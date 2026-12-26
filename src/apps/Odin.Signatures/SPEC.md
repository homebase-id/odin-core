# The signed envelope, version 1

A signed envelope is a JSON document, in UTF-8. It holds an envelope that describes what is signed, the signatures
of one or more Homebase identities, and the closures of a notarius publicus.

This document is the format: what is written, what is signed, and how it is checked. It is enough to implement the
format in another language. The folder [`vectors`](vectors) holds files to test an implementation with.

- [What each part is for](#what-each-part-is-for)
- [The document](#the-document)
- [Values](#values)
- [Canonical JSON](#canonical-json)
- [Contents](#contents)
- [Signing](#signing)
- [Closing](#closing)
- [Reading](#reading)
- [The two checks](#the-two-checks)
- [Instructions and attestations](#instructions-and-attestations)
- [Test vectors](#test-vectors)
- [The C# library](#the-c-library)

## What each part is for

For people who build a signing app on this.

**The envelope** is a description of what is being signed. People sign the envelope, not the document itself, so a
large document never has to be sent around to be signed, and one structure serves any kind of content.

| Member | What it is for |
|---|---|
| `Version` | which edition of the format this is, so a reader knows how to read it |
| `EnvelopeType` | what kind of thing is signed: `document`, `contract`, `attestation`, `instruction`, `smart contract` |
| `EnvelopeSubType` | a finer kind the app chooses, such as `sale`, or `key registration` for an instruction |
| `TimeStamp` | when the envelope was made, as its maker states it: ISO 8601, UTC, to the second |
| `Contents` | one entry for each stream of bytes the signatures stand for |
| `Name` (in an entry) | what the entry is, for people and apps: a file name or a payload's name |
| `ContentHash` | the fingerprint that ties the envelope to exactly those bytes; change one byte and it no longer matches |
| `ContentHashAlgorithm` | how the fingerprint was made |
| `ContentLength` | the size in bytes: a quick check, and something to show |
| `ContentNonce` | random bytes mixed into the fingerprint. It makes two envelopes for the same bytes carry different fingerprints |
| `Signers` | who is meant to sign, so anyone can tell whether the envelope is complete |
| `AdditionalInfo` | whatever the app wants signed along with the content: a title, an author, a serial number, terms |

**A signature** is one identity's statement that it signs this envelope.

| Member | What it is for |
|---|---|
| `Version` | the edition of the signature's own shape |
| `DataHash` | the fingerprint of what this signature covers, so a reader can see what was signed |
| `DataHashAlgorithm` | how that fingerprint was made |
| `Identity` | who signs: a Homebase identity, by its domain name |
| `PublicKeyJwkBase64Url` | the key to check the signature with. It is carried along so the signature can be checked without asking anyone, and so the key can be looked up later when the identity has replaced it |
| `TimeStamp` | when the signer says it signed. Only a closure's time is one others can rely on |
| `SignatureAlgorithm` | how the signature was made |
| `Role` | in what capacity the identity signs: seller, buyer, witness |
| `Signature` | the signature itself |

**A closure** (`NotariusPublicus`) is a signature by an independent party, the notarius publicus. It states that at its
time these signatures were on this envelope and that it checked them and their keys. It turns "the parties say they
signed" into something a third party can rely on later, and it fixes the set of signatures: nothing can be added or
removed afterwards without it showing.

**The order of events:** an app makes the envelope for its content; each signer signs it; when all have signed, a
notarius closes it; anyone who holds the envelope and the content can then check both.

**An app decides what a content is.** The format knows only "bytes with a name". A Homebase file can hold many
payloads, and an envelope can cover several files: the app decides how payloads and files become entries.

## The document

```json
{
  "Envelope": {
    "Version": 1,
    "EnvelopeType": "contract",
    "EnvelopeSubType": "sale",
    "TimeStamp": "2026-12-26T14:16:54Z",
    "Contents": [
      {
        "Name": "contract.pdf",
        "ContentHash": "<base64, 32 bytes>",
        "ContentHashAlgorithm": "SHA-256",
        "ContentLength": 48213,
        "ContentNonce": "<base64, 32 bytes>"
      }
    ],
    "Signers": ["odin.valhalla.com", "thor.valhalla.com"],
    "AdditionalInfo": { "title": "Sale of a boat", "price": "1500.00 EUR" }
  },
  "Signatures": [
    {
      "Version": 1,
      "DataHash": "<base64, 32 bytes>",
      "DataHashAlgorithm": "SHA-256",
      "Identity": "odin.valhalla.com",
      "PublicKeyJwkBase64Url": "<base64url of the JWK>",
      "TimeStamp": "2026-12-26T14:17:02Z",
      "SignatureAlgorithm": "ES384",
      "Role": "seller",
      "Signature": "<base64 of the raw signature, 96 bytes>"
    }
  ],
  "NotariusPublicus": [
    { "...": "the same members as a signature" }
  ]
}
```

**The document** has three members.

| Member | | |
|---|---|---|
| `Envelope` | required | an object, below |
| `Signatures` | may be left out when empty | a list of signatures |
| `NotariusPublicus` | may be left out when empty | a list of at most 100 closures, in the order they were made |

**The envelope:**

| Member | | |
|---|---|---|
| `Version` | required | the number 1 |
| `EnvelopeType` | required | text |
| `EnvelopeSubType` | optional | text |
| `TimeStamp` | required | a time, as text: `2026-12-26T14:16:54Z` |
| `Contents` | required | a list of at least one entry |
| `Signers` | optional | a list of at least one identity, none twice |
| `AdditionalInfo` | optional | an object. Its members are the app's; see [Values](#values) |

**An entry of `Contents`:**

| Member | | |
|---|---|---|
| `Name` | required | text |
| `ContentHash` | required | base64 of 32 bytes; see [Contents](#contents) |
| `ContentHashAlgorithm` | required | the text `SHA-256` |
| `ContentLength` | required | a number, 0 or more: the count of bytes |
| `ContentNonce` | required | base64 of 32 bytes |

**A signature or a closure:**

| Member | | |
|---|---|---|
| `Version` | required | the number 1 |
| `DataHash` | required | base64 of 32 bytes: the SHA-256 of what is covered |
| `DataHashAlgorithm` | required | the text `SHA-256` |
| `Identity` | required | an identity |
| `PublicKeyJwkBase64Url` | required | text: the signer's public key; see [Signing](#signing) |
| `TimeStamp` | required | a time, as text: `2026-12-26T14:16:54Z` |
| `SignatureAlgorithm` | required | the text `ES384` |
| `Role` | optional | text |
| `Signature` | required | base64 of 96 bytes |

Rules for all of it:

- **No other members.** An object of the format holds the members listed for it and no others. Only
  `AdditionalInfo` holds members of the app's choosing.
- **A member that has no value is left out.** It is never written as `null`.
- **An identity** is a Homebase identity's domain name as text: `odin.valhalla.com`. A reader refuses a name that
  breaks one of these rules, and applies no others:
  - It is 3 to 255 characters long.
  - Every character is a lower-case letter `a` to `z`, a digit `0` to `9`, a hyphen `-` or a dot `.`. So there is
    no upper case, no underscore and nothing outside ASCII: `Odin.valhalla.com` and `odin_a.valhalla.com` are
    refused.
  - The dots split the name into labels, and there are 2 to 126 labels: `localhost` is refused.
  - A label is 1 to 63 characters long. So the name does not start or end with a dot, and no two dots stand
    together.
  - A label does not start or end with a hyphen: `-odin.valhalla.com` and `odin-.valhalla.com` are refused.
- **Bytes** are written as text in standard base64 with padding (RFC 4648 section 4). `PublicKeyJwkBase64Url` alone
  is base64url without padding (RFC 4648 section 5), and so are the `x` and `y` of the JWK in it.
- **A time** is text: ISO 8601, in UTC, to the second, in exactly one spelling: `2026-12-26T14:16:54Z`. That is
  the year in four digits, the month, the day, the hour, the minute and the second in two digits each, with `-`,
  `T`, `:` and `Z` where the example has them: 20 characters, all ASCII. There is no fraction of a second and no
  offset, and `T` and `Z` are capitals.
- **A time is a real date and time.** The year is 0001 to 9999. The day exists in that month of that year, by
  the Gregorian calendar (also for years before that calendar was in use): there is no 30th of February, and a
  29th only in a leap year. The hour is 00 to 23, the minute and the second 00 to 59: there is no hour 24 and no
  second 60.
- **Times are to the second everywhere,** so what is signed is what is written. A time taken from a clock is cut
  to the whole second it is in when the envelope or the signature is made.
- **One way to write each value.** The text of an identity, of base64 and of a time is part of what is signed. A
  reader refuses an identity that breaks its rules above; base64 that is not the one standard spelling of its bytes
  (missing padding, the base64url alphabet, bits set beyond the last byte); a key text that is not the one
  base64url spelling of its bytes (see [Signing](#signing)); and a time that is not the one spelling of a real
  time: a number, `2026-12-26T14:16:54.000Z`, `2026-12-26T14:16:54+00:00`, `2026-02-30T12:00:00Z`.

## Values

A value is one of:

- **text**;
- **a whole number** from -9007199254740991 to 9007199254740991 (2 to the 53rd, less one);
- **true** or **false**;
- **an object:** members with a name and a value, no name twice;
- **a list** of values.

There is no `null` and there are no decimals. An amount goes in as text: `"1500.00 EUR"`. A time is text too, never
a number: see [the rules for a time](#the-document).

**A number is read as a browser reads it:** as an IEEE 754 double. `2`, `2.0` and `20e-1` are the same number, 2. A
number whose double is not whole, or is beyond the range, is refused: `1.5`, `2e-3`, `9007199254740992`, `1e400`.
Within the range every number is a double of its own, so no number is read as another.

**Text is Unicode.** Half of a surrogate pair is refused, written out or as an escape.

**Objects and lists are nested at most 64 levels deep.** The levels are counted from the document: the signed
envelope itself is level 1, `Envelope`, `Signatures` and `NotariusPublicus` are level 2, and `AdditionalInfo` is
level 3, so 61 more levels fit inside `AdditionalInfo`. A text, a number, true or false is not a level of its own. A
65th level is refused, by a writer as by a reader. The canonical JSON of a part (the envelope alone, for a
`DataHash`) is the same bytes wherever the levels are counted from; the count only decides what is refused.

## Canonical JSON

What is hashed and signed is never the document as it happens to be written. It is the canonical JSON of the value
covered, by [RFC 8785](https://www.rfc-editor.org/rfc/rfc8785), encoded as UTF-8. For the values above, RFC 8785
comes to this:

- **No whitespace** between tokens.
- **An object's members are sorted by name.** Names are compared as lists of UTF-16 code units, each as an
  unsigned number; a shorter name comes before a longer one that starts with it. The sorting does not follow any
  language's alphabet.
- **A list keeps its order.**
- **A whole number** is written in decimal digits with a `-` in front when negative, and nothing else: no `+`, no
  decimal point, no exponent, no leading zeros. Minus zero is `0`.
- **true and false** are written `true` and `false`.
- **Text** is written between double quotes. `"` is written `\"` and `\` is written `\\`. The characters
  U+0008, U+0009, U+000A, U+000C and U+000D are written `\b`, `\t`, `\n`, `\f` and `\r`. Any other character
  below U+0020 is written `\u` and four hex digits in lower case: `\u000f`. Every other character is written as
  it is, in UTF-8, never as an escape. Text is not normalized.

In JavaScript, for a value that holds only what [Values](#values) allows, this is `JSON.stringify` of the value with
its members sorted, as in appendix A of the RFC.

Because of this, whitespace, the order of members and the escapes used in a document do not matter. A document
written one way verifies when it is read back from another.

## Contents

A content is one stream of bytes: a file, or one payload of a Homebase file.

- **`ContentNonce`** is 32 random bytes, made new for each entry.
- **`ContentHash`** is the SHA-256 of the nonce followed by the content's bytes.
- **`ContentLength`** is the count of the content's bytes, without the nonce.

**To check a stream of bytes against an entry:** hash the nonce followed by the bytes, and count the bytes. The
stream is the entry's content when the hash equals `ContentHash` and the count equals `ContentLength`.

## Signing

One or more identities sign, each once.

**What a signer signs:**

1. Take the canonical JSON of the `Envelope` object. `DataHash` is its SHA-256.
2. Fill in the signature's members, all but `Signature`: `Version` 1, `DataHash`, `DataHashAlgorithm` `SHA-256`,
   `Identity`, `PublicKeyJwkBase64Url`, `TimeStamp`, `SignatureAlgorithm` `ES384`, and `Role` if there is one.
3. Take the canonical JSON of that signature object, without a `Signature` member. These are the bytes to sign.
4. Sign them with ES384. `Signature` is the result.

So a signature covers the envelope, with its `Signers` list, and its own identity, public key, time, algorithms and
role.

**ES384** is ECDSA on the curve P-384 with SHA-384 (RFC 7518 section 3.4). The signature is the two numbers r and s
one after the other, each as 48 bytes, big-endian: 96 bytes. This is what WebCrypto's `sign` returns for
`{ name: "ECDSA", hash: "SHA-384" }`. It is not the DER form many server libraries return; convert that.

**The key** is the public key as a JWK (RFC 7517): an object with `kty` `EC`, `crv` `P-384`, and `x` and `y`, each
base64url of 48 bytes. The JWK's JSON text, in UTF-8, is written as base64url without padding into
`PublicKeyJwkBase64Url`. The text is kept as it is; a reader does not rewrite it. Other members in the JWK are
read and not used: a browser adds `ext` and `key_ops` when it exports a key. The curve has to match the algorithm:
a key on another curve is refused.

**A JWK with a `d` member is refused.** `d` is the private key (RFC 7518 section 6.2.2): a JWK that has one is what
exporting the private key gives, `exportKey("jwk", privateKey)` in a browser. The key text is kept as it is and
goes into every copy of the envelope, so a reader does not take such a JWK as a public key, whatever its `d` holds.

**The JWK is JSON by this format's own rules,** all of it, the members that are not used included: valid UTF-8,
[values](#values) the format allows, no member twice. A reader refuses a key whose JWK breaks one of them.

**The key text has one spelling.** `PublicKeyJwkBase64Url`, and `x` and `y` in the JWK, are each base64url
without padding (RFC 4648 section 5) in the one spelling of their bytes: the characters `A` to `Z`, `a` to `z`,
`0` to `9`, `-` and `_`, and nothing else. A reader refuses a key whose text, or whose `x` or `y`, has padding
(`=`), is in the standard alphabet (`+` or `/`), holds whitespace, or has bits set beyond its last byte. This is
about how the bytes are written as text. The JWK itself, the JSON those bytes are, is as its writer made it: its
members in any order, other members beside the four, whitespace between them.

**Two JWKs are the same key** when both are on P-384 and their `x` and `y` are the same bytes. Their text may
differ.

**Who may sign:**

- An identity signs once.
- With a `Signers` list, only the identities on it sign. Without one, any identity may.
- After the first closure nobody signs.

**The order of `Signatures`:** by `TimeStamp`, earliest first; signatures with the same `TimeStamp` by `Identity`,
compared as text by code unit. A writer writes them in this order. A reader puts them in this order whatever order
they were written in. Every time has the one spelling, so comparing two `TimeStamp` texts by code unit gives the
order of the times.

**Signing in two steps.** The private key need not be where the envelope is. Steps 1 to 3 need only the public key;
step 4 needs only the bytes to sign. An app can do steps 1 to 3, have another service sign the bytes, and put the
result in.

## Closing

A notarius publicus closes the envelope with a signature of its own. The closure has the same members as a
signature and is made the same way. Only what it covers differs.

**What a closure covers:** the canonical JSON of an object with three members:

- `Envelope`: the envelope;
- `Signatures`: all signatures, in their order, each with its `Signature`;
- `NotariusPublicus`: the closures made before this one, in their order, each with its `Signature`. For the first
  closure this is an empty list, `[]`.

`DataHash` is the SHA-256 of that. For the first closure, this is the canonical JSON of the document as it stands
just before closing, with `NotariusPublicus` written as `[]`.

**More closures may follow.** Each covers everything before it: the envelope, the signatures and the earlier
closures. A document can be closed again years later, by the same notarius or another.

**An envelope carries at most 100 closures.** A notarius does not add a 101st. To check a closure, everything it
covers is put together again, the closures before it included, so the work of checking grows with the square of
their number; the limit keeps it small.

**A closure can be taken off again.** A closure is not part of what a signer signs, so removing every closure leaves
the envelope and its signatures as they were. That is how somebody signs an envelope that was closed before everyone
had signed: the closures are removed, the missing signer signs, and a notarius closes again over all the signatures.
A copy kept from before still verifies with the closures it has. A notarius may close an envelope whose `Signers`
list is not complete: the envelope is then intact and not complete.

**Before it closes, a notarius runs [the two checks](#the-two-checks):** that the envelope is intact, and that the
keys are confirmed. If either fails it does not close.

**The clock tolerance is five minutes** (300 seconds). A signer's clock may run a little ahead of the notarius'
clock, and a notarius does not refuse to close for that: a signature whose `TimeStamp` is up to five minutes after
the first closure's `TimeStamp` is accepted, by the notarius when it closes and by the intact check alike. Exactly
five minutes after is accepted; one second more is not. So the first notarius does not close when a signature is
dated more than five minutes after its closure's time: that closure would leave the envelope not intact. A later
closure's time is not compared with the signatures.

## Reading

A reader takes a document in any formatting. It refuses a document that is not a version 1 signed envelope:

- it is not JSON, or holds a value [Values](#values) does not allow, or is nested deeper than 64 levels;
- a `Version` is missing or is not 1;
- an algorithm is not the one this version knows: `SHA-256` for hashes, `ES384` for signatures;
- a required member is missing, a member has the wrong kind of value, or there is a member this version does not
  know;
- an identity breaks [its rules](#the-document);
- base64 or a time is not written the one way: for a `TimeStamp`, anything but the one spelling of a real time,
  such as a number, a fraction of a second, an offset, or a date that does not exist;
- a hash or a nonce is not 32 bytes, a signature is not 96 bytes, a key is not a P-384 JWK or its JWK has a `d`
  member;
- `Contents` is empty, or `Signers` is empty or names an identity twice;
- `NotariusPublicus` holds more than 100 closures.

A reader never guesses: a version or an algorithm it does not know is refused, not skipped.

## The two checks

Checking a signed envelope gives two results. They answer different questions and neither stands in for the other.

### Intact

The envelope and its signatures are what was signed. All of these hold:

1. The document is one a reader takes: versions and algorithms are known, and there are at most 100 closures.
2. There is at least one signature.
3. Every signature verifies: its `DataHash` is the SHA-256 of the canonical JSON of `Envelope`, and its `Signature`
   is the ES384 signature, by the key it carries, of the canonical JSON of the signature without `Signature`.
4. No identity has signed twice.
5. With a `Signers` list, every signature's identity is on it.
6. Every closure verifies the same way, its `DataHash` being the SHA-256 of what that closure covers.
7. No signature has a `TimeStamp` more than the clock tolerance, five minutes, after the first closure's (see
   [Closing](#closing)).

**Complete** is reported beside it. An envelope is complete when it is intact, it has a `Signers` list, and every
identity on the list has signed. An envelope without a list is never complete.

Intact says nothing about whose the keys are. Anyone can make a key and sign in another's name; such an envelope
is intact.

### Keys confirmed

For every signature and every closure, the key it carries is the signing key of the identity it names.

**The keys of an envelope nobody has signed are not confirmed.** With no signature nothing was confirmed, so the
answer is no, whatever would be said of any key.

How to find that out is the checker's business, not the format's. The identity can be asked for its current public
signing key, and the two keys compared; the Notarius service does this. A key the identity has since replaced is
then not confirmed: confirming it takes a record of the identity's earlier keys.

## Instructions and attestations

Both use the same envelope and are signed the same way. Checking one takes the intact check and the rule for its
content, below.

**An instruction** asks a service to carry something out. Its `EnvelopeType` is `instruction`; its
`EnvelopeSubType` says what is asked: `key registration`, `attestation`. Its `AdditionalInfo` holds `requested`,
`expiration`, `usagePolicyUrl` and, when there is any, `data`. `requested` and `expiration` are times, as text in the
one spelling of a `TimeStamp`: `2026-12-26T14:16:54Z`. It has one content, named `AdditionalInfo`: the canonical JSON
of the `AdditionalInfo` object. The requesting identity signs.

**An attestation** is an authority's statement about an identity. Its `EnvelopeType` is `attestation`. Its
`AdditionalInfo` holds `identity`, `issued`, `expiration`, `authority`, `URL`, `attestationFormat`,
`usagePolicyUrl`, `attestationId` and `data`, the data attested. `issued` and `expiration` are dates, as text by
ISO 8601: `2026-12-26`. It has one content,
named `AdditionalInfo.data`: the canonical JSON of the `data` object. The authority signs.

**The rule for the content is checked.** Whoever takes an instruction or an attestation checks that it has exactly
one content, that the content has the name above, and that its `ContentHash` and `ContentLength` are those of the
canonical JSON of what it stands for (see [Contents](#contents)): the `AdditionalInfo` object of an instruction, the
`data` object of an attestation. The signatures do not show this: an envelope with another content, signed as it
is, is intact.

**An instruction carries no closure.** It is signed and handed to the service; nobody closes it. A service refuses
an instruction that has one, before it checks any signature.

## Test vectors

In [`vectors`](vectors). Every file is JSON, in UTF-8.

| File | What it holds |
|---|---|
| `canonical-json.json` | JSON texts with the canonical text and bytes each must give, among them the examples of RFC 8785 that fit the allowed values; and texts a reader must refuse |
| `keys.json` | the test keys: for each identity its signing key, with the private half. They answer "keys confirmed" for the vectors |
| `walkthrough.json` | one envelope step by step: the content hash, the canonical JSON of the envelope and its hash, the bytes each signer signed, what the closure covers and its hash |
| `valid/*.json` | signed envelopes that are intact |
| `invalid/*.json` | signed envelopes that are not: a reader refuses them, or reads them and finds them not intact |

A file under `valid` or `invalid` has these members:

- `description`: what the vector shows; for an invalid one, the one thing wrong with it;
- `intact`, `complete`: the results a checker must give;
- `keysConfirmed`: the second result, with `keys.json` as each identity's signing key. Present when `intact` is
  true;
- `signedEnvelope`: the document. Use its text as it stands in the file: in `valid/written-another-way.json` the
  formatting is the point.

The signatures in the files were made once with the test keys. ECDSA signatures differ every time they are made, so
an implementation checks these and does not reproduce them.

## The C# library

`Odin.Signatures`, in this folder.

| To | Use |
|---|---|
| make an envelope | `new EnvelopeData(type, subType)`, then `AddContent`, `SetSigners`, `SetAdditionalInfo` |
| check bytes against a content | `EnvelopeContent.Matches(stream)` |
| sign | `SignedEnvelope.CreateEnvelopeSignature(identity, keyPassword, key, role)` |
| sign in two steps | `PrepareEnvelopeSignature`, sign the result's `GetBytesToSign()`, then `AddEnvelopeSignature` |
| close | `SignNotariusPublicusAsync(identity, keyPassword, key, isSigningKeyOf)`, or in two steps `PrepareNotariusPublicusAsync` and `AddNotariusPublicus` |
| take the closures off again | `RemoveClosures()`, then sign and close anew |
| write and read | `GetCompactSortedJson()` and `SignedEnvelope.Deserialize(json)`; a refused document throws `SignedEnvelopeException` |
| check | `CheckIntact()` gives `Intact`, `Complete` and `Problem`; `CheckKeysConfirmedAsync(isSigningKeyOf)` gives `KeysConfirmed` and `NotConfirmed` |
| get canonical JSON | `CanonicalJson.Serialize(value)` and `CanonicalJson.Parse(json)` |
| turn a DER signature into the raw form | `Es384.DerToRaw(der)` |
| check an instruction | `InstructionSignedEnvelope.VerifyInstructionEnvelope(json)`, or the same with a signed envelope that has been read: it throws when the instruction is not one to take |
| check an attestation | `AttestationManagement.VerifyAttestation(signedEnvelope)` |
| know the clock tolerance | `SignedEnvelope.ClockToleranceSeconds`: 300 |
| know the most closures | `SignedEnvelope.MaxClosures`: 100 |
| tell one envelope from another, as the three services do | `EnvelopeData.GetEnvelopeId()`: the nonce of the first content. Not a member of the format |

`isSigningKeyOf` is a function the caller supplies: given an identity and the key a signature carries, it answers
whether that is the identity's signing key. The library makes no network calls itself. `Es384.IsSameKey` compares
two keys.

A `TimeStamp` is a `UnixTimeUtc` held to the whole second: a time set on an envelope or a signature is cut to the
second it is in, and it is written and read as the text above.

In `AdditionalInfo`, text is a `string`, a whole number an `int` or a `long`, true or false a `bool`, an object an
`IDictionary<string, object>` (a `SortedDictionary<string, object>`, say), and a list an enumerable that is not a
dictionary and not a `byte[]` (a `List<object>`, a `string[]`). Anything else is refused, on setting the info and
on writing it: `null`, a decimal, a dictionary of any other type (a `Dictionary<string, string>`, a `JsonObject`)
and a `byte[]`. Bytes go in as text.
