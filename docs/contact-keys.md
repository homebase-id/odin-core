# Contact keys: a connected identity's public keys, kept beside its contact

An app that sends to a friend seals to the friend's keys: a drive's write-only key for a file's key header
(`TransitOptions.RecipientKeyHeaders`), and the identity's keys. The server keeps each connected identity's
public keys in a **keys file** on the Contacts drive, so apps read them like any other file, and
keep a copy, instead of asking the friend first.

## Asking an identity for its keys

`POST /api/peer/v1/host/keys` (`PeerKeysController`), server to server, with the connection's token. The body is
empty. The answer is the caller's own view (`PeerKeysService`), by its own grants: a connected identity's come from
its circles, and any other caller is answered as the public is.

- the identity's keys: `identitySigning`, `identityOnline`, `identityOffline`. `identitySigning` is the signing key
  the identity publishes ([owner-keys.md](owner-keys.md#the-signing-key)); an identity that has none yet gives none;
- `driveWriteOnly`: the write-only key of every drive the caller may write to. Each is named by `driveId`, the
  drive's id, which a send to the drive names it by on any identity; by `appId`, the app it belongs to; and by
  `appSlug` and `driveSlug`, as `/apps/{appSlug}/drives/{driveSlug}` names it, each missing when the app or the drive
  has none. `isCommunityChannel` marks a community channel, which takes no sealed file: the one drive the caller's
  server doesn't seal a file's key to when its client didn't ([file-access.md](file-access.md), "A file is sent with
  its key locked for each recipient"). Every writable drive is listed, so a drive the caller's keys file lacks is one
  granted since the file was fetched: the caller's server fetches the keys again before it sends there.

```json
{
  "format": 1,
  "keys": [
    { "kind": "identityOnline", "alg": "P-384", "key": "BAx…", "keyId": "crc32c:714933981" },
    { "kind": "driveWriteOnly", "alg": "P-384", "key": "BPq…", "keyId": "zkseal1:1931782891",
      "publicKeyCrc32": 3423040317, "driveId": "2f6d1a0c-…", "appId": "9b1e7c44-…",
      "appSlug": "recovery", "driveSlug": "shard-recovery", "isZeroKnowledge": true,
      "sharingModel": "private",
      "callerMayWrite": true, "isCommunityChannel": false }
  ]
}
```

- `key` is base64 of the raw public key; for P-384 the uncompressed point `0x04 ‖ x ‖ y`, 97 bytes.
- `keyId` is opaque, and two equal ids are the same key: **compare `keyId` to tell whether a key changed.** A drive
  key's id is the one a value sealed to it carries (`ZkSeal.KeyId`).
- A drive key also carries `publicKeyCrc32`, only so the per-drive public-key answer can be given from the file: it
  is taken over the server's own encoding of the key, so a reader can't compute it from `key`. Don't use it to
  compare keys.
- Readers ignore fields they don't know. New fields join format 1. Only a change an old reader would misread
  raises the format; a server keeps the file as it was when an answer comes in a format it doesn't know.
- The file's keys are sorted by `keyId`, and the file holds at most 1 MB of them; a bigger answer is refused.

## The keys file

One per connected identity, on the Contacts drive (`ContactKeysService`). It stays when the connection ends, as the
contact does. Only a refused send still queued from before the disconnect refreshes it then.

| | |
|---|---|
| File type | `101` |
| Unique id | `md5("keys:" + domain)`, written as a guid like the contact's id |
| Group id | the contact's unique id, `md5(domain)` |
| Content | `{"format": 1, "odinId": "<domain>"}`, not encrypted |
| Payload `pub_keys` | `application/json`, not encrypted: `{"format": 1, "keys": [...]}`, each key as the answer gives it, plus `retired` |
| Access | owner only; never sent to anyone |

- **Not encrypted:** the keys are public. That's also why the server can write the file without the
  drive's key, from a background worker too.
- **Retired keys:** a key the identity stops giving stays in the file, with `retired` set to when it was
  first missed. It's dropped 30 days later. A value sealed to it may still be opened; don't seal a new one to it.
  A drive whose keys are all retired (the caller lost write access, or the drive went) has no current key: read it
  as not listed.
- **Only the server writes it.** Apps read it with `GET /api/v2/contacts/{odinId}/keys` (below), or with the
  ordinary drive reads (query by file type 101, or fetch it by its unique id). Deleting the contact (`DELETE /api/v2/contacts/{uniqueId}`) deletes its keys file.
  A later refresh (a refused send, say) writes it again, so a keys file can be there without its contact.

## When the server asks

Each time is best effort: a failure leaves the file as it was. The request gives up after 10 seconds, so a
refresh inside a connection's handshake can't outlast the other side's wait for it.

- **A contact sync**, `POST /api/v2/contacts/sync/{odinId}`, when connected and the caller holds the
  connection's key: the owner, or an app with a transit permission (`UseTransitRead` or `UseTransitWrite`).
- **Accepting a connection** (the accepting side), and **when a connection completes** (the requesting
  side).
- **After a refused send:** a deposit refused for being sealed to a key the drive doesn't hold
  (`recipientIdentityReturnedSealedToUnknownKey`, 93), or refused for access (`recipientIdentityReturnedAccessDenied`,
  40: the file may still say the caller may write). The outbox asks with the item's own token, whatever the
  connection's state now: after a disconnect the identity answers as it does the public, and the file loses its drive
  keys (retired), or comes back if the contact was deleted.
- **When a drive key is looked up** and the file's answer isn't one a send would correct (below).
- **When a file is sent** to a drive the keys file doesn't list ([file-access.md](file-access.md), "A file is sent
  with its key locked for each recipient").

An identity that gave no answer to a keys request (unreachable, or it refused) isn't asked again by a send for five
minutes, remembered in the node's memory; a refresh that gets an answer ends that
(`ContactKeysService.GetConnectedAsync`). A caller that can't ask, or an answer that couldn't be stored, isn't
remembered. The same five minutes hold, for that drive, after an answer that still doesn't list the drive a file is
sent to: granted in that time, it is found once they pass. A drive-key lookup and the keys route below ask every time, as
before.

## Reading the keys

The server reads a keys file from storage once for each version of it: what it read is kept in the node's memory by
the file's version tag for an hour, so a file written again is read again (`ContactKeysService.ReadStoredKeysAsync`).
A send asks for the keys of every recipient.

**`GET /api/v2/contacts/{odinId}/keys`** gives an app a connected identity's keys file: `{"versionTag": "...",
"format": 1, "keys": [...]}`, asked of the identity first when there is no file. `versionTag` is the keys file's own, as
it is after this read, so an app that syncs the Contacts drive knows the file is the one it already has. It is not in
the file's payload, which is `{"format": 1, "keys": [...]}`. A 404 says why in its error code:
`NotAConnectedIdentity`, or `RemoteServerOfflineOrUnavailable` when there is no file and the identity couldn't be asked
(unreachable, or its answer was refused), which may pass. Needs a transit permission
(`UseTransitRead` or `UseTransitWrite`), as fetching one drive's key does.

**The server's own lookup of a drive key** (`PeerDriveQueryService.GetRemoteDriveWriteOnlyPublicKeyAsync`: the
per-drive `public-key` route and Shamir dealing) answers a connected identity from its keys file, and anyone else
from the identity:

- **An answer saying the drive is zero knowledge and the caller may write** is used as it is, and kept for a while
  (`Host:PeerDriveKeyCacheSeconds`). If it has changed, the next send is refused (93 or 40), and the refusal forgets
  the kept copy and refreshes the file.
- **Any other answer the file gives** (a drive that isn't zero knowledge) is one no send would correct, so the whole
  file is refreshed first and its fresh answer used.
- **A drive the file doesn't list** (none by that address, or one the caller may not write) is asked about on its
  own, as for an identity that isn't connected, with no refresh of the file first. The file lists only drives the caller may write to, so
  refreshing it wouldn't bring that drive.
- **A check that must not go by a copy** (Shamir dealing checks the holder's drive before a deal) asks for a fresh
  answer: the file is refreshed first when it lists the drive, and the drive is asked about on its own when it doesn't.
- A YouAuth caller isn't answered from the connection's file. The kept copy is shared by every caller of this
  identity, so it may still get an answer kept for another.
- A lookup makes a second request only when the refreshed file doesn't list the drive after all (no file yet, or the
  drive dropped out of it): then the drive is asked about on its own too.

The identity's encryption keys are looked up apart from the file (`PublicPrivateKeyService`, its own stored copy).
