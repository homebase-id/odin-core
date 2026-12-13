using System;
using System.Collections.Generic;
using Odin.Core;
using Odin.Core.Time;
using Odin.Services.Drives;

namespace Odin.Hosting.Controllers.ClientToken.Shared.Drive
{
    public class ClientDriveData
    {

        public TargetDrive TargetDrive { get; set; }
        
        public Dictionary<string,string> Attributes { get; set; }
        public string Name { get; set; }

        /// <summary>
        /// The app that owns this drive; null means an owner drive.
        /// </summary>
        /// <remarks>
        /// <see cref="AppId"/>, <see cref="DriveSlug"/> and <see cref="DriveTypeSlug"/> are columns on
        /// the Drives table, set on every drive since #1901; see <c>docs/security-model.md, Drive
        /// addressing</c>.
        /// </remarks>
        public Guid? AppId { get; set; }

        /// <summary>
        /// The drive's portable name, and the readable form of its type.
        /// </summary>
        public OdinSlug DriveSlug { get; set; }

        public OdinSlug DriveTypeSlug { get; set; }

        /// <summary>
        /// When the drive was made, Unix ms.  A drive deleted and made again keeps its id and slugs, so this is how
        /// a client tells it from the one before (#2038): compare it for a change, not for order, since the clocks
        /// of the hosts that made the two need not agree.  Set by the V2 drive answers (<see cref="From"/>).
        /// </summary>
        public UnixTimeUtc? Created { get; set; }

        /// <summary>
        /// What the drive is: Collaborative, Private or SelectiveShare (docs/zero-knowledge-drive-api-plan.md, 4.2).  On a
        /// zero-knowledge drive the app's own copy of the key can lag behind: a grant with none means sign in again.
        /// </summary>
        public DriveSharingModel? SharingModel { get; set; }

        /// <summary>
        /// Whether only the owner, the owner's apps and the server may list it, and whether only the owner may reach it:
        /// for an app to see that its drive has the settings it needs, and ask the owner (extend permissions) if not.
        /// </summary>
        public bool? BlockEnumeration { get; set; }

        public bool? OwnerOnly { get; set; }

        /// <summary>
        /// The drive as a caller may see it: whole for an owner or an app, and only its address for anyone
        /// else, with the name blank, as V1's <c>metadata/type</c> has always answered a guest.
        /// </summary>
        public static ClientDriveData ForCaller(StorageDrive drive, bool callerIsOwner) => callerIsOwner
            ? From(drive)
            : new ClientDriveData { TargetDrive = drive.TargetDriveInfo, Name = string.Empty };

        /// <summary>The whole drive, as the V2 answers give it to an owner or an app.</summary>
        public static ClientDriveData From(StorageDrive drive) => new()
        {
            TargetDrive = drive.TargetDriveInfo,
            Name = drive.Name,
            Attributes = drive.Attributes,
            AppId = drive.AppId,
            DriveSlug = drive.DriveSlug,
            DriveTypeSlug = drive.DriveTypeSlug,
            Created = drive.Created,
            SharingModel = drive.SharingModel,
            BlockEnumeration = drive.BlockEnumeration,
            OwnerOnly = drive.OwnerOnly
        };
    }
}