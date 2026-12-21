#nullable enable
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using Odin.Core;
using Odin.Core.Cryptography.Crypto;
using Odin.Core.Exceptions;
using Odin.Hosting.Tests._Universal.DriveTests;
using Odin.Hosting.Tests.OwnerApi.ApiClient.Drive;
using Odin.Hosting.Tests.V2.Api;
using Odin.Hosting.UnifiedV2.Drive.Write;
using Odin.Services.Apps;
using Odin.Services.Authorization.Acl;
using Odin.Services.Drives;
using Odin.Services.Drives.DriveCore.Query;
using Odin.Services.Drives.DriveCore.Storage;
using Odin.Services.Drives.FileSystem.Base.Upload;
using Odin.Services.Peer.Encryption;
using Odin.Services.Peer.Outgoing.Drive;

namespace Odin.Hosting.Tests.V2.Peer;

/// <summary>
/// Payload hashes over peer (#1895, docs/payload-hashes.md rule 8): the stored bytes are identical on both
/// servers, so the hash travels unchanged, and the receiving server verifies storedHash and applies its own
/// drive's requirePayloadHashes.
/// </summary>
[TestFixture]
public class PayloadHashPeerTests : V2Fixture
{
    protected override string[] HostIdentities => [Identities.Frodo, Identities.Sam];

    [TestCase(HashTrailer.None)]
    [TestCase(HashTrailer.AfterPayload)]
    public async Task AnUnencryptedHashArrivesUnchanged(HashTrailer trailer)
    {
        var (frodo, sam, drive) = await ConnectAsync();

        var payload = SamplePayloadDefinitions.GetPayloadDefinition1().WithHash(ContentHashAlgorithm.Blake3);
        payload.HashTrailer = trailer;
        var sent = await SendUnencrypted(frodo, sam, drive, payload);

        await PeerFlow.DistributeAsync(frodo, sam, drive);

        var received = await ReceivedDescriptor(sam, drive, sent.GlobalTransitId!.Value, payload.Key);
        DriveAsserts.AssertSameHash(received?.Hash, payload.Hash);
    }

    [TestCase(HashTrailer.None)]
    [TestCase(HashTrailer.AfterPayload)]
    public async Task AnEncryptedHashArrivesUnchanged(HashTrailer trailer)
    {
        var (frodo, sam, drive) = await ConnectAsync();

        var (sent, payload) = await SendEncrypted(frodo, sam, drive, trailer);

        await PeerFlow.DistributeAsync(frodo, sam, drive);

        // Sam's server verified the ciphertext against storedHash on receipt; the opaque content hash came along as-is
        var received = await ReceivedDescriptor(sam, drive, sent.GlobalTransitId!.Value, payload.Key);
        DriveAsserts.AssertSameHash(received?.Hash, payload.Hash);
    }

    [Test]
    public async Task TheReceivingServerRejectsBytesThatDoNotMatchAndKeepsNothing()
    {
        var (frodo, sam, drive) = await ConnectAsync();

        var payload = SamplePayloadDefinitions.GetPayloadDefinition1().WithHash(ContentHashAlgorithm.Blake3);
        var sent = await SendUnencrypted(frodo, sam, drive, payload);

        await CorruptStoredPayload(frodo, drive, sent, payload.Key);

        await PeerFlow.DistributeAsync(frodo, sam, drive);

        await DriveAsserts.AssertTransferStatus(frodo, FileOf(sent, drive), sam.Identity, LatestTransferStatus.RecipientIdentityReturnedBadRequest);
        Assert.That(await ReceivedDescriptor(sam, drive, sent.GlobalTransitId!.Value, payload.Key), Is.Null);
        await AssertNoPayloadFilesAsync(sam, drive);
    }

    [Test]
    public async Task TheReceivingServerRejectsCorruptedEncryptedBytesAndKeepsNothing()
    {
        // A write-only grant on a non-anonymous drive gives Frodo no storage key on Sam's drive, so Sam's server
        // routes the encrypted file through the inbox, which streams payloads straight to long-term storage
        var (frodo, sam, drive) = await ConnectAsync(allowAnonymousReads: false);

        var (sent, payload) = await SendEncrypted(frodo, sam, drive);
        await CorruptStoredPayload(frodo, drive, sent, payload.Key);

        await PeerFlow.DistributeAsync(frodo, sam, drive);

        await DriveAsserts.AssertTransferStatus(frodo, FileOf(sent, drive), sam.Identity, LatestTransferStatus.RecipientIdentityReturnedBadRequest);
        Assert.That(await ReceivedDescriptor(sam, drive, sent.GlobalTransitId!.Value, payload.Key), Is.Null);
        await AssertNoPayloadFilesAsync(sam, drive);
    }

    [Test]
    public async Task TheReceivingDriveCanRequireHashes()
    {
        var (frodo, sam, drive) = await ConnectAsync();
        await sam.Admin.SetRequirePayloadHashes(drive, true);

        var unhashed = await SendUnencrypted(frodo, sam, drive, SamplePayloadDefinitions.GetPayloadDefinition1());
        var hashedPayload = SamplePayloadDefinitions.GetPayloadDefinition2().WithHash(ContentHashAlgorithm.Blake3);
        var hashed = await SendUnencrypted(frodo, sam, drive, hashedPayload);

        await PeerFlow.DistributeAsync(frodo, sam, drive);

        await DriveAsserts.AssertTransferStatus(frodo, FileOf(unhashed, drive), sam.Identity, LatestTransferStatus.RecipientIdentityReturnedBadRequest);
        await DriveAsserts.AssertTransferStatus(frodo, FileOf(hashed, drive), sam.Identity, LatestTransferStatus.Delivered);

        var received = await ReceivedDescriptor(sam, drive, hashed.GlobalTransitId!.Value, hashedPayload.Key);
        DriveAsserts.AssertSameHash(received?.Hash, hashedPayload.Hash);
    }

    [Test]
    public async Task ADeferredHashArrivesOverAWriteOverPeer()
    {
        // files/send: the sender keeps no copy, so the upload is staged on its transient drive and sent from there
        var (frodo, sam, drive) = await ConnectAsync();

        var payload = SamplePayloadDefinitions.GetPayloadDefinition1().WithHash(ContentHashAlgorithm.Blake3);
        payload.HashTrailer = HashTrailer.AfterPayload;
        var send = await WriteOverPeer(frodo, sam, drive, payload);
        Assert.That(send.IsSuccessStatusCode, Is.True, $"actual {send.StatusCode}: {send.Error?.Content}");

        await PeerFlow.DistributeAsync(frodo, sam, drive);

        var received = await ReceivedDescriptor(sam, drive, send.Content!.RemoteGlobalTransitIdFileIdentifier.GlobalTransitId, payload.Key);
        DriveAsserts.AssertSameHash(received?.Hash, payload.Hash);
    }

    /// <summary>
    /// A drive that requires hashes (Filesync's) takes a member's new file sent with deferred hashes (#1936): the sender's
    /// server stores the real values from the part after the bytes, and sends those on, not the placeholders
    /// </summary>
    [Test]
    public async Task ADeferredHashArrivesOverAWriteOverPeerToADriveThatRequiresHashes()
    {
        var (frodo, sam, drive) = await ConnectAsync();
        await sam.Admin.SetRequirePayloadHashes(drive, true);

        var payload = SamplePayloadDefinitions.GetPayloadDefinition1().WithHash(ContentHashAlgorithm.Blake3);
        payload.HashTrailer = HashTrailer.AfterPayload;
        var send = await WriteOverPeer(frodo, sam, drive, payload);
        Assert.That(send.IsSuccessStatusCode, Is.True, $"actual {send.StatusCode}: {send.Error?.Content}");

        await PeerFlow.DistributeAsync(frodo, sam, drive);

        var received = await ReceivedDescriptor(sam, drive, send.Content!.RemoteGlobalTransitIdFileIdentifier.GlobalTransitId, payload.Key);
        DriveAsserts.AssertSameHash(received?.Hash, payload.Hash);
    }

    /// <summary>
    /// As above, for a member's update of that file (append or overwrite), sent with deferred hashes: the recipient's
    /// requirement is met, and the real values are stored
    /// </summary>
    [Test]
    public async Task ADeferredHashArrivesInAPeerUpdateToADriveThatRequiresHashes()
    {
        var (frodo, sam, drive) = await ConnectAsync();
        await sam.Admin.SetRequirePayloadHashes(drive, true);

        var first = SamplePayloadDefinitions.GetPayloadDefinition1().WithHash(ContentHashAlgorithm.Blake3);
        var send = await WriteOverPeer(frodo, sam, drive, first);
        Assert.That(send.IsSuccessStatusCode, Is.True, $"actual {send.StatusCode}: {send.Error?.Content}");
        await PeerFlow.DistributeAsync(frodo, sam, drive);
        var globalTransitId = send.Content!.RemoteGlobalTransitIdFileIdentifier.GlobalTransitId;

        var added = SamplePayloadDefinitions.GetPayloadDefinition2().WithHash(ContentHashAlgorithm.Blake3);
        added.HashTrailer = HashTrailer.AfterPayload;
        var update = await UpdateOverPeer(frodo, sam, drive, globalTransitId, added);
        Assert.That(update.IsSuccessStatusCode, Is.True, $"actual {update.StatusCode}: {update.Error?.Content}");

        await PeerFlow.DistributeAsync(frodo, sam, drive);

        DriveAsserts.AssertSameHash((await ReceivedDescriptor(sam, drive, globalTransitId, added.Key))?.Hash, added.Hash);
        DriveAsserts.AssertSameHash((await ReceivedDescriptor(sam, drive, globalTransitId, first.Key))?.Hash, first.Hash);
    }

    /// <summary>The requirement covers a member's update too: one whose payload has no hash is refused, and nothing is stored</summary>
    [Test]
    public async Task APeerUpdateWithoutAHashIsRefusedByADriveThatRequiresHashes()
    {
        var (frodo, sam, drive) = await ConnectAsync();
        await sam.Admin.SetRequirePayloadHashes(drive, true);

        var first = SamplePayloadDefinitions.GetPayloadDefinition1().WithHash(ContentHashAlgorithm.Blake3);
        var send = await WriteOverPeer(frodo, sam, drive, first);
        Assert.That(send.IsSuccessStatusCode, Is.True, $"actual {send.StatusCode}: {send.Error?.Content}");
        await PeerFlow.DistributeAsync(frodo, sam, drive);
        var globalTransitId = send.Content!.RemoteGlobalTransitIdFileIdentifier.GlobalTransitId;

        var unhashed = SamplePayloadDefinitions.GetPayloadDefinition2();
        var update = await UpdateOverPeer(frodo, sam, drive, globalTransitId, unhashed);
        Assert.That(update.IsSuccessStatusCode, Is.True, $"its own server takes it: actual {update.StatusCode}: {update.Error?.Content}");

        await PeerFlow.DistributeAsync(frodo, sam, drive);

        var stored = await StoredFile(sam, drive, globalTransitId);
        Assert.That(stored.FileMetadata.Payloads.Select(p => p.Key).ToList(), Is.EqualTo(new[] { first.Key }), "the update didn't land");
    }

    [Test]
    public async Task AWriteOverPeerWithoutThePayloadHashPartIsRejected()
    {
        var (frodo, sam, drive) = await ConnectAsync();

        var payload = SamplePayloadDefinitions.GetPayloadDefinition1().WithHash(ContentHashAlgorithm.Blake3);
        payload.HashTrailer = HashTrailer.Missing;

        DriveAsserts.AssertRejected(await WriteOverPeer(frodo, sam, drive, payload), OdinClientErrorCode.PayloadHashMissing);
    }

    //
    // Helpers
    //

    private async Task<(OwnerSession frodo, OwnerSession sam, TargetDrive drive)> ConnectAsync(bool allowAnonymousReads = true)
    {
        var frodo = await LoginAsOwner(Identities.Frodo);
        var sam = await LoginAsOwner(Identities.Sam);
        var drive = await PeerFlow.CreatePeerDriveAsync(frodo, sam, DrivePermission.Write, "payload hashes",
            allowAnonymousReads: allowAnonymousReads);
        return (frodo, sam, drive);
    }

    /// <summary>
    /// Corrupts the sender's stored copy after its server accepted it, so the bytes the recipient's server receives no
    /// longer match storedHash. The outbox only runs when drained, so nothing has been sent yet.
    /// </summary>
    private async Task CorruptStoredPayload(OwnerSession sender, TargetDrive drive, CreateFileResult sent, string key)
    {
        var storedPath = await StoredPayloadPathAsync(sender, drive, sent.FileId, key);
        var bytes = await File.ReadAllBytesAsync(storedPath);
        bytes[0] ^= 0xFF;
        await File.WriteAllBytesAsync(storedPath, bytes);
    }

    /// <summary>
    /// Sends an encrypted file with one hashed payload: storedHash over the ciphertext, contentHash over the plaintext
    /// encrypted with the file key under the derived IV
    /// </summary>
    private static async Task<(CreateFileResult sent, TestPayloadDefinition payload)> SendEncrypted(OwnerSession frodo,
        OwnerSession sam, TargetDrive drive, HashTrailer hashTrailer = HashTrailer.None)
    {
        var keyHeader = KeyHeader.NewRandom16();
        var payload = SamplePayloadDefinitions.GetPayloadDefinition1();
        payload.Iv = ByteArrayUtil.GetRndByteArray(16);
        var ciphertext = new KeyHeader { Iv = payload.Iv, AesKey = new SensitiveByteArray(keyHeader.AesKey.GetKey()) }
            .EncryptDataAes(payload.Content);
        payload.WithEncryptedHash(ciphertext, keyHeader.AesKey.GetKey(), ContentHashAlgorithm.Blake3);
        payload.HashTrailer = hashTrailer;

        var metadata = SampleMetadataData.CreateWithContent(fileType: 100, "encrypted app content", AccessControlList.Connected);
        metadata.AllowDistribution = true;
        var (response, _, _, _) = await frodo.Drives.Writer.CreateEncryptedFile(drive.Alias, metadata,
            new TransitOptions { Recipients = [sam.Identity] },
            new UploadManifest { PayloadDescriptors = [payload.ToPayloadDescriptor()] }, [payload],
            keyHeader: keyHeader);
        Assert.That(response.IsSuccessStatusCode, Is.True, $"actual {response.StatusCode}");
        return (response.Content!, payload);
    }

    private static Task<Refit.ApiResponse<TransitResult>> WriteOverPeer(OwnerSession frodo, OwnerSession sam, TargetDrive drive,
        TestPayloadDefinition payload) =>
        frodo.Drives.PeerWriter.SendUnencryptedFileOverPeer(sam.Identity, drive,
            SampleMetadataData.Create(fileType: 100, acl: AccessControlList.Connected, allowDistribution: true), [payload],
            new UploadManifest { PayloadDescriptors = [payload.ToPayloadDescriptor()] });

    /// <summary>Frodo's update of his file on Sam's drive, adding <paramref name="payload"/></summary>
    private static Task<Refit.ApiResponse<UpdateFileResult>> UpdateOverPeer(OwnerSession frodo, OwnerSession sam, TargetDrive drive,
        System.Guid globalTransitId, TestPayloadDefinition payload) =>
        frodo.Drives.Writer.UpdatePeerFileByGlobalTransitId(sam.Identity, drive.Alias, globalTransitId,
            new FileUpdateInstructionSetV2
            {
                TransferIv = ByteArrayUtil.GetRndByteArray(16),
                Manifest = new UploadManifest { PayloadDescriptors = [payload.ToPayloadDescriptor(PayloadUpdateOperationType.AppendOrOverwrite)] }
            }, SampleMetadataData.Create(fileType: 100, acl: AccessControlList.Connected, allowDistribution: true), [payload]);

    private static ExternalFileIdentifier FileOf(CreateFileResult result, TargetDrive drive) =>
        new() { FileId = result.FileId, TargetDrive = drive };

    private static async Task<CreateFileResult> SendUnencrypted(OwnerSession frodo, OwnerSession sam, TargetDrive drive,
        TestPayloadDefinition payload)
    {
        var metadata = SampleMetadataData.Create(fileType: 100, acl: AccessControlList.Connected);
        metadata.AllowDistribution = true;

        var response = await frodo.Drives.Writer.CreateNewUnencryptedFile(drive.Alias, metadata,
            new UploadManifest { PayloadDescriptors = [payload.ToPayloadDescriptor()] }, [payload],
            new TransitOptions { Recipients = [sam.Identity] });
        Assert.That(response.IsSuccessStatusCode, Is.True, $"actual {response.StatusCode}");
        return response.Content!;
    }

    private static async Task<PayloadDescriptor?> ReceivedDescriptor(OwnerSession sam, TargetDrive drive,
        System.Guid globalTransitId, string key) =>
        (await StoredFile(sam, drive, globalTransitId, orNone: true))?.FileMetadata.Payloads.SingleOrDefault(p => p.Key == key);

    private static async Task<SharedSecretEncryptedFileHeader?> StoredFile(OwnerSession sam, TargetDrive drive,
        System.Guid globalTransitId, bool orNone = false)
    {
        var query = await sam.Drives.Reader.GetBatchAsync(drive.Alias, new QueryBatchRequest
        {
            QueryParams = new FileQueryParamsV1 { GlobalTransitId = [globalTransitId] },
            ResultOptionsRequest = new QueryBatchResultOptionsRequest { MaxRecords = 10, IncludeMetadataHeader = true }
        });
        Assert.That(query.IsSuccessStatusCode, Is.True, $"Sam query failed: {query.StatusCode}");
        var file = query.Content!.SearchResults.SingleOrDefault();
        Assert.That(orNone || file != null, $"Sam has no file {globalTransitId}");
        return file;
    }
}
