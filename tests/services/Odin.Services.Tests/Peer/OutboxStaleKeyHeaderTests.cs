using NUnit.Framework;
using Odin.Core;
using Odin.Services.Drives.DriveCore.Storage;
using Odin.Services.Peer.Encryption;
using Odin.Services.Peer.Outgoing.Drive.Transfer.Outbox;

namespace Odin.Services.Tests.Peer;

/// <summary>
/// Which queued sends the outbox gives up on because the file has a new key header since
/// (<see cref="OutboxWorkerBase.IsQueuedUnderAnotherIv"/>, #2420).
/// </summary>
public class OutboxStaleKeyHeaderTests
{
    private static readonly byte[] FilesIv = ByteArrayUtil.GetRndByteArray(16);

    private static ServerFileHeader File(bool isEncrypted = true, EncryptionType type = EncryptionType.Aes) => new()
    {
        FileMetadata = new FileMetadata { IsEncrypted = isEncrypted },
        EncryptedKeyHeader = Queued(type, FilesIv)
    };

    private static EncryptedKeyHeader Queued(EncryptionType type, byte[] iv) =>
        new() { EncryptionVersion = 1, Type = type, Iv = iv, EncryptedAesKey = ByteArrayUtil.GetRndByteArray(48) };

    [TestCase(EncryptionType.Sealed)]
    [TestCase(EncryptionType.Share)]
    [TestCase(EncryptionType.FileKey)]
    public void AKeyHeaderPassedOnAsSentUnderAnotherIvIsForAVersionBefore(EncryptionType type)
    {
        Assert.That(OutboxWorkerBase.IsQueuedUnderAnotherIv(Queued(type, ByteArrayUtil.GetRndByteArray(16)), File()), Is.True);
    }

    [TestCase(EncryptionType.Sealed)]
    [TestCase(EncryptionType.Share)]
    [TestCase(EncryptionType.FileKey)]
    public void OneUnderTheFilesIvIsSent(EncryptionType type)
    {
        Assert.That(OutboxWorkerBase.IsQueuedUnderAnotherIv(Queued(type, (byte[])FilesIv.Clone()), File()), Is.False,
            "the file's own key header, locked by the server");
        Assert.That(OutboxWorkerBase.IsQueuedUnderAnotherIv(Queued(type, (byte[])FilesIv.Clone()), File(type: EncryptionType.ZkDrive)), Is.False,
            "the file's own key header, locked by a client");
    }

    [Test]
    public void OneLockedWithTheSharedSecretHidesTheFilesIvAndIsSentAsBefore()
    {
        // Its IV is one made for the locking, never the file's
        Assert.That(OutboxWorkerBase.IsQueuedUnderAnotherIv(Queued(EncryptionType.Aes, ByteArrayUtil.GetRndByteArray(16)), File()), Is.False);
    }

    [Test]
    public void AnUnencryptedFileHasNoKeyToGoStale()
    {
        // Queued while the file was encrypted, or with the empty key header an unencrypted file is queued with
        Assert.That(OutboxWorkerBase.IsQueuedUnderAnotherIv(Queued(EncryptionType.Sealed, ByteArrayUtil.GetRndByteArray(16)),
            File(isEncrypted: false)), Is.False);
        Assert.That(OutboxWorkerBase.IsQueuedUnderAnotherIv(EncryptedKeyHeader.Empty(), File(isEncrypted: false)), Is.False);
    }

    [Test]
    public void AnItemWithNoKeyHeaderIsSentAsBefore()
    {
        Assert.That(OutboxWorkerBase.IsQueuedUnderAnotherIv(null, File()), Is.False);
    }
}
