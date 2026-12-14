using FamilyMoney.Configuration;
using FamilyMoney.Models;
using FamilyMoney.Models.Sync;
using FamilyMoney.State;
using FamilyMoney.Sync;
using LiteDB;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;

namespace FamilyMoney.DataAccess;

public class LiteDbRepository : IRepository
{
    private const string SyncOutboxCollectionName = "_SyncOutbox";
    private const string SyncImageOutboxCollectionName = "_SyncImageOutbox";
    private const string SyncImageMetaCollectionName = "_SyncImageMeta";

    private readonly IGlobalConfiguration _configuration;
    private readonly IAccountLocalSettingsStore _accountLocalSettings;
    private readonly ILogger<LiteDbRepository> _logger;

    public LiteDbRepository(
        IGlobalConfiguration configuration,
        IAccountLocalSettingsStore accountLocalSettings,
        ILogger<LiteDbRepository> logger)
    {
        _configuration = configuration;
        _accountLocalSettings = accountLocalSettings;
        _logger = logger;
    }

    private DatabaseConfiguration DatabaseConfiguration => _configuration.GetSelectedDatabase();

    private string DatabasePath => DatabaseConfiguration.GetResolvedPath();

    public SyncPendingChanges GetPendingSyncChanges()
    {
        using var db = OpenDatabase();
        return new SyncPendingChanges
        {
            Entities = db.GetCollection<SyncOutboxEntry>(SyncOutboxCollectionName).FindAll().ToList(),
            Images = db.GetCollection<SyncImageOutboxEntry>(SyncImageOutboxCollectionName).FindAll().ToList(),
        };
    }

    public SyncChangesBatch GetSyncChangesSince(DateTime since, int maxRecords = 2000)
    {
        if (maxRecords <= 0)
        {
            maxRecords = 2000;
        }

        if (since == DateTime.MaxValue)
        {
            return new SyncChangesBatch(new SyncPendingChanges(), since, since, false);
        }

        // since — сохранённый watermark (максимальный уже применённый LastChange).
        // Запрос намеренно включает записи на самой отметке: так не теряются
        // изменения, попавшие в ту же миллисекунду. Повтор безопасен.
        // Для страниц используется отдельный курсор Next (watermark + 1 мс).
        var effectiveSince = since;

        using var db = OpenDatabase();
        var items = new List<SyncChangeItem>();

        AddEntities(db.GetCollection<Account>(nameof(Account)));
        AddEntities(db.GetCollection<Category>(nameof(Category)));
        AddEntities(db.GetCollection<SubCategory>(nameof(SubCategory)));
        AddEntities(db.GetCollection<Transaction>(nameof(Transaction)));

        var images = new Dictionary<Guid, SyncImageOutboxEntry>();
        foreach (var meta in effectiveSince == DateTime.MinValue
                     ? db.GetCollection<SyncImageMeta>(SyncImageMetaCollectionName).FindAll()
                     : db.GetCollection<SyncImageMeta>(SyncImageMetaCollectionName)
                         .Find(x => x.LastChange >= effectiveSince))
        {
            AddImage(new SyncImageOutboxEntry
            {
                EntityId = meta.EntityId,
                LastChange = meta.LastChange,
                DeletedAt = meta.DeletedAt,
                FileName = string.IsNullOrWhiteSpace(meta.FileName) ? "image" : meta.FileName,
            });
        }

        // Старые версии писали картинки только в outbox; meta могла не существовать.
        foreach (var outbox in effectiveSince == DateTime.MinValue
                     ? db.GetCollection<SyncImageOutboxEntry>(SyncImageOutboxCollectionName).FindAll()
                     : db.GetCollection<SyncImageOutboxEntry>(SyncImageOutboxCollectionName)
                         .Find(x => x.LastChange >= effectiveSince))
        {
            AddImage(outbox);
        }

        foreach (var image in images.Values)
        {
            items.Add(new SyncChangeItem(
                image.LastChange,
                image.EntityId,
                null,
                image));
        }

        var ordered = items
            .OrderBy(item => item.LastChange)
            .ThenBy(item => item.EntityId)
            .ThenBy(item => item.Entity == null ? 1 : 0)
            .ToList();
        var selected = ordered.Take(maxRecords).ToList();

        // Не разрезаем записи с одинаковым LastChange: иначе следующая
        // страница начнётся с +1 мс и потеряет «хвост» той же миллисекунды.
        if (selected.Count > 0 && ordered.Count > selected.Count)
        {
            var lastChange = selected[^1].LastChange;
            selected.AddRange(
                ordered.Skip(selected.Count).TakeWhile(item => item.LastChange == lastChange));
        }

        var watermark = selected.Count == 0 ? since : selected[^1].LastChange;
        var next = selected.Count == 0 ? since : NextWatermark(watermark);

        return new SyncChangesBatch(
            new SyncPendingChanges
            {
                Entities = selected
                    .Where(item => item.Entity != null)
                    .Select(item => item.Entity!)
                    .ToList(),
                Images = selected
                    .Where(item => item.Image != null)
                    .Select(item => item.Image!)
                    .ToList(),
            },
            next,
            watermark,
            ordered.Count > selected.Count);

        void AddImage(SyncImageOutboxEntry candidate)
        {
            if (!images.TryGetValue(candidate.EntityId, out var existing)
                || candidate.LastChange > existing.LastChange
                || (candidate.LastChange == existing.LastChange
                    && candidate.DeletedAt != null
                    && existing.DeletedAt == null))
            {
                images[candidate.EntityId] = candidate;
            }
        }

        void AddEntities<T>(ILiteCollection<T> collection)
            where T : class, ISyncable
        {
            // Записи, созданные до появления LastChange, лежат в базе с null в этом
            // поле (DateTime.MinValue LiteDB сохраняет как отсутствующее значение).
            // Запрос «LastChange >= DateTime.MinValue» их не находит, поэтому при
            // самой первой, полной синхронизации читаем коллекцию целиком.
            var entities = effectiveSince == DateTime.MinValue
                ? collection.FindAll()
                : collection.Find(x => x.LastChange >= effectiveSince);

            foreach (var entity in entities)
            {
                var record = SyncEntitySerializer.CreateRecord(entity);
                items.Add(new SyncChangeItem(
                    record.LastChange,
                    record.Id,
                    new SyncOutboxEntry
                    {
                        EntityType = record.EntityType,
                        EntityId = record.Id,
                        LastChange = record.LastChange,
                        DeletedAt = record.DeletedAt,
                        DataJson = record.DataJson,
                    },
                    null));
            }
        }
    }

    public void ClearPendingSyncChanges(SyncPendingChanges pushed)
    {
        using var db = OpenDatabase();

        var entities = db.GetCollection<SyncOutboxEntry>(SyncOutboxCollectionName);
        foreach (var entry in pushed.Entities)
        {
            var current = entities.FindById(entry.Id);
            if (current == null)
            {
                continue;
            }

            if (current.LastChange == entry.LastChange
                && current.DeletedAt == entry.DeletedAt
                && string.Equals(current.DataJson, entry.DataJson, StringComparison.Ordinal))
            {
                entities.Delete(entry.Id);
            }
        }

        var images = db.GetCollection<SyncImageOutboxEntry>(SyncImageOutboxCollectionName);
        foreach (var image in pushed.Images)
        {
            var current = images.FindById(image.Id);
            if (current == null)
            {
                continue;
            }

            if (current.LastChange == image.LastChange
                && current.DeletedAt == image.DeletedAt
                && string.Equals(current.FileName, image.FileName, StringComparison.Ordinal))
            {
                images.Delete(image.Id);
            }
        }
    }

    public bool HasLocalData()
    {
        if (!File.Exists(DatabasePath))
        {
            return false;
        }

        using var db = OpenDatabase();
        return db.GetCollection<Account>(nameof(Account)).Count() > 0
            || db.GetCollection<Category>(nameof(Category)).Count() > 0
            || db.GetCollection<SubCategory>(nameof(SubCategory)).Count() > 0
            || db.GetCollection<Transaction>(nameof(Transaction)).Count() > 0;
    }

    public void ApplySyncDelta(SyncDelta delta)
    {
        using var _ = SyncContext.EnterApplyScope();
        using var db = OpenDatabase();

        // Страница применяется целиком: если приложение упадёт посреди страницы,
        // транзакции не останутся без своих категорий и подкатегорий.
        if (!db.BeginTrans())
        {
            throw new InvalidOperationException("Не удалось начать применение синхронизации.");
        }

        try
        {
            foreach (var record in delta.Accounts)
            {
                ApplySyncRecord(db.GetCollection<Account>(nameof(Account)), record);
            }

            foreach (var record in delta.Categories)
            {
                ApplySyncRecord(db.GetCollection<Category>(nameof(Category)), record);
            }

            foreach (var record in delta.SubCategories)
            {
                ApplySyncRecord(db.GetCollection<SubCategory>(nameof(SubCategory)), record);
            }

            foreach (var record in delta.Transactions)
            {
                ApplySyncRecord(db.GetCollection<Transaction>(nameof(Transaction)), record);
            }

            RecalculateAccountBalances(db);

            db.Commit();
        }
        catch
        {
            db.Rollback();
            throw;
        }

        _logger.LogInformation(
            "Applied sync delta {Revision} from device {DeviceId}",
            delta.Revision,
            delta.DeviceId);
    }

    public PeerApplyResult ApplyPeerDelta(SyncDelta delta, bool enqueueForPublish)
    {
        using var _ = SyncContext.EnterApplyScope();
        using var db = OpenDatabase();
        if (!db.BeginTrans())
        {
            throw new InvalidOperationException("Не удалось начать применение peer-дельты.");
        }

        var changed = new List<SyncEntityRecord>();

        try
        {
            ApplyCollection(db.GetCollection<Account>(nameof(Account)), delta.Accounts);
            ApplyCollection(db.GetCollection<Category>(nameof(Category)), delta.Categories);
            ApplyCollection(db.GetCollection<SubCategory>(nameof(SubCategory)), delta.SubCategories);
            ApplyCollection(db.GetCollection<Transaction>(nameof(Transaction)), delta.Transactions);

            RecalculateAccountBalances(db);

            if (enqueueForPublish)
            {
                foreach (var record in changed)
                {
                    EnqueuePeerRecord(db, record);
                }
            }

            db.Commit();
        }
        catch
        {
            db.Rollback();
            throw;
        }

        _logger.LogInformation(
            "Applied peer delta from device {DeviceId}: {Count} changed records",
            delta.DeviceId,
            changed.Count);

        return new PeerApplyResult(changed);

        void ApplyCollection<T>(ILiteCollection<T> collection, IEnumerable<SyncEntityRecord> records)
            where T : class, ISyncable
        {
            foreach (var record in records)
            {
                if (ApplySyncRecord(collection, record))
                {
                    changed.Add(record);
                }
            }
        }
    }

    public Task<SyncImagesApplyResult> ApplySyncedImagesAsync(
        IEnumerable<SyncImageRecord> images,
        Func<SyncImageRecord, CancellationToken, Task<Stream?>> downloadImageAsync,
        CancellationToken cancellationToken = default) =>
        ApplyImagesAsync(images, downloadImageAsync, enqueueForPublish: false, cancellationToken);

    public Task<SyncImagesApplyResult> ApplyPeerImagesAsync(
        IEnumerable<SyncImageRecord> images,
        Func<SyncImageRecord, CancellationToken, Task<Stream?>> downloadImageAsync,
        bool enqueueForPublish,
        CancellationToken cancellationToken = default) =>
        ApplyImagesAsync(images, downloadImageAsync, enqueueForPublish, cancellationToken);

    private async Task<SyncImagesApplyResult> ApplyImagesAsync(
        IEnumerable<SyncImageRecord> images,
        Func<SyncImageRecord, CancellationToken, Task<Stream?>> downloadImageAsync,
        bool enqueueForPublish,
        CancellationToken cancellationToken = default)
    {
        using var _ = SyncContext.EnterApplyScope();
        var failed = new List<Guid>();
        var applied = new List<SyncImageRecord>();

        foreach (var image in images)
        {
            try
            {
                // База открывается короткими подключениями: файл нельзя держать
                // открытым, пока картинка качается из сети — иначе сохранение
                // счёта на UI-потоке ждало бы конца загрузки.
                if (!NeedsApply(image))
                {
                    continue;
                }

                var storageId = image.EntityId.ToString();
                if (image.DeletedAt != null)
                {
                    ApplyImage(image, storageId, buffer: null);
                    continue;
                }

                await using var stream = await downloadImageAsync(image, cancellationToken);
                if (stream == null)
                {
                    _logger.LogWarning("Remote image {EntityId} was not downloaded", image.EntityId);
                    failed.Add(image.EntityId);
                    continue;
                }

                // Скачивание заканчиваем до транзакции, чтобы не держать блокировку
                // LiteDB на время сети. Байты временно лежат в памяти.
                using var buffer = new MemoryStream();
                await stream.CopyToAsync(buffer, cancellationToken);
                buffer.Position = 0;

                ApplyImage(image, storageId, buffer);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Remote image {EntityId} was not applied", image.EntityId);
                failed.Add(image.EntityId);
            }
        }

        return new SyncImagesApplyResult(failed, applied);

        bool NeedsApply(SyncImageRecord image)
        {
            using var db = OpenDatabase();
            var localMeta = db.GetCollection<SyncImageMeta>(SyncImageMetaCollectionName)
                .FindOne(x => x.EntityId == image.EntityId);

            return localMeta == null || ShouldReplaceImage(localMeta, image);
        }

        void ApplyImage(SyncImageRecord image, string storageId, MemoryStream? buffer)
        {
            using var db = OpenDatabase();
            var metaCollection = db.GetCollection<SyncImageMeta>(SyncImageMetaCollectionName);

            if (!db.BeginTrans())
            {
                throw new InvalidOperationException("Не удалось начать применение картинки.");
            }

            try
            {
                string fileName;
                if (buffer == null)
                {
                    db.FileStorage.Delete(storageId);
                    fileName = string.IsNullOrWhiteSpace(image.FileName) ? "image" : image.FileName;
                }
                else
                {
                    fileName = string.IsNullOrWhiteSpace(image.FileName) ? "image" : image.FileName;
                    db.FileStorage.Upload(storageId, fileName, buffer);
                }

                metaCollection.Upsert(new SyncImageMeta
                {
                    EntityId = image.EntityId,
                    LastChange = image.LastChange,
                    DeletedAt = image.DeletedAt,
                    FileName = fileName,
                });

                if (enqueueForPublish)
                {
                    EnqueuePeerImage(db, image);
                }

                db.Commit();
                applied.Add(image);
            }
            catch
            {
                db.Rollback();
                throw;
            }
        }
    }

    public void Checkpoint()
    {
        if (!File.Exists(DatabasePath))
        {
            return;
        }

        using var db = OpenDatabase();
        db.Checkpoint();
    }

    public void UpdateDbSchema()
    {
        _logger.LogInformation("Start update schema");

        var directory = Path.GetDirectoryName(DatabasePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        using var db = OpenDatabase();

        var subcategories = db.GetCollection<SubCategory>(nameof(SubCategory));
        subcategories.EnsureIndex(s => s.Name);

        var transactions = db.GetCollection<Transaction>(nameof(Transaction));
        transactions.EnsureIndex(t => t.Date);
        transactions.EnsureIndex(t => t.AccountId);
        transactions.EnsureIndex(t => t.SubCategoryId);

        MigrateAccountLocalFlags(db);
        BackfillSyncImageMeta(db);

        _logger.LogInformation("End update schema");
    }

    /// <summary>
    /// Заполняет метаданные картинок для баз, созданных до появления state-based P2P.
    /// Без этого старые локальные фото не попали бы в первый Wi-Fi-обмен.
    /// </summary>
    private static void BackfillSyncImageMeta(LiteDatabase db)
    {
        var collection = db.GetCollection<SyncImageMeta>(SyncImageMetaCollectionName);
        var known = collection.FindAll().Select(item => item.EntityId).ToHashSet();

        // Список файлов материализуем до вставок: иначе запись в ту же базу
        // обрывает незавершённое чтение FileStorage.
        foreach (var file in db.FileStorage.FindAll().ToList())
        {
            if (!Guid.TryParse(file.Id, out var entityId) || !known.Add(entityId))
            {
                continue;
            }

            collection.Insert(new SyncImageMeta
            {
                EntityId = entityId,
                LastChange = file.UploadDate == default ? DateTime.UtcNow : file.UploadDate,
                DeletedAt = null,
                FileName = string.IsNullOrWhiteSpace(file.Filename) ? "image" : file.Filename,
            });
        }
    }

    /// <summary>
    /// Одноразовый перенос IsHidden/IsExpanded из документов Account в локальные
    /// настройки устройства: раньше флаги хранились в базе и синхронизировались.
    /// </summary>
    private void MigrateAccountLocalFlags(LiteDatabase db)
    {
        if (_accountLocalSettings.IsSeeded)
        {
            return;
        }

        var flags = db.GetCollection(nameof(Account)).FindAll()
            .Select(doc => new AccountLocalFlags(
                doc["_id"].AsGuid,
                doc.TryGetValue("IsHidden", out var hidden) && hidden.AsBoolean,
                doc.TryGetValue("IsExpanded", out var expanded) && expanded.AsBoolean))
            .Where(f => f.IsHidden || f.IsExpanded)
            .ToList();

        _accountLocalSettings.Seed(flags);
        _logger.LogInformation("Migrated local account flags for {Count} accounts", flags.Count);
    }

    public void DoBackup()
    {
        foreach (var configuration in _configuration.Get().Databases)
        {
            if (configuration != null)
            {
                DoBackup(configuration);
            }
        }
    }

    public void DoBackup(DatabaseConfiguration configuration)
    {
        try
        {
            CreateBackup(configuration, force: false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Backup failed for database {Database}", configuration.Name);
        }
    }

    public DatabaseBackupResult BackupNow(DatabaseConfiguration configuration)
    {
        if (configuration.MaxBackups <= 0)
        {
            return new DatabaseBackupResult(false, "Резервные копии выключены: максимум равен 0.");
        }

        if (!File.Exists(configuration.GetResolvedPath()))
        {
            return new DatabaseBackupResult(false, "Файл базы не найден.");
        }

        try
        {
            var backupPath = CreateBackup(configuration, force: true);
            if (backupPath == null)
            {
                return new DatabaseBackupResult(false, "Не удалось создать копию.");
            }

            return new DatabaseBackupResult(true, "Создана копия " + Path.GetFileName(backupPath) + ".");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Backup failed for database {Database}", configuration.Name);
            return new DatabaseBackupResult(false, "Не удалось создать копию: " + ex.Message);
        }
    }

    public DatabaseBackupResult BackupToFile(DatabaseConfiguration configuration, string destinationPath)
    {
        if (configuration.MaxBackups <= 0)
        {
            return new DatabaseBackupResult(false, "Резервные копии выключены: максимум равен 0.");
        }

        if (string.IsNullOrWhiteSpace(destinationPath))
        {
            return new DatabaseBackupResult(false, "Не выбран файл резервной копии.");
        }

        var databasePath = configuration.GetResolvedPath();
        if (!File.Exists(databasePath))
        {
            return new DatabaseBackupResult(false, "Файл базы не найден.");
        }

        var destination = Path.GetFullPath(destinationPath);
        if (string.IsNullOrEmpty(Path.GetExtension(destination)))
        {
            destination += ".db";
        }

        if (PathsEqual(destination, Path.GetFullPath(databasePath)))
        {
            return new DatabaseBackupResult(false, "Нельзя сохранить копию поверх файла базы.");
        }

        try
        {
            var destinationDirectory = Path.GetDirectoryName(destination);
            if (!string.IsNullOrEmpty(destinationDirectory))
            {
                Directory.CreateDirectory(destinationDirectory);
            }

            using (var db = OpenShared(databasePath))
            {
                db.Checkpoint();
            }

            File.Copy(databasePath, destination, overwrite: true);

            var managedDirectory = Path.GetFullPath(configuration.GetResolvedBackupDirectory());
            if (!string.IsNullOrEmpty(destinationDirectory)
                && PathsEqual(Path.GetFullPath(destinationDirectory), managedDirectory))
            {
                var others = ListBackupFiles(managedDirectory)
                    .Where(file => !PathsEqual(file.FullName, destination))
                    .Skip(Math.Max(0, configuration.MaxBackups - 1));
                foreach (var file in others)
                {
                    file.Delete();
                }
            }

            _logger.LogInformation("Backup created at {Path}", destination);
            return new DatabaseBackupResult(true, "Создана копия " + Path.GetFileName(destination) + ".");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Backup failed for database {Database}", configuration.Name);
            return new DatabaseBackupResult(false, "Не удалось создать копию: " + ex.Message);
        }
    }

    public DatabaseBackupResult RestoreFromFile(DatabaseConfiguration configuration, string backupPath)
    {
        if (string.IsNullOrWhiteSpace(backupPath) || !File.Exists(backupPath))
        {
            return new DatabaseBackupResult(false, "Файл резервной копии не найден.");
        }

        var source = Path.GetFullPath(backupPath);
        var databasePath = Path.GetFullPath(configuration.GetResolvedPath());
        if (PathsEqual(source, databasePath))
        {
            return new DatabaseBackupResult(false, "Выбран файл текущей базы, а не резервная копия.");
        }

        try
        {
            EnsureDatabaseFile(source);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Backup file {Path} cannot be opened", source);
            return new DatabaseBackupResult(false, "Выбранный файл не является базой данных.");
        }

        try
        {
            var directory = Path.GetDirectoryName(databasePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            string? safetyName = null;
            if (File.Exists(databasePath))
            {
                using (var db = OpenShared(databasePath))
                {
                    db.Checkpoint();
                }

                safetyName = Path.GetFileName(SaveSafetyCopy(configuration, databasePath, source));
            }

            InstallDatabaseFile(source, databasePath);
            _logger.LogInformation("Database {Database} restored from {Path}", configuration.Name, source);
            var message = safetyName == null
                ? "База восстановлена из " + Path.GetFileName(source) + "."
                : "База восстановлена из " + Path.GetFileName(source) + ". Прежнее состояние сохранено в " + safetyName + ".";
            return new DatabaseBackupResult(true, message);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Restore failed for database {Database}", configuration.Name);
            return new DatabaseBackupResult(false, "Не удалось восстановить базу: " + ex.Message);
        }
    }

    /// <summary>
    /// Снимок одной базы рядом с её файлом. Без force повторно не копирует файл с тем же содержимым.
    /// При MaxBackups не больше нуля ничего не делает. Возвращает путь созданного файла.
    /// </summary>
    private string? CreateBackup(DatabaseConfiguration configuration, bool force)
    {
        if (configuration.MaxBackups <= 0)
        {
            return null;
        }

        var databasePath = configuration.GetResolvedPath();
        if (!File.Exists(databasePath))
        {
            _logger.LogInformation("Backup skipped, database file is missing: {Path}", databasePath);
            return null;
        }

        var backupDirectory = configuration.GetResolvedBackupDirectory();
        Directory.CreateDirectory(backupDirectory);

        var source = new FileInfo(databasePath);
        var newest = ListBackupFiles(backupDirectory).FirstOrDefault();
        if (!force && newest != null && HasSameContent(source, newest))
        {
            _logger.LogInformation("Backup skipped, database {Database} is unchanged", configuration.Name);
            return null;
        }

        using (var db = OpenShared(databasePath))
        {
            db.Checkpoint();
        }

        source.Refresh();
        var backupPath = Path.Combine(backupDirectory, configuration.GetSuggestedBackupFileName(DateTime.Now));
        if (File.Exists(backupPath))
        {
            backupPath = Path.Combine(
                backupDirectory,
                DateTime.Now.ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture) + ".db");
        }

        File.Copy(databasePath, backupPath, overwrite: false);

        foreach (var file in ListBackupFiles(backupDirectory).Skip(configuration.MaxBackups))
        {
            file.Delete();
        }

        _logger.LogInformation("Backup created at {Path}", backupPath);
        return backupPath;
    }

    private static List<FileInfo> ListBackupFiles(string backupDirectory)
    {
        return Directory.EnumerateFiles(backupDirectory, "*.db")
            .Select(path => new FileInfo(path))
            .OrderByDescending(file => file.LastWriteTimeUtc)
            .ThenByDescending(file => file.Name, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// Одинаковое время и размер — быстрый путь после копирования с сохранением даты.
    /// Если время сдвинулось, а размер тот же, сравнивается хеш: открытие базы
    /// не должно создавать новую копию, а правка того же размера должна.
    /// </summary>
    private static bool HasSameContent(FileInfo source, FileInfo backup)
    {
        if (source.Length != backup.Length)
        {
            return false;
        }

        if (source.LastWriteTimeUtc == backup.LastWriteTimeUtc)
        {
            return true;
        }

        return HashFile(source.FullName).AsSpan().SequenceEqual(HashFile(backup.FullName));
    }

    private static byte[] HashFile(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return SHA256.HashData(stream);
    }

    private string SaveSafetyCopy(DatabaseConfiguration configuration, string databasePath, string sourcePath)
    {
        var backupDirectory = configuration.GetResolvedBackupDirectory();
        Directory.CreateDirectory(backupDirectory);
        var safetyPath = Path.Combine(backupDirectory, configuration.GetSuggestedBackupFileName(DateTime.Now));
        var attempt = 0;
        while (File.Exists(safetyPath) || PathsEqual(safetyPath, sourcePath) || PathsEqual(safetyPath, databasePath))
        {
            attempt++;
            safetyPath = Path.Combine(
                backupDirectory,
                DateTime.Now.ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture) + "_" + attempt.ToString(CultureInfo.InvariantCulture) + ".db");
        }

        File.Copy(databasePath, safetyPath, overwrite: false);
        return safetyPath;
    }

    private void EnsureDatabaseFile(string path)
    {
        using var db = OpenShared(path, readOnly: true);
        _ = db.GetCollectionNames().ToList();
    }

    private static void InstallDatabaseFile(string sourcePath, string databasePath)
    {
        var temp = databasePath + ".restore";
        File.Copy(sourcePath, temp, overwrite: true);
        try
        {
            if (!File.Exists(databasePath))
            {
                File.Move(temp, databasePath);
                return;
            }

            File.Replace(temp, databasePath, destinationBackupFileName: null, ignoreMetadataErrors: true);
        }
        catch
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }

            throw;
        }
    }

    private static bool PathsEqual(string left, string right)
    {
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return string.Equals(
            left.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            right.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            comparison);
    }

    public void UpdateImage(Guid id, string fileName, Stream stream)
    {
        var strId = id.ToString();
        using var db = OpenDatabase();
        db.FileStorage.Upload(strId, fileName, stream);
        EnqueueImageUpload(db, id, fileName);
    }

    public void RemoveImage(Guid id)
    {
        using var db = OpenDatabase();
        db.FileStorage.Delete(id.ToString());
        EnqueueImageDelete(db, id);
    }

    public Stream? TryGetImage(Guid id)
    {
        var strId = id.ToString();
        using var db = OpenDatabase();
        var file = db.FileStorage.FindById(strId);
        if (file != null)
        {
            var memoryStream = new MemoryStream();
            file.CopyTo(memoryStream);
            memoryStream.Position = 0;

            return memoryStream;
        }

        return null;
    }

    public Account GetAccount(Guid id)
    {
        using var db = OpenDatabase();
        var collection = db.GetCollection<Account>(nameof(Account));
        return collection.FindOne(c => c.Id == id);
    }

    public IEnumerable<Account> GetAccounts() => GetAccounts(includeDeleted: false);

    public IEnumerable<Account> GetAccounts(bool includeDeleted)
    {
        using var db = OpenDatabase();
        var collection = db.GetCollection<Account>(nameof(Account));

        return includeDeleted
            ? collection.FindAll().ToList()
            : collection.Find(a => a.DeletedAt == null).ToList();
    }

    public void RecalculateAccountBalances()
    {
        using var db = OpenDatabase();
        RecalculateAccountBalances(db);
    }

    public void UpdateAccount(Account account)
    {
        Touch(account);
        using var db = OpenDatabase();
        var collection = db.GetCollection<Account>(nameof(Account));
        collection.Upsert(account);
        EnqueueEntity(db, account);
    }

    public void DeleteAccount(Guid id)
    {
        using var db = OpenDatabase();
        var collection = db.GetCollection<Account>(nameof(Account));
        var account = collection.FindOne(c => c.Id == id);
        if (account == null)
        {
            return;
        }

        MarkDeleted(account);
        collection.Upsert(account);
        EnqueueEntity(db, account);
        EnqueueImageDelete(db, id);
        db.FileStorage.Delete(id.ToString());
    }

    public void UpdateCategroty(Category category)
    {
        Touch(category);
        using var db = OpenDatabase();
        var collection = db.GetCollection<Category>(nameof(Category));
        collection.Upsert(category);
        EnqueueEntity(db, category);
    }

    public Category GetCategory(Guid id)
    {
        using var db = OpenDatabase();
        var collection = db.GetCollection<Category>(nameof(Category));
        return collection.FindOne(c => c.Id == id);
    }

    public IEnumerable<Category> GetCategories()
    {
        using var db = OpenDatabase();
        var collection = db.GetCollection<Category>(nameof(Category));
        return collection.Find(c => c.DeletedAt == null).ToList();
    }

    public SubCategory GetSubCategory(Guid id)
    {
        using var db = OpenDatabase();
        var collection = db.GetCollection<SubCategory>(nameof(SubCategory));
        return collection.FindOne(c => c.Id == id);
    }

    public SubCategory GetOrCreateSubCategory(Guid? categoryId, string name, Func<SubCategory> factory)
    {
        using var db = OpenDatabase();
        var collection = db.GetCollection<SubCategory>(nameof(SubCategory));
        var result = collection.Query()
                        .Where(s => s.CategoryId == categoryId && s.Name == name && s.DeletedAt == null)
                        .FirstOrDefault();

        if (result == null)
        {
            result = collection.Query()
                            .Where(s => s.CategoryId == categoryId && s.Name.ToLower() == name.ToLower() && s.DeletedAt == null)
                            .FirstOrDefault();
        }

        if (result == null)
        {
            result = factory();
            Touch(result);
            collection.Insert(result);
            EnqueueEntity(db, result);
        }

        return result;
    }

    public IEnumerable<SubCategory> GetSubCategories()
    {
        using var db = OpenDatabase();
        var collection = db.GetCollection<SubCategory>(nameof(SubCategory));
        return collection.Find(s => s.DeletedAt == null).ToList();
    }

    public void UpdateSubCategory(SubCategory subCategory)
    {
        Touch(subCategory);
        using var db = OpenDatabase();
        var collection = db.GetCollection<SubCategory>(nameof(SubCategory));
        collection.Upsert(subCategory);
        EnqueueEntity(db, subCategory);
    }

    public IReadOnlyDictionary<Guid, int> CountActiveTransactionsBySubCategories(IEnumerable<Guid> subCategoryIds)
    {
        ArgumentNullException.ThrowIfNull(subCategoryIds);
        var ids = subCategoryIds.Distinct().ToList();
        var result = ids.ToDictionary(id => id, _ => 0);
        if (ids.Count == 0)
        {
            return result;
        }

        using var db = OpenDatabase();
        var collection = db.GetCollection<Transaction>(nameof(Transaction));
        var transactions = collection.Query()
            .Where(SubCategoryIdsEqual(ids))
            .Where(t => t.DeletedAt == null)
            .ToList();

        foreach (var transaction in transactions)
        {
            if (transaction.SubCategoryId is Guid id && result.ContainsKey(id))
            {
                result[id]++;
            }
        }

        return result;
    }

    public void MergeSubCategories(Guid targetId, IReadOnlyCollection<Guid> sourceIds)
    {
        ArgumentNullException.ThrowIfNull(sourceIds);
        var sources = sourceIds.Distinct().ToList();
        if (sources.Count == 0)
        {
            throw new InvalidOperationException("Нужно выбрать хотя бы одну подкатегорию для объединения.");
        }

        if (sources.Contains(targetId))
        {
            throw new InvalidOperationException("Оставшаяся подкатегория не может быть среди удаляемых.");
        }

        using var db = OpenDatabase();
        if (!db.BeginTrans())
        {
            throw new InvalidOperationException("Не удалось начать объединение подкатегорий.");
        }

        try
        {
            var subCategories = db.GetCollection<SubCategory>(nameof(SubCategory));
            var target = subCategories.FindOne(s => s.Id == targetId);
            if (target == null || target.DeletedAt != null)
            {
                throw new InvalidOperationException("Оставшаяся подкатегория не найдена.");
            }

            var sourceEntities = new List<SubCategory>(sources.Count);
            foreach (var sourceId in sources)
            {
                var source = subCategories.FindOne(s => s.Id == sourceId);
                if (source == null || source.DeletedAt != null)
                {
                    throw new InvalidOperationException("Подкатегория для объединения не найдена.");
                }

                if (source.CategoryId != target.CategoryId || source.GetType() != target.GetType())
                {
                    throw new InvalidOperationException("Объединять можно только подкатегории одной категории.");
                }

                sourceEntities.Add(source);
            }

            var transactions = db.GetCollection<Transaction>(nameof(Transaction));
            var affected = transactions.Query()
                .Where(SubCategoryIdsEqual(sources))
                .ToList();
            var changedAt = DateTime.UtcNow;
            foreach (var transaction in affected)
            {
                transaction.SubCategoryId = targetId;
                transaction.LastChange = changedAt;
                transactions.Upsert(transaction);
                EnqueueEntity(db, transaction);
            }

            foreach (var source in sourceEntities)
            {
                MarkDeleted(source);
                subCategories.Upsert(source);
                EnqueueEntity(db, source);
            }

            db.Commit();
        }
        catch
        {
            db.Rollback();
            throw;
        }
    }

    private static BsonExpression SubCategoryIdsEqual(IReadOnlyList<Guid> ids)
    {
        if (ids.Count == 1)
        {
            return Query.EQ(nameof(Transaction.SubCategoryId), ids[0]);
        }

        return Query.Or(ids.Select(id => Query.EQ(nameof(Transaction.SubCategoryId), id)).ToArray());
    }

    public IEnumerable<SubCategoryLastSum> GetLastSumsBySubCategories(DateTime from, IEnumerable<Guid> subCategoryIds)
    {
        var requestedIds = subCategoryIds.Distinct().ToHashSet();
        if (requestedIds.Count == 0)
        {
            return [];
        }

        using var db = OpenDatabase();
        var collection = db.GetCollection<Transaction>(nameof(Transaction));

        // Один проход по операциям вместо отдельного запроса и BeginTrans/Rollback
        // на каждую подкатегорию. В Shared-режиме транзакция на каждую из сотен
        // подкатегорий занимала секунды и задерживала открытие формы операции.
        var rows = collection.Query()
            .Where(t => t.Date >= from
                && t.DeletedAt == null
                && t.SubCategoryId != null)
            .Select(t => new { t.SubCategoryId, t.Date, t.Sum, t.LastChange })
            .ToList();

        var latestBySubCategory = new Dictionary<Guid, (DateTime Date, DateTime LastChange, decimal Sum)>();
        foreach (var row in rows)
        {
            if (row.SubCategoryId is not Guid id || !requestedIds.Contains(id))
            {
                continue;
            }

            if (!latestBySubCategory.TryGetValue(id, out var current)
                || row.Date > current.Date
                || (row.Date == current.Date && row.LastChange > current.LastChange))
            {
                latestBySubCategory[id] = (row.Date, row.LastChange, row.Sum);
            }
        }

        return latestBySubCategory
            .Select(pair => new SubCategoryLastSum(pair.Key, pair.Value.Sum))
            .ToList();
    }

    public IEnumerable<SubCategoryCommentSuggestions> GetCommentSuggestionsBySubCategories(DateTime from)
    {
        using var db = OpenDatabase();
        var collection = db.GetCollection<Transaction>(nameof(Transaction));

        var rows = collection.Query()
            .Where(t => t.Date >= from
                && t.DeletedAt == null
                && !string.IsNullOrEmpty(t.Comment)
                && t.CategoryId != null
                && t.SubCategoryId != null)
            .Select(t => new { t.CategoryId, t.SubCategoryId, t.Comment, t.Date, t.LastChange })
            .ToList();

        return rows
            .GroupBy(t => (CategoryId: t.CategoryId!.Value, SubCategoryId: t.SubCategoryId!.Value))
            .Select(g => new SubCategoryCommentSuggestions(
                g.Key.CategoryId,
                g.Key.SubCategoryId,
                CommentSuggestionBuilder.Build(g.Select(t =>
                    new CommentCandidate(t.Date, t.LastChange, t.Comment!))).ToList()))
            .ToList();
    }

    public IEnumerable<SubCategoryTags> GetTagsBySubCategories(DateTime from)
    {
        using var db = OpenDatabase();
        var collection = db.GetCollection<Transaction>(nameof(Transaction));

        return collection.Query()
            .Where(t => t.Date >= from && t.DeletedAt == null && t.SubCategoryId != null && t.CategoryId != null)
            .ToList()
            .Where(t => t.Tags is { Length: > 0 })
            .GroupBy(t => (CategoryId: t.CategoryId!.Value, SubCategoryId: t.SubCategoryId!.Value))
            .Select(g => new SubCategoryTags(
                g.Key.SubCategoryId,
                g.Key.CategoryId,
                g.SelectMany(t => t.Tags!)
                    .Where(tag => !string.IsNullOrWhiteSpace(tag))
                    .Select(tag => tag.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(tag => tag)
                    .ToList()))
            .ToList();
    }

    public IEnumerable<Transaction> GetTransactions(TransactionsFilter filter)
    {
        using var db = OpenDatabase();
        var collection = db.GetCollection<Transaction>(nameof(Transaction));

        var query = collection.Query()
            .Where(t => t.Date >= filter.PeriodFrom && t.Date <= filter.PeriodTo && t.DeletedAt == null);

        if (filter.AccountId.HasValue)
        {
            var accountsCollection = db.GetCollection<Account>(nameof(Account));
            var accounts = accountsCollection.Find(a => a.Id == filter.AccountId || a.ParentId == filter.AccountId);
            var queries = new List<BsonExpression>();
            foreach (var account in accounts)
            {
                queries.Add(Query.EQ(nameof(Transaction.AccountId), account.Id));
                queries.Add(Query.EQ(nameof(TransferTransaction.ToAccountId), account.Id));
            }

            query = query.Where(Query.Or(queries.ToArray()));
        }

        return query.OrderByDescending(t => t.Date)
            .ToList();
    }

    public Transaction? GetTransaction(Guid id)
    {
        using var db = OpenDatabase();
        var collection = db.GetCollection<Transaction>(nameof(Transaction));
        var transaction = collection.FindById(id);
        return transaction is { DeletedAt: not null } ? null : transaction;
    }

    public void DeleteTransaction(Guid id)
    {
        using var db = OpenDatabase();
        var collection = db.GetCollection<Transaction>(nameof(Transaction));
        var transaction = collection.FindById(id);
        if (transaction == null)
        {
            return;
        }

        MarkDeleted(transaction);
        collection.Upsert(transaction);
        EnqueueEntity(db, transaction);
    }

    public void UpdateTransaction(Transaction transaction)
    {
        if (transaction.LastChange == default)
        {
            transaction.LastChange = DateTime.UtcNow;
        }

        transaction.DeletedAt = null;
        using var db = OpenDatabase();
        var collection = db.GetCollection<Transaction>(nameof(Transaction));
        collection.Upsert(transaction);
        EnqueueEntity(db, transaction);
    }

    public void InsertTransactions(IEnumerable<Transaction> transactions)
    {
        var items = transactions.ToList();
        using var db = OpenDatabase();
        var collection = db.GetCollection<Transaction>(nameof(Transaction));
        foreach (var transaction in items)
        {
            Touch(transaction);
            collection.Insert(transaction);
            EnqueueEntity(db, transaction);
        }
    }

    /// <summary>Сколько раз пробуем открыть файл, если его держит внешний процесс.</summary>
    private const int OpenAttempts = 3;

    /// <summary>Пауза между попытками, если файл занят внешним процессом.</summary>
    private const int OpenRetryDelayMs = 50;

    /// <summary>Открытие дольше этого пишем в журнал: это уже заметно пользователю.</summary>
    private const int SlowOpenThresholdMs = 300;

    // Раньше база открывалась в Direct-режиме, и второй LiteDatabase в том же
    // процессе получал sharing violation: фоновая пересборка списка операций
    // держит файл, а UI-поток в это время сохраняет счёт. Повторы с Thread.Sleep
    // на UI-потоке превращали эту гонку в секундное «зависание», а после десяти
    // неудач — в исключение посреди сохранения. Shared-режим разрешает нескольким
    // подключениям работать с одним файлом одновременно, поэтому гонки нет.
    private LiteDatabase OpenDatabase() => OpenShared(DatabasePath);

    private LiteDatabase OpenShared(string databasePath, bool readOnly = false)
    {
        var started = Stopwatch.StartNew();

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var database = new LiteDatabase(new ConnectionString
                {
                    Filename = databasePath,
                    Connection = ConnectionType.Shared,
                    ReadOnly = readOnly,
                });

                // Медленное открытие — симптом внешней блокировки (сетевой диск,
                // антивирус, облачная папка). Без этой записи такое «зависание»
                // не видно в журнале вообще.
                if (started.ElapsedMilliseconds > SlowOpenThresholdMs)
                {
                    _logger.LogWarning(
                        "Opening database {Path} took {Elapsed} ms (attempt {Attempt})",
                        databasePath,
                        started.ElapsedMilliseconds,
                        attempt);
                }

                return database;
            }
            catch (IOException ex) when (attempt < OpenAttempts && IsDatabaseBusy(ex))
            {
                _logger.LogWarning(
                    ex,
                    "Database {Path} is busy, retry {Attempt}/{Attempts}",
                    databasePath,
                    attempt,
                    OpenAttempts);
                Thread.Sleep(OpenRetryDelayMs);
            }
        }
    }

    private static bool IsDatabaseBusy(IOException ex) =>
        ex.HResult == unchecked((int)0x80070020)
        || ex.HResult == unchecked((int)0x80070021);

    private void RecalculateAccountBalances(LiteDatabase db)
    {
        var accounts = db.GetCollection<Account>(nameof(Account)).Find(a => a.DeletedAt == null).ToList();
        var transactions = db.GetCollection<Transaction>(nameof(Transaction)).Find(t => t.DeletedAt == null).ToList();
        var sums = AccountBalanceCalculator.Calculate(accounts, transactions);
        var collection = db.GetCollection<Account>(nameof(Account));

        foreach (var account in accounts)
        {
            if (account.IsGroup)
            {
                if (account.Sum != 0m)
                {
                    account.Sum = 0m;
                    collection.Update(account);
                }

                continue;
            }

            if (!sums.TryGetValue(account.Id, out var sum))
            {
                continue;
            }

            if (account.Sum != sum)
            {
                account.Sum = sum;
                collection.Update(account);
            }
        }
    }

    private static void EnqueueEntity(LiteDatabase db, ISyncable entity)
    {
        if (SyncContext.IsApplying)
        {
            return;
        }

        var collection = db.GetCollection<SyncOutboxEntry>(SyncOutboxCollectionName);
        var record = SyncEntitySerializer.CreateRecord(entity);
        var existing = collection.FindOne(x => x.EntityType == record.EntityType && x.EntityId == record.Id);
        if (existing != null)
        {
            existing.LastChange = record.LastChange;
            existing.DeletedAt = record.DeletedAt;
            existing.DataJson = record.DataJson;
            collection.Update(existing);
            return;
        }

        collection.Insert(new SyncOutboxEntry
        {
            EntityType = record.EntityType,
            EntityId = record.Id,
            LastChange = record.LastChange,
            DeletedAt = record.DeletedAt,
            DataJson = record.DataJson,
        });
    }

    private static void EnqueueImageUpload(LiteDatabase db, Guid entityId, string fileName)
    {
        if (SyncContext.IsApplying)
        {
            return;
        }

        var now = DateTime.UtcNow;
        var collection = db.GetCollection<SyncImageOutboxEntry>(SyncImageOutboxCollectionName);
        var existing = collection.FindOne(x => x.EntityId == entityId);
        if (existing != null)
        {
            existing.LastChange = now;
            existing.DeletedAt = null;
            existing.FileName = fileName;
            collection.Update(existing);
        }
        else
        {
            collection.Insert(new SyncImageOutboxEntry
            {
                EntityId = entityId,
                LastChange = now,
                FileName = fileName,
            });
        }

        // _SyncImageMeta — канонические метаданные для state-based P2P.
        db.GetCollection<SyncImageMeta>(SyncImageMetaCollectionName).Upsert(new SyncImageMeta
        {
            EntityId = entityId,
            LastChange = now,
            DeletedAt = null,
            FileName = fileName,
        });
    }

    private static void EnqueueImageDelete(LiteDatabase db, Guid entityId)
    {
        if (SyncContext.IsApplying)
        {
            return;
        }

        var now = DateTime.UtcNow;
        var collection = db.GetCollection<SyncImageOutboxEntry>(SyncImageOutboxCollectionName);
        var existing = collection.FindOne(x => x.EntityId == entityId);
        if (existing != null)
        {
            existing.LastChange = now;
            existing.DeletedAt = now;
            collection.Update(existing);
        }
        else
        {
            collection.Insert(new SyncImageOutboxEntry
            {
                EntityId = entityId,
                LastChange = now,
                DeletedAt = now,
            });
        }

        var metaCollection = db.GetCollection<SyncImageMeta>(SyncImageMetaCollectionName);
        var meta = metaCollection.FindOne(x => x.EntityId == entityId);
        metaCollection.Upsert(new SyncImageMeta
        {
            EntityId = entityId,
            LastChange = now,
            DeletedAt = now,
            FileName = meta?.FileName ?? "image",
        });
    }

    private static bool ShouldReplaceImage(SyncImageMeta local, SyncImageRecord remote)
    {
        if (remote.LastChange > local.LastChange)
        {
            return true;
        }

        if (remote.LastChange < local.LastChange)
        {
            return false;
        }

        return remote.DeletedAt.HasValue && !local.DeletedAt.HasValue;
    }

    private static bool ApplySyncRecord<T>(ILiteCollection<T> collection, SyncEntityRecord record)
        where T : class, ISyncable
    {
        var existing = collection.FindOne(x => x.Id == record.Id);
        if (record.DeletedAt != null)
        {
            if (existing == null)
            {
                // Локальной записи нет, но tombstone всё равно считаем изменением:
                // публикатор должен отправить удаление в облако.
                return true;
            }

            if (!ShouldReplaceSyncRecord(existing, record))
            {
                return false;
            }

            existing.LastChange = record.LastChange;
            existing.DeletedAt = record.DeletedAt;
            collection.Update(existing);
            return true;
        }

        var entity = SyncEntitySerializer.Deserialize(record) as T;
        if (entity == null)
        {
            return false;
        }

        if (existing != null && !ShouldReplaceSyncRecord(existing, record))
        {
            return false;
        }

        collection.Upsert(entity);
        return true;
    }

    private static void EnqueuePeerRecord(LiteDatabase db, SyncEntityRecord record)
    {
        var collection = db.GetCollection<SyncOutboxEntry>(SyncOutboxCollectionName);
        var existing = collection.FindOne(x => x.EntityType == record.EntityType && x.EntityId == record.Id);

        if (existing != null)
        {
            if (existing.LastChange > record.LastChange)
            {
                return;
            }

            if (existing.LastChange == record.LastChange
                && !(record.DeletedAt.HasValue && !existing.DeletedAt.HasValue))
            {
                return;
            }

            existing.LastChange = record.LastChange;
            existing.DeletedAt = record.DeletedAt;
            existing.DataJson = record.DataJson;
            collection.Update(existing);
            return;
        }

        collection.Insert(new SyncOutboxEntry
        {
            EntityType = record.EntityType,
            EntityId = record.Id,
            LastChange = record.LastChange,
            DeletedAt = record.DeletedAt,
            DataJson = record.DataJson,
        });
    }

    private static void EnqueuePeerImage(LiteDatabase db, SyncImageRecord image)
    {
        var collection = db.GetCollection<SyncImageOutboxEntry>(SyncImageOutboxCollectionName);
        var existing = collection.FindOne(x => x.EntityId == image.EntityId);
        var fileName = string.IsNullOrWhiteSpace(image.FileName) ? "image" : image.FileName;

        if (existing != null)
        {
            if (existing.LastChange > image.LastChange)
            {
                return;
            }

            if (existing.LastChange == image.LastChange
                && !(image.DeletedAt.HasValue && !existing.DeletedAt.HasValue))
            {
                return;
            }

            existing.LastChange = image.LastChange;
            existing.DeletedAt = image.DeletedAt;
            existing.FileName = fileName;
            collection.Update(existing);
            return;
        }

        collection.Insert(new SyncImageOutboxEntry
        {
            EntityId = image.EntityId,
            LastChange = image.LastChange,
            DeletedAt = image.DeletedAt,
            FileName = fileName,
        });
    }

    private static bool ShouldReplaceSyncRecord(ISyncable existing, SyncEntityRecord incoming)
    {
        if (incoming.LastChange > existing.LastChange)
        {
            return true;
        }

        if (incoming.LastChange < existing.LastChange)
        {
            return false;
        }

        return incoming.DeletedAt.HasValue && !existing.DeletedAt.HasValue;
    }

    private static DateTime NextWatermark(DateTime lastChange) =>
        lastChange == DateTime.MaxValue
            ? DateTime.MaxValue
            : lastChange.AddMilliseconds(1);

    private sealed record SyncChangeItem(
        DateTime LastChange,
        Guid EntityId,
        SyncOutboxEntry? Entity,
        SyncImageOutboxEntry? Image);

    private static void Touch(ISyncable entity)
    {
        entity.LastChange = DateTime.UtcNow;
        entity.DeletedAt = null;
    }

    private static void MarkDeleted(ISyncable entity)
    {
        entity.LastChange = DateTime.UtcNow;
        entity.DeletedAt = DateTime.UtcNow;
    }
}
