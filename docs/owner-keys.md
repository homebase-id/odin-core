# Owner keys: names, shorthand, and what locks what

One place for every key the owner's identity uses, today's and the zero-knowledge ones, with the
shorthand we write them in. It describes `main`, both recovery pairs included. Other words are as in
[terminology.md](terminology.md). The design behind it is in [zero-knowledge-recovery-plan.md](zero-knowledge-recovery-plan.md) and
[zero-knowledge-keys-plan.md](zero-knowledge-keys-plan.md).

Claims checked against the code are marked **(V)**, as in [security-model.md](security-model.md).

## How to read the shorthand

| Written | Means |
|---|---|
| `aes(K, x)` | `x` locked by the key `K`. Only `K` opens it. |
| `seal(Pub, x)` | `x` sealed to the public key `Pub`. Anyone with `Pub` can seal; only the private half opens it. |
| `pbkdf2(pw, salt)` | a key stretched from the password: slow on purpose, so guessing is slow. |
| `hkdf(K, "label")` | a key derived from `K`, one way: it can't be turned back into `K`. |
| `sha256(x)` | a hash of `x`. |
| `PK` | a public/private key pair. |
| `PK-Pub` / `PK-Priv` | the pair's halves: the public one seals and may be shared, the private one opens and stays locked. |
| `Enc…` | a stored value, locked with `aes` or sealed with `seal`. `EncMK` is "MK, locked". A suffix names the key that locks it (`EncMK_bip`: locked by `BipK`). The definition spells it out. |

Two kinds of `aes`: the server's own values are AES-CBC with a key check (`SymmetricKeyEncryptedAes`)
**(V)**; the browser's zero-knowledge values are AES-GCM, base64 of a 12-byte IV, the ciphertext and
its 16-byte tag **(V)**. The shorthand doesn't tell them apart; the tables say which.

## The keys

### Root keys

| Shorthand | Name | What it is | Made by | Kept where |
|---|---|---|---|---|
| `pw` | password | what the owner types | the owner | the owner's head; the browser only at login and password change |
| `MK` | master key | 16 random bytes; opens drive keys, connections, everything the server decrypts today | the server, at setup | never stored in the clear |
| `ZKMK` | zero-knowledge master key | 16 random bytes; opens every zero-knowledge drive key | the browser, at its first login | never stored in the clear; the server never sees it |
| `BipK` | BIP39 key (the recovery phrase) | 16 random bytes = the 12 BIP39 words the owner wrote down | the server, at setup; the browser takes it over at the next password login (below) | the owner's paper; copies below |
| `MK-KEK` | master key's key-encryption key | `pbkdf2(pw, SaltKek)` | the browser, at login | never stored; split between the session cookie and the server (below) |
| `ZKMK-KEK` | zero-knowledge master key's key-encryption key | `pbkdf2(pw, ZkSaltKek)`: the same maths as the MK-KEK with its own salt | the browser, at login | never stored |

### BIP keys

| Shorthand | Name | What it is | Made by | Kept where |
|---|---|---|---|---|
| `Bip-PK` (`Bip-PK-Pub` / `Bip-PK-Priv`) | BIP key pair | a P-384 key pair | the browser, whenever it has the phrase (takeover, re-entry) | `Bip-PK-Pub` stored as is (a JWK); `Bip-PK-Priv` locked, next line |
| `EncBip-PK-Priv` | the stored BIP private key | `aes(BipK, Bip-PK-Priv)`: the private half as PKCS8, locked by `BipK` with AES-GCM: base64 of a 12-byte IV, the ciphertext and its 16-byte tag (`zkLock`) **(V)** | the browser, with the pair | the server (`ZkKeyRecord.PhraseKeyEncryptedPhrasePrivateKey`) **(V)**, which can't open it |
| `Bip-RK` | BIP reset key | `hkdf(BipK, "homebase-recovery-reset-key")`, 16 bytes: from the phrase, not `ZKMK` (below) | the browser, from the phrase | never stored; the server keeps only what it locks |

### Shamir keys

| Shorthand | Name | What it is | Made by | Kept where |
|---|---|---|---|---|
| `AutoK` | automated-recovery key (the server's distribution key, `distributionKey` in code) | 16 random bytes, split into shards | the server, for a server-made deal only: every automated deal before the browser dealt it, and the takeover's move off the phrase **(V)** | never stored; the shards go to the automated identities. The next password login deals the automated deal again in the browser, with `SmrK`, and that deletes `EncMK_auto` **(V)** |
| `SmrK` | Shamir key: the deal's secret, `BipK`'s twin | 16 random bytes, split into one piece per holder | the browser, at each deal: to friends, or the automated deal to the host's automated identities (`dealToFriends`) **(V)** | never stored; only enough shards rebuild it |
| `Smr-PK` (`Smr-PK-Pub` / `Smr-PK-Priv`) | Shamir recovery key pair | a P-384 key pair; the BIP key pair's twin | the browser, at each deal it makes (friends or the automated deal) | `Smr-PK-Pub` stored as is (a JWK); `Smr-PK-Priv` locked, next line |
| `EncSmr-PK-Priv` | the stored Shamir private key | `aes(SmrK, Smr-PK-Priv)`: the private half as PKCS8, locked by `SmrK` with AES-GCM: base64 of a 12-byte IV, the ciphertext and its 16-byte tag (`zkLock`) **(V)** | the browser, at each deal it makes | the server (`ZkKeyRecord.ShamirKeyEncryptedShamirPrivateKey`) **(V)**, which can't open it |
| `Smr-RK` | Shamir reset key | `hkdf(SmrK, "homebase-shamir-reset-key")`, 16 bytes **(V)** | the browser, from `SmrK` | never stored; the server keeps only what it locks |
| `ShardKey` | per-shard key | 16 random bytes and a 16-byte IV per shard, AES-CBC: the dealer's lock on each piece, so a holder never sees a raw piece **(V)** | whoever deals: the browser (`dealToFriends`), or the server for a server-made deal (`CreateShards`) **(V)** | the dealer package (below), which the dealer's own server can read **(V)** |
| `Tmp-PK` (`Tmp-PK-Pub` / `Tmp-PK-Priv`) | throwaway key pair | P-384, made when a recovery starts in this browser, and reused for the next start from it unless a recovery is under way for another browser **(V)** | the recovering browser | `Tmp-PK-Priv` in that browser's localStorage (`shamir-recovery-key`) until the recovery is over, a reset, or the next login **(V)**; `Tmp-PK-Pub` goes to the server with the start and to each friend with the shard request **(V)** |

### Session keys

| Shorthand | Name | What it is | Made by | Kept where |
|---|---|---|---|---|
| `SessK` | session key | 16 random bytes per owner session | the server, at login, or on the first ask of a session from before login made one | the server's session record; released only to a request carrying the HttpOnly cookie |

### Drive keys

| Shorthand | Name | What it is | Made by | Kept where |
|---|---|---|---|---|
| `DrvK` | drive key (the code's storage key) | 16 random bytes per drive | the server (Server Share drives) or the browser (zero-knowledge drives: Private and Private Share) | locked, see below |
| `WO-PK` (`WO-PK-Pub` / `WO-PK-Priv`) | a drive's write-only key pair | P-384; lets others deposit to a drive they can't read | the server (Server Share drives) or the browser (zero-knowledge drives) | `WO-PK-Pub` as is; `WO-PK-Priv` locked, next lines |
| `EncWO-PK-Priv` | the stored write-only private key, Server Share drive | `aes(DrvK, WO-PK-Priv)`: the private half as PKCS8 DER, locked by `DrvK` with AES-CBC, a 16-byte IV and a key check (`keyHash`, a reduced SHA-256 of `DrvK`) (`EccFullKeyData.storedKey`) **(V)** | the server, when it creates the drive | the server (`Drives.WriteOnlyKeyPair`, with the public half) **(V)**; it opens it whenever it holds `DrvK` |
| `AppZkK` | zero-knowledge app key (zero-knowledge-drive-api-plan.md step 3) | 16 random bytes per app; opens the zero-knowledge drive keys the app is granted, and its copy of the signing key when it may sign. The zero-knowledge twin of the app's key store key. Not derived from `ZKMK`, so one app's key can be replaced alone | the browser, the first time the app needs it | `aes(ZKMK, AppZkK)` on the app registration, for the browser; sealed to a device's YouAuth public key once, then in the device's secure storage |
| `EncWO-PK-Priv_zk` | the stored write-only private key, zero-knowledge drive | `aes(DrvK, WO-PK-Priv)`: the private half as PKCS8, locked by `DrvK` with AES-GCM: base64 of a 12-byte IV, the ciphertext and its 16-byte tag (`zkLock`) **(V)** | the browser, when it creates or converts the drive | the server (`StorageDrive.ZkStorageKeyEncryptedWriteOnlyPrivateKey`) **(V)**, which can't open it, except once in a conversion that keeps `DrvK`: there it opens it to check it against the public half and wipes it (`ZkDriveConversionService.AssertLockedWithTheDriveKey`) **(V)**; `Drives.WriteOnlyKeyPair` then holds only the public half **(V)** |

### Signing keys

| Shorthand | Name | What it is | Made by | Kept where |
|---|---|---|---|---|
| `Sign-PK` (`Sign-PK-Pub` / `Sign-PK-Priv`) | the identity's signing key pair | a P-384 key pair, one per identity. It signs signed-envelope signatures and nothing else, so a signature can't be passed off as another kind of message; that rule is the signing apps', since the server never signs | the browser, at a password login that finds none: a new identity's first-run login, an existing identity's next one; also when an app is first given the permission to sign in a session that began before a login made it **(V, odin-js; run in a browser)** | `Sign-PK-Pub` stored as a JWK of its four members (`kty`, `crv`, `x`, `y`) and published; `Sign-PK-Priv` locked, next lines |
| `EncSign-PK-Priv` | the stored signing private key | `aes(ZKMK, Sign-PK-Priv)`: the private half as PKCS8, locked by `ZKMK` with AES-GCM, as every zero-knowledge value: base64 of a 12-byte IV, the ciphertext and its 16-byte tag (`zkLock`). The server checks only that shape **(V)** | the browser, with the pair | the server (`ZkSigningKeyRecord.ZkMasterKeyEncryptedSigningPrivateKey`) **(V)**, which can't open it |
| `EncSign-PK-Priv_app` | an app's copy of the signing private key | `aes(AppZkK, Sign-PK-Priv)`, as above with the app's zero-knowledge key | the browser, for an app the owner lets sign | the server, on the app registration (`AppRegistration.ZkAppKeyEncryptedSigningPrivateKey`) **(V)**, which can't open it; the app's devices open it with `AppZkK` |
| `Srv-Sign-PK` | the server-made signing key pair | a P-384 key pair with its private half locked by `MK`. Nothing ever signed with it | the server, at the setup of an identity from before the browser made the signing key | the server (`PublicPrivateKeyService`, its own key-value record) until the browser stores `Sign-PK`, which deletes both halves **(V, tested)** |

### File keys

| Shorthand | Name | What it is | Made by | Kept where |
|---|---|---|---|---|
| `FileKey` | a file's own key (its key header) | 16 random bytes and a 16-byte IV per file; the content is AES-CBC **(V)** | whoever writes the file; for a deposit, the depositor | locked by `DrvK`: by the server on a Server Share drive (server-locked, type `Aes`, 11), by an owner device on a zero-knowledge drive (drive-locked, type `ZkDrive`, 13, stored and returned as sent); for a deposit, `seal(WO-PK-Pub, IV ‖ FileKey)` in a key header of type `Sealed` (12) **(V)**. Two more kinds never lock a file key of their own: a Private Share comment's `FileKey` header holds only its IV, the commented file's key being the key, and a `Share` header carries a share's locked file key to a member ([terminology.md](terminology.md#key-headers)) |

## What is stored

| Stored | = | Field in code | Server can open? | Written when |
|---|---|---|---|---|
| `PwHash` | `pbkdf2(pw, SaltPassword)` | `PasswordData.HashPassword` **(V)** | it checks it; can't reverse it | password set or changed |
| `EncMK` | `aes(MK-KEK, MK)` | `PasswordData.KekEncryptedMasterKey` **(V)** | only with a live session's MK-KEK | password set or changed |
| session split | `MK-KEK` = cookie half ⊕ server half | `OwnerConsoleClientRegistration.TokenEncryptedKek` **(V)** | only with the cookie | login |
| `EncDrvK` | `aes(MK, DrvK)` | `StorageDrive.MasterKeyEncryptedStorageKey` **(V)** | yes, with MK | drive created (Server Share drives) by the owner console; for a drive an app created, the owner's next session, from `EncDrvK_app` (`AppDriveService.EnsureOwnerKeyCopiesAsync`) **(V)** |
| `EncDrvK_ksk` | `aes(KSK, DrvK)`, where `KSK` is the key store key of a grant | `DriveGrant.KeyStoreKeyEncryptedStorageKey` **(V)** | with `KSK`: the grantee's token opens it, and the owner's `MK` opens an app's (`KeyStore.MasterKeyEncryptedKeyStoreKey`) | grant made |
| `EncDrvK_app` | `aes(KSK_app, DrvK)`, the app's key store key | `StorageDrive.AppKeyEncryptedStorageKey` (the drive's details) **(V)** | with the app's token, or with `MK` through the app's `KeyStore.MasterKeyEncryptedKeyStoreKey` | a drive an app creates (#2248), or the owner console creates for a registered app, at creation; for one the app created, until the owner's next session, the server's only way to the drive's key besides the app's grant |
| `EncZKMK` | `aes(ZKMK-KEK, ZKMK)` | `ZkKeyRecord.ZkKekEncryptedZkMasterKey` **(V)** | no | first login; re-locked at password change |
| `ZKMK` in the browser | `aes(SessK, ZKMK)` | localStorage `ZKMK` **(V)** | no (no localStorage); the browser alone has no `SessK` | every password login, or the first ask of a session from before session keys |
| `EncDrvK_zk` | `aes(ZKMK, DrvK)` | `StorageDrive.ZkMasterKeyEncryptedStorageKey` **(V)** | no | drive created zero knowledge (a new identity's browser-made drives, `PlatformApps.BrowserMadeDrives`: Chat, Vault, Email, Filesync, Photos and Location; an app's Private or Private Share drive) or converted (Shard Recovery, by its own path at login; any existing drive an app asks to make private, such as an older identity's Vault, Email, Filesync or Location, but never by `ZkDriveConversionService` a drive a core app's definition names, so not its Chat drive) |
| `EncAppZkK` | `aes(ZKMK, AppZkK)` | the app registration | no | first sign-in or conversion that needs it; kept at a reset with today's master key, though only the app's devices still open it |
| `EncDrvK_app` | `aes(AppZkK, DrvK)`, one per zero-knowledge drive the app is granted reading | the app registration | no | drive converted, or granted to the app, in the browser |
| `EncWO-PK-Priv` | `aes(DrvK, WO-PK-Priv)`, AES-CBC | `StorageDrive.WriteOnlyKeyPair` (`EccFullKeyData.storedKey`) **(V)** | yes, with `DrvK` | drive created (Server Share drives) |
| `EncWO-PK-Priv_zk` | `aes(DrvK, WO-PK-Priv)`, AES-GCM | `StorageDrive.ZkStorageKeyEncryptedWriteOnlyPrivateKey` **(V)** | no (once, to check it, in a conversion that keeps `DrvK`) | drive created zero knowledge or converted |
| `Sign-PK-Pub` | a JWK of its four members, `kty`, `crv`, `x` and `y` | `ZkSigningKeyRecord.SigningPublicKeyJwk`, a key-value record of its own beside `ZkKeyRecord` **(V)** | it's public | the browser stores a signing key (`POST /api/v2/security/zk/signing-key`), on an identity that has none |
| `EncSign-PK-Priv` | `aes(ZKMK, Sign-PK-Priv)` | `ZkSigningKeyRecord.ZkMasterKeyEncryptedSigningPrivateKey` **(V)** | no | with `Sign-PK-Pub` |
| `EncSign-PK-Priv_app` | `aes(AppZkK, Sign-PK-Priv)`, one per app that may sign | `AppRegistration.ZkAppKeyEncryptedSigningPrivateKey` **(V)** | no | the browser gives an app holding `SignDocuments` its copy (`POST app-keys`); removed when the app loses the permission, and for every app when a signing key is stored (one left from an earlier key, after a reset with today's master key) |
| `Srv-Sign-PK` | the public half as is, the private half `aes(MK, …)` | `PublicPrivateKeyService`'s signing key record **(V)** | yes, with MK | setup, for an identity from before the browser's signing key; **deleted when the browser stores `Sign-PK`** |
| `EncZKMK_bip` | `aes(BipK, ZKMK)` | `ZkKeyRecord.PhraseKeyEncryptedZkMasterKey` **(V)** | no | takeover; re-entry |
| `EncBipK_zk` | `aes(ZKMK, BipK)` | `ZkKeyRecord.ZkMasterKeyEncryptedPhraseKey` **(V)** | no | takeover; re-entry |
| `Bip-PK-Pub` | as is | `ZkKeyRecord.PhrasePublicKeyJwk` **(V)** | it's public | takeover; re-entry |
| `EncBip-PK-Priv` | `aes(BipK, Bip-PK-Priv)` | `ZkKeyRecord.PhraseKeyEncryptedPhrasePrivateKey` **(V)** | no | takeover; re-entry |
| `EncPw_bip` | `seal(Bip-PK-Pub, pw)` | `ZkKeyRecord.PhrasePublicKeyEncryptedPassword` **(V)** | no | takeover; password change; a login that finds it missing |
| `EncMK_bipRK` | `aes(Bip-RK, MK)` | `ZkKeyRecord.ResetKeyEncryptedMasterKey` **(V)** | only with `Bip-RK` | takeover; re-entry (the server locks it itself) |
| `PhraseCheck` | `sha256("homebase-recovery-phrase-check" ‖ BipK)` | `RecoveryKeyRecord.PhraseCheck64` **(V)** | it compares; `BipK` is random, so it can't be reversed | takeover |
| `EncBipK_server` | `aes(MK, BipK)` | `RecoveryKeyRecord.MasterKeyEncryptedRecoverKey` **(V)** | yes | setup (today); **deleted at the takeover** |
| `EncMK_bip` | `aes(BipK, MK)` | `RecoveryKeyRecord.RecoveryKeyEncryptedMasterKey` **(V)** | with the phrase | setup (today); **deleted at the takeover** |
| `EncMK_auto` | `aes(AutoK, MK)` | `ShamirKeyRecord.ShamirDistributionKeyEncryptedMasterKey` **(V)** | when enough shards come back | a server-made deal; deleted when the browser deals |
| `EncBipK_auto` (old) | `aes(AutoK, BipK)` | `ShamirKeyRecord.ShamirDistributionKeyEncryptedRecoveryKey` **(V)** | when enough shards come back | deals made before this change; re-dealt at the handover |
| `EncZKMK_smr` | `aes(SmrK, ZKMK)` | `ZkKeyRecord.ShamirKeyEncryptedZkMasterKey` **(V)** | no | each browser deal |
| `Smr-PK-Pub` | as is | `ZkKeyRecord.ShamirPublicKeyJwk` **(V)** | it's public | each browser deal |
| `EncSmr-PK-Priv` | `aes(SmrK, Smr-PK-Priv)` | `ZkKeyRecord.ShamirKeyEncryptedShamirPrivateKey` **(V)** | no | each browser deal |
| `EncPw_smr` | `seal(Smr-PK-Pub, pw)` | `ZkKeyRecord.ShamirPublicKeyEncryptedPassword` **(V)** | no | the next password login after a deal (the console deals without `pw`); password change **(V)** |
| `EncMK_smrRK` | `aes(Smr-RK, MK)` | `ZkKeyRecord.ShamirResetKeyEncryptedMasterKey` **(V)** | only with `Smr-RK` | each browser deal: the browser sends `Smr-RK`, the server locks `MK` with it and keeps nothing else of it **(V)** |
| the dealer package | each shard's `ShardKey`, IV, index and player | an unencrypted, owner-only file on the dealer's Shard Recovery drive (`DealerShardPackage`) **(V)** | yes | each deal |
| a gated friend's shard | a deposit. Content: `aes(FileKey, {id, index, player, aes(ShardKey, piece of SmrK)})`; key header: `seal(WO-PK-Pub_friend, IV ‖ FileKey)`. The holder's checks read plain metadata: the shard id (`UniqueId`) and the recovery email hash (`GroupId`) **(V)** | a file on the friend's Shard Recovery drive, which must be zero knowledge (9020) **(V)** | no: only the friend's browser opens `WO-PK-Priv_friend` | each friend deal |
| an automatic holder's shard (an automatic friend, or an automated identity) | `aes(ShardKey, piece of SmrK)`, unencrypted file **(V)** | a file on the holder's Shard Recovery drive | the holder's server holds it, but releases it only once the owner clicks the link it emailed, sealed to `Tmp-PK-Pub` **(V)** | each deal |
| a server-made deal's shard | `aes(ShardKey, piece of AutoK)`, unencrypted file **(V)** | a file on that identity's Shard Recovery drive | as an automatic holder's | each server-made deal |

The `seal` format (v1, `ZkSeal` in C#, `zkSeal` in js-lib) **(V)**: base64 of
`0x01 ‖ key id (4 bytes, big-endian) ‖ throwaway P-384 public key (97 bytes) ‖ 12-byte IV ‖ AES-GCM
ciphertext and tag`. The AES key is `hkdf-sha256(ECDH(throwaway, recipient), no salt,
"homebase-zk-seal")`, 16 bytes.
- The key id is the IEEE CRC-32 of the recipient's raw public point, so a sealed value says which
  key opens it, and the server can check a value is sealed to the current key. It is computed with
  `CRC32C.CalculateCRC32C`, which despite its name is the IEEE CRC-32 (a test pins `cbf43926`).
- It is not `PublicKeyCrc32`: that hashes BouncyCastle's DER, and the same key has a different DER
  depending on where it came from (441, 464 or 120 bytes), so a browser can't reproduce it.
- C# and the browser share vectors both ways.
- **A sealed value names no sender.** The throwaway key pair is made for one seal and its private
  half is never kept (`ZkSeal.Seal`) **(V)**, so anyone holding the recipient's public key could have
  made the value, and the GCM tag proves only that it wasn't changed after sealing. Who sent a
  deposit comes from the transport: the receiving server records the authenticated peer caller as
  the file's `SenderOdinId` (`PeerDriveIncomingTransferService`, `PeerFileWriter`) **(V)**, so the
  reader trusts its server for that. A deposit that must prove its sender to the reader
  would need the sender to sign it with a key of their own; nothing does that today, and Shamir
  doesn't need it.
- Sealed with it: `EncPw_bip`, `EncPw_smr`, a deposit's `FileKey`, every holder's piece on its way
  back, the recovery bundle, and the status's slot list.

## The flows, step by step

### At every password login
1. The browser proves `pw` and gets a session: the cookie holds one half of `MK-KEK`, the server the
   other; `MK` opens on each request **(V)**.
2. The server makes `SessK` for the session **(V)**.
3. The browser makes `ZKMK-KEK` from `pw` and opens `ZKMK` from `EncZKMK` (or makes `ZKMK` the first
   time). It stores `aes(SessK, ZKMK)` in localStorage **(V)**. It makes `Sign-PK` when the identity has none
   ("The signing key"; the order of the browser's steps is under "A new identity's keys, and adding a key the
   browser makes").
4. If the phrase is taken over and `EncPw_bip` is missing, it writes `seal(Bip-PK-Pub, pw)`, with a
   fresh proof of `pw` **(V)**. The same for `EncPw_smr` after a friend deal, with `Smr-PK-Pub`
   **(V)**.
5. If the server still holds the phrase: the takeover (next).
6. It forgets any `Tmp-PK` left from a recovery **(V)**.

### The takeover (once per owner)
1. **Handover.** With a fresh proof of `pw`, the server first moves any old Shamir deal off the
   phrase: an automated deal on a host with automated recovery is dealt again (`EncBipK_auto` →
   `EncMK_auto`), any other is removed. Then it opens `EncBipK_server` with `MK` and hands `BipK` to
   the browser **(V)**. If moving the deal fails, nothing is handed over **(V)**.
2. The browser makes `EncZKMK_bip`, `EncBipK_zk`, a new `Bip-PK-Pub`/`Bip-PK-Priv`, `EncBip-PK-Priv`,
   `EncPw_bip`, `PhraseCheck` and `Bip-RK` **(V)**.
3. **Takeover.** With another proof of `pw`, it sends all of them. The server checks `PhraseCheck`
   against its own copy, stores them, locks `EncMK_bipRK = aes(Bip-RK, MK)` itself, and deletes
   `EncBipK_server` and `EncMK_bip` **(V)**. From here the server can't open `BipK`.

### Password change
The browser re-locks `ZKMK` under the new `pw` (`EncZKMK`) and sends `seal(Bip-PK-Pub, new pw)` in
the same request **(V)**. `ZKMK`, `BipK` and the phrase copies don't change.

### Showing the phrase again
After the 14-day wait, the server releases `EncBipK_zk`; the browser opens it with `ZKMK` and shows
the words **(V)**.

### Recovery with the phrase (forgot password, no login)
1. The owner types the 12 words; the browser gets `BipK`.
2. It fetches `EncZKMK_bip`, `EncBip-PK-Priv`, `Bip-PK-Pub` and `EncPw_bip` (no login: all useless
   without `BipK`) **(V)**.
3. `BipK` opens `Bip-PK-Priv`, which opens `EncPw_bip`: **the password**, shown only in this browser **(V)**.
4. If there is no `EncPw_bip`, or it doesn't open or doesn't log in: the browser computes `Bip-RK` from
   `BipK`, opens `ZKMK` from `EncZKMK_bip`, and sends `Bip-RK` (encrypted to the host's key), a new
   password, and `ZKMK` locked by it. The server opens `MK` from `EncMK_bipRK`, sets the new
   password, keeps `ZKMK`, and ends every owner-console session **(V)**.
5. If the server answers "needs re-entry" (409), the phrase can't recover: another reset forgot
   its copies (below) **(V)**.

### Reset with today's master key (a server-made deal, or the phrase before the takeover)
The server gets `MK` (from `EncMK_auto`, the secret the recovering browser rebuilt and sent, or from
`EncMK_bip`), sets the new password, and
deletes the whole zero-knowledge record: `ZKMK` is locked by the forgotten password, so it and
everything locked by it are lost **(V)**. The next login makes a new `ZKMK`. The phrase is still
valid on paper, but nothing on the server is locked by it any more: the console asks the owner to
type it once (**re-entry**), which makes the phrase copies again; the next login writes `EncPw_bip`
**(V)**. The deal's copies go with the record: a friend deal can't recover any more, so the next
owner request removes it and the security page shows the red dot **(V)**; an automated deal is dealt
again at the next password login **(V)**.

### The signing key
The identity signs with one key pair, `Sign-PK`, which the server can never use: nothing on the server opens
`Sign-PK-Priv`, and no route signs **(V)**.

1. **Making it.** The owner console's browser makes the pair and posts `Sign-PK-Pub` and `EncSign-PK-Priv` to
   `POST /api/v2/security/zk/signing-key`, owner console only **(V, tested)**. The server checks only their shape (a
   P-384 public key; a locked value of at most 1024 characters, the same limit as an app's copy) and stores both in a key-value record of their own
   (`ZkSigningKeyRecord`), beside the zero-knowledge record (`ZkKeyRecord`), which must exist first (9009): the
   private half as given **(V, tested with a value no key opens)**, the public half as a JWK of its four members
   `kty`, `crv`, `x` and `y` **(V, tested)**. Of the posted JWK the server reads those four, which must be text
   (`kty` `EC`, `crv` `P-384`), and ignores any other member, whatever its type: a browser's `exportKey("jwk")` is
   taken as it is, with its `ext` and `key_ops` **(V, tested)**. A JWK that carries the private part (`d`) is
   refused, so the server is never handed the key it must not hold **(V, tested)**. The browser reads both back
   with its zero-knowledge status (`GET security/zk`: `signingPublicKeyJwk`,
   `zkMasterKeyEncryptedSigningPrivateKey`) **(V)**.
2. **What is published.** The guest route (`GET /api/guest/v1/public/keys/signing`), its V2 twin
   (`GET /api/v2/public/keys/signing`), the DID document's `#key-authentication` key and the `identitySigning` key
   given to contacts all read one place (`PublicPrivateKeyService.GetSigningPublicKeyAsync`): `Sign-PK-Pub` once the
   browser has stored it, `Srv-Sign-PK`'s public half until then, and none for an identity with neither, which is a
   new identity until its browser stores one **(V, tested)**. The guest route answers the key as DER
   (`publicKey`) with its CRC32C (`crc32`). The DER spells the curve out by its parameters, which a browser's
   `importKey("spki", …)` may refuse, so the V2 route answers both and the key as a JWK string of the four members
   too (`publicKeyJwk`, `V2SigningPublicKeyResponse`), which a browser, Kotlin and Rust import **(V, tested: the JWK
   and the DER are one key)**. A contact's server learns of a changed signing key as
   of any other key: at its next refresh of the keys file, where the key it replaced stays for a while, retired
   ([contact-keys.md](contact-keys.md)) **(V, tested)**.
3. **Only an identity with no signing key stores one.** A second store is refused (9008,
   `ZeroKnowledgeKeysAlreadySet`) and changes nothing, so of two first logins at once one wins, and a stale tab
   can't replace the key the identity has **(V, tested)**: the store inserts the record only when there is none
   (`ZeroKnowledgeKeyService.SaveSigningKeyAsync`) **(V)**. Nothing else writes that record. The writers of the
   zero-knowledge record (a password login, the phrase, a friend deal) each write the whole of theirs back, and
   don't touch the signing key **(V, tested for the takeover and a password login's copy)**. In the same
   transaction as the store the server deletes `Srv-Sign-PK` and any app's `EncSign-PK-Priv_app`: one can only be
   left from an earlier key, after a reset with today's master key (7) **(V, tested)**. Replacing a signing key is
   **Not decided**.
4. **Letting an app sign.** An app asks for the permission key `SignDocuments` (1010), which only an app can hold
   ([security-model.md](security-model.md), "Permission keys"). The server gives it only on an identity that has a
   browser-made signing key (`Sign-PK`; `Srv-Sign-PK` doesn't count): registering an app with it, or adding it to an app's permissions, is refused without one (2,
   `ArgumentError`) **(V, tested)**. An app that already holds it keeps it through other changes, also after a reset
   forgot the key **(V, tested)**. For an app that holds it, the browser opens
   `Sign-PK-Priv` with `ZKMK` and the app's `AppZkK`, and posts `aes(AppZkK, Sign-PK-Priv)` with the app's other
   keys (`POST app-keys`, `zkAppKeyEncryptedSigningPrivateKey`). The server stores it as given, and refuses it for an
   app without the permission, an app with no `AppZkK` (9030), and an identity with no signing key (2, `ArgumentError`)
   **(V, tested)**. `GET app-keys` says of each app whether it may sign and whether it has its copy
   (`maySignDocuments`, `hasSigningKeyCopy`) **(V, tested)**.
5. **The app reads its copy** where it reads its drive keys: in its permission context
   (`permissionContext.zkAppKeyEncryptedSigningPrivateKey`, on `GET /api/v2/auth/context` and in its socket's
   grants, whose version changes with it), any token of the app. It is left out for every other caller: an app
   without the permission or without a copy, the owner console, a guest, a peer **(V, tested)**. The app's devices
   open it with `AppZkK` and sign on the device; asking for a fingerprint first is the app's own business.
6. **Taking the permission away** removes the app's copy in the same write (`AppRegistrationService.SaveAsync`), and
   giving it back brings none: the browser makes a fresh copy **(V, tested)**. A device that already opened its
   copy still holds the key; taking that back means a new signing key, and replacing one is **Not decided** (3).
7. **A password change** keeps the signing key: it re-locks `ZKMK` only **(V, tested)**. **A reset with today's
   master key** deletes the zero-knowledge record and the signing key's record together
   (`ZeroKnowledgeKeyService.DeleteAsync`), and leaves the apps' copies of the key as they are **(V, tested)**.
   Storing a new signing key then removes those copies (3) **(V, tested)**, and the browser has nothing to lock a
   new one with: each app's `EncAppZkK` is still locked by the forgotten `ZKMK`
   ([zero-knowledge-drive-api-plan.md](zero-knowledge-drive-api-plan.md), 3.6). So after a reset an app has no
   copy of the new key until the browser can open that app's key again. What a reset should do with the signing
   key and those copies is **Not decided**.

### A new identity's keys, and adding a key the browser makes
Where the keys of a new identity come from, what to watch when another browser-made key is added, and how the
browser asks for the password when it needs it again. The owner console's code is in odin-js; what is said of it
here was read there and run in a browser against a local server **(V, odin-js)**.

**Where a new identity's keys are made**

- **The server's keys** (`MK` and what it locks, the server-made key pairs) are made on the server, at the moments
  the tables above name.
- **The browser's keys:** `ZKMK` and `Sign-PK` are made by one function of the owner console,
  `ensureZeroKnowledgeKeys` (`packages/apps/owner-app/src/provider/auth/ZeroKnowledgeProvider.ts`). It runs after
  every password login, while the browser still has `pw`, makes what is missing and leaves the rest alone. It also
  makes the built-in private drives' keys and any `AppZkK` or app copy still missing; an app's own private drive
  and its `AppZkK` can be made earlier, where the owner installs the app or signs it in **(V, odin-js)**.
- **For a new identity that login is part of creating the account:** the first-run page sets the password and logs
  in straight away (`FirstRun.tsx`). For an identity that exists already it is the next password login. A session
  that began before a key shipped has none until then **(V, odin-js)**.

**A new identity's first login comes before its setup**

The first-run login happens before the setup wizard has run `initialize`, so the identity has no drives and no
apps yet. The login's steps run in this order **(V, odin-js; run in a browser)**:

1. `ZKMK` is made and stored (`POST security/zk/keys`), and kept for the session as `aes(SessK, ZKMK)`.
2. `Sign-PK` is made and stored (`POST security/zk/signing-key`), beside step 3.
3. The Shard Recovery drive is converted. **On a new identity the server refuses this** (`InvalidDrive`: the drive
   is not there yet), and the login's key steps stop here.
4. The built-in private drives, each app's `AppZkK` and copies, the recovery deal and the takeover.

After the setup the wizard finishes the drives and the apps' keys with the session's `ZKMK` (`useInit.ts`,
`completeZkDrivesAndAppKeys`), and deals the automatic recovery when the owner chose it. The conversion and the
takeover wait for the second password login.

So a key that needs nothing from the setup belongs with steps 1 and 2. A key that needs a drive or an app belongs
in step 4 and in what the wizard finishes, or a new identity has none until its second login. That is the fault a
step placed after step 3 has, and no test shows it unless its server refuses the conversion as the real one does.

**Adding a key the browser makes**

- **Storage:** the public half openly, the private half locked by `ZKMK` (or by the key it belongs under), stored
  as given. The server checks only the shape and never opens it.
- **A record of its own,** not a member of `ZkKeyRecord`: the password, phrase and deal flows write that record
  back whole and would erase a key stored in between (`ZkSigningKeyRecord` is the example) **(V)**.
- **Stored only when there is none:** an insert, and a refusal after it (9008), so two first logins can't both win
  and a stale tab can't replace the key **(V, tested)**.
- **Read with the status** (`GET security/zk`), so the login knows what is missing without another call **(V)**.
- **Made in `ensureZeroKnowledgeKeys`,** in the step its needs allow (above). Its failure is logged and does not
  stop the login; the next login tries again. The login gives all these steps 10 seconds before it moves on
  (`useAuth.ts`), so a new step must not hold up the others **(V, odin-js)**.
- **Say what a password change and a reset do to it.** A password change re-locks `ZKMK` only. A reset with
  today's master key deletes the zero-knowledge record (`ZeroKnowledgeKeyService.DeleteAsync`); whatever `ZKMK`
  locked is lost with it **(V)**.
- **A new route or field is discussed first** ([`ARCHITECT.md`](../ARCHITECT.md)).
- **Run it in a browser on a new identity** before it merges: the first-run page, then the setup.

**When the browser needs the password again**

The browser opens `ZKMK` from `aes(SessK, ZKMK)` in its storage. When that is missing (a session from another
browser, storage cleared, a login from before the session key) it has to ask for `pw`. It asks on a page that
already does, never in a new dialog **(V, odin-js; run in a browser)**:

- **On a consent page** (an app is installed, or asks for more): the page's own password field
  (`ZkPasswordField`, `useZkPasswordPrompt`). The request throws `ZkPasswordNeededError` before anything is saved,
  the field appears, and the request is made again with the password. The key is used for that request and kept
  for the session when it can be.
- **Anywhere else:** the login page, shown to an owner who is logged in, with a reason and the way back
  (`loginHref(returnUrl, { redeal: … })`; the reasons are in `hooks/auth/loginQuery.ts`, their texts in
  `templates/Login/Login.tsx`). It is a full password login, so it also runs every step above, and then returns.
  Nothing was saved before it, so the owner does the action again. A new case adds a reason and its text.

Either way nothing that depends on the key is saved before the key is at hand.

## ⚠ Why the phrase, not ZKMK, guards the password

This is the part to read slowly.

**The rejected design** (never released):
- `EncPw_bip` was `aes(ZKMK, pw)`.
- `Bip-RK` was `hkdf(ZKMK, …)`.

**The hole, step by step:**
1. Someone learns your password once (phished, shoulder-surfed).
2. They log in. The browser code gives them `ZKMK` (that's how your own browser gets it).
3. You notice and change your password. `ZKMK` doesn't change; only `EncZKMK` is re-locked.
4. They still hold `ZKMK`. With no login at all they could now:
   - fetch `aes(ZKMK, new pw)` from the recovery read and **read your new password**;
   - compute `Bip-RK = hkdf(ZKMK)` and **reset your password**.
5. They never needed the phrase, so the 14-day wait before the phrase is shown didn't apply.

**As built:**
- `Bip-RK = hkdf(BipK, …)`: only the phrase gives it.
- `EncPw_bip = seal(Bip-PK-Pub, pw)`: your browser writes it at login without the phrase, using
  `Bip-PK-Pub`; only `Bip-PK-Priv` opens it, and only `BipK` opens `Bip-PK-Priv`.
- Nothing `ZKMK` opens reads `EncPw_bip` or makes `Bip-RK`. A test proves it **(V)**.

**What the same attacker can still do:** write junk as `EncPw_bip` while they know the password.
Recovery then finds junk and falls back to `Bip-RK`, which they can't make. We decided against a check
value or rewriting the copy at every login: whoever writes junk knows the password, so a check
can't tell junk from good, and a check bound to `ZKMK` would let them test guesses at your new
password.

**What still never changes:** `ZKMK`, like `MK` today. Using it needs a session, which needs the
current password.

## Recovery with friends, and the automated deal

Plan and as-built notes: [zero-knowledge-recovery-plan.md, Building the friends pair](zero-knowledge-recovery-plan.md#building-the-friends-pair)
and [Building the automated deal](zero-knowledge-recovery-plan.md#building-the-automated-deal).

The automated deal is a deal like a friend deal, made by the same browser code, to the host's
automated identities, all automatic: it gives back the password too. Every automatic holder, an
automated identity or an automatic friend, releases its shard only once the owner clicks a link it
emailed them itself. So the automated deal trusts the owner's inbox: that is its point, for owners
who want only a password reset. A deal with a gated friend never does.

**The simple model, and the one step it needs.** The friends' shards rebuild a random 128-bit `SmrK`,
and `SmrK` gives back the password. Recovery works with just `aes(SmrK, pw)`. A password change breaks
it: the copy then holds the old password, and to store the new one the browser needs `SmrK`, which
nobody holds (only the friends' shards together make it).

So `SmrK` opens a key pair, as `BipK` does:
- `SmrK` opens `Smr-PK-Priv`, and `Smr-PK-Priv` opens `EncPw_smr`: **the password**.
- `Smr-PK-Pub` is stored, so a password change seals the new password with it, without `SmrK` and
  without touching the friends.
- Recovery is still "shards → `SmrK` → password".

Rejected:
- **Keeping `SmrK` locked by `ZKMK`**, so a password change can re-lock the copy. That is the hole
  above: anyone who once knew the password opens `ZKMK`, then `SmrK`, then every
  later password.
- **Dealing again at every password change** (today's server rotation, moved to the browser). A
  password change would have to reach every friend, and while one can't be reached, the deal keeps
  the old password. A friend deal is never rotated **(V)**.

**A junk copy.** Anyone who knows the current password can seal junk as `EncPw_smr`, as with
`EncPw_bip`. `Smr-RK` repairs it, and `EncZKMK_smr` keeps `ZKMK` across that reset: the same steps
as phrase recovery, step 4.

### Dealing to friends
1. The owner console's browser makes `SmrK`, `Smr-PK` and `Smr-RK`, and the copies above **(V)**.
2. It splits `SmrK` into one piece per friend and locks each piece with its own `ShardKey`, as
   `CreateShards` does for a server-made deal **(V)**.
3. **Gated friend** (must approve): the browser fetches the friend's Shard Recovery `WO-PK-Pub` and
   makes the shard a deposit sealed to it. The server refuses a friend whose drive isn't zero
   knowledge (9020), or a shard not sealed to their current key **(V)**.
   **Automatic friend:** the shard keeps today's form; their server releases it once the owner
   clicks the link it emails.
4. Fewer automatic friends than the threshold, and a threshold of at least 2, so the owner's inbox
   alone can never rebuild `SmrK`; at least one gated friend must approve. The browser and the
   server both refuse otherwise (9021), except for the automated deal: its players exactly the
   host's automated identities, all automatic **(V)**.
5. The browser posts the deal: the shards, the dealer package, the copies and `Smr-RK`. The server
   stores the dealer package, locks `EncMK_smrRK`, deletes a server-made deal's `EncMK_auto`, and
   sends the shards, as today **(V)**.
6. The next password login writes `EncPw_smr` **(V)**.

The automated deal is dealt the same way, at first run, from the security page, or by a password
login that finds the server-made one (`DealNeedsDealing`), which also writes `EncPw_smr` at once
**(V)**. A recovery email change deals the deal again the same way: each shard hashed the address
(trimmed, lower case; a server-made deal hashed it as stored), so the verify link sends the owner to
the login, which re-deals to the same holders and writes `EncPw_smr` **(V)**. Not flagged: a deal
whose package records no hash (from before), and an automated deal on a host without automated
identities, which no login could deal again **(V)**.

### Password change (with the friends pair)
As above, plus `seal(Smr-PK-Pub, new pw)` in the same request. Nothing is dealt again **(V)**.

### Recovery (forgot password, no login)
1. The recovering browser makes `Tmp-PK` and starts recovery with `Tmp-PK-Pub`. The server keeps it
   with the email's one-time link **(V)**.
2. The email link only opens the recovery page, which posts the link with `Tmp-PK-Pub`. Another key
   is refused (9022) before the link is used up **(V)**. Why: anyone can start recovery, and without
   this check the friends would seal their shards to a stranger's key.
3. The dealer's server asks each holder, with `Tmp-PK-Pub`. The start email already said whom to ask
   and who will email a link **(V)**.
   - **An automatic holder** checks the recovery address the dealer sends against the hash it stored
     at the deal, and emails it a link with a code (only the code's hash is kept; seven days, until a
     newer email replaces it; at most one email per five minutes). The click, on any device, posts the
     code to the dealer's server, which passes it on; the holder seals `aes(ShardKey, piece)` to
     `Tmp-PK-Pub` and releases it. A click doesn't use the link up, and the dealer keeps one copy of
     each shard however often it comes **(V)**.
   - **A gated friend** approves in their console: their browser opens `ZKMK`, then `DrvK`, then
     `WO-PK-Priv_friend`, then `FileKey`, then the content, and seals `aes(ShardKey, piece)` to
     `Tmp-PK-Pub`.
   - Either way the holder learns nothing: the piece stays locked by `ShardKey` **(V)**.
4. The dealer's server takes a shard only from its own player, and only if it is sealed to
   `Tmp-PK-Pub` **(V)**. While shards come in, the status shows the counts, and the holders with
   which are in, sealed to `Tmp-PK-Pub` for the browser that started **(V)**.
5. At the threshold it sends one email without a link: "go back to the browser where you started"
   **(V)**.
6. That browser fetches the recovery bundle, sealed to `Tmp-PK-Pub`: the dealer package's
   envelopes, the collected shards and `Smr-PK-Pub`, `EncSmr-PK-Priv`, `EncZKMK_smr` and `EncPw_smr`.
   It opens every piece with `Tmp-PK-Priv` and then its `ShardKey`, and rebuilds `SmrK` with the
   dealer's indexes. If one piece spoils the rebuild it tries subsets. Then `SmrK` opens
   `Smr-PK-Priv`, which opens `EncPw_smr`: **the password**, shown only in this browser **(V)**.
7. If `EncPw_smr` is missing or junk: `Smr-RK` and a new password, as phrase recovery step 4. The
   same request ends recovery mode **(V)**.
8. **A server-made deal** (not yet dealt again): the bundle has no copies, and the browser rebuilds
   `AutoK` with the dealer's envelope indexes (the server shifts old 0-based positions to the piece's
   x first) and sends it with a new password. That is a reset with today's master key (above) **(V)**.

## Who can do what

| Attacker | Can | Can't |
|---|---|---|
| A stolen session (no password) | what the owner console can do until it expires or a reset ends it | the handover, the takeover, write `EncPw_bip`: each needs a fresh proof of `pw` **(V)** |
| Someone who knew the password once | log in until it changes; write junk `EncPw_bip` meanwhile; leave app tokens, a Shamir deal or a recovery email behind (#2005) | read a later password; reset without the phrase; read the phrase before the 14-day wait (except the one-time handover window, accepted) |
| Someone with the phrase | recover the password; reset it | nothing less: the phrase is the master recovery secret |
| Anyone, starting a recovery | make the owner get a recovery email | get shards sealed to their own key: the link checks the browser's key before it is used up **(V)** |
| A gated friend | approve or not | read their piece: it stays locked by `ShardKey` **(V)** |
| Someone with the owner's inbox | with the automated deal, recover the account and its zero-knowledge data, by design | with a gated friend in the deal, rebuild `SmrK`: the automatic shards are below the threshold **(V)** |
| The dealer's server taken over, or a copy of its data and peer credentials | ask the holders; read the dealer package | get an automatic shard without the link the holder emails the owner **(V)**. (Running the server live, they could serve the console code that reads `pw` at the next login: a limit of any web app.) |
| A database copy | `PwHash` (offline guessing at pbkdf2 cost, as today); every locked value | open any zero-knowledge value without `pw` or `BipK`; open `MK` without a session's MK-KEK; sign as the identity |
| The server operator, live | today's `MK` during a session; `BipK` until the takeover (accepted, like converting a drive with its existing key); `Bip-RK` and `Smr-RK` when they are set, which reset the password but open nothing zero knowledge; publish another key as the identity's signing key | `ZKMK`, `BipK` after the takeover, `SmrK`, `pw`; `Sign-PK-Priv`, so it can't make a signature the identity's own signing key verifies |
| An app that may sign | sign as the identity, on its devices, for as long as the identity keeps its signing key: removing its permission or its copy doesn't take back a key a device already opened | `ZKMK`, or anything it locks that the app wasn't given a copy of |
