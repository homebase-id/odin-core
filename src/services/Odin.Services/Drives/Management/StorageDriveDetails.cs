using System;
using System.Collections.Generic;
using Odin.Core.Cryptography.Data;
using Odin.Services.Peer.Encryption;

namespace Odin.Services.Drives.Management;

public class StorageDriveDetails
{
    /// <summary>
    /// Data specified by the client to further help with usage of this drive (i.e. a json string indicating things like description, etc.)
    /// </summary>
    public virtual string Metadata { get; set; }
    
    public virtual bool OwnerOnly { get; set; }

    /// <summary>
    /// Specifies a public identifier for accessing this drive.  This stops us from sharing the Id outside of this system.
    /// </summary>
    public virtual TargetDrive TargetDriveInfo { get; set; }

    /// <summary>
    /// Specifies the drive can only be written to by the owner while in the OwnerAuth context
    /// </summary>
    public virtual bool IsReadonly { get; set; }

    /// <summary>
    /// Specifies if anonymous callers can read this drive.
    /// </summary>
    public virtual bool AllowAnonymousReads { get; set; }

    /// <summary>
    /// Indicates if the drive allows data subscriptions to be configured.  It is an error
    /// for a drive to be marked OwnerOnly == true and AllowSubscriptions === true
    /// </summary>
    public virtual bool AllowSubscriptions { get; set; }

    /// <summary>
    /// Specifies if the CDN may read this drive's payloads. Opt-in: a drive is not CDN-readable
    /// unless this is set, including every drive stored before the flag existed.
    /// </summary>
    public virtual bool AllowCdn { get; set; }

    /// <summary>
    /// When set, every payload written to this drive must carry client-computed hashes (#1895).
    /// Off for every drive stored before the flag existed.
    /// </summary>
    public virtual bool RequirePayloadHashes { get; set; }

    /// <summary>
    /// When set, only the owner (and the owner's apps) and the server may list or query this drive; anyone else reaches
    /// a file only by an address they were given, as a capability link carries a unique id (WebDrop).  Off for every
    /// drive stored before the flag existed, so absent means listable, as before.
    /// </summary>
    public virtual bool BlockEnumeration { get; set; }

    public virtual Dictionary<string, string> Attributes { get; set; }
    
    public bool IsArchived { get; set; }

    /// <summary>On a drive an app created: its key, locked with the app's key store key (#2248).  Null otherwise.</summary>
    public SymmetricKeyEncryptedAes AppKeyEncryptedStorageKey { get; set; }

}