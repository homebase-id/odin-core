using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using Odin.Core.Storage.ObjectStorage;
using Odin.Test.Helpers.Logging;
using Odin.Test.Helpers.Secrets;
using Testcontainers.Minio;

namespace Odin.Core.Storage.Tests.ObjectStorage;

#if RUN_S3_TESTS

public class S3AwsStorageTests
{
    // Every bucket these tests create carries this prefix, and S3AwsStorage_CleanUpLeakedTestBuckets
    // deletes everything that carries it -- including buckets leaked by earlier runs. Do not point
    // these tests at an account holding anything else named this way.
    private const string TestBucketPrefix = "zzz-ci-test";

    private string _accessKey = "";
    private string _secretAccessKey = "";
    private string _bucketName = "";
    private string _testRootPath = "";
    private IAmazonS3 _s3Client = null!;
    private MinioContainer _minioContainer = null!;
    private readonly ILogger<S3AwsStorage> _logger = TestLogFactory.CreateConsoleLogger<S3AwsStorage>();

    [SetUp]
    public async Task SetUp()
    {
        TestSecrets.Load();

        var runTestAgainstHetzner = Environment.GetEnvironmentVariable("ODIN_S3_RUN_HETZNER_TESTS")?.ToLower() == "true";
        var runTestAgainstOvh = Environment.GetEnvironmentVariable("ODIN_S3_RUN_OVH_TESTS")?.ToLower() == "true";
        if (runTestAgainstHetzner && runTestAgainstOvh)
        {
            throw new Exception("Both runTestAgainstHetzner and runTestAgainstOvh cannot be true at the same time.");
        }

        if (runTestAgainstHetzner)
        {
            _accessKey = Environment.GetEnvironmentVariable("ODIN_S3_HETZNER_ACCESS_KEY")!;
            _secretAccessKey = Environment.GetEnvironmentVariable("ODIN_S3_HETZNER_SECRET_ACCESS_KEY")!;

            _s3Client = new AmazonS3Client(
                _accessKey,
                _secretAccessKey,
                new AmazonS3Config
                {
                    ServiceURL = "https://hel1.your-objectstorage.com",
                    AuthenticationRegion = "hel1",
                    ForcePathStyle = false,
                    ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
                    RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED
                });
        }
        else if (runTestAgainstOvh)
        {
            _accessKey = Environment.GetEnvironmentVariable("ODIN_S3_OVH_ACCESS_KEY")!;
            _secretAccessKey = Environment.GetEnvironmentVariable("ODIN_S3_OVH_SECRET_ACCESS_KEY")!;

            _s3Client = new AmazonS3Client(
                _accessKey,
                _secretAccessKey,
                new AmazonS3Config
                {
                    ServiceURL = "https://s3.us-east-va.io.cloud.ovh.us",
                    AuthenticationRegion = "us-east-va",
                    ForcePathStyle = false,
                    ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
                    RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED
                });
        }
        else
        {
            _minioContainer = new MinioBuilder("rustfs/rustfs:1.0.0")
                .WithUsername("minioadmin")
                .WithPassword("minioadmin123")
                .Build();

            await _minioContainer.StartAsync();

            _accessKey = _minioContainer.GetAccessKey();
            _secretAccessKey = _minioContainer.GetSecretKey();

            _s3Client = new AmazonS3Client(
                _accessKey,
                _secretAccessKey,
                new AmazonS3Config
                {
                    ServiceURL = _minioContainer.GetConnectionString(),
                    AuthenticationRegion = "foo",
                    ForcePathStyle = true,
                    ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
                    RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED
                });
        }

        _bucketName = $"{TestBucketPrefix}-{Guid.NewGuid():N}";
        await CreateBucketAndWaitUntilReadyAsync(_bucketName, waitForConsistency: runTestAgainstHetzner);

        _testRootPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        Directory.CreateDirectory(_testRootPath);
    }

    //

    [TearDown]
    public async Task TearDown()
    {
        // Remove all objects in the bucket and the bucket itself
        await DeleteAllObjectsAsync(_bucketName);
        await _s3Client.DeleteBucketAsync(new DeleteBucketRequest { BucketName = _bucketName });

        // Remove test root path
        if (Directory.Exists(_testRootPath))
        {
            Directory.Delete(_testRootPath, true);
        }

        if (_minioContainer != null)
        {
            await _minioContainer.DisposeAsync();
        }
    }

    //

    // Runs after every test's TearDown has already removed that test's own bucket, so anything still
    // carrying the prefix is genuinely leaked and safe to delete. Doing it here rather than from a test
    // body is what keeps the two from racing: a sweep inside a test would delete the bucket that the
    // test's own TearDown is about to delete, and TearDown would then fail on a bucket that is gone.
    [OneTimeTearDown]
    public async Task OneTimeTearDown()
    {
        // Skipped for MinIO: its container is created and disposed per test, so a leaked bucket dies with
        // it. The endpoint is also gone by now, so sweeping would just log a failure to list buckets.
        if (_minioContainer == null && _s3Client != null)
        {
            await DeleteTestBucketsAsync();
        }
    }

    //

    // Sweeps every bucket carrying the test prefix, not just the ones this run created: a run that
    // crashes or is killed leaks its bucket, and on a shared provider account those pile up and keep
    // billing. Best-effort per bucket -- one that refuses to go (versioned objects, a provider hiccup)
    // is logged and skipped rather than failing the run, and the warning is what makes it visible.
    // Assumes runs are never concurrent against the same account: this cannot tell a leaked bucket from
    // one another run is using right now.
    private async Task DeleteTestBucketsAsync()
    {
        List<string> bucketNames;
        try
        {
            // Single call, no pagination, matching BucketExistsAsync: an account holding enough test
            // buckets to truncate this listing has a bigger problem than this sweep can fix.
            var response = await _s3Client.ListBucketsAsync();
            bucketNames = (response.Buckets ?? new List<S3Bucket>())
                .Select(b => b.BucketName)
                .Where(name => name != null && name.StartsWith(TestBucketPrefix, StringComparison.Ordinal))
                .ToList();
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Could not list buckets to clean up '{Prefix}*': {Error}", TestBucketPrefix, ex.Message);
            return;
        }

        foreach (var bucketName in bucketNames)
        {
            try
            {
                // A bucket only deletes when it is empty, and "empty" includes incomplete multipart
                // uploads, which ListObjectsV2 does not report. These tests upload multi-part files, so a
                // run killed mid-upload leaves parts that block every later attempt to delete the bucket.
                // That is very likely how such buckets leaked in the first place, so abort those first.
                await AbortAllMultipartUploadsAsync(bucketName);
                await DeleteAllObjectsAsync(bucketName);
                await _s3Client.DeleteBucketAsync(new DeleteBucketRequest { BucketName = bucketName });

                _logger.LogDebug("Deleted test bucket '{Bucket}'", bucketName);
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Could not delete test bucket '{Bucket}': {Error}. Continuing.",
                    bucketName, ex.Message);
            }
        }
    }

    //

    private async Task AbortAllMultipartUploadsAsync(string bucketName)
    {
        string keyMarker = null;
        string uploadIdMarker = null;

        do
        {
            var response = await _s3Client.ListMultipartUploadsAsync(new ListMultipartUploadsRequest
            {
                BucketName     = bucketName,
                KeyMarker      = keyMarker,
                UploadIdMarker = uploadIdMarker
            });

            foreach (var upload in response.MultipartUploads ?? new List<MultipartUpload>())
            {
                await _s3Client.AbortMultipartUploadAsync(new AbortMultipartUploadRequest
                {
                    BucketName = bucketName,
                    Key        = upload.Key,
                    UploadId   = upload.UploadId
                });
            }

            if (response.IsTruncated != true)
            {
                return;
            }

            keyMarker = response.NextKeyMarker;
            uploadIdMarker = response.NextUploadIdMarker;
        }
        // Guard against a provider that reports truncation without advancing the markers: without this
        // the loop would abort the same page forever.
        while (keyMarker != null || uploadIdMarker != null);
    }

    //

    // Deliberately empty. The sweep itself lives in OneTimeTearDown, which runs after any selection of
    // tests; this exists so you can trigger it without sitting through the whole suite:
    //
    //   dotnet test tests/core/Odin.Core.Storage.Tests --filter \
    //     "FullyQualifiedName~S3AwsStorageTests.S3AwsStorage_CleanUpLeakedTestBuckets"
    //
    // [Explicit] keeps it out of unfiltered runs. SetUp still creates a bucket for it, as for every test,
    // and TearDown destroys it again before the sweep looks at anything.
    [Test, Explicit]
    public void S3AwsStorage_CleanUpLeakedTestBuckets()
    {
        Assert.Pass("Run OneTimeTearDown to sweep all buckets carrying the test prefix, including any leaked by earlier runs.");
    }

    //

    // SEB:NOTE this will not delete versioned objects (if versioning is enabled on the bucket).
    private async Task DeleteAllObjectsAsync(string bucketName)
    {
        string continuationToken = null;

        do
        {
            var listResponse = await _s3Client.ListObjectsV2Async(new ListObjectsV2Request
            {
                BucketName            = bucketName,
                ContinuationToken     = continuationToken,
                MaxKeys               = 1000
            });

            if (listResponse.S3Objects is { Count: > 0 })
            {
                var deleteRequest = new DeleteObjectsRequest
                {
                    BucketName = bucketName,
                    Objects    = listResponse.S3Objects
                        .Select(o => new KeyVersion { Key = o.Key })
                        .ToList()
                };

                await _s3Client.DeleteObjectsAsync(deleteRequest);
            }

            continuationToken = listResponse.NextContinuationToken;
        }
        while (continuationToken != null);
    }

    //

    // Hetzner Object Storage is eventually consistent on bucket creation: PutBucket returns before the
    // bucket is fully usable, so an object op issued immediately after can fail (writes come back 404,
    // lists throw an opaque HTTP error, and reads can lag writes). The not-ready signal is heterogeneous,
    // so rather than filter on a status code we poll a real write -> read-back -> delete until the whole
    // round-trip succeeds - exactly what the tests do. Once a bucket becomes observable it stays
    // observable, so blocking here in SetUp also covers the same race in the test body and in TearDown.
    // MinIO is strongly consistent and skips the wait.
    private async Task CreateBucketAndWaitUntilReadyAsync(string bucketName, bool waitForConsistency)
    {
        // Which endpoint this run is actually talking to, before anything can fail against it: the
        // provider is picked from environment variables, so a log full of 404s is otherwise ambiguous
        // between "the provider misbehaved" and "this ran against a different provider than you think".
        _logger.LogDebug("Creating bucket '{Bucket}' on {ServiceUrl} (consistency wait: {Wait})",
            bucketName, _s3Client.Config.ServiceURL, waitForConsistency);

        await _s3Client.PutBucketAsync(bucketName);

        if (!waitForConsistency)
        {
            return;
        }

        const string probeKey = "__bucket-ready-probe__";
        var timeout = TimeSpan.FromSeconds(60);
        var pollInterval = TimeSpan.FromSeconds(1);
        var sw = Stopwatch.StartNew();

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await _s3Client.PutObjectAsync(new PutObjectRequest
                {
                    BucketName = bucketName,
                    Key = probeKey,
                    ContentBody = "ready",
                });

                // Confirm read-after-write, not just write: on a freshly created Hetzner bucket a write
                // can start succeeding a moment before a read of the same key does, and the tests
                // write-then-read (e.g. S3AwsStorage_ItShouldWriteNonSeekableStream_WithRootPath). A 404
                // here is just "not ready yet" and is retried like any other probe failure.
                (await _s3Client.GetObjectAsync(new GetObjectRequest
                {
                    BucketName = bucketName,
                    Key = probeKey,
                })).Dispose();

                await _s3Client.DeleteObjectAsync(new DeleteObjectRequest
                {
                    BucketName = bucketName,
                    Key = probeKey,
                });

                _logger.LogDebug("Bucket '{Bucket}' ready after {Elapsed}ms ({Attempt} attempt(s))",
                    bucketName, sw.ElapsedMilliseconds, attempt);
                return;
            }
            // The not-ready window is the whole point of this loop, and on Hetzner it surfaces with an
            // unpredictable status: 404, but also 401/403 while the new bucket's ownership/policy
            // propagates, 5xx, or an opaque error carrying no status at all. A transient 401/403 is
            // indistinguishable by code from a permanent auth failure, so we retry every S3 error until
            // the bucket works or the timeout elapses; a genuine misconfig still surfaces (slower) via
            // the TimeoutException, which carries the last status, error code, and message.
            catch (AmazonS3Exception ex)
            {
                if (sw.Elapsed >= timeout)
                {
                    throw new TimeoutException(
                        $"Bucket '{bucketName}' was not ready within {timeout.TotalSeconds:0}s of creation " +
                        $"(last error: status={ex.StatusCode}, code='{ex.ErrorCode}', {ex.Message}).", ex);
                }

                _logger.LogDebug(
                    "Bucket '{Bucket}' not ready yet (attempt {Attempt}, status={Status}, code='{Code}'); retrying in {Delay}ms",
                    bucketName, attempt, ex.StatusCode, ex.ErrorCode, pollInterval.TotalMilliseconds);
                await Task.Delay(pollInterval);
            }
        }
    }

    //

    [Test]
    public async Task S3AwsStorage_ItShouldCreateABucket()
    {
        var someOtherBucketName = $"{TestBucketPrefix}-{Guid.NewGuid():N}";
        var bucket = new S3AwsStorage(_logger, _s3Client, someOtherBucketName);
        // CreateBucketAsync also best-effort installs the abort-incomplete-multipart lifecycle rule.
        // MinIO (the CI backend) rejects bucket-level abort rules by design (it purges stale uploads
        // globally), so the rule won't be stored here -- we only assert that creation still succeeds,
        // i.e. the best-effort path swallows the unsupported-lifecycle error. Rule installation is
        // exercised against providers that support it (AWS/Hetzner/Linode), not against MinIO.
        await bucket.CreateBucketAsync();
        var bucketExists = await bucket.BucketExistsAsync();
        await _s3Client.DeleteBucketAsync(new DeleteBucketRequest { BucketName = someOtherBucketName });
        Assert.That(bucketExists, Is.True);
    }

    //

    [Test]
    public async Task S3AwsStorage_BucketShouldExist()
    {
        var bucket = new S3AwsStorage(_logger, _s3Client, _bucketName);
        var bucketExists = await bucket.BucketExistsAsync();
        Assert.That(bucketExists, Is.True);
        Assert.That(bucket.BucketName, Is.EqualTo(_bucketName));
    }

    //

    [Test]
    public async Task S3AwsStorage_ItShouldReadAndWriteFile()
    {
        const string path = "the-file";
        const string text = "test";

        var bucket = new S3AwsStorage(_logger, _s3Client, _bucketName);

        // Write to bucket
        await bucket.WriteBytesAsync(path, System.Text.Encoding.UTF8.GetBytes(text));

        // Read back from bucket
        var copy = await bucket.ReadBytesAsync(path);
        Assert.That(copy.ToStringFromUtf8Bytes(), Is.EqualTo(text));
    }

    //

    [Test]
    public async Task S3AwsStorage_ItShouldOpenAnObjectForStreamingReads()
    {
        const string path = "the-streamed-file";
        var bytes = new byte[3 * 1024 * 1024];
        Random.Shared.NextBytes(bytes);

        var bucket = new S3AwsStorage(_logger, _s3Client, _bucketName, "some/root");
        await bucket.WriteBytesAsync(path, bytes);

        await using var stream = await bucket.OpenReadAsync(path);
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy);

        Assert.That(stream.Length, Is.EqualTo(bytes.Length));
        Assert.That(copy.ToArray(), Is.EqualTo(bytes));
    }

    //

    [Test]
    public void S3AwsStorage_OpenReadThrowsNotFoundForAMissingObject()
    {
        var bucket = new S3AwsStorage(_logger, _s3Client, _bucketName);
        var exception = Assert.ThrowsAsync<S3StorageException>(() => bucket.OpenReadAsync("no-such-file"));
        var inner = exception!.InnerException as Amazon.S3.AmazonS3Exception;
        Assert.That(inner, Is.Not.Null, exception.ToString());
        Assert.That(inner!.StatusCode, Is.EqualTo(System.Net.HttpStatusCode.NotFound));
    }

    //

    [Test]
    public async Task S3AwsStorage_ItShouldReadAndWriteStream()
    {
        const string path = "the-file";
        const string text = "test";
        var bytes = System.Text.Encoding.UTF8.GetBytes(text);

        var bucket = new S3AwsStorage(_logger, _s3Client, _bucketName);

        // Write to bucket from a stream
        using var stream = new MemoryStream(bytes);
        var bytesWritten = await bucket.WriteStreamAsync(path, stream);
        Assert.That(bytesWritten, Is.EqualTo(bytes.Length));

        // Read back from bucket
        var copy = await bucket.ReadBytesAsync(path);
        Assert.That(copy.ToStringFromUtf8Bytes(), Is.EqualTo(text));
    }

    //

    [Test]
    public async Task S3AwsStorage_ItShouldWriteEntireStreamRegardlessOfPosition()
    {
        const string path = "the-file";
        var bytes = new byte[]{ 0, 1, 2, 3, 4, 5, 6, 7, 8, 9 };

        var bucket = new S3AwsStorage(_logger, _s3Client, _bucketName);

        // The S3 SDK rewinds the stream, so the whole object is written even when the
        // position is advanced, and the returned count equals the full stream length.
        using var stream = new MemoryStream(bytes);
        stream.Position = 3;
        var bytesWritten = await bucket.WriteStreamAsync(path, stream);
        Assert.That(bytesWritten, Is.EqualTo(bytes.Length));

        var copy = await bucket.ReadBytesAsync(path);
        Assert.That(copy, Is.EqualTo(bytes));
    }

    //

    [Test]
    public void S3AwsStorage_ItShouldThrowWhenWritingStreamToFolder()
    {
        const string path = "the-file/";

        var bucket = new S3AwsStorage(_logger, _s3Client, _bucketName);

        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("test"));
        Assert.ThrowsAsync<S3StorageException>(async () => await bucket.WriteStreamAsync(path, stream));
    }

    //

    [Test]
    public async Task S3AwsStorage_ItShouldReadAndWriteFileWithRootPath()
    {
        const string path = "the-file";
        const string text = "test";

        var bucket = new S3AwsStorage(_logger, _s3Client, _bucketName, "the-root");

        // Write to bucket
        await bucket.WriteBytesAsync(path, System.Text.Encoding.UTF8.GetBytes(text));

        // Read back from bucket
        var copy = await bucket.ReadBytesAsync(path);
        Assert.That(copy.ToStringFromUtf8Bytes(), Is.EqualTo(text));
    }

    //

    [Test]
    public async Task S3AwsStorage_ItShouldReadAndWriteFileWithOffsetAndLength()
    {
        const string path = "the-file";
        var bytes = new byte[]{ 0, 1, 2, 3, 4, 5, 6, 7, 8, 9 };

        var bucket = new S3AwsStorage(_logger, _s3Client, _bucketName);

        // Write to bucket
        await bucket.WriteBytesAsync(path, bytes);

        // Read back from bucket
        var copy = await bucket.ReadBytesAsync(path, 1, 8);
        Assert.That(copy, Is.EqualTo(new byte[]{ 1, 2, 3, 4, 5, 6, 7, 8 }));
    }

    //

    [Test]
    public async Task S3AwsStorage_ItShouldReadAndWriteFileWithOffsetAndLengthMaxedOut()
    {
        const string path = "the-file";
        var bytes = new byte[]{ 0, 1, 2, 3, 4, 5, 6, 7, 8, 9 };

        var bucket = new S3AwsStorage(_logger, _s3Client, _bucketName);

        // Write to bucket
        await bucket.WriteBytesAsync(path, bytes);

        // Read back from bucket
        var copy = await bucket.ReadBytesAsync(path, 9, long.MaxValue);
        Assert.That(copy, Is.EqualTo(new byte[]{ 9 }));
    }

    //

    [Test]
    public async Task S3AwsStorage_ItShouldThrowOnBadOffset()
    {
        const string path = "the-file";
        var bytes = new byte[]{ 0, 1, 2, 3, 4, 5, 6, 7, 8, 9 };

        var bucket = new S3AwsStorage(_logger, _s3Client, _bucketName);

        await bucket.WriteBytesAsync(path, bytes);

        var exception = Assert.ThrowsAsync<S3StorageException>(() =>  bucket.ReadBytesAsync(path, 10, long.MaxValue));
        var inner = exception!.InnerException as AmazonS3Exception;
        Assert.That(inner!.StatusCode, Is.EqualTo(System.Net.HttpStatusCode.RequestedRangeNotSatisfiable));
    }

    //

    [Test]
    public async Task S3AwsStorage_ItShouldOpenRangesForStreamingReads()
    {
        const string path = "the-ranged-file";
        var bytes = new byte[3 * 1024 * 1024 + 17];
        Random.Shared.NextBytes(bytes);

        var bucket = new S3AwsStorage(_logger, _s3Client, _bucketName);
        await bucket.WriteBytesAsync(path, bytes);

        // ReadBytesAsync (test helper) also checks that the stream's Length is what it yields
        const long start = 1024 * 1024 - 3;
        Assert.That(await bucket.ReadBytesAsync(path, start, 100), Is.EqualTo(bytes[(int)start..((int)start + 100)]));
        Assert.That(await bucket.ReadBytesAsync(path, start, null), Is.EqualTo(bytes[(int)start..]), "open-ended");
        Assert.That(await bucket.ReadBytesAsync(path, bytes.Length - 1, 1000), Is.EqualTo(bytes[^1..]),
            "a range past the end is clamped");
        Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => bucket.OpenReadAsync(path, 0, 0));
        Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => bucket.OpenReadAsync(path, -1, null));
    }

    //

    [Test]
    public async Task S3AwsStorage_ItShouldReadAZeroLengthObjectWhole()
    {
        const string path = "the-empty-file";
        var bucket = new S3AwsStorage(_logger, _s3Client, _bucketName);
        await bucket.WriteBytesAsync(path, []);

        // A whole read sends no Range header: 'bytes=0-' on an empty object is a 416
        Assert.That(await bucket.ReadBytesAsync(path), Is.Empty);
    }

    //

    [Test]
    public void S3AwsStorage_ItShouldThrowWhenReadingNotExistingPath()
    {
        const string path = "the-file-not-existing";

        var bucket = new S3AwsStorage(_logger, _s3Client, _bucketName);

        var exception = Assert.ThrowsAsync<S3StorageException>(() =>  bucket.ReadBytesAsync(path));
        var inner = exception!.InnerException as AmazonS3Exception;
        Assert.That(inner!.StatusCode, Is.EqualTo(System.Net.HttpStatusCode.NotFound));
    }


    //

    [Test]
    public async Task S3AwsStorage_ItShouldCheckFileExistence()
    {
        const string path = "the-file";
        const string text = "test";

        var bucket = new S3AwsStorage(_logger, _s3Client, _bucketName);

        var exists = await bucket.FileExistsAsync(path);
        Assert.That(exists, Is.False);

        await bucket.WriteBytesAsync(path, System.Text.Encoding.UTF8.GetBytes(text));

        exists = await bucket.FileExistsAsync(path);
        Assert.That(exists, Is.True);
    }

    //

    [Test]
    public void S3AwsStorage_ItShouldThrowWhenWritingToFolder()
    {
        const string path = "the-file/";
        const string text = "test";

        var bucket = new S3AwsStorage(_logger, _s3Client, _bucketName);

        var result = bucket.WriteBytesAsync(path, System.Text.Encoding.UTF8.GetBytes(text));
        Assert.ThrowsAsync<S3StorageException>(async () => await result);
    }

    //

    [Test]
    public async Task S3AwsStorage_ItShouldDeleteFile()
    {
        const string path = "the-file";
        const string text = "test";

        var bucket = new S3AwsStorage(_logger, _s3Client, _bucketName);

        await bucket.DeleteFileAsync(path); // should not throw
        await bucket.WriteBytesAsync(path, System.Text.Encoding.UTF8.GetBytes(text));
        await bucket.DeleteFileAsync(path);

        var exists = await bucket.FileExistsAsync(path);
        Assert.That(exists, Is.False);
    }

    //

    [Test]
    [TestCase("")]
    [TestCase("payloads")]
    public async Task S3AwsStorage_ItShouldDeleteADirectory(string root)
    {
        const string dir = "the-dir/";
        const string path = dir + "the-file";
        const string text = "test";
        const int fileCount = 10;

        var bucket = new S3AwsStorage(_logger, _s3Client, _bucketName, root);

        await bucket.DeleteDirectoryAsync(dir); // Should not throw

        // Create files
        for (var idx = 0; idx < fileCount; idx++)
        {
            await bucket.WriteBytesAsync(path + idx, System.Text.Encoding.UTF8.GetBytes(text));
        }

        // Check that files exist
        for (var idx = 0; idx < fileCount; idx++)
        {
            var exists = await bucket.FileExistsAsync(path + idx);
            Assert.That(exists, Is.True);
        }

        // Delete directory
        await bucket.DeleteDirectoryAsync(dir);

        // Check that files don't exist anymore
        for (var idx = 0; idx < fileCount; idx++)
        {
            var exists = await bucket.FileExistsAsync(path + idx);
            Assert.That(exists, Is.False);
        }
    }

    //

    [Test]
    [TestCase("")]
    [TestCase("inbox")]
    public async Task S3AwsStorage_ItShouldDeleteByPrefix(string root)
    {
        const string text = "test";
        var bucket = new S3AwsStorage(_logger, _s3Client, _bucketName, root);

        var driveDir = "drives/aaaa";
        var fileId = "1234567890abcdef";
        var otherFileId = "fedcba0987654321";

        var targetKeys = new[]
        {
            $"{driveDir}/{fileId}.metadata",
            $"{driveDir}/{fileId}.transferkeyheader",
            $"{driveDir}/{fileId}.foo-1.payload",
            $"{driveDir}/{fileId}.foo-1-320x320.thumb",
        };
        var survivorKey = $"{driveDir}/{otherFileId}.foo-2.payload";

        foreach (var k in targetKeys)
            await bucket.WriteBytesAsync(k, System.Text.Encoding.UTF8.GetBytes(text));
        await bucket.WriteBytesAsync(survivorKey, System.Text.Encoding.UTF8.GetBytes(text));

        await bucket.DeleteByPrefixAsync($"{driveDir}/{fileId}.");

        foreach (var k in targetKeys)
            Assert.That(await bucket.FileExistsAsync(k), Is.False, $"{k} should be deleted");
        Assert.That(await bucket.FileExistsAsync(survivorKey), Is.True, "sibling fileId must survive");
    }

    //

    [Test]
    public async Task S3AwsStorage_ItShouldCopyFile()
    {
        const string srcPath = "the-src-file";
        const string dstPath = "the-dst-file";
        const string text = "test";

        var bucket = new S3AwsStorage(_logger, _s3Client, _bucketName);

        await bucket.WriteBytesAsync(srcPath, System.Text.Encoding.UTF8.GetBytes(text));
        await bucket.CopyFileAsync(srcPath, dstPath);

        var srcCopy = await bucket.ReadBytesAsync(srcPath);
        Assert.That(srcCopy.ToStringFromUtf8Bytes(), Is.EqualTo(text));

        var dstCopy = await bucket.ReadBytesAsync(dstPath);
        Assert.That(dstCopy.ToStringFromUtf8Bytes(), Is.EqualTo(text));
    }

    //

    [Test]
    public async Task S3AwsStorage_ItShouldMoveFile()
    {
        const string srcPath = "the-src-file";
        const string dstPath = "the-dst-file";
        const string text = "test";

        var bucket = new S3AwsStorage(_logger, _s3Client, _bucketName);

        await bucket.WriteBytesAsync(srcPath, System.Text.Encoding.UTF8.GetBytes(text));
        await bucket.MoveFileAsync(srcPath, dstPath);

        var exists = await bucket.FileExistsAsync(srcPath);
        Assert.That(exists, Is.False);

        var dstCopy = await bucket.ReadBytesAsync(dstPath);
        Assert.That(dstCopy.ToStringFromUtf8Bytes(), Is.EqualTo(text));
    }

    //

    [Test]
    public async Task S3AwsStorage_ItShouldCopyALargeObjectInParts_AcrossBuckets()
    {
        const string srcPath = "the-src-file";
        const string dstPath = "the-dst-file";
        var bytes = new byte[(int)S3AwsStorage.MinPartSizeBytes + 1234];
        Random.Shared.NextBytes(bytes);

        var source = new S3AwsStorage(_logger, _s3Client, _bucketName, "source/root");
        await source.WriteBytesAsync(srcPath, bytes);
        var destinationBucket = $"{TestBucketPrefix}-{Guid.NewGuid():N}";
        await CreateBucketAndWaitUntilReadyAsync(destinationBucket, waitForConsistency: false);
        try
        {
            var destination = new S3AwsStorage(_logger, _s3Client, destinationBucket, "dest/root", S3AwsStorage.MinPartSizeBytes, S3AwsStorage.MinPartSizeBytes)
            {
                CopyConcurrencyLimit = 3
            };

            await destination.CopyFromBucketAsync(_bucketName, source.GetFullKey(srcPath), dstPath, sizeHint: bytes.Length);

            Assert.That(await destination.ReadBytesAsync(dstPath), Is.EqualTo(bytes));
            var boundary = (int)S3AwsStorage.MinPartSizeBytes;
            Assert.That(await destination.ReadBytesAsync(dstPath, boundary - 100, 200), Is.EqualTo(bytes[(boundary - 100)..(boundary + 100)]));

            var metadata = await _s3Client.GetObjectMetadataAsync(destinationBucket, destination.GetFullKey(dstPath));
            Assert.That(metadata.ETag, Does.EndWith("-2\""), "a multipart object's ETag counts its parts");
            Assert.That(await InProgressUploadsAsync(destinationBucket), Is.Empty);
        }
        finally
        {
            await DeleteAllObjectsAsync(destinationBucket);
            await _s3Client.DeleteBucketAsync(new DeleteBucketRequest { BucketName = destinationBucket });
        }
    }

    //

    [Test]
    public async Task S3AwsStorage_ItShouldCopyAnObjectTheHintUnderstates_Whole()
    {
        const string srcPath = "the-src-file";
        var bytes = new byte[2 * (int)S3AwsStorage.MinPartSizeBytes + 1];
        Random.Shared.NextBytes(bytes);

        var bucket = new S3AwsStorage(_logger, _s3Client, _bucketName, "", S3AwsStorage.MinPartSizeBytes, S3AwsStorage.MinPartSizeBytes);
        await bucket.WriteBytesAsync(srcPath, bytes);

        foreach (var hint in new long?[] { null, 1, S3AwsStorage.MinPartSizeBytes + 1 })
        {
            await bucket.CopyFromBucketAsync(_bucketName, bucket.GetFullKey(srcPath), $"copy-{hint}", hint);
            Assert.That(await bucket.ReadBytesAsync($"copy-{hint}"), Is.EqualTo(bytes), $"hint {hint}");
        }
    }

    //

    [Test]
    public async Task S3AwsStorage_ACopyUnderTheThreshold_IsOneRequestWhateverItsSize()
    {
        const string srcPath = "the-src-file";
        var bytes = new byte[2 * (int)S3AwsStorage.MinPartSizeBytes + 1];
        Random.Shared.NextBytes(bytes);

        var bucket = new S3AwsStorage(_logger, _s3Client, _bucketName, "", S3AwsStorage.MinPartSizeBytes);
        await bucket.WriteBytesAsync(srcPath, bytes);
        await bucket.CopyFromBucketAsync(_bucketName, bucket.GetFullKey(srcPath), "the-copy", bytes.Length);

        var copied = await _s3Client.GetObjectMetadataAsync(_bucketName, bucket.GetFullKey("the-copy"));
        Assert.That(copied.ETag, Does.Not.Contain("-"), "a copy in parts has an ETag ending -<parts>");
        Assert.That(await bucket.ReadBytesAsync("the-copy"), Is.EqualTo(bytes));
    }

    [TestCase(false, TestName = "S3AwsStorage_APartThatFailsOnce_IsRetriedWithoutRestartingTheCopy")]
    [TestCase(true, TestName = "S3AwsStorage_APartThatTimesOutOnce_IsRetriedWithoutRestartingTheCopy")]
    public async Task S3AwsStorage_APartThatFailsOnce_IsRetriedWithoutRestartingTheCopy(bool timesOut)
    {
        const string srcPath = "the-src-file";
        const string dstPath = "the-dst-file";
        var bytes = new byte[2 * (int)S3AwsStorage.MinPartSizeBytes + 1];
        Random.Shared.NextBytes(bytes);

        using var client = new FailingCopyPartClient(_accessKey, _secretAccessKey, (AmazonS3Config)_s3Client.Config,
            failAtPart: 2, failures: 1, timesOut: timesOut);
        var bucket = new S3AwsStorage(_logger, client, _bucketName, "", S3AwsStorage.MinPartSizeBytes, S3AwsStorage.MinPartSizeBytes);
        await bucket.WriteBytesAsync(srcPath, bytes);

        await bucket.CopyFromBucketAsync(_bucketName, bucket.GetFullKey(srcPath), dstPath, bytes.Length);

        Assert.That(await bucket.ReadBytesAsync(dstPath), Is.EqualTo(bytes));
        Assert.That(client.UploadsStarted, Is.EqualTo(1), "the copy was not restarted");
        Assert.That(client.PartsCopied, Is.EqualTo(3), "each part was copied once");
        Assert.That(await InProgressUploadsAsync(_bucketName), Is.Empty);
    }

    //

    [Test]
    public async Task S3AwsStorage_AFailedCopyInParts_LeavesNoObjectAndNoUploadInProgress()
    {
        using var client = new FailingCopyPartClient(_accessKey, _secretAccessKey, (AmazonS3Config)_s3Client.Config,
            failAtPart: 3, failures: int.MaxValue);

        var exception = await AssertCopyInPartsFailsCleanlyAsync(client, copyConcurrencyLimit: 2, CancellationToken.None);

        Assert.That(exception.InnerException, Is.InstanceOf<AmazonS3Exception>());
        Assert.That(client.PartsCopied, Is.GreaterThan(0), "parts were copied before the failure");
    }

    //

    [Test]
    public async Task S3AwsStorage_ACancelledCopyInParts_LeavesNoObjectAndNoUploadInProgress()
    {
        using var cancel = new CancellationTokenSource();
        using var client = new FailingCopyPartClient(_accessKey, _secretAccessKey, (AmazonS3Config)_s3Client.Config,
            afterPart: n => { if (n == 2) cancel.Cancel(); });

        var exception = await AssertCopyInPartsFailsCleanlyAsync(client, copyConcurrencyLimit: 1, cancel.Token);

        Assert.That(exception.InnerException, Is.InstanceOf<OperationCanceledException>());
        Assert.That(client.PartsCopied, Is.EqualTo(2));
    }

    //

    // Copies a 3-part object through the client, expecting the copy to fail with nothing left behind
    private async Task<S3StorageException> AssertCopyInPartsFailsCleanlyAsync(FailingCopyPartClient client,
        int copyConcurrencyLimit, CancellationToken cancellationToken)
    {
        const string srcPath = "the-src-file";
        const string dstPath = "the-dst-file";
        var bytes = new byte[2 * (int)S3AwsStorage.MinPartSizeBytes + 1];
        Random.Shared.NextBytes(bytes);

        var bucket = new S3AwsStorage(_logger, client, _bucketName, "", S3AwsStorage.MinPartSizeBytes, S3AwsStorage.MinPartSizeBytes)
        {
            CopyConcurrencyLimit = copyConcurrencyLimit
        };
        await bucket.WriteBytesAsync(srcPath, bytes);

        var exception = Assert.ThrowsAsync<S3StorageException>(() =>
            bucket.CopyFromBucketAsync(_bucketName, bucket.GetFullKey(srcPath), dstPath, bytes.Length, cancellationToken));

        Assert.That(await bucket.FileExistsAsync(dstPath), Is.False);
        Assert.That(await InProgressUploadsAsync(_bucketName), Is.Empty);
        return exception!;
    }

    //

    // Copies a real object in parts with the production part size, concurrency and request timeout, and reports the
    // time. 6 GiB: past S3's 5 GB limit on a single copy.
    [Test]
    [Explicit("Copies a 6 GiB object server-side. Slow and needs ~20 GB free disk (the source file, and both objects in " +
              "the container); run on demand only.")]
    public async Task S3AwsStorage_ItShouldCopyAMultiGigabyteObjectInParts()
    {
        const long fileSize = 6L * 1024 * 1024 * 1024;
        const string srcPath = "big-src.bin";
        const string dstPath = "big-dst.bin";

        var config = (AmazonS3Config)_s3Client.Config;
        await using var services = new ServiceCollection()
            .AddAmazonS3Client(_accessKey, _secretAccessKey, config.ServiceURL, config.AuthenticationRegion, config.ForcePathStyle)
            .BuildServiceProvider();
        var bucket = new S3AwsStorage(_logger, services.GetRequiredService<IAmazonS3>(), _bucketName, "bigcopy");
        var localPath = Path.Combine(_testRootPath, "big-src.bin");

        try
        {
            var srcHash = await WriteBlockFileAsync(localPath, fileSize);

            await bucket.UploadFileAsync(localPath, srcPath);
            File.Delete(localPath);

            var sw = Stopwatch.StartNew();
            await bucket.CopyFromBucketAsync(_bucketName, bucket.GetFullKey(srcPath), dstPath, sizeHint: fileSize);
            sw.Stop();
            TestContext.Out.WriteLine($"Copied {fileSize:N0} bytes in parts of {S3AwsStorage.DefaultCopyPartSizeBytes:N0} in {sw.Elapsed}");

            Assert.That(await bucket.FileLengthAsync(dstPath), Is.EqualTo(fileSize));
            byte[] dstHash;
            await using (var copy = await bucket.OpenReadAsync(dstPath))
            {
                dstHash = await SHA256.HashDataAsync(copy);
            }
            Assert.That(Convert.ToHexString(dstHash), Is.EqualTo(Convert.ToHexString(srcHash)));
            Assert.That(await InProgressUploadsAsync(_bucketName), Is.Empty);
        }
        finally
        {
            await bucket.DeleteFileAsync(srcPath);
            await bucket.DeleteFileAsync(dstPath);
            if (File.Exists(localPath)) File.Delete(localPath);
        }
    }

    //

    private async Task<List<MultipartUpload>> InProgressUploadsAsync(string bucketName)
    {
        var response = await _s3Client.ListMultipartUploadsAsync(new ListMultipartUploadsRequest { BucketName = bucketName });
        return response.MultipartUploads ?? [];
    }

    // Writes a file of 64 MiB blocks without buffering it in memory and returns its SHA-256. Each block carries its index
    // in the first 8 bytes so blocks differ (a misassembled object fails the hash).
    private static async Task<byte[]> WriteBlockFileAsync(string path, long size)
    {
        const int blockSize = 64 * 1024 * 1024;
        var block = new byte[blockSize];
        new Random(0xC0FFEE).NextBytes(block);

        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var fs = new FileStream(
            path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20, FileOptions.Asynchronous);
        for (long i = 0; i < size / blockSize; i++)
        {
            BitConverter.TryWriteBytes(block, i);
            await fs.WriteAsync(block.AsMemory(0, blockSize));
            hasher.AppendData(block, 0, blockSize);
        }
        return hasher.GetHashAndReset();
    }

    //

    // Fails the copy of one part a number of times, and reports each upload started and part copied, around the real client
    private sealed class FailingCopyPartClient(string accessKey, string secretKey, AmazonS3Config config, int failAtPart = 0,
        int failures = 0, Action<int> afterPart = null, bool timesOut = false) : AmazonS3Client(accessKey, secretKey, config)
    {
        private int _failuresLeft = failures;
        private int _uploadsStarted;
        private int _partsCopied;
        public int UploadsStarted => _uploadsStarted;
        public int PartsCopied => _partsCopied;

        public override Task<InitiateMultipartUploadResponse> InitiateMultipartUploadAsync(InitiateMultipartUploadRequest request,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _uploadsStarted);
            return base.InitiateMultipartUploadAsync(request, cancellationToken);
        }

        public override async Task<CopyPartResponse> CopyPartAsync(CopyPartRequest request, CancellationToken cancellationToken = default)
        {
            if (request.PartNumber == failAtPart && Interlocked.Decrement(ref _failuresLeft) >= 0)
            {
                // HttpClient reports its own timeout as a TaskCanceledException, with the caller's token not cancelled
                if (timesOut) throw new TaskCanceledException("injected part timeout");
                throw new AmazonS3Exception("injected part failure") { StatusCode = System.Net.HttpStatusCode.BadRequest };
            }

            var response = await base.CopyPartAsync(request, cancellationToken);
            var copied = Interlocked.Increment(ref _partsCopied);
            afterPart?.Invoke(copied);
            return response;
        }
    }

    //

    [Test]
    public async Task S3AwsStorage_ItShouldUploadFile()
    {
        const string srcPath = "the-src-file";
        const string dstPath = "the-dst-file";

        var srcFile = Path.Combine(_testRootPath, srcPath);
        await File.WriteAllTextAsync(srcFile, "Hello");

        var bucket = new S3AwsStorage(_logger, _s3Client, _bucketName);
        await bucket.UploadFileAsync(srcFile, dstPath);

        var exists = await bucket.FileExistsAsync(dstPath);
        Assert.That(exists, Is.True);

        var dstCopy = await bucket.ReadBytesAsync(dstPath);
        Assert.That(dstCopy.ToStringFromUtf8Bytes(), Is.EqualTo("Hello"));
    }

    //

    [Test]
    public async Task S3AwsStorage_ItShouldDownloadFile()
    {
        const string srcPath = "the-src-file";
        const string dstPath = "the-dst-file";
        const string text = "hello";

        var bucket = new S3AwsStorage(_logger, _s3Client, _bucketName);

        // Write to bucket
        await bucket.WriteBytesAsync(srcPath, System.Text.Encoding.UTF8.GetBytes(text));

        // Download to local file
        var dstFile = Path.Combine(_testRootPath, dstPath);
        await bucket.DownloadFileAsync(srcPath, dstFile);

        // Check that the file exists
        Assert.That(File.Exists(dstFile), Is.True);

        // Check that the file content is correct
        var content = await File.ReadAllTextAsync(dstFile);
        Assert.That(content, Is.EqualTo(text));
    }

    //

    [Test]
    [Explicit("Round-trips an 8GB file (multipart upload + download). Slow and needs ~16GB free disk; run on demand only.")]
    public async Task S3AwsStorage_ItShouldRoundTripALargeMultipartFile()
    {
        const long fileSize = 8L * 1024 * 1024 * 1024; // 8 GiB -> far past the 5GB single-PUT limit, forces multipart
        const string key = "big-object.bin";

        var bucket = new S3AwsStorage(_logger, _s3Client, _bucketName, "bigfile");
        var srcPath = Path.Combine(_testRootPath, "big-src.bin");
        var dstPath = Path.Combine(_testRootPath, "big-dst.bin");

        try
        {
            var srcHash = await WriteBlockFileAsync(srcPath, fileSize);
            Assert.That(new FileInfo(srcPath).Length, Is.EqualTo(fileSize), "source file should be exactly 8 GiB");

            // Upload (multipart via TransferUtility) and download again.
            await bucket.UploadFileAsync(srcPath, key);
            Assert.That(await bucket.FileLengthAsync(key), Is.EqualTo(fileSize), "stored object size must match");

            await bucket.DownloadFileAsync(key, dstPath);
            Assert.That(new FileInfo(dstPath).Length, Is.EqualTo(fileSize), "downloaded file size must match");

            byte[] dstHash;
            await using (var fs = new FileStream(
                             dstPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.Asynchronous))
            {
                dstHash = await SHA256.HashDataAsync(fs);
            }

            Assert.That(Convert.ToHexString(dstHash), Is.EqualTo(Convert.ToHexString(srcHash)),
                "round-tripped 8GB object must be byte-identical");
        }
        finally
        {
            await bucket.DeleteFileAsync(key);
            if (File.Exists(srcPath)) File.Delete(srcPath);
            if (File.Exists(dstPath)) File.Delete(dstPath);
        }
    }

    //

    [Test]
    public async Task S3AwsStorage_ItShouldGetTheFileSize()
    {
        const string srcPath = "the-src-file";
        const string text = "hello";

        var bucket = new S3AwsStorage(_logger, _s3Client, _bucketName);

        // Write to bucket
        await bucket.WriteBytesAsync(srcPath, System.Text.Encoding.UTF8.GetBytes(text));

        // Get the file size
        var fileSize = await bucket.FileLengthAsync(srcPath);
        Assert.That(fileSize, Is.EqualTo(text.Length));
    }

    //

    [Test]
    public void S3AwsStorage_ItShouldThrow_WhenGettingTheFileSize_OfMissingFile()
    {
        var srcPath = Guid.NewGuid().ToString("N");

        var bucket = new S3AwsStorage(_logger, _s3Client, _bucketName);

        var exception = Assert.ThrowsAsync<S3StorageException>(() => bucket.FileLengthAsync(srcPath));
        var inner = exception!.InnerException as AmazonS3Exception;
        Assert.That(inner!.StatusCode, Is.EqualTo(System.Net.HttpStatusCode.NotFound));
    }

    //

    [Test]
    public async Task S3AwsStorage_ItShouldWriteNonSeekableStream()
    {
        const string path = "the-file";
        var bytes = new byte[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9 };

        var bucket = new S3AwsStorage(_logger, _s3Client, _bucketName);

        // A non-seekable stream (e.g. an ASP.NET multipart request section) has no determinable
        // length; WriteStreamAsync must spill it to a temp file so the upload still succeeds.
        using var stream = new NonSeekableStream(bytes);
        var bytesWritten = await bucket.WriteStreamAsync(path, stream);
        Assert.That(bytesWritten, Is.EqualTo(bytes.Length));

        var copy = await bucket.ReadBytesAsync(path);
        Assert.That(copy, Is.EqualTo(bytes));
    }

    //

    [Test]
    public async Task S3AwsStorage_ItShouldWriteNonSeekableStream_WithRootPath()
    {
        const string path = "the-file";
        var bytes = new byte[] { 10, 20, 30, 40, 50 };

        // With a root path, the non-seekable spill must still land at the rootPath-prefixed key
        // (and not double-apply the prefix); reading back through the same store proves the key matches.
        var bucket = new S3AwsStorage(_logger, _s3Client, _bucketName, "the-root");

        using var stream = new NonSeekableStream(bytes);
        var bytesWritten = await bucket.WriteStreamAsync(path, stream);
        Assert.That(bytesWritten, Is.EqualTo(bytes.Length));

        var copy = await bucket.ReadBytesAsync(path);
        Assert.That(copy, Is.EqualTo(bytes));
    }

    //

    // Mimics a forward-only request section (ASP.NET's MultipartReaderStream): readable, not
    // seekable, and Length/Position throw.
    private sealed class NonSeekableStream : Stream
    {
        private readonly MemoryStream _inner;
        public NonSeekableStream(byte[] bytes) => _inner = new MemoryStream(bytes);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override int Read(Span<byte> buffer) => _inner.Read(buffer);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => _inner.ReadAsync(buffer, cancellationToken);

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }
            base.Dispose(disposing);
        }
    }

}

#endif