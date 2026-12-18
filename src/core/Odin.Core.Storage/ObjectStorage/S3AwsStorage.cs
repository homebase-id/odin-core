using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Amazon.S3.Transfer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Odin.Core.Storage.ObjectStorage;

#nullable enable

//
// SEB:NOTE
// There is no TryRetry here because S3 SDK already has retry logic built-in.
// It defaults to 3 retries with exponential backoff.
// Can be overridden by configuring the AmazonS3Config when creating the client.
//

public class S3AwsStorage : IS3Storage
{
    private readonly ILogger<S3AwsStorage> _logger;
    private readonly IAmazonS3 _s3Client;
    private readonly string _rootPath;

    // Multipart part size for TransferUtility file uploads (16 MB).
    // AWSSDK.S3 4.0.17's default part size is 5 MB, which inflates the part/request count for the
    // 5GB+ files this path targets (TODO #1). 16 MB = fewer requests while staying well under the
    // 10,000-part ceiling (16 MB * 10,000 ~= 160 GB before the cap bites) and each part is <= 5 GB.
    // Tune per provider / object-size profile.
    private const long UploadPartSizeBytes = 16L * 1024 * 1024;

    // Max concurrent part uploads for TransferUtility. 1 = parts go up one at a time, NOT the SDK
    // default of 10. On eu-metal (OVH S3) a file upload sent in parallel parts stalled one request
    // into the client Timeout almost every time: 31 of 37 multipart uploads, every 4-part one, while
    // 76 of 76 one-part-at-a-time stream uploads (up to 21 parts) never did (chat-kmp #1835). Why a
    // parallel part hangs is not known. Sequential costs little: a 60 MB object took 1.4-2.7 s. Do
    // not raise this without a parallel upload proven against every provider in use.
    private const int UploadConcurrencyLimit = 1;

    // Per-request ceiling for the S3 client: how long one request may run before the SDK abandons and
    // retries it (MaxErrorRetry). It bounds a single PUT, part or server-side copy, never a whole
    // multipart upload, and a GET only up to its response headers. No upload request carries more
    // than one 16 MB part, and the slowest of ~42,000 logged writes on the OVH fleet took 11.6 s. It was
    // 5 minutes, which turned one stalled request into a response every caller had given up on.
    internal static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);

    // S3's own limits on a multipart upload: every part but the last is at least 5 MiB, none over 5 GiB, at most
    // 10,000 parts
    public const long MinPartSizeBytes = 5L * 1024 * 1024;
    public const long MaxPartSizeBytes = 5L * 1024 * 1024 * 1024;
    private const int MaxPartCount = 10_000;

    // A copy in parts uses parts of this size, so no one request copies more. Each part has
    // RequestTimeout to finish. Copy speed on the fleet isn't measured; a 60 MB upload took 1.4-2.7 s there, so 64 MB
    // should finish an order of magnitude inside it. A copy over 640 GiB gets larger parts, to stay within MaxPartCount.
    public const long DefaultCopyPartSizeBytes = 64L * 1024 * 1024;

    private readonly long _copyPartSizeBytes;

    // S3's largest single copy: anything smaller is copied in one request, as it was before copies in parts
    public const long DefaultMultipartCopyThresholdBytes = MaxPartSizeBytes;

    private readonly long _multipartCopyThresholdBytes;

    // A part the client has given up on is tried again, after the client's own retries, before the whole copy fails
    private const int CopyPartAttempts = 3;
    private static readonly TimeSpan CopyPartRetryDelay = TimeSpan.FromMilliseconds(500);

    // Parts copied at once. The parallel-upload stall above has no known cause, so a copy is held to the same limit
    internal int CopyConcurrencyLimit { get; init; } = UploadConcurrencyLimit;

    public string BucketName { get; }

    public S3AwsStorage(ILogger<S3AwsStorage> logger, IAmazonS3 s3Client, string bucketName, string rootPath = "",
        long copyPartSizeBytes = DefaultCopyPartSizeBytes, long multipartCopyThresholdBytes = DefaultMultipartCopyThresholdBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bucketName, nameof(bucketName));
        ArgumentNullException.ThrowIfNull(rootPath, nameof(rootPath));
        ArgumentOutOfRangeException.ThrowIfLessThan(copyPartSizeBytes, MinPartSizeBytes, nameof(copyPartSizeBytes));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(copyPartSizeBytes, MaxPartSizeBytes, nameof(copyPartSizeBytes));
        ArgumentOutOfRangeException.ThrowIfLessThan(multipartCopyThresholdBytes, MinPartSizeBytes, nameof(multipartCopyThresholdBytes));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(multipartCopyThresholdBytes, MaxPartSizeBytes, nameof(multipartCopyThresholdBytes));

        _logger = logger;
        _s3Client = s3Client;
        BucketName = bucketName;
        _rootPath = S3Path.Combine(rootPath);
        _copyPartSizeBytes = copyPartSizeBytes;
        _multipartCopyThresholdBytes = multipartCopyThresholdBytes;
    }

    //

    public async Task CreateBucketAsync(CancellationToken cancellationToken = default)
    {
        if (!await BucketExistsAsync(cancellationToken))
        {
            try
            {
                await _s3Client.PutBucketAsync(BucketName, cancellationToken);
            }
            catch (Exception ex)
            {
                throw CreateS3StorageException(ex, $"Create bucket '{BucketName} failed'.");
            }
        }

        // Every bucket gets the abort-incomplete-multipart backstop: S3 reaps crash-orphaned upload
        // parts (process died before CompleteMultipartUpload, so no in-process abort ran). Reconciled
        // on every call -- not only first creation -- so pre-existing buckets pick it up on restart.
        // Best-effort: some providers reject this (Vultr has no lifecycle; MinIO refuses bucket-level
        // abort rules by design and purges stale uploads globally instead). They must NOT fail bucket
        // creation over a cost-hygiene rule, so log and continue. Cancellation still propagates.
        try
        {
            await EnsureAbortIncompleteMultipartLifecycleAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Single line, not a stack trace: this is the expected outcome on providers that reject
            // bucket-level abort rules (MinIO purges stale uploads globally; Vultr needs a manual sweep).
            // Not ex.Message though -- see DescribeS3Error for why that is routinely empty here.
            _logger.LogWarning(
                "Could not install the abort-incomplete-multipart lifecycle rule on bucket '{BucketName}': " +
                "{Error}. Continuing (expected on MinIO/Vultr).", BucketName, DescribeS3Error(ex));
        }
    }

    //

    public async Task<bool> BucketExistsAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var response = await _s3Client.ListBucketsAsync(cancellationToken);
            return response.Buckets != null && response.Buckets.Any(b => b.BucketName == BucketName);
        }
        catch (Exception ex)
        {
            throw CreateS3StorageException(ex, $"Failed to check if bucket '{BucketName}'.");
        }
    }

    //

    public async Task WriteBytesAsync(string path, byte[] bytes, CancellationToken cancellationToken = default)
    {
        _logger.LogTrace(nameof(WriteBytesAsync));

        S3Path.AssertFileName(path);
        path = S3Path.Combine(_rootPath, path);

        var memoryStream = new MemoryStream(bytes);
        try
        {
            var request = new PutObjectRequest
            {
                BucketName = BucketName,
                Key = path,
                InputStream = memoryStream,
                ContentType = "application/octet-stream"
            };

            var sw = Stopwatch.StartNew();
            await _s3Client.PutObjectAsync(request, cancellationToken);
            _logger.LogDebug("S3AwsStorage:WriteBytesAsync {elapsed}ms {bytes} bytes {throughput:N0} bytes/sec",
                sw.ElapsedMilliseconds, bytes.Length, BytesPerSecond(bytes.Length, sw));
        }
        catch (Exception ex)
        {
            throw CreateS3StorageException(ex, $"Failed to write object '{path}' to bucket '{BucketName}'.");
        }
        finally
        {
            await memoryStream.DisposeAsync();
        }
    }

    //

    public async Task<long> WriteStreamAsync(string path, Stream stream, CancellationToken cancellationToken = default)
    {
        _logger.LogTrace(nameof(WriteStreamAsync));

        S3Path.AssertFileName(path);

        // The AWS SDK's PutObject needs a known Content-Length. A NON-seekable stream (e.g. an
        // ASP.NET MultipartReaderStream from an incoming request section) has no determinable
        // length, and an InputStream-based PutObject fails with
        // "content would exceed Content-Length". Spill such streams to a temp file and upload from
        // the file (the SDK reads the length from the file via FilePath, exactly like
        // UploadFileAsync). CopyToAsync is chunked, so this stays memory-bounded for large payloads.
        if (!stream.CanSeek)
        {
            var tempFile = Path.Combine(Path.GetTempPath(), "s3-stream-" + Guid.NewGuid().ToString("N"));
            try
            {
                long written;
                // CreateNew, not Create: Create truncates, and ext4 then writes the whole file out on close (#2245)
                await using (var fileStream = new FileStream(
                                 tempFile, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    await stream.CopyToAsync(fileStream, cancellationToken);
                    written = fileStream.Length;
                }

                // UploadFileAsync applies _rootPath to the (raw) destination key itself, so pass `path` un-combined.
                await UploadFileAsync(tempFile, path, cancellationToken);
                return written;
            }
            finally
            {
                try { File.Delete(tempFile); }
                catch (Exception ex) { _logger.LogDebug(ex, "Failed to delete temp file '{tempFile}'", tempFile); }
            }
        }

        // Seekable stream: upload via TransferUtility so a stream over the 5 GB single-PUT limit goes
        // multipart instead of failing. For a seekable stream the SDK reads it in part-sized chunks
        // rather than buffering the whole object wholesale (only the unseekable/unknown-length case
        // above gets fully buffered), so this stays memory-bounded. Below MinSizeBeforePartUpload
        // (16 MB) it falls back to a single PUT. AutoResetStreamPosition (default true, set
        // explicitly) rewinds to 0 so the whole object is written regardless of the caller's stream
        // position; AutoCloseStream=false keeps the stream owned by the caller.
        path = S3Path.Combine(_rootPath, path);
        var bytesToWrite = stream.Length;

        try
        {
            using var transferUtility = CreateTransferUtility();

            var request = new TransferUtilityUploadRequest
            {
                InputStream = stream,
                BucketName = BucketName,
                Key = path,
                PartSize = UploadPartSizeBytes,
                ContentType = "application/octet-stream",
                AutoCloseStream = false,        // the caller owns the stream
                AutoResetStreamPosition = true, // write the whole object regardless of position
            };

            var sw = Stopwatch.StartNew();
            await transferUtility.UploadAsync(request, cancellationToken);
            _logger.LogDebug("S3AwsStorage:WriteStreamAsync {elapsed}ms {bytes} bytes {throughput:N0} bytes/sec",
                sw.ElapsedMilliseconds, bytesToWrite, BytesPerSecond(bytesToWrite, sw));

            return bytesToWrite;
        }
        catch (Exception ex)
        {
            throw CreateS3StorageException(ex, $"Failed to write stream to object '{path}' in bucket '{BucketName}'.");
        }
    }

    //

    public async Task<bool> FileExistsAsync(string path, CancellationToken cancellationToken = default)
    {
        S3Path.AssertFileName(path);
        path = S3Path.Combine(_rootPath, path);

        try
        {
            var request = new GetObjectMetadataRequest
            {
                BucketName = BucketName,
                Key = path
            };

            await _s3Client.GetObjectMetadataAsync(request, cancellationToken);
            return true;
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return false;
        }
        catch (Exception ex)
        {
            throw CreateS3StorageException(ex,
                $"Failed to check if object '{path}' exists in bucket '{BucketName}'.");
        }
    }

    //

    public async Task<Stream> OpenReadAsync(string path, Int64 start = 0, Int64? length = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(start);
        if (length < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(length), "Length must be greater than 0");
        }

        S3Path.AssertFileName(path);
        var key = S3Path.Combine(_rootPath, path);
        var request = new GetObjectRequest { BucketName = BucketName, Key = key };

        // A whole read sends no Range header: 'bytes=0-' against a zero-length object is unsatisfiable on any
        // compliant S3 (AWS included) and yields 416, while a rangeless GET returns 200 with an empty body.
        // A range running past the end is clamped by S3, and the response's ContentLength says what came back.
        if (length != null && length.Value <= Int64.MaxValue - start)
        {
            request.ByteRange = new ByteRange(start, start + length.Value - 1);
        }
        else if (start > 0)
        {
            request.ByteRange = new ByteRange($"bytes={start}-");
        }

        try
        {
            var response = await _s3Client.GetObjectAsync(request, cancellationToken);
            return new ResponseOwningStream(response);
        }
        catch (Exception ex)
        {
            throw CreateS3StorageException(ex,
                $"Failed to open object '{key}' in bucket '{BucketName}' for reading (start {start}, length {length}).");
        }
    }

    // The object's body; disposing it disposes the response, which returns the connection
    private sealed class ResponseOwningStream(GetObjectResponse response) : Stream
    {
        private readonly Stream _body = response.ResponseStream;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => response.ContentLength;
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => _body.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => _body.ReadAsync(buffer, cancellationToken);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => _body.ReadAsync(buffer, offset, count, cancellationToken);

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                response.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    //

    public async Task DeleteFileAsync(string path, CancellationToken cancellationToken = default)
    {
        S3Path.AssertFileName(path);
        path = S3Path.Combine(_rootPath, path);

        try
        {
            var request = new DeleteObjectRequest
            {
                BucketName = BucketName,
                Key = path
            };

            await _s3Client.DeleteObjectAsync(request, cancellationToken);
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            // Ignore if file doesn't exist
        }
        catch (Exception ex)
        {
            throw CreateS3StorageException(ex,
                $"Failed to delete object '{path}' from bucket '{BucketName}'.");
        }
    }

    //

    // SEB:NOTE this will not delete versioned objects (if versioning is enabled on the bucket).
    public async Task DeleteDirectoryAsync(string path, CancellationToken cancellationToken = default)
    {
        S3Path.AssertFolderName(path);
        path = S3Path.Combine(_rootPath, path);
        await DeletePrefixInternalAsync(path, cancellationToken);
    }

    // Delete every object whose key starts with the given (non-folder) prefix.
    // Used by inbox cleanup to remove all "{fileId:N}." staging objects for one fileId.
    public async Task DeleteByPrefixAsync(string prefix, CancellationToken cancellationToken = default)
    {
        prefix = S3Path.Combine(_rootPath, prefix);
        await DeletePrefixInternalAsync(prefix, cancellationToken);
    }

    private async Task DeletePrefixInternalAsync(string prefix, CancellationToken cancellationToken)
    {
        // S3 doesn't have directories, so we list and delete all objects with the given prefix.
        try
        {
            bool isTruncated;
            string? continuationToken = null;
            do
            {
                var listResponse = await _s3Client.ListObjectsV2Async(new ListObjectsV2Request
                {
                    BucketName = BucketName,
                    ContinuationToken = continuationToken,
                    MaxKeys = 1000,
                    Prefix = prefix,
                }, cancellationToken);

                if (listResponse.S3Objects?.Count > 0)
                {
                    var deleteRequest = new DeleteObjectsRequest
                    {
                        BucketName = BucketName,
                        Objects = listResponse.S3Objects
                            .Select(o => new KeyVersion { Key = o.Key })
                            .ToList()
                    };
                    await _s3Client.DeleteObjectsAsync(deleteRequest, cancellationToken);
                }

                continuationToken = listResponse.NextContinuationToken;
                isTruncated = listResponse.IsTruncated ?? false;
            }
            while (isTruncated);
        }
        catch (Exception ex)
        {
            throw CreateS3StorageException(ex, $"Failed delete all objects from '{prefix}' in bucket '{BucketName}'.");
        }
    }


    //

    public string GetFullKey(string path) => S3Path.Combine(_rootPath, path);

    //

    public async Task CopyFromBucketAsync(string sourceBucket, string sourceKey, string destKey, long? sizeHint = null,
        CancellationToken cancellationToken = default)
    {
        S3Path.AssertFileName(destKey);
        destKey = S3Path.Combine(_rootPath, destKey);

        if (sizeHint > _multipartCopyThresholdBytes)
        {
            // The hint only chooses the way: a range past the object's end fails, and one short of it truncates the copy
            var length = await ObjectLengthAsync(sourceBucket, sourceKey, cancellationToken);
            if (length > _multipartCopyThresholdBytes)
            {
                await CopyInPartsAsync(sourceBucket, sourceKey, destKey, length, cancellationToken);
                return;
            }
        }

        var request = new CopyObjectRequest
        {
            SourceBucket = sourceBucket,
            SourceKey = sourceKey,   // RAW: caller already built the full source key
            DestinationBucket = BucketName,
            DestinationKey = destKey
        };

        try
        {
            var sw = Stopwatch.StartNew();
            await _s3Client.CopyObjectAsync(request, cancellationToken);
            _logger.LogDebug("S3AwsStorage:CopyFromBucketAsync {elapsed}ms src={sourceBucket}/{sourceKey} dst={BucketName}/{destKey}",
                sw.ElapsedMilliseconds, sourceBucket, sourceKey, BucketName, destKey);
        }
        catch (Exception ex)
        {
            throw CreateS3StorageException(ex,
                $"Failed to copy object from '{sourceBucket}/{sourceKey}' to '{BucketName}/{destKey}'.");
        }
    }

    //

    // A single CopyObject is one request, bound by RequestTimeout and by S3 to 5 GB. Each part here is a request of its
    // own, retried on its own by the client and then here, so one bad part doesn't redo the others. On any failure,
    // cancellation included, the upload is aborted so no parts are left billing.
    private async Task CopyInPartsAsync(string sourceBucket, string sourceKey, string destKey, long length,
        CancellationToken cancellationToken)
    {
        var partSize = Math.Max(_copyPartSizeBytes, (length + MaxPartCount - 1) / MaxPartCount);
        var partCount = (int)((length + partSize - 1) / partSize);
        var sw = Stopwatch.StartNew();

        string uploadId;
        try
        {
            var initiated = await _s3Client.InitiateMultipartUploadAsync(new InitiateMultipartUploadRequest
            {
                BucketName = BucketName,
                Key = destKey,
                ContentType = "application/octet-stream"
            }, cancellationToken);
            uploadId = initiated.UploadId;
        }
        catch (Exception ex)
        {
            throw CreateS3StorageException(ex, $"Failed to start copying '{sourceBucket}/{sourceKey}' to '{BucketName}/{destKey}'.");
        }

        try
        {
            var parts = new PartETag[partCount];
            var options = new ParallelOptions
            {
                MaxDegreeOfParallelism = CopyConcurrencyLimit,
                CancellationToken = cancellationToken
            };

            // Returns only once every part under way has finished, so the abort below can't race a part still landing
            await Parallel.ForEachAsync(Enumerable.Range(0, partCount), options, async (index, ct) =>
            {
                var firstByte = index * partSize;
                for (var attempt = 1;; attempt++)
                {
                    try
                    {
                        var response = await _s3Client.CopyPartAsync(new CopyPartRequest
                        {
                            SourceBucket = sourceBucket,
                            SourceKey = sourceKey,
                            DestinationBucket = BucketName,
                            DestinationKey = destKey,
                            UploadId = uploadId,
                            PartNumber = index + 1,
                            FirstByte = firstByte,
                            LastByte = Math.Min(firstByte + partSize, length) - 1
                        }, ct);
                        parts[index] = new PartETag(index + 1, response.ETag);
                        return;
                    }
                    // A timed-out request is a TaskCanceledException too: only the copy's own cancellation stops the retry
                    catch (Exception ex) when (attempt < CopyPartAttempts && !ct.IsCancellationRequested)
                    {
                        _logger.LogWarning(
                            "Copying part {PartNumber} of {PartCount} to '{BucketName}/{Key}' failed (attempt {Attempt}), retrying: {Error}",
                            index + 1, partCount, BucketName, destKey, attempt, DescribeS3Error(ex));
                        await Task.Delay(CopyPartRetryDelay * attempt, ct);
                    }
                }
            });

            await _s3Client.CompleteMultipartUploadAsync(new CompleteMultipartUploadRequest
            {
                BucketName = BucketName,
                Key = destKey,
                UploadId = uploadId,
                PartETags = parts.ToList()
            }, cancellationToken);

            _logger.LogDebug(
                "S3AwsStorage:CopyInPartsAsync {elapsed}ms {bytes} bytes in {parts} parts src={sourceBucket}/{sourceKey} dst={BucketName}/{destKey}",
                sw.ElapsedMilliseconds, length, partCount, sourceBucket, sourceKey, BucketName, destKey);
        }
        catch (Exception ex)
        {
            await AbortMultipartUploadAsync(destKey, uploadId);
            throw CreateS3StorageException(ex,
                $"Failed to copy '{sourceBucket}/{sourceKey}' to '{BucketName}/{destKey}' in {partCount} parts.");
        }
    }

    //

    private async Task AbortMultipartUploadAsync(string key, string uploadId)
    {
        try
        {
            // Not the caller's token: a cancelled copy is exactly the one whose parts must go
            await _s3Client.AbortMultipartUploadAsync(new AbortMultipartUploadRequest
            {
                BucketName = BucketName,
                Key = key,
                UploadId = uploadId
            }, CancellationToken.None);
        }
        catch (Exception ex)
        {
            // The copy's own failure is the one thrown. Left over, the parts are reaped by the abort-incomplete lifecycle rule
            // where the provider has one (see CreateBucketAsync)
            _logger.LogWarning("Could not abort the multipart copy to '{BucketName}/{Key}' ({UploadId}): {Error}",
                BucketName, key, uploadId, DescribeS3Error(ex));
        }
    }

    //

    public async Task CopyFileAsync(string srcPath, string dstPath, CancellationToken cancellationToken = default)
    {
        if (string.Equals(srcPath, dstPath, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Source and destination paths cannot be the same", nameof(dstPath));
        }

        S3Path.AssertFileName(srcPath);
        S3Path.AssertFileName(dstPath);
        srcPath = S3Path.Combine(_rootPath, srcPath);
        dstPath = S3Path.Combine(_rootPath, dstPath);

        var request = new CopyObjectRequest
        {
            SourceBucket = BucketName,
            SourceKey = srcPath,
            DestinationBucket = BucketName,
            DestinationKey = dstPath
        };

        try
        {
            var sw = Stopwatch.StartNew();
            await _s3Client.CopyObjectAsync(request, cancellationToken);
            _logger.LogDebug("S3AwsStorage:CopyFileAsync {elapsed}ms", sw.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            throw CreateS3StorageException(ex,
                $"Failed to copy object from '{srcPath}' to '{dstPath}' in bucket '{BucketName}'.");
        }

    }

    //

    public async Task MoveFileAsync(string srcPath, string dstPath, CancellationToken cancellationToken = default)
    {
        await CopyFileAsync(srcPath, dstPath, cancellationToken);
        await DeleteFileAsync(srcPath, cancellationToken);
    }

    //

    // Builds a TransferUtility wired with the flagged upload defaults (concurrency lives here; the
    // per-request PartSize is set at each call site). TransferUtility does multipart automatically
    // once the payload exceeds MinSizeBeforePartUpload (SDK default 16 MB), so callers are NOT bound
    // by the 5 GB single-PUT limit; smaller payloads fall back to a single PUT.
    // NOTE: a TransferUtility built from an injected IAmazonS3 does NOT dispose that client on its
    // own Dispose, so wrapping the returned instance in `using` is safe for the shared singleton.
    private TransferUtility CreateTransferUtility()
    {
        return new TransferUtility(_s3Client, new TransferUtilityConfig
        {
            ConcurrentServiceRequests = UploadConcurrencyLimit,
            // MinSizeBeforePartUpload left at the SDK default (16 MB).
        });
    }

    //

    public async Task UploadFileAsync(string srcPath, string dstPath, CancellationToken cancellationToken = default)
    {
        S3Path.AssertFileName(dstPath);
        dstPath = S3Path.Combine(_rootPath, dstPath);

        var bytesToWrite = new FileInfo(srcPath).Length;

        try
        {
            // Multipart-on-demand handles the 5GB+ video case; the 5 GB single-PUT limit
            // does not apply here. On a thrown exception the SDK aborts the multipart upload it
            // started (the crash-not-exception orphaned-parts case is still open).
            using var transferUtility = CreateTransferUtility();

            var request = new TransferUtilityUploadRequest
            {
                FilePath = srcPath,
                BucketName = BucketName,
                Key = dstPath,
                PartSize = UploadPartSizeBytes,
                ContentType = "application/octet-stream" // correct: opaque/encrypted bytes; real type served from PayloadDescriptor, not S3
            };

            var sw = Stopwatch.StartNew();
            await transferUtility.UploadAsync(request, cancellationToken);
            _logger.LogDebug("S3AwsStorage:UploadFileAsync {elapsed}ms {bytes} bytes {throughput:N0} bytes/sec",
                sw.ElapsedMilliseconds, bytesToWrite, BytesPerSecond(bytesToWrite, sw));
        }
        catch (Exception ex)
        {
            throw CreateS3StorageException(ex,
                $"Failed to upload file '{srcPath}' to '{dstPath}' in bucket '{BucketName}.");
        }
    }

    //

    public async Task DownloadFileAsync(string srcPath, string dstPath, CancellationToken cancellationToken = default)
    {
        S3Path.AssertFileName(srcPath);
        srcPath = S3Path.Combine(_rootPath, srcPath);

        Directory.CreateDirectory(Path.GetDirectoryName(dstPath) ?? throw new InvalidOperationException());

        try
        {
            var request = new GetObjectRequest
            {
                BucketName = BucketName,
                Key = srcPath
            };

            using var response = await _s3Client.GetObjectAsync(request, cancellationToken);
            await response.WriteResponseStreamToFileAsync(dstPath, false, cancellationToken);
        }
        catch (Exception ex)
        {
            throw CreateS3StorageException(ex, $"Failed to download object '{srcPath}' to '{dstPath}'.");
        }
    }

    //

    public async Task<long> FileLengthAsync(string path, CancellationToken cancellationToken = default)
    {
        S3Path.AssertFileName(path);
        path = S3Path.Combine(_rootPath, path);

        return await ObjectLengthAsync(BucketName, path, cancellationToken);
    }

    //

    private async Task<long> ObjectLengthAsync(string bucket, string fullKey, CancellationToken cancellationToken)
    {
        try
        {
            var metadata = await _s3Client.GetObjectMetadataAsync(
                new GetObjectMetadataRequest { BucketName = bucket, Key = fullKey }, cancellationToken);
            return metadata.ContentLength;
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            throw CreateS3StorageException(ex, $"File '{fullKey}' does not exist in bucket '{bucket}'.");
        }
        catch (Exception ex)
        {
            throw CreateS3StorageException(ex, $"Failed to get file size of '{fullKey}' in bucket '{bucket}'.");
        }
    }

    //

    private static double BytesPerSecond(long bytes, Stopwatch sw)
    {
        var seconds = sw.Elapsed.TotalSeconds;
        return seconds > 0 ? bytes / seconds : 0;
    }

    //

    private const string AbortIncompleteMultipartRuleId = "odin-abort-incomplete-multipart";

    // Days after which S3 auto-aborts an incomplete multipart upload: a
    // crash-orphaned set of parts that bills as storage but is invisible as an object. Must exceed
    // the longest legitimate upload; a single upload (even 5GB+) finishes in minutes, so 7 days is
    // comfortably safe and the conventional default (min is 1; S3 sweeps ~once/day). Installed on
    // every bucket by CreateBucketAsync (best-effort). Provider support varies: AWS S3 / Hetzner /
    // Linode honor it; Vultr has no lifecycle (needs a manual sweep); MinIO rejects bucket-level
    // abort rules by design and purges stale uploads globally (api stale_uploads_expiry) instead --
    // so the install is allowed to fail without breaking startup.
    private const int AbortIncompleteMultipartUploadDays = 7;

    // Always-on backstop installed on every bucket by CreateBucketAsync: S3 auto-aborts incomplete
    // multipart uploads older than AbortIncompleteMultipartUploadDays, reaping parts left behind when
    // a process dies mid-upload (no in-process abort ran). Scoped to this storage's root prefix.
    private Task EnsureAbortIncompleteMultipartLifecycleAsync(CancellationToken cancellationToken)
    {
        var prefix = string.IsNullOrEmpty(_rootPath) ? "" : _rootPath + "/";
        var rule = new LifecycleRule
        {
            Id = AbortIncompleteMultipartRuleId,
            Status = LifecycleRuleStatus.Enabled,
            Filter = new LifecycleFilter
            {
                LifecycleFilterPredicate = new LifecyclePrefixPredicate { Prefix = prefix }
            },
            AbortIncompleteMultipartUpload = new LifecycleRuleAbortIncompleteMultipartUpload
            {
                DaysAfterInitiation = AbortIncompleteMultipartUploadDays
            }
        };
        return ReconcileLifecycleRuleAsync(AbortIncompleteMultipartRuleId, rule, cancellationToken);
    }

    // Idempotently upserts a single lifecycle rule by id, leaving every foreign rule in place.
    private async Task ReconcileLifecycleRuleAsync(string ruleId, LifecycleRule rule, CancellationToken cancellationToken)
    {
        List<LifecycleRule> rules;
        try
        {
            var existing = await _s3Client.GetLifecycleConfigurationAsync(
                new GetLifecycleConfigurationRequest { BucketName = BucketName }, cancellationToken);
            rules = existing.Configuration?.Rules ?? new List<LifecycleRule>();
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            rules = new List<LifecycleRule>();
        }

        // Replace any previous copy of our rule; foreign rules are left untouched.
        rules = rules.Where(r => r.Id != ruleId).ToList();
        rules.Add(rule);

        await _s3Client.PutLifecycleConfigurationAsync(new PutLifecycleConfigurationRequest
        {
            BucketName = BucketName,
            Configuration = new LifecycleConfiguration { Rules = rules }
        }, cancellationToken);
    }

    //

    private S3StorageException CreateS3StorageException(Exception exception, string message)
    {
        return new S3StorageException($"{message} {DescribeS3Error(exception)}", exception);
    }

    //

    // Renders an S3 failure as one diagnostic line. Never log AmazonS3Exception.Message on its own: the
    // SDK only fills it in when the provider's error XML carried an <Error><Message> element, and the
    // Ceph-based providers (Hetzner, Vultr) routinely omit it -- which is how you end up with a log line
    // reading "...: ." and nothing else. The identifying bits (HTTP status, S3 error code, request id,
    // host id) live on separate properties and are populated regardless, so always emit those.
    private static string DescribeS3Error(Exception exception)
    {
        var parts = new List<string>();

        var error = exception.Message;
        if (string.IsNullOrWhiteSpace(error) &&
            exception.InnerException is not Amazon.Runtime.Internal.HttpErrorResponseException)
        {
            // Skipped for HttpErrorResponseException: it carries no message of its own, so .NET renders
            // the "Exception of type '...' was thrown." boilerplate, which reads like information and
            // is not. Its status code is picked up further down instead.
            error = exception.InnerException?.Message;
        }
        // AmazonS3Exception.Message already appends the raw response body when the SDK could not parse
        // the error XML at all, so it is never added a second time here, only flattened and capped --
        // that body can be an entire HTML error page.
        parts.Add(string.IsNullOrWhiteSpace(error) ? "(provider returned no error message)" : Truncate(error, 1024));

        if (exception is AmazonServiceException ase)
        {
            if (ase.StatusCode != default)
            {
                parts.Add($"httpStatus={(int)ase.StatusCode} {ase.StatusCode}");
            }
            // Note: when the provider omits <Error><Code>, the SDK back-fills ErrorCode with the HTTP
            // status name, so this can echo httpStatus rather than name a real S3 error code.
            if (!string.IsNullOrWhiteSpace(ase.ErrorCode))
            {
                parts.Add($"errorCode={ase.ErrorCode}");
            }
            if (!string.IsNullOrWhiteSpace(ase.RequestId))
            {
                parts.Add($"requestId={ase.RequestId}");
            }
        }

        if (exception is AmazonS3Exception { AmazonId2: not null and not "" } s3e)
        {
            parts.Add($"hostId={s3e.AmazonId2}");
        }
        else if (exception.InnerException is Amazon.Runtime.Internal.HttpErrorResponseException httpException)
        {
            var status = httpException.Response.StatusCode;
            parts.Add($"httpStatus={(int)status} {status}");
        }

        parts.Add($"exception={exception.GetType().Name}");

        return string.Join(", ", parts);
    }

    //

    private static string Truncate(string value, int maxLength)
    {
        value = value.Replace("\r", "").Replace("\n", " ").Trim();
        return value.Length <= maxLength ? value : value[..maxLength] + "...[truncated]";
    }

    //

}

//

public static class S3AwsStorageExtensions
{
    public static IServiceCollection AddAmazonS3Client(
        this IServiceCollection services,
        string accessKey,
        string secretAccessKey,
        string serviceUrl,
        string region,
        bool forcePathStyle)
    {
        services.AddSingleton<IAmazonS3>(_ => new AmazonS3Client(
            accessKey,
            secretAccessKey,
            new AmazonS3Config
            {
                ServiceURL = serviceUrl,
                AuthenticationRegion = region,
                ForcePathStyle = forcePathStyle,
                ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
                RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
                MaxErrorRetry = 2,
                Timeout = S3AwsStorage.RequestTimeout,
            }));
        return services;
    }
}

