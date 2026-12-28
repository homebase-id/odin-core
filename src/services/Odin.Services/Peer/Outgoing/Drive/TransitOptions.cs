using System;
using System.Collections.Generic;
using Odin.Services.Drives;
using Odin.Services.Drives.DriveCore.Storage;
using Odin.Services.Peer.Encryption;

namespace Odin.Services.Peer.Outgoing.Drive
{
    /// <summary>
    /// Specifies what to do with a file when it is uploaded
    /// </summary>
    public class TransitOptions
    {
        /// <summary>
        /// If true, the file is hard-deleted when all recipients have received the file.
        /// </summary>
        public bool IsTransient { get; set; }

        /// <summary>
        /// List of identities that should receive this file 
        /// </summary>
        public List<string> Recipients { get; set; }

        /// <summary>
        /// When true, transfer history will not be tracked for this file.
        /// </summary>
        public bool DisableTransferHistory { get; set; }

        public bool UseAppNotification { get; set; }

        public AppNotificationOptions AppNotificationOptions { get; set; }

        // public SendContents SendContents { get; set; }

        /// <summary>
        /// If set, the target drive will be this one instead of that from the file
        /// </summary>
        public TargetDrive RemoteTargetDrive { get; set; }

        /// <summary>
        /// If set, the recipient will receive this in the file's metadata instead of that in the file
        /// </summary>
        //TODO: hack - This is a hack in place for alpha to support transit direct send
        public Guid? OverrideRemoteGlobalTransitId { get; set; }

        /// <summary>
        /// Sets the fileId on which this file depends when sending over peer
        /// </summary>
        public Guid? OutboxDependencyFileId { get; set; }

        public OutboxPriority Priority { get; set; } = OutboxPriority.Low;

        /// <summary>
        /// The file's key sealed for its recipients by the sender's client, for all of them or for some: the recipient's
        /// domain name, in lower case, and the key header sealed to the public key of their drive the file goes to
        /// (<see cref="EncryptionType.Sealed"/>), under the IV of the file's own key header.  Each recipient named here is
        /// sent theirs as it came, in place of the file's key locked for them by this server, which locks it for the others
        /// where it can; where it can't, the file isn't queued for them, and its transfer history says so
        /// (<see cref="ZkDriveFiles.AssertMayBeSent"/>).
        /// </summary>
        public Dictionary<string, EncryptedKeyHeader> RecipientKeyHeaders { get; set; }

        /// <summary>
        /// These options as an outbox item keeps them: without the recipient list and the recipients' key headers.  An item
        /// is for one recipient, which it names itself, with that recipient's key header in its instruction set, and its
        /// worker reads no one else's; a copy of either in every item would grow with the square of the recipients.  A
        /// shallow copy, which every item of a send shares: the notification options, with their own recipient list, are
        /// the caller's.
        /// </summary>
        public TransitOptions ForOutboxItem()
        {
            var kept = (TransitOptions)MemberwiseClone();
            kept.Recipients = null;
            kept.RecipientKeyHeaders = null;
            return kept;
        }
    }
    
    [Flags]
    public enum OutboxPriority
    {
        High,
        Medium,
        Low
    }
    
    [Flags]
    public enum SendContents
    {
        Header = 1,
        Payload = 2,
        All = Header | Payload
    }
}