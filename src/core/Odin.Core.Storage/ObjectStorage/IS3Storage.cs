using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Odin.Core.Storage.ObjectStorage;

#nullable enable

public sealed record S3ObjectInfo(string Key, DateTimeOffset LastModified, long Size);

public interface IS3Storage
{
    string BucketName { get; }
    Task CreateBucketAsync(CancellationToken cancellationToken = default);
    Task<bool> BucketExistsAsync(CancellationToken cancellationToken = default);
    Task<bool> FileExistsAsync(string path, CancellationToken cancellationToken = default);
    Task WriteBytesAsync(string path, byte[] bytes, CancellationToken cancellationToken = default);
    Task<long> WriteStreamAsync(string path, System.IO.Stream stream, CancellationToken cancellationToken = default);

    /// Opens the object, or <paramref name="length"/> bytes of it from <paramref name="start"/>, for reading without
    /// loading it into memory. There is deliberately no read into a byte[]: an object is unbounded (#1892).
    /// A null length reads to the end, and a range running past the end is clamped to it. The caller disposes
    /// the stream, which releases the underlying response. Length is the number of bytes the stream yields.
    Task<System.IO.Stream> OpenReadAsync(string path, Int64 start = 0, Int64? length = null,
        CancellationToken cancellationToken = default);
    Task DeleteFileAsync(string path, CancellationToken cancellationToken = default);
    Task DeleteDirectoryAsync(string path, CancellationToken cancellationToken = default);
    Task DeleteByPrefixAsync(string prefix, CancellationToken cancellationToken = default);
    Task CopyFileAsync(string srcPath, string dstPath, CancellationToken cancellationToken = default);
    Task MoveFileAsync(string srcPath, string dstPath, CancellationToken cancellationToken = default);
    Task UploadFileAsync(string srcPath, string dstPath, CancellationToken cancellationToken = default);
    Task DownloadFileAsync(string srcPath, string dstPath, CancellationToken cancellationToken = default);
    Task<long> FileLengthAsync(string filePath, CancellationToken cancellationToken = default);

    /// Returns the full S3 key (rootPath + path) for a relative path, without touching S3.
    string GetFullKey(string path);

    /// Server-side copy from a different bucket into this store's bucket.
    /// <paramref name="sourceBucket"/> and <paramref name="sourceKey"/> are the raw source coordinates
    /// (sourceKey must already be the full key including the source store's rootPath — do NOT let
    /// this store apply its own rootPath to the source).
    /// <paramref name="destKey"/> is relative; this store applies its own rootPath to it.
    /// <paramref name="sizeHint"/>, the source's stored size: over the copy part size, the source's actual size is read
    /// and a larger object is copied in parts, so no one request runs into the request timeout or S3's 5 GB limit on a
    /// single copy. Required, so no caller can fall back to one request by leaving it out.
    Task CopyFromBucketAsync(string sourceBucket, string sourceKey, string destKey, long sizeHint,
        CancellationToken cancellationToken = default);
}

