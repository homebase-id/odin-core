using System.Linq;
using Odin.Core;
using Odin.Core.Cryptography.Crypto;
using Odin.Core.Cryptography.Data;
using Odin.Core.Exceptions;
using Odin.Core.Time;
using Odin.Services.Apps.Platform;
using Odin.Services.Base;
using Odin.Services.Drives.DriveCore.Storage;
using Odin.Services.Drives.FileSystem.Base;
using Odin.Services.Security.ZeroKnowledge;
using Odin.Services.Util;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;

namespace Odin.Services.Drives;

/// <summary>
/// Information about a drive
/// </summary>
[DebuggerDisplay("{Name} AllowAnon={AllowAnonymousReads} AllowSubs={AllowSubscriptions} ReadOnly={IsReadonly}")]
public sealed class StorageDrive(TenantPathManager tenantPathManager, StorageDriveData data)
{
    internal StorageDriveData Data { get; } = data;

    public Guid Id => Data.Id;
    public UnixTimeUtc Created => Data.Created;
    public string Name => Data.Name;
    public TargetDrive TargetDriveInfo => Data.TargetDriveInfo;
    public Guid TempOriginalDriveId => Data.TempOriginalDriveId;

    public string Metadata
    {
        get => Data.Metadata;
        set => Data.Metadata = value;
    }

    public bool IsReadonly
    {
        get => Data.IsReadonly;
        set => Data.IsReadonly = value;
    }

    public bool AllowSubscriptions
    {
        get => Data.AllowSubscriptions;
        set => Data.AllowSubscriptions = value;
    }

    public bool RequirePayloadHashes
    {
        get => Data.RequirePayloadHashes;
        set => Data.RequirePayloadHashes = value;
    }

    /// <summary>
    /// Only the owner, the owner's apps and the server may list it. See <see cref="StorageDriveDetails"/>.  A system drive
    /// has what its built-in definition says (<see cref="PlatformApps.BlockEnumerationOf"/>), whatever is stored.
    /// </summary>
    public bool BlockEnumeration
    {
        get => PlatformApps.BlockEnumerationOf(TargetDriveInfo) ?? Data.BlockEnumeration;
        set => Data.BlockEnumeration = value;
    }

    /// <summary>
    /// Whether <paramref name="caller"/> may list or count the drive's files: whoever may read it, unless it blocks
    /// enumeration, when only the owner, the owner's apps and the server may.
    /// </summary>
    public bool MayBeListedBy(CallerContext caller) =>
        !BlockEnumeration || Authorization.Acl.DriveAclAuthorizationService.PassesEveryAcl(caller);

    public bool IsArchived
    {
        get => Data.IsArchived;
        set => Data.IsArchived = value;
    }

    /// <summary>
    /// Null on a zero-knowledge drive (see <see cref="IsZeroKnowledge"/>), and on one an app created until the owner is
    /// next present (<see cref="AwaitsOwnerKeyCopy"/>).
    /// </summary>
    public SymmetricKeyEncryptedAes MasterKeyEncryptedStorageKey => Data.MasterKeyEncryptedStorageKey;

    /// <summary>
    /// A Server Share drive an app created without the master key (#2248): its key is locked only with the app's key
    /// store key (<see cref="AppKeyEncryptedStorageKey"/>) until the owner is next present and the master-key copy is
    /// made from it (<c>AppDriveService.EnsureOwnerKeyCopiesAsync</c>).
    /// </summary>
    public bool AwaitsOwnerKeyCopy => !IsZeroKnowledge && MasterKeyEncryptedStorageKey == null;

    /// <summary>
    /// On a drive an app created (#2248): its key locked with the owning app's key store key, which the owner opens with
    /// the master key.  Kept on the drive, not only on the app's grant, so no change to the grant can lose it.  Null on
    /// every other drive.
    /// </summary>
    public SymmetricKeyEncryptedAes AppKeyEncryptedStorageKey => Data.AppKeyEncryptedStorageKey;

    public DriveSharingModel SharingModel => Data.SharingModel;

    /// <summary>
    /// The server holds no copy of the drive key it can open, so it never encrypts or decrypts for
    /// this drive: the only copy is locked by the owner's zero-knowledge master key, which only the
    /// browser can open.  By its sharing model (<see cref="DriveSharingModelExtensions.IsZeroKnowledgeDrive"/>); a save
    /// keeps its key copies to match (<c>DriveManager.AssertKeyCopies</c>).
    /// </summary>
    public bool IsZeroKnowledge => Data.SharingModel.IsZeroKnowledgeDrive();

    /// <summary>
    /// Whether a peer's write may wait in the inbox for a key holder to sign in: only where the server re-locks what
    /// arrives, a drive whose key it holds.  On a zero-knowledge drive every peer write is written at once
    /// (docs/terminology.md, "Files from others").
    /// </summary>
    public bool HasInbox => !IsZeroKnowledge;

    /// <summary>Whether <paramref name="sealedValue"/> was sealed to this drive's write-only key (<see cref="ZkSeal"/>).</summary>
    public bool IsSealedToWriteOnlyKey(byte[] sealedValue) =>
        WriteOnlyKeyId() is { } keyId && ZkSeal.IsSealedTo(sealedValue, keyId);

    // The write-only key's id, worked out once per key pair: every deposit a read, query or socket sees asks it
    private (EccFullKeyData KeyPair, uint KeyId)? _writeOnlyKeyId;

    private uint? WriteOnlyKeyId()
    {
        var keyPair = WriteOnlyKeyPair;
        if (keyPair == null)
        {
            return null;
        }

        if (_writeOnlyKeyId is not { } cached || !ReferenceEquals(cached.KeyPair, keyPair))
        {
            _writeOnlyKeyId = cached = (keyPair, ZkSeal.KeyId(keyPair.PublicKeyJwk()));
        }

        return cached.KeyId;
    }

    /// <summary>
    /// Whether this drive takes a deposit (a key header sealed to its write-only public key): a zero-knowledge drive, the
    /// transient drive that passes one on, and a Server Share drive with a write-only key pair, which its server opens
    /// (<see cref="ServerOpensDeposits"/>).  Never a community channel, nor a drive whose shards stay sealed
    /// (docs/zero-knowledge-drives.md, "Server Share").
    /// </summary>
    public bool CanHoldDeposits => IsZeroKnowledge || SystemDriveConstants.IsTransientTempDrive(Id) ||
                                   (ServerOpensDeposits && !IsCollaborationDrive());

    /// <summary>
    /// A Server Share drive whose server opens a deposit and locks it as its own on a read (<see cref="Deposits.ConvertedOnServerShare"/>):
    /// one with a write-only key pair, not the Shard Recovery drive.  A community channel takes no new deposit (it sends a
    /// member's post on as it lands, needing its key then, <see cref="CanHoldDeposits"/>), but still opens those it took
    /// before it was marked one.
    /// </summary>
    public bool ServerOpensDeposits => SharingModel == DriveSharingModel.Collaborative && WriteOnlyKeyPair != null &&
                                       !ShardsStaySealed && !SystemDriveConstants.IsTransientTempDrive(Id);

    /// <summary>
    /// The Shard Recovery drive, whose deposits nothing converts, neither its server nor a key holder's transform
    /// (<see cref="ZkDriveFiles.AssertCallerMayTransform"/>).  An exception for Shamir, not a rule of drives: before it
    /// releases a friend's shard the server asks whether their browser can still open it, from the write-only key the seal
    /// names (ShamirBaseService.CanReleaseAsync), and a converted key header names none.  It goes once Shamir keeps its own
    /// record of a shard's key (#2075).
    /// </summary>
    public bool ShardsStaySealed => Id == RecoveryApp.ShardRecoveryDrive.Alias.Value;

    /// <summary>
    /// Whether a grant with <paramref name="permission"/> carries the drive's storage key: reading
    /// needs it, and ConditionalTemporalRead does too so the grantee can decrypt in-window files while
    /// the owner is offline.  Never on a zero-knowledge drive, whose key reaches an app only from the
    /// browser (docs/zero-knowledge-drives.md).
    /// </summary>
    public bool GrantCarriesStorageKey(DrivePermission permission) => !IsZeroKnowledge && PermissionNeedsKey(permission);

    /// <summary>
    /// Whether a grant with <paramref name="permission"/> needs the drive's key: reading does, and
    /// ConditionalTemporalRead does too so the grantee can decrypt in-window files while the owner is offline.
    /// Writing alone doesn't: on a zero-knowledge drive it deposits, sealed to the drive's public key.
    /// </summary>
    public static bool PermissionNeedsKey(DrivePermission permission) =>
        permission.HasFlag(DrivePermission.Read) || permission.HasFlag(DrivePermission.ConditionalTemporalRead);

    /// <summary>The browser's locked copy of the drive key.  Opaque to the server.</summary>
    public string ZkMasterKeyEncryptedStorageKey => Data.ZkMasterKeyEncryptedStorageKey;

    /// <summary>The browser's locked copy of the write-only private key.  Opaque to the server.</summary>
    public string ZkStorageKeyEncryptedWriteOnlyPrivateKey => Data.ZkStorageKeyEncryptedWriteOnlyPrivateKey;

    /// <summary>The drive's write-only keypair; see <see cref="StorageDriveData.WriteOnlyKeyPair"/>.</summary>
    public EccFullKeyData WriteOnlyKeyPair
    {
        get => Data.WriteOnlyKeyPair;
        set => Data.WriteOnlyKeyPair = value;
    }

    public byte[] EncryptedIdIv => Data.EncryptedIdIv;
    public byte[] EncryptedIdValue => Data.EncryptedIdValue;

    public bool AllowAnonymousReads
    {
        get => Data.AllowAnonymousReads;
        set => Data.AllowAnonymousReads = value;
    }


    public Dictionary<string, string> Attributes
    {
        get => Data.Attributes ?? new Dictionary<string, string>();
        set => Data.Attributes = value;
    }

    public bool OwnerOnly => Data.OwnerOnly;

    public Guid AppId
    {
        get => Data.AppId;
        set => Data.AppId = value;
    }

    public OdinSlug DriveSlug
    {
        get => Data.DriveSlug;
        set => Data.DriveSlug = value;
    }

    public OdinSlug DriveTypeSlug
    {
        get => Data.DriveTypeSlug;
        set => Data.DriveTypeSlug = value;
    }

    public string GetDrivePayloadPath()
    {
        return tenantPathManager.GetDrivePayloadPath(Id);
    }

    public string GetDriveUploadPath()
    {
        return tenantPathManager.GetDriveUploadPath(Id);
    }

    public string GetDriveInboxPath()
    {
        return tenantPathManager.GetDriveInboxPath(Id);
    }

    public void CreateDirectories()
    {
        string payloadDirectory = GetDrivePayloadPath();

        // Just for sanity, to see if anything fails.  An empty one is what a create rolled back with its transaction
        // leaves (an app's install that was refused after making its drive), and holds nothing to lose
        if (!tenantPathManager.S3PayloadsEnabled && Directory.Exists(payloadDirectory) &&
            Directory.EnumerateFileSystemEntries(payloadDirectory).Any())
        {
            throw new Exception("CreateDirectories() called but drive folder already exists on disk.");
        }

        Directory.CreateDirectory(GetDriveUploadPath());

        // TODO:INBOX The per-drive inbox folder is intentionally NOT created: nothing writes to it anymore
        // (peer payloads stream to long-term, metadata rides the inbox row). The read/cleanup paths that remain
        // for draining legacy items tolerate its absence. Drop GetDriveInboxPath with the rest once the folder is gone.

        if (!tenantPathManager.S3PayloadsEnabled && !string.IsNullOrEmpty(payloadDirectory))
        {
            Directory.CreateDirectory(payloadDirectory);
        }

        /* This code will oddly cause Overwrite_Encrypted_PayloadManyTimes_Concurrently_MultipleThreads TEST to fail
        for (int first = 0; first < 16; first++)
        {
            Directory.CreateDirectory(Path.Combine(payloadDirectory, first.ToString("x")));

            for (int second = 0; second < 16; second++)
            {
                Directory.CreateDirectory(Path.Combine(payloadDirectory, first.ToString("x"), second.ToString("x")));
            }
        }
        */
    }

    public void AssertValidStorageKey(SensitiveByteArray storageKey)
    {
        var decryptedDriveId = AesCbc.Decrypt(this.EncryptedIdValue, storageKey, this.EncryptedIdIv);
        if (!ByteArrayUtil.EquiByteArrayCompare(decryptedDriveId, this.TempOriginalDriveId.ToByteArray()))
        {
            throw new OdinSecurityException("Invalid key storage attempted to encrypt data");
        }
    }

    public bool AttributeHasTrueValue(string attribute) => BuiltInDriveAttributes.IsTrue(Attributes, attribute);

    public bool IsCollaborationDrive() => BuiltInDriveAttributes.IsCollaborativeChannelIn(Attributes);

    /// <summary>Shares are its index rows (docs/selective-share-pr3-plan.md); see <see cref="SelectiveShareDrives"/>.</summary>
    public bool IsSelectiveShare => SharingModel == DriveSharingModel.SelectiveShare;

    /// <summary>An archived drive is the owner's alone: anyone else is refused as for a drive that isn't there.</summary>
    public void AssertNotArchivedFor(IOdinContext odinContext)
    {
        if (!IsArchived)
        {
            return;
        }

        OdinValidationUtils.AssertNotNull(odinContext, "odinContext must not be null");
        if (!odinContext.Caller.HasMasterKey)
        {
            throw new OdinClientException("Drive is archived", OdinClientErrorCode.InvalidDrive);
        }
    }

    /// <summary>
    /// Whether the CDN may read this drive's payloads.
    ///
    /// The single place anything asks that question - go through this rather than reading the
    /// underlying flag, so the rule can be changed here without touching call sites.
    ///
    /// Note this only gates drives that actually need a grant: an AllowAnonymousReads drive's
    /// payloads are world-readable, so the CDN reaches them whatever this returns.
    /// </summary>
    public bool IsCdnEnabled()
    {
        return Data.AllowCdn;
    }

    /// <summary>
    /// Sets CDN eligibility on this in-memory drive. Persisting it is
    /// <see cref="Odin.Services.Drives.Management.DriveManager.SetDriveAllowCdnAsync"/>.
    /// </summary>
    public void SetCdnEnabled(bool value)
    {
        Data.AllowCdn = value;
    }
}

// This guy needs to be serializable
public sealed class StorageDriveData
{
    /// <summary>
    /// Part of the drive cache's keys, so an entry cached before a change is never read after it: raise it with any
    /// field added here.  2, entries before the NOT NULL migration (#1901) may carry a null AppId; 3, they have no
    /// <see cref="Created"/> (#2038); 4, they have no <see cref="BlockEnumeration"/>, so a cached WebDrop drive would
    /// read as listable; 5, they have no <see cref="AppKeyEncryptedStorageKey"/>.
    /// </summary>
    public const int CacheVersion = 5;

    public Guid Id { get; init; }

    /// <summary>
    /// When the drive was made (the row's <c>created</c>).  A drive deleted and made again keeps its id and slugs,
    /// so this is how a client tells it from the one before (#2038).
    /// </summary>
    public UnixTimeUtc Created { get; init; }

    /// <summary>
    /// What <see cref="EncryptedIdValue"/> decrypts to (the StorageKeyCheckValue column).  On drives
    /// older than the alias migration it is not <see cref="Id"/>; a browser-made key encrypts
    /// <see cref="Id"/>, so conversion sets it to that.
    /// </summary>
    public Guid TempOriginalDriveId { get; set; }

    public string Name { get; init; }

    /// <summary>
    /// Data specified by the client to further help with usage of this drive (i.e. a json string indicating things like description, etc.)
    /// </summary>
    public string Metadata { get; set; }

    public bool OwnerOnly { get; init; }

    /// <summary>
    /// Specifies a public identifier for accessing this drive.  This stops us from sharing the Id outside of this system.
    /// </summary>
    public TargetDrive TargetDriveInfo { get; init; }

    /// <summary>
    /// Specifies the drive can only be written to by the owner while in the OwnerAuth context
    /// </summary>
    public bool IsReadonly { get; set; }

    /// <summary>
    /// The encryption key used to encrypt the <see cref="ServerFileHeader.EncryptedKeyHeader"/>.
    /// Null on a zero-knowledge drive, whose key is in <see cref="ZkMasterKeyEncryptedStorageKey"/>.
    /// </summary>
    public SymmetricKeyEncryptedAes MasterKeyEncryptedStorageKey { get; set; }

    /// <summary>See <see cref="StorageDrive.AppKeyEncryptedStorageKey"/>.  In the details, not a column.</summary>
    public SymmetricKeyEncryptedAes AppKeyEncryptedStorageKey { get; set; }

    /// <summary>
    /// The drive id encrypted with the storage key, to check a key is this drive's.  Replaced when
    /// the browser gives a drive a new key.
    /// </summary>
    public byte[] EncryptedIdIv { get; set; }

    public byte[] EncryptedIdValue { get; set; }

    /// <summary>A column, like the addressing fields.  See <see cref="DriveSharingModel"/>.</summary>
    public DriveSharingModel SharingModel { get; set; }

    /// <summary>
    /// The storage key of a zero-knowledge drive, locked in the browser by the owner's zero-knowledge
    /// master key.  Opaque to the server.  Null on every other drive.
    /// </summary>
    public string ZkMasterKeyEncryptedStorageKey { get; set; }

    /// <summary>
    /// The write-only private key of a zero-knowledge drive, locked in the browser by the drive's
    /// storage key.  Opaque to the server; the public half stays in <see cref="WriteOnlyKeyPair"/>.
    /// </summary>
    public string ZkStorageKeyEncryptedWriteOnlyPrivateKey { get; set; }

    /// <summary>
    /// Specifies if anonymous callers can read this drive.
    /// </summary>
    public bool AllowAnonymousReads { get; set; }

    /// <summary>
    /// Indicates if the drive allows data subscriptions to be configured.  It is an error
    /// for a drive to be marked OwnerOnly == true and AllowSubscriptions === true
    /// </summary>
    public bool AllowSubscriptions { get; set; }

    /// <summary>
    /// Specifies if the CDN may read this drive's payloads. Opt-in; see <see cref="StorageDriveDetails"/>.
    /// </summary>
    public bool AllowCdn { get; set; }

    /// <summary>
    /// Every payload written to this drive must carry client-computed hashes. See <see cref="StorageDriveDetails"/>.
    /// </summary>
    public bool RequirePayloadHashes { get; set; }

    /// <summary>
    /// Only the owner, the owner's apps and the server may list it. See <see cref="StorageDriveDetails"/>.
    /// </summary>
    public bool BlockEnumeration { get; set; }

    /// <summary>
    /// The app that owns this drive. Every drive has one (#1901); owner drives belong to the owner console.
    /// </summary>
    /// <remarks>
    /// <see cref="AppId"/>, <see cref="DriveSlug"/> and <see cref="DriveTypeSlug"/> are columns on the
    /// Drives table, not part of <see cref="StorageDriveDetails"/>.  They are deliberately kept out of
    /// detailsJson: <c>UNIQUE(identityId, AppId, DriveSlug)</c> constrains the columns, and a second copy
    /// in the blob could disagree with what the constraint is enforcing.  All three are NOT NULL
    /// (#1901); see <c>docs/security-model.md, Drive addressing</c>.
    /// </remarks>
    public Guid AppId { get; set; }

    /// <summary>
    /// The drive's portable name -- the segment a remote caller uses to address it
    /// (<c>/apps/{appSlug}/drives/{driveSlug}</c>).
    /// </summary>
    public OdinSlug DriveSlug { get; set; }

    /// <summary>
    /// Readable form of the drive's type, e.g. <c>channel</c>.  A category to filter on, not an address.
    /// </summary>
    public OdinSlug DriveTypeSlug { get; set; }

    /// <summary>
    /// The drive's write-only keypair -- an ECC-384 <c>EccFullKeyData</c> holding the public half in
    /// clear and the private half escrowed under this drive's own storage key.  Anyone with the public
    /// half can seal a deposit to the drive; only a holder of the storage key can unseal it, so
    /// deposit-collection custody is exactly existing read access (docs/security-model.md, Drive addressing).
    /// </summary>
    /// <remarks>
    /// A column, not part of <see cref="StorageDriveDetails"/>, for the same reason the addressing
    /// fields are: it is minted with the storage key in scope and has no business round-tripping
    /// through a blob that other writers rebuild.
    /// <para>
    /// Null on every drive that predates this and on any drive whose creation had no master key in
    /// scope.  The v14 -&gt; v15 migration backfills existing drives.
    /// </para>
    /// </remarks>
    public EccFullKeyData WriteOnlyKeyPair { get; set; }

    public Dictionary<string, string> Attributes { get; set; }

    public bool IsArchived { get; set; }
}