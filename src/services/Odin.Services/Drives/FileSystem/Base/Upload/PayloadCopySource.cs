using System;
using Odin.Services.Drives.DriveCore.Storage;
using Odin.Services.Util;

namespace Odin.Services.Drives.FileSystem.Base.Upload;

/// <summary>
/// A payload of another of this identity's files, which a new file's payload is copied from on the server instead of being
/// uploaded (<see cref="UploadManifestPayloadDescriptor.CopyFrom"/>).  The bytes are copied as stored, so an encrypted
/// payload stays encrypted under its file's key: the client gives the new file that same file key, with a new IV.
/// Whoever the new file is shared with or sent to then has the key of the source file too, so don't copy into a file that
/// more people may read than the source.
/// </summary>
public class PayloadCopySource
{
    public Guid DriveId { get; set; }

    public Guid FileId { get; set; }

    public string PayloadKey { get; set; }

    public void AssertIsValid()
    {
        OdinValidationUtils.AssertNotEmptyGuid(DriveId, nameof(DriveId));
        OdinValidationUtils.AssertNotEmptyGuid(FileId, nameof(FileId));
        TenantPathManager.AssertValidPayloadKey(PayloadKey);
    }
}
