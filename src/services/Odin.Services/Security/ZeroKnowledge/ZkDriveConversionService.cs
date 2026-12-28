#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Odin.Core;
using Odin.Core.Cryptography.Data;
using Odin.Core.Exceptions;
using Odin.Core.Serialization;
using Odin.Core.Storage.Cache;
using Odin.Core.Storage.Database.Identity;
using Odin.Core.Storage.Database.Identity.Table;
using Odin.Services.AppNotifications.WebSocket;
using Odin.Services.Authorization.Apps;
using Odin.Services.Base;
using Odin.Services.Apps;
using Odin.Services.Apps.Platform;
using Odin.Services.Drives;
using Odin.Services.Drives.Management;
using Odin.Services.Membership.Connections;
using Odin.Services.Membership.Connections.Requests;
using Odin.Services.Peer.Encryption;

namespace Odin.Services.Security.ZeroKnowledge;

/// <summary>
/// Converts a drive to zero knowledge while it keeps its key (docs/zero-knowledge-drive-api-plan.md, step 3): the owner's
/// browser re-locks the drive key with the zero-knowledge master key, and the server drops every copy it could open.
/// No file is re-encrypted.  An app changes only the drives it owns, never a system drive: it asks with its own token
/// (<see cref="RequestConversionAsync"/>), and the owner's browser converts with the ticket it got.  Without a ticket,
/// only the pre-installed apps' drives defined zero knowledge convert, as older identities catch up (Michael: until the
/// apps ask).  A core app's drive never converts here, with a ticket or without: an older identity's Chat drive stays
/// Server Share though a new identity's is made Private (#2418).
/// </summary>
/// <remarks>
/// The trade, accepted: the server opened the key every time it served the drive before, so a key leaked then still
/// opens the drive's files.  Conversion gives "the server can't open it from now on" (zero-knowledge-drives.md, "Risk we
/// accept").
/// </remarks>
public class ZkDriveConversionService(
    ILogger<ZkDriveConversionService> logger,
    DriveManager driveManager,
    IAppRegistrationService appRegistrationService,
    CircleNetworkService circleNetworkService,
    CircleNetworkRequestService circleNetworkRequestService,
    TableDriveMainIndexCached driveMainIndex,
    OdinContextCache contextCache,
    AppNotificationDispatcher notificationDispatcher,
    IdentityDatabase db,
    ITenantLevel2Cache<ZkDriveConversionService> tickets)
{
    /// <summary>How long a ticket waits for the owner's browser: the owner logs in and confirms in that time</summary>
    public static readonly TimeSpan TicketLifetime = TimeSpan.FromMinutes(10);

    /// <summary>
    /// An app asks for a drive it owns to become zero knowledge: a ticket, which the
    /// owner's browser converts the drive with once the owner confirms.  Only the drive's own app may ask
    /// (OdinSecurityException otherwise, before anything of the drive is told), and only for a drive that may convert to
    /// that model (<see cref="AssertConvertible"/>).  A drive the app just made, whose owner's key copy the owner's next
    /// login makes, may ask: that login is the one the ticket sends the owner to.
    /// </summary>
    public async Task<Guid> RequestConversionAsync(DriveConversionRequest request, IOdinContext odinContext)
    {
        var appId = CallingApp.Id(odinContext, "Only an app asks to make its drive zero knowledge");
        request.Validate();

        // A missing drive is refused as another's: the answer tells an app nothing of drives it doesn't own
        var drive = await driveManager.GetDriveAsync(request.DriveId);
        if (drive == null || !CallingApp.Owns(drive.AppId, appId))
        {
            throw new OdinSecurityException($"Drive {request.DriveId} isn't the app's own");
        }

        AssertConvertible(drive);
        DriveSettings.AssertFit(request.SharingModel, drive.OwnerOnly, false, false, false, drive.Attributes);

        // One ticket a drive, the latest: asking again replaces it, so an app can't fill the cache
        var ticket = Guid.NewGuid();
        await tickets.SetAsync(drive.Id.ToString(),
            new DriveConversionTicket { Ticket = ticket, SharingModel = request.SharingModel, AppId = appId }, TicketLifetime);
        return ticket;
    }

    /// <summary>
    /// The key of a drive about to be converted, for the browser to re-lock: the server's last look at it.  The owner's
    /// context holds it, opened with the master key, and the response travels under the owner's shared secret.
    /// </summary>
    public async Task<string> GetDriveKeyForConversionAsync(Guid driveId, Guid? ticket, IOdinContext odinContext)
    {
        odinContext.Caller.AssertHasMasterKey();
        await GetConvertibleDriveAsync(driveId);
        await AssertAskedForAsync(driveId, ticket, sharingModel: null);

        var key = odinContext.PermissionsContext.GetDriveStorageKey(driveId);
        return key.GetKey().ToBase64();
    }

    /// <summary>
    /// Converts the drive in one transaction: the drive row (the browser's copy of the key, no master-key copy, a new
    /// write-only key pair), each granted app's copy of the key locked with its zero-knowledge key, no key left on any
    /// grant, and every encrypted file's key header relabelled from <c>aes</c> to <c>zkDrive</c>, a deposit's opened first.
    /// </summary>
    public async Task ConvertDriveKeepingKeyAsync(ZkConvertDriveKeepingKeyRequest request, IOdinContext odinContext)
    {
        odinContext.Caller.AssertHasMasterKey();
        request.Validate();

        var writeOnlyPublicKey = DriveWriteOnlyKey.FromPublicKeyJwk(request.WriteOnlyPublicKeyJwk);

        // Before the transaction: the ticket may be read from another node's cache, which the write shouldn't wait for
        await AssertAskedForAsync(request.DriveId, request.Ticket, request.SharingModel);

        int relabelled;
        StorageDrive drive;
        await using (var tx = await db.BeginStackedTransactionAsync())
        {
            // In the transaction, which reads past the drive cache: a second conversion at once finds it converted
            drive = await GetConvertibleDriveAsync(request.DriveId);
            AssertLockedWithTheDriveKey(request, odinContext.PermissionsContext.GetDriveStorageKey(drive.Id));

            await driveManager.ApplyZeroKnowledgeKeysKeepingKeyAsync(drive.Id, request.SharingModel,
                request.ZkMasterKeyEncryptedStorageKey, writeOnlyPublicKey, request.ZkStorageKeyEncryptedWriteOnlyPrivateKey,
                odinContext);

            await appRegistrationService.SetZkAppKeysForConversionAsync(drive.Id, request.Apps, odinContext);
            await circleNetworkService.RemoveStorageKeyFromAllGrantsAsync(drive.Id, odinContext);
            await circleNetworkRequestService.RemoveStorageKeyFromSentRequestsAsync(drive.Id, odinContext);

            // Last, so a file written meanwhile has the least time to miss it.  The drive in hand still has the write-only
            // key pair its deposits were sealed to: the drive row was written from a copy read from the table
            relabelled = await RelabelKeyHeadersAsync(drive, odinContext);

            // Cached contexts carry grants with the key, and the apps' contexts no copies yet; so does every open
            // socket's, kept from when it authenticated
            tx.AddPostCommitAction(() => contextCache.ResetAsync());
            tx.AddPostCommitAction(() => notificationDispatcher.PublishDriveKeysChangedAsync(drive.Id));
            if (request.Ticket is { } used)
            {
                tx.AddPostCommitAction(() => tickets.RemoveAsync(drive.Id.ToString()).AsTask());
            }

            tx.Commit();
        }

        logger.LogInformation("Drive {driveId} is now zero knowledge and kept its key; {count} key headers relabelled zkDrive",
            drive.Id, relabelled);
    }

    /// <summary>
    /// Every file whose key header the server locked with this drive's key becomes <c>zkDrive</c>: version 1 of
    /// <c>zkDrive</c> is the same 48 bytes as <c>aes</c> under the drive key (EncryptedKeyHeader), so only the type changes
    /// and nothing is opened.  The version tag and <c>modified</c> don't move, so no client resyncs.  A header is
    /// relabelled when it has the shape every <c>zkDrive</c> header must (<see cref="EncryptedKeyHeader.HasZkDriveShape"/>):
    /// an unencrypted file's empty key header (a zero IV) stays <c>aes</c>; a deleted file's tombstone keeps its real key
    /// header, and is relabelled with the rest.  A deposit the server took for the drive (a Server Share drive opens them,
    /// <see cref="Deposits"/>) is opened with the write-only key pair it was sealed to, which <paramref name="drive"/> still
    /// holds, and relabelled with the rest: left sealed, it would be sealed to a private key no one holds any more.  A write-only private
    /// key that doesn't open fails the conversion, which can't be undone; a deposit whose seal doesn't open to its file key
    /// (a sender's junk) stays as it is.  A file written meanwhile fails the conversion, which the owner retries.
    /// </summary>
    private async Task<int> RelabelKeyHeadersAsync(StorageDrive drive, IOdinContext odinContext)
    {
        var keyHeaders = (await driveMainIndex.GetKeyHeadersByDriveIdAsync(drive.Id))
            .Select(r => (r.FileId, r.VersionTag, KeyHeader: OdinSystemSerializer.Deserialize<EncryptedKeyHeader>(r.EncryptedKeyHeader)))
            .ToList();
        Dictionary<Guid, EncryptedKeyHeader> opened;
        try
        {
            opened = Deposits.OpenedOnServerShare(drive, keyHeaders.Select(k => (k.FileId, k.KeyHeader)), odinContext)
                .ToDictionary(o => o.Item, o => o.KeyHeader);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            throw new OdinSystemException($"Drive {drive.Id}'s deposits can't be opened, so it isn't converted: they would be lost", e);
        }

        var relabelled = new List<(Guid, Guid, string)>();
        foreach (var (fileId, versionTag, stored) in keyHeaders)
        {
            var keyHeader = opened.GetValueOrDefault(fileId) ?? stored;
            if (keyHeader is not { Type: EncryptionType.Aes } || !keyHeader.HasZkDriveShape())
            {
                continue;
            }

            keyHeader.Type = EncryptionType.ZkDrive;
            relabelled.Add((fileId, versionTag, OdinSystemSerializer.Serialize(keyHeader)));
        }

        var moved = await driveMainIndex.UpdateEncryptedKeyHeadersAsync(drive.Id, relabelled);
        if (moved.Count > 0)
        {
            throw new OdinClientException($"{moved.Count} file(s) on drive {drive.Id} changed during the conversion; try again",
                OdinClientErrorCode.VersionTagMismatch);
        }

        return relabelled.Count;
    }

    /// <summary>
    /// The server's last check before a conversion with no way back: the browser locked the new write-only private key
    /// with the drive key it was handed, which the server still holds, and it is the private half of the new public
    /// key.  A browser that locked another key would leave the drive unreadable.  The copies locked with the
    /// zero-knowledge master key and the apps' keys can't be checked: the server opens neither.
    /// </summary>
    private static void AssertLockedWithTheDriveKey(ZkConvertDriveKeepingKeyRequest request, SensitiveByteArray driveKey)
    {
        byte[]? privateKeyPkcs8 = null;
        try
        {
            var locked = request.ZkStorageKeyEncryptedWriteOnlyPrivateKey.FromBase64();
            privateKeyPkcs8 = Odin.Core.Cryptography.Crypto.AesGcm.Decrypt(locked[12..], driveKey, locked[..12]);
            using var ecdh = ECDiffieHellman.Create();
            ecdh.ImportPkcs8PrivateKey(privateKeyPkcs8, out _);
            var point = ecdh.ExportParameters(false).Q;
            if (ByteArrayUtil.Combine([0x04], point.X!, point.Y!).SequenceEqual(ZkSeal.RawPublicKey(request.WriteOnlyPublicKeyJwk)))
            {
                return;
            }
        }
        catch (CryptographicException)
        {
            // falls through to the refusal
        }
        finally
        {
            // The server holds the drive key until this conversion commits, but no copy of the write-only key
            if (privateKeyPkcs8 != null)
            {
                CryptographicOperations.ZeroMemory(privateKeyPkcs8);
            }
        }

        throw new OdinClientException("The new write-only key isn't locked with the drive's key", OdinClientErrorCode.ArgumentError);
    }

    /// <summary>
    /// A drive that exists, is not yet zero knowledge, and may become so.  Not a system drive: one the server makes at setup
    /// and uses with its own key (the feed, contacts, home, profile, the outgoing sends, Shard Recovery, which
    /// converts by its own path at login), nor any other drive of a core app: an older identity's Chat drive, which the
    /// server made at setup, stays Server Share (#2418).  The pre-installed apps' drives defined zero knowledge (Vault,
    /// Email, Filesync, Photos, Location) convert, as an older identity's catch up.  Nor a drive whose master-key copy
    /// isn't made yet, nor a community channel, whose posts the server re-locks.
    /// </summary>
    private async Task<StorageDrive> GetConvertibleDriveAsync(Guid driveId)
    {
        var drive = (await driveManager.GetDriveAsync(driveId, failIfInvalid: true))!; // never null: it throws instead
        AssertConvertible(drive);
        if (drive.AwaitsOwnerKeyCopy)
        {
            throw new OdinClientException($"Drive {driveId} has no owner's copy of its key yet: it converts once the owner is next present",
                OdinClientErrorCode.DriveCannotBeConverted);
        }

        return drive;
    }

    /// <summary>Whether <paramref name="drive"/> is one that may become zero knowledge, whatever its key copies.</summary>
    private static void AssertConvertible(StorageDrive drive)
    {
        var driveId = drive.Id;

        if (drive.IsZeroKnowledge)
        {
            throw new OdinClientException($"Drive {driveId} is already zero knowledge", OdinClientErrorCode.DriveCannotBeConverted);
        }

        // A core app's drive whatever its definition says now: Chat's is Private for a new identity, and an older
        // identity's isn't converted until that is designed (#2418)
        if (Reserved.IsCoreAppDrive(driveId) || (Reserved.SystemDriveSharingModel(driveId) is { } model && !model.IsZeroKnowledgeDrive()))
        {
            throw new OdinClientException($"Drive {driveId} is a system drive, which the server uses with its own key",
                OdinClientErrorCode.DriveCannotBeConverted);
        }

        if (BuiltInDriveAttributes.IsCollaborativeChannelIn(drive.Attributes))
        {
            throw new OdinClientException($"Drive {driveId} is a community channel, whose posts the server re-locks",
                OdinClientErrorCode.DriveCannotBeConverted);
        }
    }

    /// <summary>
    /// Whether <paramref name="driveId"/>'s own app asked for it (<see cref="RequestConversionAsync"/>), as the ticket says,
    /// for <paramref name="sharingModel"/> when given.  Without a ticket, or with one expired, only a built-in drive defined
    /// zero knowledge, and only in the model its definition gives it.  (A core app's drive is refused either way, by
    /// <see cref="AssertConvertible"/>.)
    /// </summary>
    private async Task AssertAskedForAsync(Guid driveId, Guid? ticket, DriveSharingModel? sharingModel)
    {
        if (ticket is { } id)
        {
            var asked = await tickets.TryGetAsync<DriveConversionTicket>(driveId.ToString());
            if (asked.HasValue && asked.Value.Ticket == id)
            {
                // Still the app that asked: the owner may have given the drive to another app since
                var drive = await driveManager.GetDriveAsync(driveId);
                if (drive?.AppId != asked.Value.AppId ||
                    (sharingModel != null && asked.Value.SharingModel != sharingModel))
                {
                    throw new OdinClientException($"Conversion ticket {id} is for another model, or another app's drive",
                        OdinClientErrorCode.DriveCannotBeConverted);
                }

                return;
            }
        }

        if (Reserved.SystemDriveSharingModel(driveId) is not { } defined || !defined.IsZeroKnowledgeDrive())
        {
            throw new OdinClientException(ticket == null
                    ? $"Drive {driveId} converts only when its own app asks (a conversion ticket)"
                    : $"Conversion ticket {ticket} expired: the app asks again",
                OdinClientErrorCode.DriveCannotBeConverted);
        }

        if (sharingModel != null && sharingModel != defined)
        {
            throw new OdinClientException($"Drive {driveId} is {defined} by its definition, not {sharingModel}",
                OdinClientErrorCode.DriveCannotBeConverted);
        }
    }
}

/// <summary>An app's request that its drive become zero knowledge, as <see cref="ZkDriveConversionService"/> keeps it.</summary>
public sealed class DriveConversionTicket
{
    public Guid Ticket { get; init; }
    public DriveSharingModel SharingModel { get; init; }
    public Guid AppId { get; init; }
}

/// <summary>A drive the calling app owns, by its alias, and the zero-knowledge model it asks for.</summary>
public class DriveConversionRequest
{
    public Guid DriveId { get; set; }
    public DriveSharingModel SharingModel { get; set; }

    public void Validate()
    {
        if (!SharingModel.IsZeroKnowledgeDrive())
        {
            throw new OdinClientException($"{SharingModel} isn't zero knowledge", OdinClientErrorCode.ArgumentError);
        }
    }
}

public class DriveConversionRequestResponse
{
    public Guid Ticket { get; set; }
    public int ExpiresInSeconds { get; set; }
}

/// <summary>What the browser made to convert a drive that keeps its key (docs/zero-knowledge-drive-api-plan.md, 3.3).</summary>
public sealed class ZkConvertDriveKeepingKeyRequest
{
    public Guid DriveId { get; set; }

    /// <summary>What the drive becomes, as the app that asked for the upgrade wants it: Private or SelectiveShare.</summary>
    public DriveSharingModel SharingModel { get; set; }

    /// <summary>The drive's existing key, locked with the zero-knowledge master key.</summary>
    public string ZkMasterKeyEncryptedStorageKey { get; set; } = "";

    /// <summary>The new write-only public key, as the browser exports ECC public keys.</summary>
    public string WriteOnlyPublicKeyJwk { get; set; } = "";

    /// <summary>The new write-only private key (PKCS8), locked with the drive key.</summary>
    public string ZkStorageKeyEncryptedWriteOnlyPrivateKey { get; set; } = "";

    /// <summary>Each app granted the drive: its copy of the drive key, and its zero-knowledge key where it had none.</summary>
    public List<ZkAppKeysRequest> Apps { get; set; } = [];

    /// <summary>The ticket the drive's own app got for this conversion; none for a built-in drive defined zero knowledge.</summary>
    public Guid? Ticket { get; set; }

    public void Validate()
    {
        if (DriveId == Guid.Empty)
        {
            throw new OdinClientException("A drive id is required", OdinClientErrorCode.ArgumentError);
        }

        if (!SharingModel.IsZeroKnowledgeDrive())
        {
            throw new OdinClientException($"{nameof(SharingModel)} is Private or SelectiveShare", OdinClientErrorCode.ArgumentError);
        }

        // The limits are the Drives columns'
        ZkBlob.AssertLocked(ZkMasterKeyEncryptedStorageKey, nameof(ZkMasterKeyEncryptedStorageKey), maxLength: 1024);
        ZkBlob.AssertLocked(ZkStorageKeyEncryptedWriteOnlyPrivateKey, nameof(ZkStorageKeyEncryptedWriteOnlyPrivateKey), maxLength: 4096);
        ZkBlob.AssertPublicKey(WriteOnlyPublicKeyJwk, nameof(WriteOnlyPublicKeyJwk));
        if (Apps == null)
        {
            throw new OdinClientException($"{nameof(Apps)} is required (empty for none)", OdinClientErrorCode.ArgumentError);
        }

        foreach (var app in Apps)
        {
            if (app == null)
            {
                throw new OdinClientException($"{nameof(Apps)} holds an empty entry", OdinClientErrorCode.ArgumentError);
            }

            app.Validate();
        }

        if (Apps.Select(a => a.AppId).Distinct().Count() != Apps.Count)
        {
            throw new OdinClientException("Each app appears once", OdinClientErrorCode.ArgumentError);
        }
    }
}
