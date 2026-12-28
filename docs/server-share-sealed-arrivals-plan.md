# A Server Share drive accepts and converts sealed files: plan

Status: step 1 built 2026-11-06 on branch `server-share-sealed-arrivals` (#2077, not merged). Step 1b, with a fix for an
unsealed change over a copy still sealed, built 2026-11-07 (not merged). Step 2, a client sealing a file for each
recipient, is a design for review; step 3 is tabled. Step 3 is at the end, only so the others are seen in their place. Words follow [terminology.md](terminology.md),
keys [owner-keys.md](owner-keys.md). **(V)** read in the code (file named), **(I)** inferred.

Since 2026-12-24 a sealed file waits while the drive's inbox holds anything, where this plan says it is written at once
([zero-knowledge-drives.md](zero-knowledge-drives.md), "Server Share").

## Why

A Server Share drive (`DriveSharingModel.Collaborative`) keeps an inbox for a peer's encrypted files: a peer who may
write the drive but not read it doesn't hold the drive key, and the server can lock the file's key with the drive key
only while a caller holding it is online, so the file waits in the inbox until then
(`PeerDirectWrites.CanWriteAtOnceAsync`, `StorageDrive.HasInbox`) **(V)**. The inbox is the part of peer writes that keeps
costing: a second path for every arrival, with its own ordering, retries and draining.

A zero-knowledge drive has no inbox: a peer seals the file's key header to the drive's write-only public key (a
deposit), and it is written at once (`StorageDrive.HasInbox`) **(V)**.
This plan gives a Server Share drive the same way in, and has the server do what an owner device does on a
zero-knowledge drive: open the deposit and lock its file key with the drive key.

Step 1 changes no existing flow. Senders keep sending as they do; the inbox stays. It adds a second way in that no
sender uses yet, except clients that already seal (chat-kmp's `lockKeyHeader(sealedTo = …)`) **(V)**.

## What exists

- **Every Server Share drive has a write-only key pair** whose private half the server can open: it is minted with the
  drive's storage key and escrowed under it (`DriveWriteOnlyKey.CreateKeyPair(storageKey)`, `DriveManager.cs:486`;
  `StorageDrive.WriteOnlyKeyPair`) **(V)**. Drives from before it were backfilled by the v14 → v15 migration, except any
  created with no master key in scope, which have none (`StorageDriveData.WriteOnlyKeyPair` remarks) **(V)**.
- **Its public key is served** to peers, and senders cache it (`PeerDriveQueryService.GetDriveWriteOnlyPublicKeyAsync`,
  `PeerDriveKeyCacheTests`) **(V)**.
- **A sealed arrival already skips the inbox** on any drive (`CanWriteAtOnceAsync`) **(V)**, but a Server Share drive refuses
  it: only a zero-knowledge drive or the transient drive holds a deposit (`StorageDrive.CanHoldDeposits`,
  `Deposits.AssertCanHold`, `DepositNeedsZeroKnowledgeDrive`) **(V)**.
- **The key-header-only write** that keeps the version tag and `modified`, guarded by the version tag
  (`TableDriveMainIndex.UpdateEncryptedKeyHeaderAsync`, used by a drive's conversion and the transform) **(V)**.
- **Serving a file:** a client-locked key header is returned as stored; any other encrypted file's key header is opened
  with the drive key and re-locked with the caller's shared secret (`DriveFileUtility.CreateClientFileHeader`) **(V)**.
- **Not there:** the server never opens a sealed value. `ZkSeal` seals (`ZkSeal.Seal`) and reads a seal's key id; the
  open (P-384 ECDH, HKDF, AES-GCM) is only in the clients and the tests' `ZkBrowser.Unseal` **(V)**.

## What step 1 builds

1. **The server opens a seal.** `ZkSeal.Open(sealedValue, privateKey)`, the counterpart of `ZkSeal.Seal`, checked
   against the existing golden vector (`ClientLockedKeyHeaderVectorTests`: the sealed value opens to its IV and key).
2. **A Server Share drive takes a deposit.** `CanHoldDeposits` holds for it too, and every drive that takes deposits
   takes their payloads (`Deposits.MayCarryPayloads`), the Private drive included: a peer's file has its content. The peer write path then writes it at once, as on a zero-knowledge drive.
   - Not on a drive marked as a community channel, and standard files only (no sealed comments).
   - Only sealed to the drive's current write-only key (`ZkDriveFiles.AssertSealedToItsKey`, as today), and refused on
     a drive with no write-only key pair.
3. **The server converts it** on a read (decision 1): open the drive's write-only private key with the drive key, open
   the seal, lock the file key with the drive key as an ordinary `aes` key header under the same IV, and write only the
   key header, at the version tag read. Version tag, `modified`, content, ACL and the sender's record of their last
   write stay, so the sender may still change or delete it (decision 3).
4. **Reading a deposit not yet converted:** opened for a reader whose request carries the drive key (decision 2).
5. **Tests**, V2, beside `KeyHeaderTransformTests`:
   - a peer's sealed file on a Server Share drive is written at once, with no inbox item;
   - it is converted, and its version tag and `updated` don't move;
   - a reader holding the drive key gets the file opened, before and after conversion;
   - a seal to another key, a drive with no write-only key, and a community channel are refused;
   - the sender may still delete it after conversion.
6. **Docs:** zero-knowledge-drives.md and file-access.md, present tense, once built.

## Decisions (the user's, 2026-11-06)

**One set of deposit rules for every drive that takes deposits** (Server Share, Private, Private Share), so the same
code serves all three; the drive's model decides only who converts and what a reader gets:

| Same on every drive that takes deposits | By the drive's model |
|---|---|
| sealed to the drive's current write-only key (`ZkDriveFiles.AssertSealedToItsKey`) | **who converts:** the server on Server Share; a key-holding client on a zero-knowledge drive (the transform) |
| payloads allowed: the Private drive's "a deposit is a header only" goes too (`Deposits.MayCarryPayloads`) | **what a reader gets before conversion:** on Server Share, opened by the server for any reader whose request carries the drive key; on a zero-knowledge drive, as stored |
| standard files only: no sealed comments (a Private Share member's comment is `fileKey`, not sealed) | |
| no deposit on a drive marked as a community channel (a zero-knowledge drive can't be one) | |
| conversion keeps the version tag and `modified` | |

1. **When the server converts:** on a read whose request carries the drive key, inside that request: where a read by id
   or a write loads the header (`DriveStorageServiceBase.ReadForCallerAsync`) and where a query filters what the caller
   sees (`DriveQueryServiceBase.FilterVisibleAsync`). No background pass: finding sealed files needs a scan (the key
   header's type is no column), and since a reader gets an unconverted file opened anyway (decision 2), a file nobody
   reads loses nothing by staying sealed. A pass can come later (a per-drive "converted up to" cursor in the key-value
   table) if sealed files pile up.
2. **Before conversion** a reader holding the drive key gets the file opened, re-locked with their shared secret as for
   any file. Clients never see the sealed form on a Server Share drive.
3. **A sender's sealed update over a converted file** was refused in step 1, on every drive, as on a zero-knowledge
   drive (`ZkDriveFiles.AssertMayReplace`). Step 1b relaxes it for every drive alike.

## Step 1b: a sender's sealed update replaces a converted key header (built)

A sealed key header may replace a converted one (`zkDrive`, or the server's own `aes` on Server Share) **while the
file's record of the sender's last write is current**: a conversion doesn't move the version tag, so the update is still
the sender changing their own file, and their new seal opens to whatever key their new content uses. The file is sealed
again and converted again. Someone else's write in between (the owner's edit, under a key of their own) moves the version
tag, after which the sender's change is refused as today (`SentFileChanges`) **(V)**, so a sealed key header never
replaces another writer's. One rule for every drive; it settles "a sender's edit after the transform"
(zero-knowledge-drive-api-plan.md). Rejected: keeping the converted key header and dropping the seal, which only works
if the sender kept the same file key (the server can't check that) and leans on key header version 1's weakness (#2024).

Built:
- **Step 1b** as above, in `ZkDriveFiles.AssertMayReplace`: the record of the sender's last write must name the writer
  and still have the file's version tag (`SendersWrite.UnchangedSinceLastWriteBy`, the peer change rules' own). A
  matching version tag alone isn't enough, or a sender could replace the owner's key header after the owner's edit. The
  writer must be the file's original sender too, or a member who last edited the owner's shared file on a Private Share
  drive could replace its key. The writer is the sender a change is marked as theirs, wherever it is written, or a peer
  writing as their change arrives; never a local caller, nor whoever drains an inbox (`ZkDriveFiles.WriterIn`).
- **A sealed update over a converted key header** must rotate its IV, which both key headers show, as over any
  client-locked one; its AES key isn't compared, since the server can't open the seal, and keeping the file key is the
  sender's, as on their first write (`ZkDriveFiles.AssertFitsUpdate`, `DriveStorageServiceBase`).
- **An unsealed change over a copy still sealed** (the same sender sending the old way) makes the stored deposit the
  server's own first, where the request can open it, as a read would (`PeerFileWriter`); before, it was refused as a
  key header a zero-knowledge drive doesn't take.

Tests: `ServerShareDepositTests` (`ASendersUnsealedChangeOfTheirDepositNoOneReadLands`,
`ASendersSealedUpdateOfTheirConvertedCopyLandsUnderANewIv`, `ASendersUnsealedUpdateOfTheirStillSealedCopyLands`,
`ASendersDeleteLandsAfterTheConversion`, `ASendersSealedChangeAfterTheConversionLandsUntilSomeoneElseChangesTheFile`),
`KeyHeaderTransformTests.ASendersSealedChangeAfterTheTransformLandsUntilTheOwnerChangesIt`, `ZkDriveFilesReplaceTests`.

## Built (step 1), and where it differs

- `ZkSeal.Open`, checked by `ServerShareDepositTests` against what `ZkSeal.Seal` makes; the write-only private key is
  opened per call (`EccFullKeyData.OpenPrivateKey`), never kept on the cached drive.
- `StorageDrive.CanHoldDeposits` and `ServerOpensDeposits` (one property, asked both where a deposit arrives and where
  it is converted): a Server Share drive with a write-only key pair that isn't a community channel. A
  channel drive with followers takes deposits: only its owner's posts are sent on (`FeedDriveDistributionRouter.ShouldDistribute`:
  "if the file was received from another identity, do not redistribute", unless a community channel) **(V)**. **And
  never the Shard Recovery drive** before it is zero knowledge: its shards must stay sealed (`StorageDrive.ShardsStaySealed`,
  shared with the transform; #2075).
- No rule refuses a deposit's payloads: every drive that takes a deposit takes its payloads, and a drive that takes none
  refuses the sealed key header itself (`ZkDriveFiles.AssertDriveTakes`), new or an update. `Deposits.AssertCanHold`
  refuses a sealed comment on every drive.
- A local caller holding the drive key is refused a sealed upload, as on a zero-knowledge drive: a key holder writes a
  key header for the server to lock (`ZkDriveFiles.OpenForWrite`).
- A delete and the TTL jobs don't convert: they load the file with `includeExpired`, and `ReadForCallerAsync` converts
  only without it. The single V2 delete loads it as a write, which converts. A sealed key header on a Server Share drive
  reaches whoever holds the drive's storage key (`ZkDriveFiles.VisibleTo`, from the code review: without it an app was
  refused a delete of a deposit no read had converted, and a tombstone of one never reached an app).
- Converting the drive to a zero-knowledge one (Vault, Filesync, Email) opens its deposits inside the conversion, with
  the write-only key pair they were sealed to, and relabels them with the rest; a private key that doesn't open fails
  the conversion (from the code review).
- A tombstone has no content, so a Server Share deposit's sealed one goes out with an empty key header, as any other.
- Accepted (the user's): a read converting a deposit while the drive is converted to zero knowledge can write its `aes`
  key header over the relabelled one. Nobody converts a drive and reads it at once.
- `Deposits.ConvertedOnServerShare` (one file) and `DriveStorageServiceBase.ConvertDepositsAsync` (the write, from
  `ReadForCallerAsync` and `DriveQueryServiceBase.FilterVisibleAsync`, before the read rule); socket events open a deposit
  per device the same way, unwritten (`DriveEventMessage`).
- From the code review: the server opens a deposit it took before the drive was marked as a community channel (only new
  deposits are refused there); a seal that doesn't open to exactly the file's IV and key is logged and left sealed, never
  a failed read; a file that moved on between read and write is still served opened; conversion skips expired files; a socket event opens a deposit once for every device holding the drive key, and a
  device whose open fails retries it.
- Sending a deposit on converts it first: `SendFile` loads the header through `GetServerFileHeader`, which is
  `ReadForCallerAsync` **(V)**.
- Not converted: the loads that go straight to storage (a reaction, transfer history, a TTL job, the member-write guard)
  open no key header **(V)**. The one that does is a community channel's distribution
  (`FeedDriveDistributionRouter.DistributeToCollaborativeChannelMembers`), which opens the key header of the header the
  change event carries, and throws on a sealed one: only for a deposit taken before the drive was marked as a community
  channel (I: not tested). Opening a deposit in the server's one opener, `DriveFileUtility.OpenWithStorageKey`, would
  cover it and any later caller (a step 2 candidate).
- One open-and-save already exists: conversion and its save happen where headers are loaded for a caller
  (`ConvertDepositsAsync`, from `ReadForCallerAsync` and `FilterVisibleAsync`), which opens the drive key and the
  write-only private key once per batch. `DriveFileUtility.OpenWithStorageKey` is the one opener of a stored key header,
  static and called while responses are built and inside writes; it holds no drive and no storage, so it doesn't save.

## Races

None loses data; the worst case is the server converting a file again.
- **A read while converting:** clients never see the sealed form (decision 2): the server opens it for any reader
  holding the drive key, so a client reading before, during or after the conversion gets the same key header.
- **A write lands between the conversion's read and its write:** the conversion writes only at the version tag it read,
  so it skips the file, which is converted on a later pass.
- **A full header write that read the file before the conversion:** the version tag hasn't moved, so its guard passes
  and it writes the sealed key header back over the converted one (as for the transform, zero-knowledge-drives.md). The
  file is still readable, and the server converts it again.

## Considered and rejected

- **Leaving deposits sealed for clients to convert**, as on a zero-knowledge drive. There the clients convert because
  only they hold the drive key; on a Server Share drive the server is the key holder, and:
  - no client can open the seal: the write-only private key is escrowed under the drive key on the server
    (`DriveWriteOnlyKey.CreateKeyPair`); only a zero-knowledge drive hands clients a copy **(V)**. Giving it out is new
    key distribution;
  - readers (members, guests, apps) get key headers the server re-locks to their shared secret, and a client-locked one
    is returned as stored (`DriveFileUtility.CreateClientFileHeader`) **(V)**: they would see a file they can't open;
  - what the server shares breaks until someone converts it: community channels and feeds re-lock and send on
    (`FeedDriveDistributionRouter`) **(V)**;
  - the conversion's target is the server's own `aes` key header, so every client, odin-js included, would need a second
    conversion endpoint that hands the file key back under its shared secret.
- **Opening the seal on every read and never storing the conversion:** no write inside a read, but one ECDH per read
  forever, and the server still needs `ZkSeal.Open`. Converting once is cheaper and leaves the drive as it is today.

## Open

- **Generic drive subscriptions** (to come, beyond today's "follow a channel drive": notification only, header copy, …):
  a subscription type that sends a *peer's* file on needs its key when it distributes. It either converts a deposit
  first, as a read does, in a context carrying the drive key, or its drive takes no deposits, as a community channel.

- Whether a Server Share drive with no write-only key pair exists in production, and whether to mint one for it
  (it needs the drive key in scope, as the v14 → v15 migration did).
- What the conversion costs a read under decision 1 (a): one ECDH per sealed file, once.

## Step 2: a client seals a file for each recipient (design, for review)

Decided 2026-11-07 (the user's): the client seals, one key header per recipient, and passes them with the upload; the
server passes each on unopened. Available from Server Share and zero-knowledge drives alike, so Server Share apps have
two ways to send: the old one and the sealed one. Removing the inbox (step 3) is tabled.

### Why the client

- **A zero-knowledge drive's server can't lock a file's key for a recipient:** it holds neither the file key nor
  anything to lock it with, so such a file reaches a recipient only with its key sealed for them by the client; sent
  to a recipient with none, it is stored but not queued for them
  (`ZkDriveFiles.AssertMayBeSent`; [zero-knowledge-drives.md](zero-knowledge-drives.md), the write rule) **(V)**. Chat going private needs to send from one
  (drive-public-keys-plan.md, "Not in this work"). Only a client that holds the file key can seal it, so this is the code
  a zero-knowledge drive needs anyway; one path for every drive.
- **No key in the server's hands:** the upload answers at once, the sealed key header waits in the outbox item like any
  other and the outbox retries for days as today. Nothing depends on a node's memory or a restart.

### What exists (V)

- **An upload carries one key header** (`UploadFileDescriptor.EncryptedKeyHeader`, likewise `UpdateFileDescriptor`); its
  recipients are a list with one remote drive for all (`TransitOptions.Recipients`, `RemoteTargetDrive`).
- **A sealed key header is passed on unopened** (`Deposits.OpenWithDriveKey`, `EncryptedKeyHeader.EncryptKeyHeaderAes`),
  but the same one to every recipient, so only the drive it was sealed to can open it.
- **The receiving side is built:** a sealed file lands at once on a zero-knowledge and a Server Share drive (step 1), a
  seal to another key is refused `SealedToUnknownKey`, and a sender's sealed change of a converted copy lands (step 1b).
- **A client gets a peer drive's key** from its own server (`V2PeerAppDrivePublicKeyController`, by app and drive slug),
  which caches a zero-knowledge drive's for 7 days. The answer gives the key on every drive, and says whether it is zero
  knowledge, its sharing model and whether the caller may write.
- **Nothing seals per recipient yet:** chat-kmp's upload can seal to one drive (`DriveUploadProvider.sealedTo`) with no
  caller in the app; odin-js seals only Shamir shards, each its own file.
- **The transfer history keeps a status per recipient, not the refusal's code** (`UpdateTransferHistoryData`): a seal
  to a key the drive doesn't hold shows as `RecipientIdentityReturnedSealedToUnknownKey`, its own status.

### The API (proposed)

- **Upload and update take a sealed key header per recipient**, beside the file's own key header: the same file key and
  IV sealed to each recipient drive's write-only public key. Payloads, thumbnails and content stay encrypted once.
- **Each recipient's outbox item carries its own** and the server passes it on unopened; the recipient's server takes
  it as a deposit, as today.
- **Checked at upload:** each is a valid seal (`EncryptedKeyHeader.AssertValidSealed`), for a listed recipient, under the
  file's IV; a standard file only (a comment keeps its own key header rules).
- **From a zero-knowledge drive** a file goes to each recipient who has a sealed key header, and is not queued for one
  who has none ([file-access.md](file-access.md), "A file is sent with its key locked for each recipient"); the
  file's own key header (`zkDrive`) never leaves.
- **Deletes, reactions, read receipts and feed distribution** are unchanged: they carry no file key, or the server sends
  them from a drive whose key it holds.

### How a client knows what to seal

- **Per recipient: a key to seal to, or none,** none meaning the file wouldn't be a deposit there, so it goes the old
  way: the recipient holds the drive's key, the drive is marked as a community channel, the Shard Recovery drive before
  it is zero knowledge, or a drive with no key pair. Only the recipient's server knows the first, so it answers per
  caller.
- **Keys are kept** by the client per contact. Its server caches a peer drive's key for 7 days only when the drive is zero
  knowledge and the caller may write (`PeerDriveQueryService`) **(V)**, so a Server Share drive's would be fetched
  each time unless that changes. A key changes only when a drive is converted to
  zero knowledge (#2079 would keep it). A stale one is refused (`SealedToUnknownKey`): the client fetches the key again
  and sends again.

### Decided 2026-11-07 (the user's)

- **Not decided whether the server will ever seal;** step 2 lets the client seal. Filesync needs it next: an edited file
  sent back to another identity's drive.
- **The client always knows which drive** it sends to, and addresses it by slug.
- **The transfer history says why a send was refused,** so a client knows a seal went to the wrong key.
- **The per-recipient key headers go in the encrypted upload and update descriptors.**
- **A recipient without one** on a Server Share drive's send goes the old way.
- **An option on the existing upload and update,** not a new API.

### Open decisions

1. **How a client asks "seal to which key, or none"** for a drive it names by slug: a caller-aware answer on the existing
   slug endpoint, or a new one. Either is an API change.
2. **The refusal in the transfer history:** the recipient's error code beside the status, or a status per reason.
3. **Keys kept up to date on the client:** fetched again on a refusal only (proposed), or pushed to contacts when a drive's
   key changes.

## Idea (the user's, 2026-11-07): a key header that never changes

Not decided; written down so it isn't lost. **The thought:** keep the locked file key constant, encrypted the same way
every time, with the content's IV public beside it, new on every update. Then the server can tell a key header didn't
change by comparing bytes, also for a sealed one from a peer; and a peer's update needn't send a key header at all, only
the new IV, since the recipient already has one.

**What exists:**
- **Version 1 is close to this already** **(V)** (#2024): a key header encrypts `IV ‖ key` with AES-CBC under the file's
  own IV, so the IV cancels out and the encrypted bytes depend only on the locking key and the file key. An `aes` or
  `zkDrive` key header keeps its bytes when only the IV changes, and the IV is the visible `Iv` field. #2024 treats that
  as a weakness (equality shows, the IV isn't protected) and leans to a version 2 with its own locking IV, which would
  make the bytes change. This idea goes the other way: a constant locked key by design, the IV as data. #2024 should
  settle the two together.
- **A sealed key header changes every time:** `ZkSeal` seals `IV ‖ key` under a new throwaway key pair **(V)**, so
  neither the bytes nor the key inside can be compared without opening it. Sealing the key alone, with the IV beside it
  in the clear, is a seal format change (drive-public-keys-plan.md, "Seal v2"), for all three implementations.
- **"Keep the key, send only the IV" exists** for a Private Share member's update: a `share` key header with the new IV
  and no key (decision C, `EncryptedKeyHeader.AssertKeepsKey`) **(V)**. Opening it to every peer update, any drive, would
  make step 1b's sealed change unneeded: the server keeps the stored key header and takes the new IV, so a peer can't
  change the file key at all, and the update can't leave payloads it didn't re-upload unreadable.

## Considered and rejected for step 2

- **The sending server seals** (built on the branch, then dropped, 2026-11-07): it needs the file key when it seals,
  which only the upload's request holds. Fetching each recipient's key there makes an upload wait on peers; handing the
  send off means keeping file keys in a node's memory, lost on a restart and missing on another node; and from a
  zero-knowledge drive the server has no key to seal. The client seals with what it already holds.

## Later steps (not this plan)

- **Step 3, the inbox goes** for a peer's files, once every sender seals (tabled, 2026-11-07). Read receipts move separately: they go through
  the inbox on every drive (`PeerDriveIncomingTransferService.MarkFileAsReadAsync`) **(V)**.
