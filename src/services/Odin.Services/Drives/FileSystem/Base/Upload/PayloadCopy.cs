using Odin.Services.Drives.DriveCore.Storage;

namespace Odin.Services.Drives.FileSystem.Base.Upload;

/// <summary>
/// A payload of the source file a copy makes a new file from (V2 <c>files/copy</c>), copied on the server with its
/// thumbnails and stored under <see cref="TargetPayloadKey"/>.  The bytes are copied as stored, so an encrypted payload
/// stays encrypted under its file's key: the client gives the new file that same file key, with a new IV.  Whoever the
/// new file is shared with or sent to then has the key of the source file too, so don't copy into a file that more
/// people may read than the source.
/// </summary>
public class PayloadCopy
{
    public string SourcePayloadKey { get; set; }

    public string TargetPayloadKey { get; set; }

    /// <summary>The new file's, when given; otherwise the source's</summary>
    public string DescriptorContent { get; set; }

    /// <summary>The new file's, when given; otherwise the source's</summary>
    public ThumbnailContent PreviewThumbnail { get; set; }

    public void AssertIsValid()
    {
        TenantPathManager.AssertValidPayloadKey(SourcePayloadKey);
        TenantPathManager.AssertValidPayloadKey(TargetPayloadKey);
    }
}
