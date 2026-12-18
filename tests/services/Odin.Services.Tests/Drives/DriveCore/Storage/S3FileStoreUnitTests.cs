using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Amazon.Runtime;
using Amazon.Runtime.Internal;
using Amazon.Runtime.Internal.Transform;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Extensions.Logging;
using Moq;
using NUnit.Framework;
using Odin.Core;
using Odin.Core.Identity;
using Odin.Core.Time;
using Odin.Core.Storage.ObjectStorage;
using Odin.Services.Base;
using Odin.Services.Configuration;
using Odin.Services.Drives;
using Odin.Services.Drives.DriveCore.Storage;
using Odin.Services.Drives.FileSystem.Base;
using Odin.Test.Helpers.Logging;
using Odin.Test.Helpers.Secrets;
using Testcontainers.Minio;

namespace Odin.Services.Tests.Drives.DriveCore.Storage;

// Pure unit tests for S3FileStore's own logic (retry classification, exception translation,
// cancellation passthrough, delegation). These mock IS3Storage, so they need neither Minio
// nor RUN_S3_TESTS and run on every build. The Minio round-trip behaviour lives in
// S3FileStoreTests below (gated behind RUN_S3_TESTS).
public class S3FileStoreUnitTests
{
    // Fast retry config: real prod defaults are 5 attempts / 5s backoff. Keep enough
    // attempts (>=2) for the retry-classification probes to exercise a retry, but ~zero
    // backoff so a genuine retry doesn't add wall-clock time.
    private static OdinConfiguration Config(int attempts = 5, int backoffMs = 1) =>
        new()
        {
            S3Storage = new OdinConfiguration.S3StorageSection
            {
                RetryAttempts = attempts,
                RetryInitialBackoffMs = backoffMs
            }
        };

    private static S3FileStore Sut(IS3Storage storage, OdinConfiguration? config = null) =>
        new(storage, new Mock<ILogger<S3FileStore>>().Object, config ?? Config());

    // Mirrors how S3AwsStorage surfaces failures: an S3StorageException wrapping the AmazonS3Exception.
    private static S3StorageException S3Failure(HttpStatusCode status) =>
        new("wrapped s3 error", new AmazonS3Exception("boom") { StatusCode = status });

    private static S3StorageException S3Timeout() =>
        new("wrapped timeout", new AmazonS3Exception("the request did not respond in time"));

    private static S3StorageException S3InnerHttp5xx()
    {
        var response = new Mock<IWebResponseData>();
        response.SetupGet(r => r.StatusCode).Returns(HttpStatusCode.BadGateway);
        // Outer status is deliberately non-5xx so only the inner-http branch can classify this as retryable.
        var s3 = new AmazonS3Exception("transport failure", new HttpErrorResponseException(response.Object))
        {
            StatusCode = HttpStatusCode.OK
        };
        return new S3StorageException("wrapped inner-5xx", s3);
    }

    private static async Task<Exception?> Capture(Func<Task> act)
    {
        try
        {
            await act();
            return null;
        }
        catch (Exception e)
        {
            return e;
        }
    }

    // Proves the retry predicate's decision WITHOUT sleeping through the configured backoff.
    // The storage call cancels the token the instant it is invoked, then throws `failure`:
    //   - retryable     -> execution advances to the cancellable backoff delay (already cancelled) -> OCE
    //   - non-retryable -> DriveFileStoreException is thrown immediately, never reaching the delay
    // Either way the operation is attempted exactly once, so no real retry/backoff time is spent.
    private static async Task AssertRetryable(Exception failure)
    {
        using var cts = new CancellationTokenSource();
        var storage = new Mock<IS3Storage>();
        storage.Setup(x => x.OpenReadAsync(It.IsAny<string>(), It.IsAny<Int64>(), It.IsAny<Int64?>(), It.IsAny<CancellationToken>()))
            .Callback(() => cts.Cancel())
            .ThrowsAsync(failure);

        var caught = await Capture(() => Sut(storage.Object).OpenReadAsync("d/drives/f.metadata", ct: cts.Token));

        Assert.That(caught, Is.InstanceOf<OperationCanceledException>(),
            "a retryable failure must advance into the (cancelled) backoff delay");
        storage.Verify(x => x.OpenReadAsync(It.IsAny<string>(), It.IsAny<Int64>(), It.IsAny<Int64?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    private static async Task AssertNotRetryable(Exception failure)
    {
        using var cts = new CancellationTokenSource();
        var storage = new Mock<IS3Storage>();
        storage.Setup(x => x.OpenReadAsync(It.IsAny<string>(), It.IsAny<Int64>(), It.IsAny<Int64?>(), It.IsAny<CancellationToken>()))
            .Callback(() => cts.Cancel())
            .ThrowsAsync(failure);

        var caught = await Capture(() => Sut(storage.Object).OpenReadAsync("d/drives/f.metadata", ct: cts.Token));

        Assert.That(caught, Is.InstanceOf<DriveFileStoreException>(),
            "a non-retryable failure must surface immediately, even with the token cancelled");
        Assert.That(caught!.InnerException, Is.SameAs(failure));
        storage.Verify(x => x.OpenReadAsync(It.IsAny<string>(), It.IsAny<Int64>(), It.IsAny<Int64?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    // --- backend type ---

    [Test]
    public void Backend_Is_S3()
    {
        var storage = new Mock<IS3Storage>();
        Assert.That(Sut(storage.Object).Backend, Is.EqualTo(StorageBackendType.S3));
    }

    // --- retry classification (the predicate in CreateRetry) ---

    [Test]
    public Task Retries_On_Outer_5xx() => AssertRetryable(S3Failure(HttpStatusCode.InternalServerError));

    [Test]
    public Task Retries_On_Outer_502() => AssertRetryable(S3Failure(HttpStatusCode.BadGateway));

    [Test]
    public Task Retries_On_Timeout_Message() => AssertRetryable(S3Timeout());

    [Test]
    public Task Retries_On_Inner_Http_5xx() => AssertRetryable(S3InnerHttp5xx());

    [Test]
    public Task Does_Not_Retry_On_404() => AssertNotRetryable(S3Failure(HttpStatusCode.NotFound));

    [Test]
    public Task Does_Not_Retry_On_403() => AssertNotRetryable(S3Failure(HttpStatusCode.Forbidden));

    [Test]
    public Task Does_Not_Retry_When_Inner_Not_AmazonS3() =>
        AssertNotRetryable(new S3StorageException("x", new InvalidOperationException("y")));

    [Test]
    public Task Does_Not_Retry_When_No_Inner() =>
        AssertNotRetryable(new S3StorageException("no inner at all"));

    // --- retry actually happens and config drives it ---

    [Test]
    public async Task Retries_Then_Succeeds_On_Transient_5xx()
    {
        var bytes = new byte[] { 1, 2, 3 };
        var storage = new Mock<IS3Storage>();
        storage.SetupSequence(x => x.OpenReadAsync("p", 0, null, It.IsAny<CancellationToken>()))
            .ThrowsAsync(S3Failure(HttpStatusCode.ServiceUnavailable))
            .ReturnsAsync(new MemoryStream(bytes));

        var result = await Sut(storage.Object).ReadAllBytesAsync("p");

        Assert.That(result, Is.EqualTo(bytes));
        storage.Verify(x => x.OpenReadAsync("p", 0, null, It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Test]
    public async Task RetryAttempts_Config_Is_Honored()
    {
        var failure = S3Failure(HttpStatusCode.ServiceUnavailable);
        var storage = new Mock<IS3Storage>();
        storage.Setup(x => x.OpenReadAsync("p", 0, null, It.IsAny<CancellationToken>())).ThrowsAsync(failure);

        // attempts=1 -> even a normally-retryable 5xx is attempted exactly once, then wrapped.
        var caught = await Capture(() => Sut(storage.Object, Config(attempts: 1)).OpenReadAsync("p"));

        Assert.That(caught, Is.InstanceOf<DriveFileStoreException>());
        storage.Verify(x => x.OpenReadAsync("p", 0, null, It.IsAny<CancellationToken>()), Times.Once);
    }

    // --- cancellation passthrough ---

    [Test]
    public async Task Propagates_Cancellation_Unwrapped()
    {
        var storage = new Mock<IS3Storage>();
        storage.Setup(x => x.OpenReadAsync(It.IsAny<string>(), It.IsAny<Int64>(), It.IsAny<Int64?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());

        var caught = await Capture(() => Sut(storage.Object).OpenReadAsync("p"));

        Assert.That(caught, Is.InstanceOf<OperationCanceledException>());
        Assert.That(caught, Is.Not.InstanceOf<DriveFileStoreException>());
        // OCE is never retried.
        storage.Verify(x => x.OpenReadAsync(It.IsAny<string>(), It.IsAny<Int64>(), It.IsAny<Int64?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    // --- exception translation per method ---

    [Test]
    public async Task WriteStream_Wraps_Failure_In_DriveFileStoreException()
    {
        var failure = S3Failure(HttpStatusCode.Forbidden);
        var storage = new Mock<IS3Storage>();
        storage.Setup(x => x.WriteStreamAsync(It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);

        using var ms = new MemoryStream(new byte[] { 1, 2, 3 });
        var caught = await Capture(() => Sut(storage.Object).WriteStreamAsync("p", ms));

        Assert.That(caught, Is.InstanceOf<DriveFileStoreException>());
        Assert.That(caught!.InnerException, Is.SameAs(failure));
    }

    [Test]
    public async Task WriteBytes_Wraps_Failure_In_DriveFileStoreException()
    {
        var failure = S3Failure(HttpStatusCode.Forbidden);
        var storage = new Mock<IS3Storage>();
        storage.Setup(x => x.WriteBytesAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);

        var caught = await Capture(() => Sut(storage.Object).WriteBytesAsync("p", new byte[] { 1 }));

        Assert.That(caught, Is.InstanceOf<DriveFileStoreException>());
        Assert.That(caught!.InnerException, Is.SameAs(failure));
    }

    [Test]
    public async Task OpenRead_Wraps_Failure_In_DriveFileStoreException()
    {
        var failure = S3Failure(HttpStatusCode.Forbidden);
        var storage = new Mock<IS3Storage>();
        storage.Setup(x => x.OpenReadAsync(It.IsAny<string>(), It.IsAny<Int64>(), It.IsAny<Int64?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);

        var caught = await Capture(() => Sut(storage.Object).OpenReadAsync("p"));

        Assert.That(caught, Is.InstanceOf<DriveFileStoreException>());
        Assert.That(caught!.InnerException, Is.SameAs(failure));
    }

    [Test]
    public async Task OpenReadRange_Wraps_Failure_In_DriveFileStoreException()
    {
        var failure = S3Failure(HttpStatusCode.Forbidden);
        var storage = new Mock<IS3Storage>();
        storage.Setup(x => x.OpenReadAsync(It.IsAny<string>(), It.IsAny<Int64>(), It.IsAny<Int64?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);

        var caught = await Capture(() => Sut(storage.Object).OpenReadAsync("p", 0, 10));

        Assert.That(caught, Is.InstanceOf<DriveFileStoreException>());
        Assert.That(caught!.InnerException, Is.SameAs(failure));
    }

    [Test]
    public async Task Exists_Wraps_Failure_In_DriveFileStoreException()
    {
        var failure = S3Failure(HttpStatusCode.Forbidden);
        var storage = new Mock<IS3Storage>();
        storage.Setup(x => x.FileExistsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);

        var caught = await Capture(() => Sut(storage.Object).ExistsAsync("p"));

        Assert.That(caught, Is.InstanceOf<DriveFileStoreException>());
        Assert.That(caught!.InnerException, Is.SameAs(failure));
    }

    [Test]
    public async Task Length_Wraps_Failure_In_DriveFileStoreException()
    {
        var failure = S3Failure(HttpStatusCode.Forbidden);
        var storage = new Mock<IS3Storage>();
        storage.Setup(x => x.FileLengthAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);

        var caught = await Capture(() => Sut(storage.Object).LengthAsync("p"));

        Assert.That(caught, Is.InstanceOf<DriveFileStoreException>());
        Assert.That(caught!.InnerException, Is.SameAs(failure));
    }

    [Test]
    public async Task Delete_Wraps_Failure_In_DriveFileStoreException()
    {
        var failure = S3Failure(HttpStatusCode.Forbidden);
        var storage = new Mock<IS3Storage>();
        storage.Setup(x => x.DeleteFileAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);

        var caught = await Capture(() => Sut(storage.Object).DeleteAsync("p"));

        Assert.That(caught, Is.InstanceOf<DriveFileStoreException>());
        Assert.That(caught!.InnerException, Is.SameAs(failure));
    }

    [Test]
    public async Task DeleteSet_Wraps_Failure_In_DriveFileStoreException()
    {
        var failure = S3Failure(HttpStatusCode.Forbidden);
        var storage = new Mock<IS3Storage>();
        storage.Setup(x => x.DeleteByPrefixAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);

        var caught = await Capture(() => Sut(storage.Object).DeleteSetAsync("d", Guid.NewGuid()));

        Assert.That(caught, Is.InstanceOf<DriveFileStoreException>());
        Assert.That(caught!.InnerException, Is.SameAs(failure));
    }

    // --- delegation / mapping ---

    [Test]
    public async Task WriteStream_Returns_BytesWritten_As_UInt()
    {
        var storage = new Mock<IS3Storage>();
        storage.Setup(x => x.WriteStreamAsync("path", It.IsAny<Stream>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(123L);

        using var ms = new MemoryStream();
        var written = await Sut(storage.Object).WriteStreamAsync("path", ms);

        Assert.That(written, Is.EqualTo(123u));
    }

    [Test]
    public async Task WriteBytes_Delegates_To_S3_WriteBytesAsync()
    {
        var bytes = new byte[] { 1, 2, 3 };
        var storage = new Mock<IS3Storage>();
        storage.Setup(x => x.WriteBytesAsync("path", bytes, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        await Sut(storage.Object).WriteBytesAsync("path", bytes);

        storage.Verify(x => x.WriteBytesAsync("path", bytes, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Test]
    public async Task OpenRead_Returns_Underlying_Stream()
    {
        var bytes = new byte[] { 9, 8, 7 };
        var storage = new Mock<IS3Storage>();
        storage.Setup(x => x.OpenReadAsync("p", 0, null, It.IsAny<CancellationToken>())).ReturnsAsync(new MemoryStream(bytes));

        Assert.That(await Sut(storage.Object).ReadAllBytesAsync("p"), Is.EqualTo(bytes));
    }

    [Test]
    public async Task OpenRead_Delegates_Start_And_Length()
    {
        var bytes = new byte[] { 4, 5, 6 };
        var storage = new Mock<IS3Storage>();
        storage.Setup(x => x.OpenReadAsync("p", 10L, 20L, It.IsAny<CancellationToken>())).ReturnsAsync(new MemoryStream(bytes));

        Assert.That(await Sut(storage.Object).ReadBytesAsync("p", 10, 20), Is.EqualTo(bytes));
        storage.Verify(x => x.OpenReadAsync("p", 10L, 20L, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Test]
    public async Task Exists_Returns_Underlying_Result()
    {
        var storage = new Mock<IS3Storage>();
        storage.Setup(x => x.FileExistsAsync("p", It.IsAny<CancellationToken>())).ReturnsAsync(true);

        Assert.That(await Sut(storage.Object).ExistsAsync("p"), Is.True);
    }

    [Test]
    public async Task Length_Returns_Underlying_Result()
    {
        var storage = new Mock<IS3Storage>();
        storage.Setup(x => x.FileLengthAsync("p", It.IsAny<CancellationToken>())).ReturnsAsync(42L);

        Assert.That(await Sut(storage.Object).LengthAsync("p"), Is.EqualTo(42L));
    }

    [Test]
    public async Task Delete_Delegates_To_S3_DeleteFileAsync()
    {
        var storage = new Mock<IS3Storage>();
        storage.Setup(x => x.DeleteFileAsync("p", It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);

        await Sut(storage.Object).DeleteAsync("p");

        storage.Verify(x => x.DeleteFileAsync("p", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Test]
    public async Task DeleteSet_Deletes_By_FileId_Prefix()
    {
        string? captured = null;
        var storage = new Mock<IS3Storage>();
        storage.Setup(x => x.DeleteByPrefixAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, CancellationToken>((p, _) => captured = p)
            .Returns(Task.CompletedTask);

        var fileId = Guid.NewGuid();
        await Sut(storage.Object).DeleteSetAsync("ident/drives/abc", fileId);

        Assert.That(captured, Is.EqualTo($"ident/drives/abc/{fileId:N}"));
    }

    [TestCase("ident/drives/abc")]
    [TestCase("ident/drives/abc/")]
    public async Task DeleteDirectory_Deletes_The_Folder_Prefix(string dir)
    {
        string? captured = null;
        var storage = new Mock<IS3Storage>();
        storage.Setup(x => x.DeleteByPrefixAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, CancellationToken>((p, _) => captured = p)
            .Returns(Task.CompletedTask);

        await Sut(storage.Object).DeleteDirectoryAsync(dir);

        // the trailing slash keeps a sibling such as "abcdef/" out of it
        Assert.That(captured, Is.EqualTo("ident/drives/abc/"));
    }

    [TestCase("")]
    [TestCase("  ")]
    [TestCase("/")]
    [TestCase("//")]
    public void DeleteDirectory_Refuses_An_Empty_Folder(string dir)
    {
        // An empty folder would be the prefix "/": the whole store.
        var storage = new Mock<IS3Storage>(MockBehavior.Strict);
        Assert.ThrowsAsync<DriveFileStoreException>(() => Sut(storage.Object).DeleteDirectoryAsync(dir));
        storage.VerifyNoOtherCalls();
    }

    [Test]
    public async Task EnsureDirectory_Is_NoOp_And_Touches_No_Storage()
    {
        var storage = new Mock<IS3Storage>(MockBehavior.Strict);
        await Sut(storage.Object).EnsureDirectoryAsync("any/dir");
        storage.VerifyNoOtherCalls();
    }

    // --- CopyFromAsync ---

    // A minimal fake IDriveFileStore whose only purpose is to report a Backend value.
    private sealed class FakeStore(StorageBackendType backend, (string bucket, string fullKey)? s3Location = null) : IDriveFileStore
    {
        public StorageBackendType Backend => backend;
        public Task<Int64> WriteStreamAsync(string p, Stream s, CancellationToken ct = default) => throw new NotImplementedException();
        public Task WriteBytesAsync(string p, byte[] b, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<Stream> OpenReadAsync(string p, Int64 start = 0, Int64? length = null, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<bool> ExistsAsync(string p, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<long> LengthAsync(string p, CancellationToken ct = default) => throw new NotImplementedException();
        public Task DeleteAsync(string p, CancellationToken ct = default) => throw new NotImplementedException();
        public Task DeleteSetAsync(string d, Guid fileId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task EnsureDirectoryAsync(string d, CancellationToken ct = default) => throw new NotImplementedException();
        public Task DeleteDirectoryAsync(string d, CancellationToken ct = default) => throw new NotImplementedException();
        public Task CopyFromAsync(IDriveFileStore source, string src, string dst, long? sizeHint = null,
            CancellationToken ct = default) => throw new NotImplementedException();
        public (string bucket, string fullKey)? GetS3Location(string relativePath) => s3Location;
    }

    [Test]
    public async Task IngestFrom_Disk_Source_Calls_UploadFileAsync()
    {
        var storage = new Mock<IS3Storage>();
        storage.Setup(x => x.UploadFileAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var diskSource = new FakeStore(StorageBackendType.Disk);
        await Sut(storage.Object).CopyFromAsync(diskSource, "/tmp/src.bin", "dest/key.bin");

        storage.Verify(x => x.UploadFileAsync("/tmp/src.bin", "dest/key.bin", It.IsAny<CancellationToken>()), Times.Once);
    }

    // --- S3 -> S3 cross-bucket ingest ---

    [Test]
    public async Task IngestFrom_S3_Source_Calls_CopyFromBucketAsync_With_Full_Source_Key()
    {
        // The source store is in bucket "source-bucket" with rootPath "inbox".
        // The relative path is "drives/xyz/<fileId>.payload".
        // GetS3Location must return the FULL key: "inbox/drives/xyz/<fileId>.payload".
        const string sourceBucket = "source-bucket";
        const string sourceFullKey = "inbox/drives/xyz/abc123.payload";
        const string destRelPath = "drives/xyz/abc123.payload";

        var storage = new Mock<IS3Storage>();
        storage.Setup(x => x.CopyFromBucketAsync(
                sourceBucket, sourceFullKey, destRelPath, null, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var s3Source = new FakeStore(StorageBackendType.S3, (sourceBucket, sourceFullKey));

        await Sut(storage.Object).CopyFromAsync(s3Source, "drives/xyz/abc123.payload", destRelPath);

        // Verify the full source key (including source rootPath) was passed through, not just the relative path.
        storage.Verify(x => x.CopyFromBucketAsync(
            sourceBucket, sourceFullKey, destRelPath, null, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Test]
    public async Task IngestFrom_S3_Source_With_Null_Location_Throws_DriveFileStoreException()
    {
        // GetS3Location returns null -> must throw, not attempt a copy.
        var storage = new Mock<IS3Storage>(MockBehavior.Strict);
        var s3Source = new FakeStore(StorageBackendType.S3, s3Location: null);

        var caught = await Capture(() => Sut(storage.Object).CopyFromAsync(s3Source, "src/key", "dst/key"));

        Assert.That(caught, Is.InstanceOf<DriveFileStoreException>());
        // Storage must not be touched.
        storage.VerifyNoOtherCalls();
    }

    [Test]
    public async Task IngestFrom_Disk_Wraps_Failure_In_DriveFileStoreException()
    {
        var failure = S3Failure(HttpStatusCode.Forbidden);
        var storage = new Mock<IS3Storage>();
        storage.Setup(x => x.UploadFileAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);

        var diskSource = new FakeStore(StorageBackendType.Disk);
        var caught = await Capture(() => Sut(storage.Object).CopyFromAsync(diskSource, "/tmp/f", "k"));

        Assert.That(caught, Is.InstanceOf<DriveFileStoreException>());
        Assert.That(caught!.InnerException, Is.SameAs(failure));
    }

    // --- GetS3Location ---

    [Test]
    public void GetS3Location_Returns_Bucket_And_FullKey_Combining_RootPath()
    {
        // S3FileStore.GetS3Location(rel) must return (bucket, rootPath + "/" + rel).
        var storage = new Mock<IS3Storage>();
        storage.SetupGet(x => x.BucketName).Returns("my-bucket");
        storage.Setup(x => x.GetFullKey("drives/d1/abc.payload")).Returns("inbox/drives/d1/abc.payload");

        var loc = Sut(storage.Object).GetS3Location("drives/d1/abc.payload");

        Assert.That(loc, Is.Not.Null);
        Assert.That(loc!.Value.bucket, Is.EqualTo("my-bucket"));
        Assert.That(loc!.Value.fullKey, Is.EqualTo("inbox/drives/d1/abc.payload"));
    }

}

#if RUN_S3_TESTS

public class S3FileStoreTests : PayloadReaderWriterBaseTestFixture
{
    private string _bucketName = "";
    private IAmazonS3 _s3Client = null!;
    private IS3Storage _s3Storage = null!;
    private MinioContainer _minioContainer = null!;

    [SetUp]
    public async Task Setup()
    {
        BaseSetup();
        TestSecrets.Load();

        _minioContainer = new MinioBuilder("rustfs/rustfs:1.0.0")
            .WithUsername("minioadmin")
            .WithPassword("minioadmin123")
            .Build();
        await _minioContainer.StartAsync();

        _s3Client = new AmazonS3Client(
            _minioContainer.GetAccessKey(),
            _minioContainer.GetSecretKey(),
            new AmazonS3Config
            {
                ServiceURL = _minioContainer.GetConnectionString(),
                AuthenticationRegion = "foo",
                ForcePathStyle = true,
                ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
                RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED
            });

        _bucketName = $"zz-ci-test-{Guid.NewGuid():N}";
        await _s3Client.PutBucketAsync(_bucketName);

        var logger = TestLogFactory.CreateConsoleLogger<S3AwsStorage>();
        _s3Storage = new S3AwsStorage(logger, _s3Client, _bucketName, "drives");
    }

    [TearDown]
    public async Task TearDown()
    {
        try
        {
            await DeleteAllObjectsAsync(_bucketName);
            await _s3Client.DeleteBucketAsync(new DeleteBucketRequest { BucketName = _bucketName });
        }
        finally
        {
            BaseTearDown();
            if (_minioContainer != null) await _minioContainer.DisposeAsync();
        }
    }

    private async Task DeleteAllObjectsAsync(string bucketName)
    {
        string? continuationToken = null;
        do
        {
            var listResponse = await _s3Client.ListObjectsV2Async(new ListObjectsV2Request
            { BucketName = bucketName, ContinuationToken = continuationToken, MaxKeys = 1000 });
            if (listResponse.S3Objects is { Count: > 0 })
            {
                await _s3Client.DeleteObjectsAsync(new DeleteObjectsRequest
                {
                    BucketName = bucketName,
                    Objects = listResponse.S3Objects.Select(o => new KeyVersion { Key = o.Key }).ToList()
                });
            }
            continuationToken = listResponse.NextContinuationToken;
        }
        while (continuationToken != null);
    }

    private S3FileStore CreateSut() =>
        new(_s3Storage, TestLogFactory.CreateConsoleLogger<S3FileStore>(),
            new OdinConfiguration
            {
                S3Storage = new OdinConfiguration.S3StorageSection { RetryAttempts = 5, RetryInitialBackoffMs = 50 }
            });

    [Test]
    public async Task WriteStream_ThenReadAllBytes_RoundTrips()
    {
        var sut = CreateSut();
        var path = $"{Guid.NewGuid():N}/{Guid.NewGuid():N}.metadata";
        var bytes = "hello s3filestore".ToUtf8ByteArray();

        using var stream = new MemoryStream(bytes);
        var written = await sut.WriteStreamAsync(path, stream);
        await Task.Delay(100);

        Assert.That(written, Is.EqualTo(bytes.Length));
        Assert.That(await sut.ExistsAsync(path), Is.True);
        Assert.That(await sut.ReadAllBytesAsync(path), Is.EqualTo(bytes));
    }

    [Test]
    public async Task WriteBytes_ThenReadAllBytes_RoundTrips()
    {
        var sut = CreateSut();
        var path = $"{Guid.NewGuid():N}/{Guid.NewGuid():N}.payload";
        var bytes = "write bytes test".ToUtf8ByteArray();

        await sut.WriteBytesAsync(path, bytes);
        await Task.Delay(100);

        Assert.That(await sut.ReadAllBytesAsync(path), Is.EqualTo(bytes));
    }

    [Test]
    public async Task ReadBytes_ReturnsSlice()
    {
        var sut = CreateSut();
        var path = $"{Guid.NewGuid():N}/{Guid.NewGuid():N}.bin";
        var bytes = new byte[] { 10, 20, 30, 40, 50 };

        await sut.WriteBytesAsync(path, bytes);
        await Task.Delay(100);

        var slice = await sut.ReadBytesAsync(path, 1, 3);
        Assert.That(slice, Is.EqualTo(new byte[] { 20, 30, 40 }));
    }

    [Test]
    public async Task LengthAsync_ReturnsCorrectLength()
    {
        var sut = CreateSut();
        var path = $"{Guid.NewGuid():N}/{Guid.NewGuid():N}.bin";
        var bytes = new byte[] { 1, 2, 3, 4, 5 };

        await sut.WriteBytesAsync(path, bytes);
        await Task.Delay(100);

        Assert.That(await sut.LengthAsync(path), Is.EqualTo(5L));
    }

    [Test]
    public async Task DeleteAsync_RemovesFile()
    {
        var sut = CreateSut();
        var path = $"{Guid.NewGuid():N}/{Guid.NewGuid():N}.bin";
        await sut.WriteBytesAsync(path, new byte[] { 1 });
        await Task.Delay(100);

        await sut.DeleteAsync(path);
        await Task.Delay(100);

        Assert.That(await sut.ExistsAsync(path), Is.False);
    }

    [Test]
    public async Task DeleteSetAsync_DeletesOnlyMatchingFileId()
    {
        var sut = CreateSut();
        var driveDir = $"{Guid.NewGuid():N}/drives/{Guid.NewGuid():N}";
        var fileId = Guid.NewGuid();
        var otherId = Guid.NewGuid();

        async Task Write(string key)
        {
            using var s = new MemoryStream("x".ToUtf8ByteArray());
            await sut.WriteStreamAsync(key, s);
        }

        var t1 = $"{driveDir}/{fileId:N}.metadata";
        var t2 = $"{driveDir}/{fileId:N}.foo-1.payload";
        var survivor = $"{driveDir}/{otherId:N}.foo-2.payload";
        await Write(t1); await Write(t2); await Write(survivor);
        await Task.Delay(100);

        await sut.DeleteSetAsync(driveDir, fileId);
        await Task.Delay(100);

        Assert.That(await sut.ExistsAsync(t1), Is.False);
        Assert.That(await sut.ExistsAsync(t2), Is.False);
        Assert.That(await sut.ExistsAsync(survivor), Is.True);
    }

    [Test]
    public async Task DeleteSetAsync_NoThrow_WhenNothingMatches()
    {
        var sut = CreateSut();
        var driveDir = $"{Guid.NewGuid():N}/drives/{Guid.NewGuid():N}";
        await sut.DeleteSetAsync(driveDir, Guid.NewGuid()); // must not throw
    }

    [Test]
    public async Task EnsureDirectoryAsync_IsNoOp()
    {
        var sut = CreateSut();
        await sut.EnsureDirectoryAsync("any/dir"); // must not throw
        Assert.Pass();
    }

    [Test]
    public async Task CopyFromAsync_Disk_To_S3_UploadsFile()
    {
        var sut = CreateSut();
        var content = "disk to s3 ingest".ToUtf8ByteArray();
        var srcFile = Path.Combine(TestRootPath, $"{Guid.NewGuid():N}.bin");
        await File.WriteAllBytesAsync(srcFile, content);

        var destKey = $"{Guid.NewGuid():N}/ingested.bin";

        // Provide a disk-backed source store (Backend == Disk).
        var diskSource = new Mock<IDriveFileStore>();
        diskSource.SetupGet(x => x.Backend).Returns(StorageBackendType.Disk);
        diskSource.Setup(x => x.GetS3Location(It.IsAny<string>())).Returns((string _) => null);

        await sut.CopyFromAsync(diskSource.Object, srcFile, destKey);
        await Task.Delay(100);

        Assert.That(await sut.ExistsAsync(destKey), Is.True);
        Assert.That(await sut.ReadAllBytesAsync(destKey), Is.EqualTo(content));
    }

    [Test]
    public void ReadAllBytes_Missing_Throws_DriveFileStoreException()
    {
        var sut = CreateSut();
        var path = $"{Guid.NewGuid():N}/{Guid.NewGuid():N}.missing";
        Assert.ThrowsAsync<DriveFileStoreException>(async () => await sut.ReadAllBytesAsync(path));
    }

    // Two-bucket cross-bucket server-side copy regression test.
    // Source: bucket A, rootPath "inbox".  Dest: bucket B, rootPath "payloads".
    // Verifies that the full source key (inbox/...) is used, not just the relative path.
    [Test]
    public async Task CopyFromAsync_S3_To_S3_CrossBucket_CopiesObject()
    {
        // Create a second bucket for the destination.
        var destBucketName = $"zz-ci-dest-{Guid.NewGuid():N}";
        await _s3Client.PutBucketAsync(destBucketName);
        try
        {
            // Source store: bucket A, rootPath "inbox"
            var srcLogger = TestLogFactory.CreateConsoleLogger<S3AwsStorage>();
            IS3Storage srcS3 = new S3AwsStorage(srcLogger, _s3Client, _bucketName, "inbox");
            var srcStore = new S3FileStore(srcS3,
                TestLogFactory.CreateConsoleLogger<S3FileStore>(),
                new OdinConfiguration
                {
                    S3Storage = new OdinConfiguration.S3StorageSection { RetryAttempts = 5, RetryInitialBackoffMs = 50 }
                });

            // Destination store: bucket B, rootPath "payloads"
            var dstLogger = TestLogFactory.CreateConsoleLogger<S3AwsStorage>();
            IS3Storage dstS3 = new S3AwsStorage(dstLogger, _s3Client, destBucketName, "payloads");
            var dstStore = new S3FileStore(dstS3,
                TestLogFactory.CreateConsoleLogger<S3FileStore>(),
                new OdinConfiguration
                {
                    S3Storage = new OdinConfiguration.S3StorageSection { RetryAttempts = 5, RetryInitialBackoffMs = 50 }
                });

            // Write content via the SOURCE store at a relative key.
            // Source store applies rootPath "inbox" -> object lands at "inbox/drives/d1/<fileId>.payload" in bucket A.
            var fileId = Guid.NewGuid();
            var relKey = $"drives/d1/{fileId:N}.payload";
            var content = $"cross-bucket test {fileId:N}".ToUtf8ByteArray();
            await srcStore.WriteBytesAsync(relKey, content);
            await Task.Delay(100);

            // Confirm object exists in source at the full key.
            Assert.That(await srcStore.ExistsAsync(relKey), Is.True, "Source object should exist before copy");

            // Perform cross-bucket S3->S3 ingest.
            await dstStore.CopyFromAsync(srcStore, relKey, relKey);
            await Task.Delay(100);

            // Object must now exist in dest bucket at rootPath "payloads" + relKey.
            Assert.That(await dstStore.ExistsAsync(relKey), Is.True, "Destination object should exist after copy");
            Assert.That(await dstStore.ReadAllBytesAsync(relKey), Is.EqualTo(content), "Destination bytes must match source");

            // Source object must still exist (copy, not move).
            Assert.That(await srcStore.ExistsAsync(relKey), Is.True, "Source object must still exist after copy");
        }
        finally
        {
            await DeleteAllObjectsAsync(destBucketName);
            await _s3Client.DeleteBucketAsync(new DeleteBucketRequest { BucketName = destBucketName });
        }
    }
}

// Regression test for the S3-inbox promote bug:
// When the inbox is on S3, CopyPayloadToLongTermAsync must dispatch through CopyFromAsync
// (source-backend aware), not through a local-disk read. This test exercises the
// InboxFileStore -> LongTermPayloadStore (S3->S3 cross-bucket) promote path end-to-end
// at the store level.
[TestFixture]
public class PromoteViaIngestFromTests
{
    private string _inboxBucketName = "";
    private string _payloadBucketName = "";
    private IAmazonS3 _s3Client = null!;
    private MinioContainer _minioContainer = null!;

    [SetUp]
    public async Task Setup()
    {
        TestSecrets.Load();

        _minioContainer = new MinioBuilder("rustfs/rustfs:1.0.0")
            .WithUsername("minioadmin")
            .WithPassword("minioadmin123")
            .Build();
        await _minioContainer.StartAsync();

        _s3Client = new AmazonS3Client(
            _minioContainer.GetAccessKey(),
            _minioContainer.GetSecretKey(),
            new AmazonS3Config
            {
                ServiceURL = _minioContainer.GetConnectionString(),
                AuthenticationRegion = "foo",
                ForcePathStyle = true,
                ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
                RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED
            });

        _inboxBucketName = $"zz-ci-inbox-{Guid.NewGuid():N}";
        _payloadBucketName = $"zz-ci-payloads-{Guid.NewGuid():N}";
        await _s3Client.PutBucketAsync(_inboxBucketName);
        await _s3Client.PutBucketAsync(_payloadBucketName);
    }

    [TearDown]
    public async Task TearDown()
    {
        try
        {
            await DeleteAllObjectsAsync(_inboxBucketName);
            await _s3Client.DeleteBucketAsync(new DeleteBucketRequest { BucketName = _inboxBucketName });
            await DeleteAllObjectsAsync(_payloadBucketName);
            await _s3Client.DeleteBucketAsync(new DeleteBucketRequest { BucketName = _payloadBucketName });
        }
        finally
        {
            if (_minioContainer != null) await _minioContainer.DisposeAsync();
        }
    }

    private async Task DeleteAllObjectsAsync(string bucketName)
    {
        string? continuationToken = null;
        do
        {
            var listResponse = await _s3Client.ListObjectsV2Async(new ListObjectsV2Request
            { BucketName = bucketName, ContinuationToken = continuationToken, MaxKeys = 1000 });
            if (listResponse.S3Objects is { Count: > 0 })
            {
                await _s3Client.DeleteObjectsAsync(new DeleteObjectsRequest
                {
                    BucketName = bucketName,
                    Objects = listResponse.S3Objects.Select(o => new KeyVersion { Key = o.Key }).ToList()
                });
            }
            continuationToken = listResponse.NextContinuationToken;
        }
        while (continuationToken != null);
    }

    private static OdinConfiguration Config() => new()
    {
        S3Storage = new OdinConfiguration.S3StorageSection { RetryAttempts = 5, RetryInitialBackoffMs = 50 }
    };

    private const string Key = "testkey01";

    // One byte past the copy part size, so a copy that knows the size goes in two parts
    private static readonly byte[] LargePayload = ByteArrayUtil.GetRndByteArray((int)S3AwsStorage.MinPartSizeBytes + 1);

    private S3FileStore Store(string bucketName, string rootPath) =>
        new(new S3AwsStorage(TestLogFactory.CreateConsoleLogger<S3AwsStorage>(), _s3Client, bucketName, rootPath,
            S3AwsStorage.MinPartSizeBytes), TestLogFactory.CreateConsoleLogger<S3FileStore>(), Config());

    private (LongTermStorageManager manager, LongTermPayloadStore payloads, TenantPathManager paths) LongTerm()
    {
        var config = new OdinConfiguration
        {
            Host = new OdinConfiguration.HostSection { TenantDataRootPath = "/unused" },
            S3Payload = new OdinConfiguration.S3PayloadSection { Enabled = true }
        };
        var tenantId = Guid.NewGuid();
        var tenantContext = new TenantContext(tenantId, new OdinId("frodo.me"), new TenantPathManager(config, tenantId),
            firstRunToken: null, isPreconfigured: true, markedForDeletionDate: null, email: null);
        var payloads = new LongTermPayloadStore(Store(_payloadBucketName, ""));
        var manager = new LongTermStorageManager(TestLogFactory.CreateConsoleLogger<LongTermStorageManager>(), payloads,
            driveQuery: null!, scopedIdentityTransactionFactory: null!, tableDriveTransferHistory: null!, driveMainIndex: null!,
            tenantContext, forgottenTasks: null!);
        return (manager, payloads, tenantContext.TenantPathManager);
    }

    private static StorageDrive Drive(TenantPathManager paths) =>
        new(paths, new StorageDriveData { Id = Guid.NewGuid(), TargetDriveInfo = TargetDrive.NewTargetDrive() });

    private async Task AssertCopiedInPartsAsync(LongTermPayloadStore payloads, string path)
    {
        var metadata = await _s3Client.GetObjectMetadataAsync(_payloadBucketName, payloads.GetS3Location(path)!.Value.fullKey);
        Assert.That(metadata.ETag, Does.EndWith("-2\""), "a multipart object's ETag counts its parts");
        Assert.That(await payloads.ReadAllBytesAsync(path), Is.EqualTo(LargePayload));
    }

    [Test]
    public async Task APayloadOverThePartSize_CommittedFromTheInbox_IsCopiedInParts()
    {
        var (manager, payloads, paths) = LongTerm();
        var drive = Drive(paths);
        var inbox = new InboxFileStore(Store(_inboxBucketName, "inbox"));
        var sourcePath = $"drives/{Guid.NewGuid():N}.payload";
        await inbox.WriteBytesAsync(sourcePath, LargePayload);
        var descriptor = new PayloadDescriptor { Key = Key, Uid = UnixTimeUtcUnique.Now(), BytesWritten = LargePayload.Length };
        var targetFileId = Guid.NewGuid();

        await manager.CopyPayloadToLongTermAsync(drive, targetFileId, descriptor, sourcePath, inbox);

        await AssertCopiedInPartsAsync(payloads,
            paths.GetPayloadDirectoryAndFileName(drive.Id, targetFileId, descriptor.Key, descriptor.Uid));
    }

    [Test]
    public async Task APayloadOverThePartSize_MovedWithinLongTerm_IsCopiedInParts()
    {
        var (manager, payloads, paths) = LongTerm();
        var drive = Drive(paths);
        var descriptor = new PayloadDescriptor { Key = Key, Uid = UnixTimeUtcUnique.Now(), BytesWritten = LargePayload.Length };
        var originFileId = Guid.NewGuid();
        var targetFileId = Guid.NewGuid();
        await payloads.WriteBytesAsync(
            paths.GetPayloadDirectoryAndFileName(drive.Id, originFileId, descriptor.Key, descriptor.Uid), LargePayload);

        await manager.MovePayloadWithinLongTermAsync(drive, originFileId, targetFileId, descriptor);

        await AssertCopiedInPartsAsync(payloads,
            paths.GetPayloadDirectoryAndFileName(drive.Id, targetFileId, descriptor.Key, descriptor.Uid));
    }
}

#endif
