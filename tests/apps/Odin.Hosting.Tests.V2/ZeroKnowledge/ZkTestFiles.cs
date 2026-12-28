#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Net;
using Odin.Core;
using Odin.Core.Identity;
using Odin.Core.Serialization;
using Odin.Hosting.Tests._Universal.DriveTests;
using Odin.Hosting.Tests._V2.ApiClient;
using Odin.Hosting.Tests.V2.Api;
using Odin.Hosting.Tests.V2.Peer;
using Odin.Hosting.UnifiedV2.Drive.Write;
using Odin.Services.Apps;
using Odin.Services.Authorization.Acl;
using Odin.Services.Contacts;
using Odin.Services.Drives;
using Odin.Services.Drives.Shares;
using Odin.Services.Drives.DriveCore.Query;
using Odin.Services.Drives.FileSystem.Base.Update;
using Odin.Services.Drives.FileSystem.Base.Upload;
using Odin.Services.Drives.DriveCore.Storage;
using Odin.Services.Peer.Encryption;
using Odin.Services.Peer.Incoming.Drive.Query;
using Odin.Services.Peer.Outgoing.Drive;
using NUnit.Framework;
using Odin.Hosting.Tests.OwnerApi.ApiClient.Drive;
using Odin.Services.Apps.Platform;

namespace Odin.Hosting.Tests.V2.ZeroKnowledge;

/// <summary>
/// Files as the zero-knowledge drive tests write, send and look them up: on the Shard Recovery drive unless a test names
/// another.
/// </summary>
internal static class ZkTestFiles
{
    public static readonly TargetDrive Drive = RecoveryApp.ShardRecoveryDrive;

    public static UploadFileMetadata Metadata(Guid uniqueId, string content, Guid? versionTag = null, int fileType = 100)
    {
        var metadata = SampleMetadataData.CreateWithContent(fileType, content, AccessControlList.OwnerOnly);
        metadata.AppData.UniqueId = uniqueId;
        metadata.VersionTag = versionTag;
        return metadata;
    }

    /// <summary>As <see cref="Metadata"/>, for a file that may be sent.</summary>
    public static UploadFileMetadata SendableMetadata(Guid uniqueId, string content)
    {
        var metadata = Metadata(uniqueId, content);
        metadata.AllowDistribution = true;
        return metadata;
    }

    /// <summary>
    /// <paramref name="sender"/>'s encrypted file sent to <paramref name="recipient"/>'s <paramref name="drive"/>, with no
    /// key header sealed by a client: the sender's server locks its key for them.  The outbox isn't drained.  Under
    /// <paramref name="fileKey"/> when given, for a test that updates the file after.
    /// </summary>
    public static async Task<CreateFileResult> UploadEncryptedForAsync(OwnerSession sender, OwnerSession recipient, TargetDrive drive,
        Guid uniqueId, string content, KeyHeader? fileKey = null)
    {
        var (upload, _, _, _) = await sender.Drives.Writer.CreateEncryptedFile(drive.Alias, SendableMetadata(uniqueId, content),
            new TransitOptions { Recipients = [recipient.Identity.DomainName] }, null, null, keyHeader: fileKey ?? KeyHeader.NewRandom16());
        Assert.That(upload.StatusCode, Is.EqualTo(HttpStatusCode.OK), upload.Error?.Content);
        return upload.Content!;
    }

    public static QueryBatchRequest QueryFor(Guid uniqueId) => new()
    {
        QueryParams = new FileQueryParamsV1 { ClientUniqueIdAtLeastOne = [uniqueId] },
        ResultOptionsRequest = new QueryBatchResultOptionsRequest { MaxRecords = 10, IncludeMetadataHeader = true }
    };

    /// <summary>The header of <paramref name="caller"/>'s file with <paramref name="uniqueId"/>, which must be found.</summary>
    public static async Task<SharedSecretEncryptedFileHeader> HeaderByUniqueIdAsync(IV2Caller caller, Guid uniqueId, TargetDrive? drive = null)
    {
        var read = await caller.Drives.Reader.GetFileHeaderByUniqueIdAsync(uniqueId, (drive ?? Drive).Alias);
        Assert.That(read.StatusCode, Is.EqualTo(HttpStatusCode.OK), read.Error?.Content);
        return read.Content!;
    }

    /// <summary>The same file key with a new IV, as an encrypted update needs.</summary>
    public static KeyHeader WithNewIv(KeyHeader fileKey) => new() { Iv = ByteArrayUtil.GetRndByteArray(16), AesKey = fileKey.AesKey };

    /// <summary>
    /// An update whose <paramref name="content"/> is encrypted under <paramref name="keyHeader"/>, with <paramref name="locked"/> as
    /// its key header, or the client's default: locked with its shared secret.  With <paramref name="sealedFor"/>, sent on to
    /// those recipients, each under the key header sealed for them; with <paramref name="recipients"/> alone, under one the
    /// server locks.
    /// </summary>
    public static Task<Refit.ApiResponse<UpdateFileResult>> UpdateAsync(OwnerSession owner, Guid fileId, Guid uniqueId,
        KeyHeader keyHeader, EncryptedKeyHeader? locked, Guid versionTag, List<OdinId>? recipients = null, TargetDrive? drive = null,
        Dictionary<string, EncryptedKeyHeader>? sealedFor = null, string content = "updated", TestPayloadDefinition? addPayload = null)
    {
        List<TestPayloadDefinition> payloads = addPayload == null ? [] : [addPayload];
        var metadata = Metadata(uniqueId, content, versionTag);
        metadata.AppData.Content = keyHeader.EncryptDataAes(metadata.AppData.Content.ToUtf8ByteArray()).ToBase64();
        metadata.IsEncrypted = true;
        metadata.AllowDistribution = sealedFor != null || recipients != null;
        var sharedSecret = owner.SharedSecret;
        locked ??= EncryptedKeyHeader.EncryptKeyHeaderAes(keyHeader, keyHeader.Iv, ref sharedSecret);

        return owner.Drives.Writer.UpdateFileByFileId((drive ?? Drive).Alias, fileId, new FileUpdateInstructionSetV2
        {
            Locale = UpdateLocale.Local,
            TransferIv = ByteArrayUtil.GetRndByteArray(16),
            Manifest = new UploadManifest
            {
                PayloadDescriptors = payloads.Select(p => p.ToPayloadDescriptor(PayloadUpdateOperationType.AppendOrOverwrite)).ToList()
            },
            Recipients = recipients ?? sealedFor?.Keys.Select(name => (OdinId)name).ToList(),
            RecipientKeyHeaders = sealedFor
        }, metadata, payloads, locked);
    }

    /// <summary>
    /// <paramref name="sender"/> (an owner, or an app of <paramref name="sendersOwner"/>'s) writes a deposit to the transient
    /// drive and sends it to <paramref name="recipient"/>'s <paramref name="remoteDrive"/>, the Shard Recovery drive unless
    /// named.  Sending it again names <paramref name="versionTag"/>, the one the recipient's copy has (docs/file-access.md,
    /// "Changing a file you sent").  Under <paramref name="fileKey"/> when given, which shares sent with it lock; with the
    /// <paramref name="globalTransitId"/> the sender picked, when given, which they may be bound to; with a push
    /// <paramref name="notification"/> for the recipient, when given.
    /// </summary>
    public static async Task<(KeyHeader FileKey, EncryptedKeyHeader Sealed)> SendDepositAsync(IV2Caller sender,
        OwnerSession sendersOwner, OwnerSession recipient, string publicKeyJwk, Guid uniqueId, string content,
        TestPayloadDefinition? payload = null, TargetDrive? remoteDrive = null, Guid? groupId = null, List<ShareRequest>? shares = null,
        int fileType = 100, Guid? versionTag = null, KeyHeader? fileKey = null, Guid? globalTransitId = null,
        AppNotificationOptions? notification = null)
    {
        fileKey ??= KeyHeader.NewRandom16();
        var sealedKeyHeader = EncryptedKeyHeader.SealedTo(fileKey, publicKeyJwk);
        var metadata = Metadata(uniqueId, content, versionTag, fileType);
        metadata.AppData.GroupId = groupId;
        UploadManifest? manifest = null;
        if (payload != null)
        {
            payload.Iv = ByteArrayUtil.GetRndByteArray(16);
            manifest = new UploadManifest { PayloadDescriptors = [payload.ToPayloadDescriptor()] };
        }

        await SendFromTransientAsync(sender, sendersOwner, recipient, remoteDrive ?? Drive, metadata, manifest, payload == null ? null : [payload],
            fileKey, sealedKeyHeader, shares, globalTransitId, notification);
        return (fileKey, sealedKeyHeader);
    }

    /// <summary>
    /// <paramref name="sender"/>'s ordinary encrypted file, locked with their shared secret on their transient drive, sent to
    /// <paramref name="recipient"/>'s <paramref name="drive"/>, under <paramref name="fileKey"/> or a new one.  Sending it
    /// again names <paramref name="versionTag"/>, the one the recipient's copy has.  Returns the file key.
    /// </summary>
    public static async Task<KeyHeader> SendUnsealedAsync(OwnerSession sender, OwnerSession recipient, TargetDrive drive, Guid uniqueId,
        string content, KeyHeader? fileKey = null, Guid? versionTag = null)
    {
        fileKey ??= KeyHeader.NewRandom16();
        await SendFromTransientAsync(sender, sender, recipient, drive, Metadata(uniqueId, content, versionTag), null, null, fileKey,
            null, null, null, null);
        return fileKey;
    }

    /// <summary>A new Server Share drive of <paramref name="owner"/>'s, marked as a community channel when asked.</summary>
    public static async Task<TargetDrive> CreateServerShareDriveAsync(OwnerSession owner, bool communityChannel = false)
    {
        var drive = TargetDrive.NewTargetDrive();
        var create = await owner.Admin.CreateDrive(drive, $"{owner.Identity}'s shared", allowAnonymousReads: false,
            allowSubscriptions: communityChannel, attributes: communityChannel ? DriveSpec.CollabAttributes : null);
        Assert.That(create.StatusCode, Is.EqualTo(HttpStatusCode.OK), create.Error?.Content);
        return drive;
    }

    /// <summary>
    /// Connects <paramref name="sender"/> and <paramref name="recipient"/> with no circle of the test's: the Chat circle,
    /// granted on connect, is what lets a connection write to the Chat drive.  Returns that drive's write-only public key
    /// on <paramref name="recipient"/>'s identity, as <paramref name="sender"/>'s client fetches it to seal a message.
    /// </summary>
    public static async Task<string> ConnectForChatAsync(OwnerSession sender, OwnerSession recipient)
    {
        await PeerFlow.ConnectAsync(sender, recipient);
        var chatDrive = ChatApp.Definition.Drives.Single(d => d.TargetDrive == ChatApp.ChatDrive);
        var key = await PeerDrivePublicKeyAsync(sender, recipient.Identity, ChatApp.Definition.AppSlug, chatDrive.DriveSlug);
        Assert.That((key.SharingModel, key.IsZeroKnowledge, key.CallerMayWrite), Is.EqualTo((DriveSharingModel.Collaborative, false, true)),
            "the Chat drive is Server Share, and a connection may write to it");
        return key.PublicKeyJwk;
    }

    /// <summary>
    /// The write-only public key of <paramref name="owner"/>'s <c>/apps/{appSlug}/drives/{driveSlug}</c>, as
    /// <paramref name="asker"/>'s client fetches it through their own server.
    /// </summary>
    public static async Task<DrivePublicKeyResponse> PeerDrivePublicKeyAsync(OwnerSession asker, OdinId owner, OdinSlug appSlug,
        OdinSlug driveSlug)
    {
        var (client, sharedSecret) = asker.NewAdminHttpClient();
        var response = await RefitCreator.RestServiceFor<IPeerAppDriveHttpClientApiV2>(client, sharedSecret)
            .GetDriveWriteOnlyPublicKey(owner.DomainName, appSlug.ToString(), driveSlug.ToString());
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), response.Error?.Content);
        return response.Content!;
    }

    /// <summary>Has <paramref name="owner"/>'s server ask <paramref name="of"/> for its keys again, as a contact sync does.</summary>
    public static async Task SyncContactAsync(OwnerSession owner, OdinId of)
    {
        var sync = await new V2ContactsClient(owner.Identity, owner.Factory).SyncAsync(of.DomainName);
        Assert.That(sync.StatusCode, Is.EqualTo(HttpStatusCode.Accepted), sync.Error?.Content);
    }

    /// <summary>The keys <paramref name="owner"/>'s server keeps of <paramref name="of"/>, from its keys file, which must be there.</summary>
    public static async Task<StoredKeys> KeysFileAsync(OwnerSession owner, OdinId of)
    {
        var payload = await owner.Drives.Reader.GetPayloadByUniqueIdAsync(ContactKeysService.ToKeysUniqueId(of),
            ContactsApp.ContactDrive.Alias, ContactKeysService.KeysPayloadKey);
        Assert.That(payload.IsSuccessStatusCode, Is.True, $"reading the keys file's payload: {payload.StatusCode}");
        var json = await payload.Content!.ReadAsStringAsync();
        Assert.That(json, Does.Not.Contain("versionTag"), "the version tag is the file's, not in its payload");
        return OdinSystemSerializer.Deserialize<StoredKeys>(json)!;
    }

    /// <summary>The content of <paramref name="header"/>, as its owner's client opens it with their shared secret.</summary>
    public static string ContentAsOwner(OwnerSession owner, SharedSecretEncryptedFileHeader header) =>
        ContentWith(owner.SharedSecret, header);

    /// <summary>The content of <paramref name="header"/>, as the client it was read for opens it with its shared secret.</summary>
    public static string ContentWith(SensitiveByteArray sharedSecret, SharedSecretEncryptedFileHeader header)
    {
        return header.SharedSecretEncryptedKeyHeader.DecryptAesToKeyHeader(ref sharedSecret)
            .Decrypt(header.FileMetadata.AppData.Content.FromBase64()).ToStringFromUtf8Bytes();
    }

    private static async Task SendFromTransientAsync(IV2Caller sender, OwnerSession sendersOwner, OwnerSession recipient,
        TargetDrive drive, UploadFileMetadata metadata, UploadManifest? manifest, List<TestPayloadDefinition>? payloads, KeyHeader fileKey,
        EncryptedKeyHeader? lockedKeyHeader, List<ShareRequest>? shares, Guid? globalTransitId, AppNotificationOptions? notification)
    {
        metadata.AllowDistribution = true;
        var (upload, _, _, _) = await sender.Drives.Writer.CreateEncryptedFile(SystemDriveConstants.TransientTempDrive.Alias, metadata,
            new TransitOptions
            {
                IsTransient = true,
                Recipients = [recipient.Identity.DomainName],
                RemoteTargetDrive = drive,
                UseAppNotification = notification != null,
                AppNotificationOptions = notification
            }, manifest, payloads, keyHeader: fileKey, lockedKeyHeader: lockedKeyHeader, shares: shares, globalTransitId: globalTransitId);
        Assert.That(upload.StatusCode, Is.EqualTo(HttpStatusCode.OK), upload.Error?.Content);
        await sendersOwner.Sync.DrainOutboxAsync();
    }
}
