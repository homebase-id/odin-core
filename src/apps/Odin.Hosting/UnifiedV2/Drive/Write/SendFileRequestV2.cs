using System.Collections.Generic;
using Odin.Services.Peer;
using Odin.Services.Peer.Encryption;
using Odin.Services.Peer.Outgoing.Drive;

namespace Odin.Hosting.UnifiedV2.Drive.Write;

/// <summary>
/// Who a file already on the drive is sent to, as the write that stored it names them
/// (<see cref="TransitOptions"/>): again to a recipient whose server refused it, or to one it was not sent to.
/// </summary>
public class SendFileRequestV2
{
    public List<string> Recipients { get; init; }

    /// <summary>The file's key sealed for each recipient, as <see cref="TransitOptions.RecipientKeyHeaders"/>.</summary>
    public Dictionary<string, EncryptedKeyHeader> RecipientKeyHeaders { get; init; }

    public bool UseAppNotification { get; init; }

    public AppNotificationOptions AppNotificationOptions { get; init; }

    public TransitOptions ToTransitOptions() => new()
    {
        Recipients = Recipients,
        RecipientKeyHeaders = RecipientKeyHeaders,
        UseAppNotification = UseAppNotification,
        AppNotificationOptions = AppNotificationOptions
    };
}

public class SendFileResultV2
{
    /// <summary>Whether each recipient's send was queued; how it then went is in the file's transfer history.</summary>
    public Dictionary<string, TransferStatus> RecipientStatus { get; init; }
}
