using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using FamilyMoney.Configuration;
using FluentStorage;
using FluentStorage.Blobs;
using Microsoft.Extensions.Logging;
using System.Net;

namespace FamilyMoney.Sync;

public sealed class S3SyncObjectStore : ISyncObjectStore
{
    private const long MultipartThreshold = 8 * 1024 * 1024;
    private const long MultipartPartSize = 8 * 1024 * 1024;
    private const int MultipartConcurrency = 4;

    private readonly S3StorageConfiguration _configuration;
    private readonly ILogger<S3SyncObjectStore> _logger;

    public S3SyncObjectStore(S3StorageConfiguration configuration, ILogger<S3SyncObjectStore> logger)
    {
        _configuration = configuration;
        _logger = logger;
    }

    public bool SupportsConditionalWrite => true;

    public async Task<IReadOnlyList<SyncObjectInfo>> ListAsync(
        string prefix,
        CancellationToken cancellationToken = default)
    {
        using var storage = CreateBlobStorage(_configuration);
        var blobs = await storage.ListAsync(
            new ListOptions
            {
                FolderPath = prefix,
                Recurse = true,
            },
            cancellationToken);

        // FluentStorage отдаёт полный путь с ведущим «/». Ключи протокола
        // синхронизации заданы относительно корня бакета, поэтому листинг
        // нормализуется: иначе манифесты устройств не находятся по префиксу.
        return blobs
            .Where(blob => blob.IsFile)
            .Select(blob => new SyncObjectInfo(
                SyncObjectKeys.Normalize(blob.FullPath),
                blob.Size ?? 0,
                GetETag(blob),
                blob.LastModificationTime))
            .ToList();
    }

    public async Task<(string? Content, string? ETag)> TryDownloadTextAsync(string key, CancellationToken cancellationToken = default)
    {
        using var storage = CreateBlobStorage(_configuration);
        var blob = await storage.GetBlobAsync(key, cancellationToken);
        if (blob == null)
        {
            return (null, null);
        }

        var content = await storage.ReadTextAsync(key, cancellationToken: cancellationToken);
        return (content, GetETag(blob));
    }

    public async Task UploadTextAsync(
        string key,
        string content,
        SyncWriteCondition condition,
        CancellationToken cancellationToken = default)
    {
        // Garage не поддерживает AWS chunked payload signatures и отклоняет
        // такие PUT с "Invalid payload signature". Все записи идут обычным
        // подписанным payload без chunk encoding.
        try
        {
            using var client = CreateS3Client(_configuration);
            var request = new PutObjectRequest
            {
                BucketName = _configuration.Bucket,
                Key = key,
                ContentBody = content,
                ContentType = "application/json; charset=utf-8",
                UseChunkEncoding = false,
            };

            if (condition.IfNoneMatch)
            {
                request.IfNoneMatch = "*";
            }
            else if (!string.IsNullOrWhiteSpace(condition.IfMatchEtag))
            {
                request.IfMatch = QuoteETag(condition.IfMatchEtag);
            }

            await client.PutObjectAsync(request, cancellationToken);
            _logger.LogDebug(
                "Uploaded S3 object {Key}{Condition}",
                key,
                condition.IsConditional ? " with condition" : string.Empty);
        }
        catch (AmazonS3Exception ex) when (condition.IsConditional && IsPreconditionFailure(ex))
        {
            throw new SyncConflictException($"Объект {key} уже изменён другим устройством.");
        }
        catch (AmazonS3Exception ex) when (condition.IsConditional && IsNotSupported(ex))
        {
            throw new SyncWriteNotSupportedException(
                $"Хранилище не поддерживает условную запись объекта {key}.");
        }
    }

    public async Task UploadFileAsync(string key, string localFilePath, CancellationToken cancellationToken = default)
    {
        using var client = CreateS3Client(_configuration);
        var length = new FileInfo(localFilePath).Length;
        if (length > MultipartThreshold)
        {
            await UploadMultipartFileAsync(client, key, localFilePath, length, cancellationToken);
            _logger.LogDebug("Uploaded S3 file {Key} via multipart", key);
            return;
        }

        var request = new PutObjectRequest
        {
            BucketName = _configuration.Bucket,
            Key = key,
            FilePath = localFilePath,
            UseChunkEncoding = false,
        };

        await client.PutObjectAsync(request, cancellationToken);
        _logger.LogDebug("Uploaded S3 file {Key}", key);
    }

    private async Task UploadMultipartFileAsync(
        AmazonS3Client client,
        string key,
        string localFilePath,
        long length,
        CancellationToken cancellationToken)
    {
        var initiated = await client.InitiateMultipartUploadAsync(
            new InitiateMultipartUploadRequest
            {
                BucketName = _configuration.Bucket,
                Key = key,
            },
            cancellationToken);

        var uploadId = initiated.UploadId;
        try
        {
            using var semaphore = new SemaphoreSlim(MultipartConcurrency);
            var tasks = new List<Task<PartETag>>();
            for (long offset = 0, partNumber = 1; offset < length; offset += MultipartPartSize, partNumber++)
            {
                var position = offset;
                var size = Math.Min(MultipartPartSize, length - offset);
                var number = (int)partNumber;

                await semaphore.WaitAsync(cancellationToken);
                tasks.Add(UploadPartAsync(client, key, uploadId, localFilePath, position, size, number, semaphore, cancellationToken));
            }

            var parts = await Task.WhenAll(tasks);
            await client.CompleteMultipartUploadAsync(
                new CompleteMultipartUploadRequest
                {
                    BucketName = _configuration.Bucket,
                    Key = key,
                    UploadId = uploadId,
                    PartETags = parts.OrderBy(part => part.PartNumber).ToList(),
                },
                cancellationToken);
        }
        catch
        {
            try
            {
                await client.AbortMultipartUploadAsync(
                    new AbortMultipartUploadRequest
                    {
                        BucketName = _configuration.Bucket,
                        Key = key,
                        UploadId = uploadId,
                    },
                    CancellationToken.None);
            }
            catch
            {
                // The original upload error is more useful than an abort error.
            }

            throw;
        }
    }

    private async Task<PartETag> UploadPartAsync(
        AmazonS3Client client,
        string key,
        string uploadId,
        string localFilePath,
        long filePosition,
        long partSize,
        int partNumber,
        SemaphoreSlim semaphore,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await client.UploadPartAsync(
                new UploadPartRequest
                {
                    BucketName = _configuration.Bucket,
                    Key = key,
                    UploadId = uploadId,
                    PartNumber = partNumber,
                    FilePath = localFilePath,
                    FilePosition = filePosition,
                    PartSize = partSize,
                    UseChunkEncoding = false,
                },
                cancellationToken);

            return new PartETag
            {
                PartNumber = partNumber,
                ETag = response.ETag,
            };
        }
        finally
        {
            semaphore.Release();
        }
    }

    public async Task DownloadFileAsync(string key, string localFilePath, CancellationToken cancellationToken = default)
    {
        var directory = Path.GetDirectoryName(localFilePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        using var storage = CreateBlobStorage(_configuration);
        await storage.ReadToFileAsync(key, localFilePath, cancellationToken);
    }

    public async Task<bool> ExistsAsync(string key, CancellationToken cancellationToken = default)
    {
        using var storage = CreateBlobStorage(_configuration);
        return await storage.ExistsAsync(key, cancellationToken);
    }

    public async Task UploadStreamAsync(string key, Stream stream, string fileName, CancellationToken cancellationToken = default)
    {
        using var client = CreateS3Client(_configuration);
        var request = new PutObjectRequest
        {
            BucketName = _configuration.Bucket,
            Key = key,
            InputStream = stream,
            ContentType = "application/octet-stream",
            UseChunkEncoding = false,
        };

        if (stream.CanSeek)
        {
            request.Headers.ContentLength = stream.Length - stream.Position;
        }

        await client.PutObjectAsync(request, cancellationToken);
        _logger.LogDebug("Uploaded S3 stream {Key}", key);
    }

    public async Task<Stream?> DownloadStreamAsync(string key, CancellationToken cancellationToken = default)
    {
        using var storage = CreateBlobStorage(_configuration);
        await using var stream = await storage.OpenReadAsync(key, cancellationToken);
        if (stream == null)
        {
            return null;
        }

        var memoryStream = new MemoryStream();
        await stream.CopyToAsync(memoryStream, cancellationToken);
        memoryStream.Position = 0;
        return memoryStream;
    }

    public async Task DeleteAsync(string key, CancellationToken cancellationToken = default)
    {
        using var storage = CreateBlobStorage(_configuration);
        await storage.DeleteAsync(key, cancellationToken);
    }

    private static IBlobStorage CreateBlobStorage(S3StorageConfiguration configuration)
    {
        if (string.IsNullOrWhiteSpace(configuration.ServiceUrl) && !configuration.ForcePathStyle)
        {
            var region = string.IsNullOrWhiteSpace(configuration.Region) ? "us-east-1" : configuration.Region;
            return StorageFactory.Blobs.AwsS3(
                configuration.AccessKey,
                configuration.SecretKey,
                sessionToken: null,
                configuration.Bucket,
                region,
                serviceUrl: null);
        }

        var config = new AmazonS3Config
        {
            ForcePathStyle = configuration.ForcePathStyle,
            // Без этого AWS SDK 4 добавляет checksum trailer, который Garage
            // также не принимает.
            RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
        };

        if (!string.IsNullOrWhiteSpace(configuration.ServiceUrl))
        {
            config.ServiceURL = configuration.ServiceUrl;
        }

        if (!string.IsNullOrWhiteSpace(configuration.Region))
        {
            config.AuthenticationRegion = configuration.Region;
        }

        return StorageFactory.Blobs.AwsS3(
            configuration.AccessKey,
            configuration.SecretKey,
            sessionToken: null,
            configuration.Bucket,
            config);
    }

    private static AmazonS3Client CreateS3Client(S3StorageConfiguration configuration)
    {
        var credentials = new BasicAWSCredentials(configuration.AccessKey, configuration.SecretKey);
        var config = new AmazonS3Config
        {
            ForcePathStyle = configuration.ForcePathStyle,
            // Garage совместим с обычным SigV4 payload без checksum trailer.
            RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
        };

        if (!string.IsNullOrWhiteSpace(configuration.ServiceUrl))
        {
            config.ServiceURL = configuration.ServiceUrl;
            if (!string.IsNullOrWhiteSpace(configuration.Region))
            {
                config.AuthenticationRegion = configuration.Region;
            }
        }
        else
        {
            var region = string.IsNullOrWhiteSpace(configuration.Region) ? "us-east-1" : configuration.Region;
            config.RegionEndpoint = RegionEndpoint.GetBySystemName(region);
        }

        return new AmazonS3Client(credentials, config);
    }

    private static bool IsPreconditionFailure(AmazonS3Exception exception) =>
        exception.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.Conflict;

    private static bool IsNotSupported(AmazonS3Exception exception) =>
        exception.StatusCode is HttpStatusCode.BadRequest
            or HttpStatusCode.MethodNotAllowed
            or HttpStatusCode.NotImplemented
        || string.Equals(exception.ErrorCode, "NotImplemented", StringComparison.OrdinalIgnoreCase)
        || string.Equals(exception.ErrorCode, "UnsupportedHeader", StringComparison.OrdinalIgnoreCase);

    private static string QuoteETag(string etag)
    {
        var value = etag.Trim();
        return value.StartsWith('"') && value.EndsWith('"') ? value : "\"" + value + "\"";
    }

    private static string? GetETag(Blob blob)
    {
        if (blob.Properties.TryGetValue("ETag", out var etag) && etag != null)
        {
            return etag.ToString();
        }

        return blob.MD5;
    }
}
