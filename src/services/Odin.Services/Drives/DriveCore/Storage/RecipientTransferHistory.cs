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

    // 90 to 99: the recipient's server refused it, and sending the same again won't help.  90 says no more; each value
    // above it says why, for a refusal the sender's client can fix and then send again.  The unused ones are kept for
    // further reasons.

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
    /// an update without a new IV).  One sealed to a key its drive doesn't hold is
    /// <see cref="RecipientIdentityReturnedSealedToUnknownKey"/>.
    /// </summary>
    RecipientIdentityReturnedInvalidKeyHeader = 92,

    /// <summary>
    /// The recipient refused the file's key header because it is sealed to a public key its drive doesn't hold: the drive's
    /// key changed since the sender fetched it.  Fetch the drive's public key again, seal to it and send again.
    /// </summary>
    RecipientIdentityReturnedSealedToUnknownKey = 93,

    /// <summary>
    /// Something bad happened on the server
    /// </summary>
    UnknownServerError = 9999,
}
