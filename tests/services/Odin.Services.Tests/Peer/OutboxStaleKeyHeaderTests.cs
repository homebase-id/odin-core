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

    private static ServerFileHeader File(bool isEncrypted = true) => new()
    {
        FileMetadata = new FileMetadata { IsEncrypted = isEncrypted },
        EncryptedKeyHeader = KeyHeaderOf(EncryptionType.Aes, FilesIv)
    };

    private static EncryptedKeyHeader KeyHeaderOf(EncryptionType type, byte[] iv) =>
        new() { EncryptionVersion = 1, Type = type, Iv = iv, EncryptedAesKey = ByteArrayUtil.GetRndByteArray(48) };

    // A key header passed on as sent shows the file's IV: under another one it is for a version before.  A sealed one is
    // SealedForRecipientsTests'
    [TestCase(EncryptionType.Share, false, ExpectedResult = true)]
    [TestCase(EncryptionType.FileKey, false, ExpectedResult = true)]
    [TestCase(EncryptionType.Share, true, ExpectedResult = false)]
    [TestCase(EncryptionType.FileKey, true, ExpectedResult = false)]
    // One locked with the shared secret hides the file's IV, under one made for the locking: sent as before
    [TestCase(EncryptionType.Aes, false, ExpectedResult = false)]
    public bool AQueuedKeyHeaderIsForAVersionBefore(EncryptionType queued, bool underTheFilesIv)
    {
        var iv = underTheFilesIv ? (byte[])FilesIv.Clone() : ByteArrayUtil.GetRndByteArray(16);
        return OutboxWorkerBase.IsQueuedUnderAnotherIv(KeyHeaderOf(queued, iv), File());
    }

    [Test]
    public void AnUnencryptedFileHasNoKeyToGoStale()
    {
        // Though its send was queued while it was encrypted
        Assert.That(OutboxWorkerBase.IsQueuedUnderAnotherIv(KeyHeaderOf(EncryptionType.Sealed, ByteArrayUtil.GetRndByteArray(16)),
            File(isEncrypted: false)), Is.False);
    }

    [Test]
    public void AnItemWithNoKeyHeaderIsSentAsBefore()
    {
        Assert.That(OutboxWorkerBase.IsQueuedUnderAnotherIv(null, File()), Is.False);
    }
}
