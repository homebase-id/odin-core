using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Odin.Core.Exceptions;

namespace Odin.Services.Drives.DriveCore.Storage;

#nullable enable

public enum StorageBackendType { Disk, S3 }

/// Backend-agnostic blob I/O over a path (disk) or key (S3).
public interface IDriveFileStore
{
    StorageBackendType Backend { get; }

    Task<Int64>  WriteStreamAsync(string path, Stream stream, CancellationToken ct = default);
    Task         WriteBytesAsync(string path, byte[] bytes, CancellationToken ct = default);

    /// Opens the file, or <paramref name="length"/> bytes of it from <paramref name="start"/>, for reading without
    /// loading it into memory. There is deliberately no read into a byte[]: a payload is unbounded (#1892).
    /// A null length reads to the end and a range running past the end is clamped to it; a missing file throws.
    /// Payload readers resolve the range against the payload first (<c>FileChunk.ResolveAgainst</c>), so a start at
    /// or past the end never reaches a store, where disk and S3 answer it differently. The caller disposes the
    /// stream. Its Length is the number of bytes it yields, which callers send as Content-Length.
    Task<Stream> OpenReadAsync(string path, Int64 start = 0, Int64? length = null, CancellationToken ct = default);
    Task<bool>   ExistsAsync(string path, CancellationToken ct = default);
    Task<long>   LengthAsync(string path, CancellationToken ct = default);
    Task         DeleteAsync(string path, CancellationToken ct = default);
    // Every file in dir named for fileId: staging "{fileId:N}.ext" and long-term "{fileId:N}-key-uid..." alike. A
    // fileId in N format is a fixed 32 hex chars, so the bare id is an exact prefix and cannot match another file.
    Task         DeleteSetAsync(string dir, Guid fileId, CancellationToken ct = default);
    Task         EnsureDirectoryAsync(string dir, CancellationToken ct = default);          // no-op on S3
    Task         DeleteDirectoryAsync(string dir, CancellationToken ct = default);          // dir and all below; missing is fine

    /// <summary>
    /// Promotes a staged file from <paramref name="source"/> into THIS store (the destination): it moves a
    /// file out of a temporary staging area (an upload or an inbox) into long-term storage at commit time.
    /// </summary>
    /// <remarks>
    /// Dispatches on the pair (source.Backend, this.Backend). Four combinations are conceivable; the
    /// all-or-nothing rule below rules one of them out:
    /// <list type="bullet">
    ///   <item><b>Disk -&gt; Disk</b>: a local file copy.</item>
    ///   <item><b>Disk -&gt; S3</b>: read the local file and upload (PUT) it into this S3 store. This is the
    ///         upload-staging case, where staging is on disk and long-term storage is on S3.</item>
    ///   <item><b>S3 -&gt; S3</b>: a server-side copy that never round-trips the bytes through this host, and
    ///         may be cross-bucket (e.g. the inbox bucket into the payload bucket). The source's bucket and
    ///         full object key come from <see cref="GetS3Location"/>.</item>
    ///   <item><b>S3 -&gt; Disk</b>: does NOT occur and is rejected as a programming error (see below).</item>
    /// </list>
    /// All-or-nothing invariant: uploads are always on disk, while the inbox and long-term payload areas
    /// follow a single per-tenant S3 switch. A tenant is therefore effectively all-disk or all-S3 for the
    /// switched areas, so the only source-to-destination pairs that actually arise are Disk-to-Disk,
    /// Disk-to-S3, and S3-to-S3. An S3 source promoting into a disk destination cannot happen under that rule.
    ///
    /// Why dispatch on the SOURCE backend at all: promotion used to read the source from local disk
    /// unconditionally, which silently failed the moment inbox staging could live on S3 (the source was no
    /// longer on disk). Choosing the operation from the source's backend is what closes that bug.
    ///
    /// Path semantics: <paramref name="sourcePath"/> identifies the file within <paramref name="source"/> and
    /// <paramref name="destPath"/> identifies it within this store. For an S3-backed store these are
    /// root-relative keys (the store applies its own bucket and root prefix); for a disk store they are file
    /// system paths.
    ///
    /// <paramref name="sizeHint"/> is the source's size when the caller knows it, which lets an S3-to-S3 copy of a
    /// large object go in parts (<c>IS3Storage.CopyFromBucketAsync</c>). Without it that copy is one request.
    /// </remarks>
    Task CopyFromAsync(IDriveFileStore source, string sourcePath, string destPath, long? sizeHint = null,
        CancellationToken ct = default);

    /// <summary>
    /// Returns the (bucket, full object key) of <paramref name="relativePath"/> in THIS store, or
    /// <c>null</c> when this store is not S3-backed (a disk store has no bucket or key). The returned key
    /// already includes this store's root prefix, so it is usable as-is as a copy source. An S3 destination's
    /// <see cref="CopyFromAsync"/> calls this on the source store to perform the S3-to-S3 (cross-bucket)
    /// server-side copy.
    /// </summary>
    (string bucket, string fullKey)? GetS3Location(string relativePath);
}

public class DriveFileStoreException : OdinSystemException
{
    public DriveFileStoreException(string message) : base(message) { }
    public DriveFileStoreException(string message, Exception inner) : base(message, inner) { }
}
