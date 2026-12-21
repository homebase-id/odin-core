# Payload hashes (#1895)

## Purpose
Optional hashes on each payload, computed by the client.
- **Integrity:** the server rejects an upload or peer transfer whose bytes don't match.
- **Clients:** they can verify downloads, detect content changes without relying on mtime, and match files by content (the desktop sync client depends on this).

## Wire format
`PayloadDescriptor` gains one optional property, `hash`. When absent it is **omitted from the JSON** (never `"hash": null`), so headers without hashes are unchanged.

```json
"hash": {
  "algorithm": "blake3",
  "storedHash": "<base64, 32 bytes>",
  "contentHash": "<base64, 32 bytes unencrypted / 48 bytes encrypted>"
}
```

| Field | Meaning |
|---|---|
| `algorithm` | `"sha256"` or `"blake3"` (read also as `1` / `2`). No others. Applies to both hashes |
| `storedHash` | Hash of the bytes as uploaded and stored: ciphertext if the payload is encrypted, plaintext otherwise |
| `contentHash` | Hash of the original plaintext. Encrypted on encrypted payloads (see below) |

Bytes are standard base64, like `iv`. Clients send the same object on the upload manifest's payload descriptor.

## Rules
1. **Optional.** No `hash` → behaviour is exactly as before, unless the drive requires hashes (rule 7).
2. **Complete or absent.** `algorithm`, `storedHash` and `contentHash` are all present, or `hash` is omitted.
3. **Streaming, single pass.** Hashes are computed while the bytes flow, never by re-reading them.
   - Clients hash the plaintext going in and the ciphertext coming out of the same encryption pass.
   - A client that encrypts while it sends only knows `storedHash` once the payload is sent. It defers the hash (see "Deferred hash" below) rather than reading and encrypting the source twice.
   - The server hashes the request stream as it writes it to storage.
   - Future features (resumable upload, payload move) must keep this property.
4. **The server verifies `storedHash`** against the bytes it receives (the length check, not the hash, guards against a storage write that stores fewer bytes than were received). Mismatch → 400 `PayloadHashMismatch`, and the written bytes are deleted. Match → stored unchanged. Nothing is returned, because the client already has both values.
5. **Unencrypted payloads:** `contentHash` must equal `storedHash`.
6. **Encrypted payloads:** `contentHash` is the 32-byte plaintext hash encrypted by the client with the file's AES key (48 bytes for AES-CBC+PKCS7 and for AES-GCM+tag). The server treats it as opaque and only checks its length. A plaintext hash in the clear would let anyone with server or storage access confirm that a tenant holds a known file.
7. **Drive setting `requirePayloadHashes`** (default off; drives created before it existed read as off). When on, every payload written to the drive must carry a `hash` → otherwise 400 `PayloadHashRequired`, checked per payload before any of its bytes are read. Applies to new upload, update, add-payload and peer receive. Set at drive creation or via owner endpoint `drive/mgmt/set-require-payload-hashes`. A deferred hash (see "Deferred hash" below) meets it: its placeholder is a hash, and the real values are what is stored and sent on. Filesync's drive requires hashes: its definition says so, and the owner's browser creates the drive with the definition's settings (`missing-drives`). A drive made before gets it from the v25 → v26 upgrade (Optional, so at the owner's next login), even one whose owner had turned it off; a Filesync drive made from an install link carries what the link says. Once on, every write of a payload there without a hash is refused: an upload, an update, a copy of a file stored without hashes, a comment's attachment, a peer's file. A system drive's setting is the owner's to change; its app can't (`DriveManager.AssertCallerMayManage`).
8. **Peer transfer:** the stored bytes are identical over peer, so `hash` travels unchanged. The receiving server verifies `storedHash` (rule 4) and applies its own drive's rule 7.
9. **Scope:** payloads only. Thumbnails are not hashed. Server-generated payloads (profile, contacts) carry no hash.
10. **Remote payloads** (`dataSource.payloadsAreRemote`): no bytes pass through this server, so a `hash` stays optional even on a drive with rule 7, and when present only rules 2, 5 and 6 are checked.

## Deferred hash (#1935)
The descriptor comes before the payload, so a client would need `storedHash` before it has encrypted anything. Instead it can send the values after the payload. The server hashes the stream as it writes it either way, so it only needs the algorithm up front.

- **In the descriptor:** `hash` with the real `algorithm`, and a sentinel in place of both values: every byte `0x11`. That is 32 bytes for `storedHash` and 32 bytes for `contentHash`, or 48 when encrypted. No new field: a real hash equals the sentinel with probability 2^-256.
- **All or nothing:** both values are sentinels, or neither is. One sentinel next to a real value → `InvalidPayloadHash`. A sentinel of any other length → `InvalidPayloadHash`. The real `contentHash` in the `payloadHash` part must have its sentinel's length.
- **After the payload:** a multipart part named `payloadHash`, whose file name is the payload key:
  ```json
  { "storedHash": "<base64>", "contentHash": "<base64>" }
  ```
  It comes after its payload part, once, before the request ends. Thumbnails may come before or after it. A `payloadHash` part before its payload, a second one, or one for a payload whose hash wasn't deferred → `InvalidPayloadHash`.
- **What the server does:** it hashes the payload as it's written and keeps that hash. When the `payloadHash` part arrives, the server puts its values in place of the sentinels. It then checks them like a hash sent up front: rules 2, 4, 5 and 6, and the binding rule. A mismatch → `PayloadHashMismatch`, and the staged bytes are deleted. A stored header never holds the sentinel.
- **No `payloadHash` part:** if the request ends with a deferred hash still unresolved → `PayloadHashMissing`, and nothing is stored. This is also how a client aborts an upload, for example when it finds the source changed while it was sending it.
- **Rule 7:** a deferred hash counts as present.
- **Where:** new upload (including `files/send`, the write over peer), update and add-payload. Not on remote payloads (rule 10), which have no bytes here to follow, and not over peer (rule 8): the sending server always has the values. A sentinel in either place → `InvalidPayloadHash`.

## Content-hash IV and binding rule
- `contentHashIv = payloadIv XOR 0xAA…AA`, over the full IV length. It is derived, so nothing extra is stored. XOR with a non-zero constant never yields the payload IV itself.
- **Binding rule:** the encrypted content hash is tied to the payload IV.
  - A *different* hash must never be encrypted under an unchanged payload IV: under GCM that is nonce reuse.
  - Hashes are therefore set only together with a payload upload. Changing the algorithm or correcting a hash means re-uploading the payload, which rotates the IV.
  - **Enforced:** on an encrypted file, a payload with a `hash` that overwrites an existing payload key must use a different payload IV than the one it replaces → otherwise 400 `InvalidPayloadHash` (update, add-payload, and the V1 overwrite upload).
  - Any future "attach hash" operation is only allowed on a payload that has no hash yet.

## Errors (HTTP 400)
| Code | Value | When |
|---|---|---|
| `PayloadHashMismatch` | 4175 | received bytes ≠ `storedHash` |
| `InvalidPayloadHash` | 4176 | incomplete, unknown algorithm, wrong length, unencrypted `contentHash ≠ storedHash`, hashed encrypted overwrite reusing the payload IV, a deferred hash that is half sentinel, on a remote payload, or whose `payloadHash` part is misplaced |
| `PayloadHashRequired` | 4177 | drive requires hashes and none was sent |
| `PayloadHashMissing` | 4178 | a deferred hash was not followed by its `payloadHash` part |

## Golden vectors
Pinned in `tests/services/Odin.Services.Tests/Drives/DriveCore/Storage/PayloadHashTests.cs` and
`tests/core/Odin.Core.Cryptography.Tests/TestContentHash.cs`. Expected values were computed
independently (Python hashlib/cryptography; BLAKE3 from the official test vectors).

| Item | Value (hex) |
|---|---|
| Input | 1025 bytes, byte *i* = `i % 251` |
| SHA-256(input) | `bc0b6b10b89b9487a12fda2a8cc13194e7091c217aabf8b92846274026f4bcd0` |
| BLAKE3(input) | `d00278ae47eb27b34faecf67b4fe263f82d5412916c1ffd97c8cb7fb814b8444` |
| File AES-256 key | `000102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f` |
| Payload IV | `3c1f8e5a9b2d47e0a6c4d8f1027b9e35` |
| Content-hash IV | `96b524f03187ed4a0c6e725ba8d1349f` |
| AES-CBC(SHA-256 hash) | `707e52fbded98a6a5f2e2d29efb31bd4a76cc302e70680437b969ddbf2117a5f76efb8fe04637b3eefb16adced53ad6a` |
| AES-CBC(BLAKE3 hash) | `fe9fbd96981ea69f6b15430fab88d92acbb1e1d5c28b6d54f86c5d195f678955259f6ef4ccb89d8520416e0e20fc1c3c` |

A GCM vector is added when payloads move to GCM.
