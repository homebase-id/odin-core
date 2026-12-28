using System;
using System.Text.Json.Serialization;
using Odin.Core.Identity;
using Odin.Core.Time;

namespace Odin.Services.Drives.DriveCore.Storage;

public class RecipientTransferHistory
{
    public TransferHistorySummary Summary { get; init; }
}

public class TransferHistorySummary
{
    public int TotalInOutbox { get; set; }
    public int TotalFailed { get; set; }
    public int TotalDelivered { get; set; }
    public int TotalReadByRecipient { get; set; }
}

public class RecipientTransferHistoryItem
{
    public OdinId Recipient { get; init; }
    
    public UnixTimeUtc LastUpdated { get; set; }

    /// <summary>
    /// Indicates the latest known status of a transfer as of the LastUpdated timestmp.  If null
    /// </summary>
    public LatestTransferStatus LatestTransferStatus { get; set; }

    /// <summary>
    /// Indicates if the item is still in the outbox and attempting to be sent
    /// </summary>
    public bool IsInOutbox { get; set; }

    /// <summary>
    /// If set, indicates the last version tag of this file that was sent to this recipient
    /// </summary>
    public Guid? LatestSuccessfullyDeliveredVersionTag { get; set; }

    /// <summary>
    /// The timestamp (Unix epoch milliseconds) when the recipient read the file, 0 if not read.
    /// </summary>
    [JsonIgnore]
    public long ReadByRecipientTimestampMs { get; set; }

    /// <summary>
    /// Indicates the recipient replied that the file was read (as called by the app)
    /// </summary>
    public bool IsReadByRecipient
    {
        get => ReadByRecipientTimestampMs > 0;
        set => ReadByRecipientTimestampMs = value ? 1 : 0;
    }
}

public enum LatestTransferStatus
{
    /// <summary>
    /// No value specified
    /// </summary>
    None = 0,

    /// <summary>
    /// Item was delivered to the recipient server
    /// </summary>
    Delivered = 10,

    /// <summary>
    /// Caller does not have access to the recipient server
    /// </summary>
    RecipientIdentityReturnedAccessDenied = 40,

    /// <summary>
    /// The local file cannot be sent due to it's settings or recipient's permissions
    /// </summary>
    SourceFileDoesNotAllowDistribution = 50,

    /// <summary>
    /// The item reached the max number of attempts to send it
    /// </summary>
    SendingServerTooManyAttempts = 55,

    /// <summary>
    /// The recipient server did not respond
    /// </summary>
    RecipientServerNotResponding = 70,

    /// <summary>
    /// Indicates the recipient server returned an http status 500
    /// </summary>
    RecipientIdentityReturnedServerError = 80,

    /// <summary>
    /// The recipient is out of storage (http 507) and asked to retry later. The item stays in the outbox and is
    /// delivered once the recipient has room; this is waiting, not failure (docs/hosting-plans.md).
    /// </summary>
    RecipientIdentityOutOfStorage = 85,

    // 90 to 99: the recipient's server didn't take it, and the outbox won't try again.  90 gives no reason; 91 and up each
    // give one the sender's client can act on.  The unused values are kept for further reasons.

    /// <summary>
    /// Indicates the recipient server detected a bad request from the sending server
    /// </summary>
    RecipientIdentityReturnedBadRequest = 90,

    /// <summary>
    /// The recipient refused a change to the file because its copy changed since the version the change named: re-read
    /// it and send the change again
    /// </summary>
    RecipientIdentityReturnedVersionTagMismatch = 91,

    /// <summary>
    /// The recipient refused the file's key header: malformed, or not one it takes there (a sealed one replacing another's,
    /// an update without a new IV)
    /// </summary>
    RecipientIdentityReturnedInvalidKeyHeader = 92,

    /// <summary>
    /// The recipient refused the file's key header because it is sealed to a public key that isn't its drive's: the
    /// drive's key changed since the sender fetched it, or the seal was made for another drive.  Fetch the drive's public
    /// key again, seal to it and send again, once: a second refusal is a failure.
    /// </summary>
    RecipientIdentityReturnedSealedToUnknownKey = 93,

    /// <summary>
    /// The file's key is not sealed for the recipient, so nothing was sent to them.  The recipient's server gave none of its
    /// public keys, which the file's key is sealed to (it didn't answer, and this server holds none from before), so the
    /// file was not queued for the recipient; or the file is on a zero-knowledge drive and came with no key header sealed
    /// for them (<see cref="ZkDriveFiles.AssertMayBeSent"/>); or a send to them still waited in the outbox when the file
    /// got a new key header, which the one it was queued with doesn't open.  Send the stored file to that recipient again
    /// later.
    /// </summary>
    RecipientKeysUnavailable = 94,

    /// <summary>
    /// The recipient has deleted their copy of the file, so a change of it, or the file sent again, was not written: the
    /// copy stays deleted.  Nothing to send again.  In the file's totals the recipient counts as delivered, not failed
    /// (<see cref="TransferHistorySummary"/>): only this status tells their delete.
    /// </summary>
    RecipientIdentityReturnedFileDeleted = 95,

    /// <summary>
    /// Something bad happened on the server
    /// </summary>
    UnknownServerError = 9999,
}
