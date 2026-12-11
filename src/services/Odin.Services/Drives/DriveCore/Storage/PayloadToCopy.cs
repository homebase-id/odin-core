using Odin.Core.Time;

namespace Odin.Services.Drives.DriveCore.Storage;

/// <summary>
/// Where the stored payload is that a new file's is copied from, found and allowed
/// (<see cref="FileSystem.Base.Upload.PayloadCopySource"/> is what the client named).
/// </summary>
public record PayloadToCopy(InternalDriveFileId File, string PayloadKey, UnixTimeUtcUnique Uid);
