using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using FamilyMoney.Configuration;
using FamilyMoney.DataAccess;
using FamilyMoney.Messages;
using FamilyMoney.Services;
using FamilyMoney.State;
using FamilyMoney.Sync;
using FamilyMoney.Updates;
using FamilyMoney.Utils;
using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;

namespace FamilyMoney.ViewModels.Settings;

public partial class SettingsViewModel : ViewModelBase
{
    private readonly IGlobalConfiguration _configuration;
    private readonly IDatabaseBackup _databaseBackup;
    private readonly IFilePickerService _filePickerService;
    private readonly ISyncService _syncService;
    private readonly SyncConnectionTester _connectionTester;
    private readonly IQrScannerService? _qrScanner;
    private readonly IRepository _repository;

    /// <summary>На Linux диалоги идут через XDG-портал: без него кнопки молча не работали бы.</summary>
    private const string FilePickerUnavailableMessage =
        "Файловый диалог недоступен: в системе нет xdg-desktop-portal. " +
        "Путь можно вписать вручную в поле рядом.";

    public ObservableCollection<DatabaseViewModel> Databases { get; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(
        nameof(EditDatabaseCommand),
        nameof(ConfigureSyncCommand),
        nameof(DeleteDatabaseCommand),
        nameof(SetActiveDatabaseCommand),
        nameof(BackupNowCommand),
        nameof(RestoreBackupCommand),
        nameof(TestSyncConnectionCommand))]
    public partial DatabaseViewModel? SelectedDatabase { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SyncNowCommand))]
    public partial bool IsSyncing { get; set; }

    [ObservableProperty]
    public partial string SyncStatus { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(TestSyncConnectionCommand))]
    public partial bool IsTestingSync { get; set; }

    [ObservableProperty]
    public partial string SyncTestStatus { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(BackupNowCommand))]
    [NotifyCanExecuteChangedFor(nameof(RestoreBackupCommand))]
    public partial bool IsBackingUp { get; set; }

    [ObservableProperty]
    public partial string BackupStatus { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string IconSuggestionsStatus { get; set; } =
        "Пустые счета и категории получат иконку по названию. Картинки и уже заданные иконки не меняются.";

    [ObservableProperty]
    public partial decimal DepositWarningDays { get; set; } = RootConfiguration.DefaultDepositWarningDays;

    private bool _suppressDepositWarningWrite;

    public bool IsSyncAvailable => _syncService.IsEnabled;

    /// <summary>На устройстве доступен сценарий синхронизации по Wi-Fi (сканер QR).</summary>
    public bool CanPeerSync => PeerSync.IsAvailable;

    /// <summary>Есть хотя бы один способ синхронизации: облако или Wi-Fi.</summary>
    public bool HasAnySync => IsSyncAvailable || CanPeerSync;

    public bool IsQrImportAvailable => _qrScanner != null;

    public PeerSyncClientViewModel PeerSync { get; }

    public UpdateViewModel Update { get; }

    public SettingsViewModel(
        IGlobalConfiguration configuration,
        IDatabaseBackup databaseBackup,
        IFilePickerService filePickerService,
        ISyncService syncService,
        SyncConnectionTester connectionTester,
        IRepository repository,
        LocalSyncStateStore localState,
        IAccountLocalSettingsStore accountLocalSettings,
        IUpdateService updateService,
        IUpdatePreferences updatePreferences,
        IAppLifecycle appLifecycle,
        IQrScannerService? qrScanner = null,
        ILocalNetworkPermissionService? localNetworkPermission = null)
    {
        _configuration = configuration;
        _databaseBackup = databaseBackup;
        _filePickerService = filePickerService;
        _syncService = syncService;
        _connectionTester = connectionTester;
        _qrScanner = qrScanner;
        _repository = repository;
        Update = new UpdateViewModel(updateService, updatePreferences, appLifecycle);
        PeerSync = new PeerSyncClientViewModel(
            configuration,
            repository,
            localState,
            qrScanner,
            localNetworkPermission,
            null,
            accountLocalSettings);
        Load();
    }

    private void Load()
    {
        Databases.Clear();
        var root = _configuration.Get();
        var selectedIndex = root.SelectedDatabaseIndex;

        for (var i = 0; i < root.Databases.Length; i++)
        {
            var database = new DatabaseViewModel();
            database.FillFrom(root.Databases[i]);
            database.IsSelected = i == selectedIndex;
            Databases.Add(database);
        }

        if (Databases.Count > 0 && !Databases.Any(d => d.IsSelected))
        {
            Databases[0].IsSelected = true;
        }

        SelectedDatabase = Databases.FirstOrDefault(d => d.IsSelected) ?? Databases.FirstOrDefault();
        _suppressDepositWarningWrite = true;
        DepositWarningDays = root.GetDepositWarningDays();
        _suppressDepositWarningWrite = false;
        RefreshSyncState();
    }

    public void UpdateSyncStatus()
    {
        RefreshSyncState();
    }

    private void RefreshSyncState()
    {
        OnPropertyChanged(nameof(IsSyncAvailable));
        OnPropertyChanged(nameof(HasAnySync));

        var sync = _configuration.GetSelectedDatabase().GetSyncConfiguration();
        SyncStatus = IsSyncAvailable
            ? $"Синхронизация включена: {ProviderTitle(sync.Provider)}"
            : "Синхронизация отключена";
        SyncNowCommand.NotifyCanExecuteChanged();
        TestSyncConnectionCommand.NotifyCanExecuteChanged();
    }

    private static string ProviderTitle(SyncProvider provider) => provider switch
    {
        SyncProvider.S3 => "S3",
        SyncProvider.WebDav => "WebDAV",
        SyncProvider.Folder => "папка",
        _ => "не настроена",
    };

    [RelayCommand]
    public async Task AddDatabaseAsync()
    {
        var database = DatabaseViewModel.CreateNew(_filePickerService);
        var result = await WeakReferenceMessenger.Default.Send(new ModelEditMessage<DatabaseViewModel>(database));
        if (result == null)
        {
            return;
        }

        if (Databases.Count == 0)
        {
            result.IsSelected = true;
        }

        Databases.Add(result);
        Save();
        SelectedDatabase = result;
        DeleteDatabaseCommand.NotifyCanExecuteChanged();
        RefreshSyncState();
    }

    [RelayCommand(CanExecute = nameof(CanEditOrDelete))]
    public async Task EditDatabaseAsync()
    {
        if (SelectedDatabase == null)
        {
            return;
        }

        var copy = SelectedDatabase.Clone(_filePickerService);
        var result = await WeakReferenceMessenger.Default.Send(new ModelEditMessage<DatabaseViewModel>(copy));
        if (result == null)
        {
            return;
        }

        SelectedDatabase.ApplyFrom(result);
        Save();
        RefreshSyncState();
    }

    [RelayCommand(CanExecute = nameof(CanEditOrDelete))]
    public async Task ConfigureSyncAsync()
    {
        if (SelectedDatabase == null)
        {
            return;
        }

        var copy = SelectedDatabase.Clone(_filePickerService);
        copy.InitialTabIndex = 1;
        var result = await WeakReferenceMessenger.Default.Send(new ModelEditMessage<DatabaseViewModel>(copy));
        if (result == null)
        {
            return;
        }

        SelectedDatabase.ApplyFrom(result);
        Save();
        RefreshSyncState();
    }

    [RelayCommand(CanExecute = nameof(CanDelete))]
    public async Task DeleteDatabaseAsync()
    {
        if (SelectedDatabase == null || Databases.Count <= 1)
        {
            return;
        }

        var wasSelected = SelectedDatabase.IsSelected;
        Databases.Remove(SelectedDatabase);

        if (wasSelected)
        {
            Databases[0].IsSelected = true;
        }

        SelectedDatabase = Databases.FirstOrDefault(d => d.IsSelected) ?? Databases.FirstOrDefault();
        Save();
        DeleteDatabaseCommand.NotifyCanExecuteChanged();
        RefreshSyncState();
        await Task.CompletedTask;
    }

    [RelayCommand(CanExecute = nameof(CanEditOrDelete))]
    public async Task SetActiveDatabaseAsync()
    {
        if (SelectedDatabase == null)
        {
            return;
        }

        await SwitchToDatabaseAsync(SelectedDatabase);
    }

    [RelayCommand(CanExecute = nameof(CanSwitchToDatabase))]
    public async Task SwitchToDatabaseAsync(DatabaseViewModel? database)
    {
        if (database == null || database.IsSelected)
        {
            return;
        }

        foreach (var item in Databases)
        {
            item.IsSelected = false;
        }

        database.IsSelected = true;
        SelectedDatabase = database;
        Save();
        RefreshSyncState();
        await Task.CompletedTask;
    }

    [RelayCommand(CanExecute = nameof(IsQrImportAvailable))]
    public async Task ImportFromQrAsync()
    {
        if (_qrScanner == null)
        {
            return;
        }

        string? text;
        try
        {
            text = await _qrScanner.ScanAsync();
        }
        catch (System.OperationCanceledException)
        {
            return;
        }
        catch (System.Exception ex)
        {
            SyncStatus = $"Ошибка сканирования: {ex.Message}";
            return;
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        var payload = DatabaseQrPayload.TryParse(text);
        if (payload == null)
        {
            SyncStatus = "QR-код не содержит настроек приложения";
            return;
        }

        var config = payload.ToConfiguration();
        var previousActive = Databases.FirstOrDefault(d => d.IsSelected);

        var existing = Databases.FirstOrDefault(d => d.SyncId == config.SyncId);
        if (existing != null)
        {
            MergeSyncSecrets(config, existing.ToConfiguration().GetSyncConfiguration());
        }

        DatabasePaths.AdoptDatabase(config, GlobalConfiguration.HomeFolder);
        var database = existing;
        if (database == null)
        {
            database = new DatabaseViewModel();
            database.FillFrom(config);
            Databases.Add(database);
        }
        else
        {
            var updated = new DatabaseViewModel();
            updated.FillFrom(config);
            database.ApplyFrom(updated);
        }

        // На новом устройстве стартовая пустая база только мешает: убираем её,
        // если она действительно пуста и это именно автоматически созданная база.
        if (existing == null
            && previousActive != null
            && !ReferenceEquals(previousActive, database)
            && Databases.Count == 2
            && IsEmptyStartupDatabase(previousActive))
        {
            Databases.Remove(previousActive);
        }

        // Пользователь сканирует QR, чтобы подключиться к этой базе, поэтому
        // импортированная база сразу становится активной. Иначе на новом
        // устройстве остаётся выделенной пустая «База данных», а «Сафоновы»
        // появляется в списке неактивной.
        foreach (var item in Databases)
        {
            item.IsSelected = ReferenceEquals(item, database);
        }

        SelectedDatabase = database;
        Save();
        RefreshSyncState();
        DeleteDatabaseCommand.NotifyCanExecuteChanged();

        var importedSync = database.ToConfiguration().GetSyncConfiguration();
        if (importedSync.IsConfigured)
        {
            // Сразу подтягиваем данные, чтобы после сканирования QR база была не пустой.
            await SyncNowAsync();
        }
        else
        {
            SyncStatus = importedSync.Enabled
                ? "База добавлена, но синхронизация не включится: в QR-коде нет ключей доступа. На компьютере откройте QR базы, включите передачу секретов и отсканируйте снова."
                : $"Настройки получены: {config.Name}. Синхронизация для этой базы выключена.";
        }
    }

    private bool IsEmptyStartupDatabase(DatabaseViewModel database)
    {
        var fileName = System.IO.Path.GetFileName(database.Path);
        if (!string.Equals(fileName, GlobalConfiguration.DefaultDatabaseFileName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!string.Equals(database.Name, GlobalConfiguration.DefaultDatabaseName, StringComparison.Ordinal))
        {
            return false;
        }

        return !_repository.HasLocalData();
    }

    /// <summary>
    /// QR без секретов обновляет провайдера и адрес, но не должен стирать
    /// уже введённые на этом устройстве ключи или пароль.
    /// </summary>
    private static void MergeSyncSecrets(
        DatabaseConfiguration incoming,
        SyncStorageConfiguration existing)
    {
        var sync = incoming.GetSyncConfiguration();
        if (sync.Provider != existing.Provider)
        {
            return;
        }

        // Публикатор — локальная настройка десктопа; QR её не переносит.
        if (!sync.PublishPeerChangesToCloud)
        {
            sync.PublishPeerChangesToCloud = existing.PublishPeerChangesToCloud;
        }

        if (sync.Encryption.Enabled
            && existing.Encryption.Enabled
            && string.IsNullOrWhiteSpace(sync.Encryption.Key)
            && string.Equals(sync.Encryption.Salt, existing.Encryption.Salt, StringComparison.Ordinal)
            && string.Equals(sync.Encryption.KeyCheck, existing.Encryption.KeyCheck, StringComparison.Ordinal))
        {
            sync.Encryption.Key = existing.Encryption.Key;
        }

        switch (sync.Provider)
        {
            case SyncProvider.S3:
                var sameBucket =
                    string.Equals(sync.S3.ServiceUrl.Trim(), existing.S3.ServiceUrl.Trim(), StringComparison.OrdinalIgnoreCase)
                    && string.Equals(sync.S3.Bucket.Trim(), existing.S3.Bucket.Trim(), StringComparison.OrdinalIgnoreCase);

                if (sameBucket)
                {
                    if (string.IsNullOrWhiteSpace(sync.S3.AccessKey))
                    {
                        sync.S3.AccessKey = existing.S3.AccessKey;
                    }

                    if (string.IsNullOrWhiteSpace(sync.S3.SecretKey))
                    {
                        sync.S3.SecretKey = existing.S3.SecretKey;
                    }
                }

                incoming.S3 = sync.S3;
                break;
            case SyncProvider.WebDav:
                var sameAccount =
                    string.Equals(sync.WebDav.Url.Trim(), existing.WebDav.Url.Trim(), StringComparison.OrdinalIgnoreCase)
                    && string.Equals(sync.WebDav.UserName.Trim(), existing.WebDav.UserName.Trim(), StringComparison.OrdinalIgnoreCase);

                if (sameAccount && string.IsNullOrWhiteSpace(sync.WebDav.Password))
                {
                    sync.WebDav.Password = existing.WebDav.Password;
                }

                break;
        }
    }

    [RelayCommand(CanExecute = nameof(CanSyncNow))]
    public async Task SyncNowAsync()
    {
        IsSyncing = true;
        SyncStatus = "Синхронизация...";
        try
        {
            var result = await _syncService.SyncAsync();
            SyncStatus = result.Success ? result.Message : $"Ошибка: {result.Message}";
        }
        finally
        {
            IsSyncing = false;
        }
    }

    private bool CanSyncNow() => IsSyncAvailable && !IsSyncing;

    [RelayCommand(CanExecute = nameof(CanTestSync))]
    public async Task TestSyncConnectionAsync()
    {
        if (SelectedDatabase == null)
        {
            return;
        }

        var database = SelectedDatabase.ToConfiguration();
        IsTestingSync = true;
        SyncTestStatus = "Проверка подключения...";
        try
        {
            var result = await _connectionTester.TestAsync(database);
            SyncTestStatus = result.Success
                ? result.Message
                : $"Ошибка: {result.Message}";
        }
        finally
        {
            IsTestingSync = false;
        }
    }

    private bool CanTestSync() => SelectedDatabase != null && !IsTestingSync;

    [RelayCommand]
    public void SuggestIcons()
    {
        var accounts = 0;
        var categories = 0;
        try
        {
            foreach (var account in _repository.GetAccounts().ToList())
            {
                if (account.DeletedAt != null || !string.IsNullOrWhiteSpace(account.Icon))
                {
                    continue;
                }

                using (var image = _repository.TryGetImage(account.Id))
                {
                    if (image != null)
                    {
                        continue;
                    }
                }

                var suggestion = IconSuggester.Suggest(account.Name);
                if (string.IsNullOrWhiteSpace(suggestion))
                {
                    continue;
                }

                account.Icon = suggestion;
                account.IconColor = null;
                _repository.UpdateAccount(account);
                accounts++;
            }

            foreach (var category in _repository.GetCategories().ToList())
            {
                if (category.DeletedAt != null || !string.IsNullOrWhiteSpace(category.Icon))
                {
                    continue;
                }

                using (var image = _repository.TryGetImage(category.Id))
                {
                    if (image != null)
                    {
                        continue;
                    }
                }

                var suggestion = IconSuggester.Suggest(category.Name);
                if (string.IsNullOrWhiteSpace(suggestion))
                {
                    continue;
                }

                category.Icon = suggestion;
                category.IconColor = null;
                _repository.UpdateCategroty(category);
                categories++;
            }

            IconSuggestionsStatus = accounts + categories == 0
                ? "Подходящих пустых сущностей не нашлось."
                : $"Готово: счета — {accounts}, категории — {categories}.";
            if (accounts + categories > 0)
            {
                WeakReferenceMessenger.Default.Send(new DatabaseChangedMessage());
            }
        }
        catch (Exception)
        {
            IconSuggestionsStatus = "Не удалось подставить иконки. Проверьте, что база не занята.";
        }
    }

    [RelayCommand(CanExecute = nameof(CanBackupNow))]
    public async Task BackupNowAsync()
    {
        if (SelectedDatabase == null)
        {
            return;
        }

        if (!_filePickerService.IsAvailable)
        {
            BackupStatus = FilePickerUnavailableMessage;
            return;
        }

        var configuration = SelectedDatabase.ToConfiguration();
        if (!File.Exists(configuration.GetResolvedPath()))
        {
            BackupStatus = "Файл базы не найден.";
            return;
        }

        var directory = configuration.GetResolvedBackupDirectory();
        Directory.CreateDirectory(directory);
        var destination = await _filePickerService.PickSaveBackupFileAsync(
            directory,
            configuration.GetSuggestedBackupFileName(DateTime.Now));
        if (destination == null)
        {
            return;
        }

        var syncId = configuration.SyncId;
        IsBackingUp = true;
        BackupStatus = "Создание резервной копии...";
        try
        {
            var result = await Task.Run(() => _databaseBackup.BackupToFile(configuration, destination));
            if (SelectedDatabase?.SyncId == syncId)
            {
                BackupStatus = result.Message;
            }
        }
        finally
        {
            IsBackingUp = false;
        }
    }

    private bool CanBackupNow()
    {
        return SelectedDatabase != null && SelectedDatabase.MaxBackups > 0 && !IsBackingUp;
    }

    [RelayCommand(CanExecute = nameof(CanRestoreBackup))]
    public async Task RestoreBackupAsync()
    {
        if (SelectedDatabase == null)
        {
            return;
        }

        if (!_filePickerService.IsAvailable)
        {
            BackupStatus = FilePickerUnavailableMessage;
            return;
        }

        var configuration = SelectedDatabase.ToConfiguration();
        var directory = configuration.GetResolvedBackupDirectory();
        Directory.CreateDirectory(directory);
        var backupPath = await _filePickerService.PickBackupFileAsync(directory);
        if (backupPath == null)
        {
            return;
        }

        var syncId = configuration.SyncId;
        var wasActive = SelectedDatabase.IsSelected;
        IsBackingUp = true;
        BackupStatus = "Восстановление базы...";
        try
        {
            var result = await Task.Run(() => _databaseBackup.RestoreFromFile(configuration, backupPath));
            if (SelectedDatabase?.SyncId == syncId)
            {
                BackupStatus = result.Message;
            }

            if (result.Success && wasActive)
            {
                WeakReferenceMessenger.Default.Send(new DatabaseChangedMessage());
            }
        }
        finally
        {
            IsBackingUp = false;
        }
    }

    private bool CanRestoreBackup()
    {
        return SelectedDatabase != null && !IsBackingUp;
    }

    partial void OnSelectedDatabaseChanged(DatabaseViewModel? value)
    {
        SyncTestStatus = string.Empty;

        if (IsBackingUp)
        {
            return;
        }

        BackupStatus = value?.MaxBackups <= 0
            ? "Резервные копии выключены: максимум равен 0."
            : string.Empty;
    }

    private bool CanSwitchToDatabase(DatabaseViewModel? database)
    {
        return database != null && !database.IsSelected;
    }

    private bool CanEditOrDelete()
    {
        return SelectedDatabase != null;
    }

    private bool CanDelete()
    {
        return SelectedDatabase != null && Databases.Count > 1;
    }

    private void Save()
    {
        var root = _configuration.Get();
        var previousIndex = root.SelectedDatabaseIndex;
        var selectedIndex = 0;
        for (var i = 0; i < Databases.Count; i++)
        {
            if (Databases[i].IsSelected)
            {
                selectedIndex = i;
                break;
            }
        }

        var previousSyncId = previousIndex >= 0 && previousIndex < root.Databases.Length
            ? root.Databases[previousIndex].SyncId
            : Guid.Empty;
        var selectedSyncId = selectedIndex >= 0 && selectedIndex < Databases.Count
            ? Databases[selectedIndex].SyncId
            : Guid.Empty;

        if (selectedIndex != previousIndex
            && previousIndex >= 0
            && previousIndex < root.Databases.Length)
        {
            _databaseBackup.Backup(root.Databases[previousIndex]);
        }

        var newRoot = new RootConfiguration
        {
            Databases = Databases.Select(d => d.ToConfiguration()).ToArray(),
            SelectedDatabaseIndex = selectedIndex,
            Transactions = root.Transactions,
            AccountsPaneWidth = root.AccountsPaneWidth,
            WindowWidth = root.WindowWidth,
            WindowHeight = root.WindowHeight,
            WindowMaximized = root.WindowMaximized,
            MobileSummaryMode = root.MobileSummaryMode,
            RecentAppliedTransactionTags = root.RecentAppliedTransactionTags,
            Updates = root.Updates ?? new FamilyMoney.Updates.UpdateConfiguration(),
            DepositWarningDays = NormalizeDepositWarningDays(DepositWarningDays),
        };

        _configuration.Save(newRoot);
        BackupNowCommand.NotifyCanExecuteChanged();
        if (!IsBackingUp && SelectedDatabase?.MaxBackups <= 0)
        {
            BackupStatus = "Резервные копии выключены: максимум равен 0.";
        }

        if (selectedIndex != previousIndex || previousSyncId != selectedSyncId)
        {
            WeakReferenceMessenger.Default.Send(new DatabaseChangedMessage());
        }
    }

    partial void OnDepositWarningDaysChanged(decimal value)
    {
        if (_suppressDepositWarningWrite)
        {
            return;
        }

        var days = NormalizeDepositWarningDays(value);
        if (value != days)
        {
            DepositWarningDays = days;
            return;
        }

        var root = _configuration.Get();
        if (root.GetDepositWarningDays() == days)
        {
            return;
        }

        root.DepositWarningDays = days;
        _configuration.Save(root);
        WeakReferenceMessenger.Default.Send(new DepositWarningDaysChangedMessage(days));
    }

    private static int NormalizeDepositWarningDays(decimal value)
    {
        var days = (int)Math.Round(value, MidpointRounding.AwayFromZero);
        return Math.Clamp(days, 0, RootConfiguration.MaxDepositWarningDays);
    }
}
