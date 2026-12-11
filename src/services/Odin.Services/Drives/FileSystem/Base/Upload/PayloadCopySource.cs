using System;
using Odin.Services.Drives.DriveCore.Storage;
using Odin.Services.Util;

namespace Odin.Services.Drives.FileSystem.Base.Upload;

/// <summary>
/// A payload of another of this identity's files, which a new file's payload is copied from on the server instead of being
/// uploaded (<see cref="UploadManifestPayloadDescriptor.CopyFrom"/>).  The bytes are copied as stored, so an encrypted
/// payload stays encrypted under its file's key: the client gives the new file that same file key.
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
