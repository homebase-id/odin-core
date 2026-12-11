namespace Odin.Services.Drives.DriveCore.Storage;

/// <summary>
/// The stored payload a new file's is copied from, found and allowed
/// (<see cref="FileSystem.Base.Upload.PayloadCopySource"/> is what the client named).
/// </summary>
/// <param name="KeyHeaderIv">The IV of <paramref name="File"/>'s key header</param>
public record PayloadToCopy(InternalDriveFileId File, PayloadDescriptor Descriptor, byte[] KeyHeaderIv = null);
