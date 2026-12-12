using System.Threading.Tasks;
using Odin.Core.Exceptions;
using Odin.Core.Storage;
using Odin.Services.Drives;
using Odin.Services.Drives.DriveCore.Query;
using Odin.Services.Drives.FileSystem;
using Odin.Services.Drives.FileSystem.Comment;
using Odin.Services.Drives.FileSystem.Standard;

namespace Odin.Services.Base
{
    public class FileSystemResolver(
        StandardFileSystem standardFileSystem,
        CommentFileSystem commentFileSystem,
        DriveQuery driveQuery)
    {
        /// <summary />
        public IDriveFileSystem ResolveFileSystem(FileSystemType fileSystemType)
        {
            if (fileSystemType == FileSystemType.Standard)
            {
                return standardFileSystem;
            }

            if (fileSystemType == FileSystemType.Comment)
            {
                return commentFileSystem;
            }

            throw new OdinClientException("Invalid file system type or could not parse instruction set",
                OdinClientErrorCode.InvalidFileSystemType);
        }

        /// <summary>
        /// Gets the file system for the specified file
        /// </summary>
        public async Task<IDriveFileSystem> ResolveFileSystem(InternalDriveFileId file, IOdinContext odinContext)
        {
            //TODO: this sucks and is wierd.   i don't know at this point if the target file is 
            // comment or standard; so i have to get a IDriveFileSystem instance and look up
            // the type, then get a new IDriveFileSystem

            if (await standardFileSystem.Storage.FileExists(file, odinContext))
            {
                return standardFileSystem;
            }

            if (await commentFileSystem.Storage.FileExists(file, odinContext))
            {
                return commentFileSystem;
            }

            throw new OdinSystemException($"Could not resolve file system type for file {file}");
        }

        /// <summary>
        /// The file system <paramref name="file"/> is stored in, by its record, asking no permission: for a step that asks
        /// its own (a reaction summary's change asks React, which doesn't let the caller read the file)
        /// </summary>
        public async Task<IDriveFileSystem> ResolveFileSystemOfStoredFileAsync(InternalDriveFileId file)
        {
            var fileSystemType = await driveQuery.GetFileSystemTypeAsync(file.DriveId, file.FileId, confirmAMiss: true) ??
                                 throw new OdinSystemException($"Could not resolve file system type for file {file}");
            return ResolveFileSystem(fileSystemType);
        }

        public async Task<(IDriveFileSystem fileSystem, InternalDriveFileId? fileId)> ResolveFileSystem(
            GlobalTransitIdFileIdentifier globalTransitFileId,
            IOdinContext odinContext,
            bool tryCommentDrive = true,
            bool confirmAMiss = false)
        {
            //TODO: this sucks and is wierd.   i don't know at this point if the target file is 
            // comment or standard; so i have to get a IDriveFileSystem instance and look up
            // the type, then get a new IDriveFileSystem

            var fs = this.ResolveFileSystem(FileSystemType.Standard);
            var file = await fs.Query.ResolveFileId(globalTransitFileId, odinContext, confirmAMiss);

            if (null == file && tryCommentDrive)
            {
                //try by comment
                fs = this.ResolveFileSystem(FileSystemType.Comment);
                // Not confirmed again: the first lookup's confirm read the same row, and dropped the miss if it found one
                file = await fs.Query.ResolveFileId(globalTransitFileId, odinContext);
                return (fs, file);
            }

            return (fs, file);
        }

        public async Task<IDriveFileSystem> ResolveFileSystem(FileIdentifier fileIdentifier, IOdinContext odinContext)
        {
            fileIdentifier.AssertIsValid();

            var t = fileIdentifier.GetFileIdentifierType();

            if (t == FileIdentifierType.GlobalTransitId)
            {
                var record = await driveQuery.GetByGlobalTransitIdAsync(fileIdentifier.DriveId,
                    fileIdentifier.GlobalTransitId.GetValueOrDefault(), confirmAMiss: true);
                if (null == record)
                {
                    throw new OdinClientException($"Could not find file with global transit id {fileIdentifier.GlobalTransitId}");
                }

                return this.ResolveFileSystem((FileSystemType)record.fileSystemType);
            }

            if (t == FileIdentifierType.UniqueId)
            {
                var record = await driveQuery.GetByClientUniqueIdAsync(fileIdentifier.DriveId,
                    fileIdentifier.UniqueId.GetValueOrDefault(), confirmAMiss: true);
                if (null == record)
                {
                    throw new OdinClientException($"Could not find file with uniqueId {fileIdentifier.UniqueId}");
                }

                return this.ResolveFileSystem((FileSystemType)record.fileSystemType);
            }

            if (t == FileIdentifierType.File)
            {
                // old way
                var file = new InternalDriveFileId(fileIdentifier.DriveId, fileIdentifier.FileId.GetValueOrDefault());
                return await this.ResolveFileSystem(file, odinContext);
            }

            return null;
        }
    }
}