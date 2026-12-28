# Architect: odin-core

What Michael has said about the server (2026-12-25, unless a line says otherwise). A design that goes against one of
these says so, and why.

## Principles

What holds for every change today.

- **Drive types behave the same.** Prefer one rule for every drive type over a rule per type. A difference needs a
  reason a reader can check.
- **The database schema changes only after it is discussed.** A table, a column, an index or a migration: stop and
  ask first, with what it is for and what was tried without it.
- **A new field in a data structure is discussed first.** That is any structure that is stored or sent: a file's
  header and metadata, an API request or response, what goes to another identity's server.
- **A new API route is discussed first,** and an existing API is reused where it can do the job.
- **A permission rule follows [`docs/security-model.md`](docs/security-model.md).** Read it before adding, changing or
  centralizing a check.
- **The database: no ORM, and both SQLite and PostgreSQL.** A table is defined once and its CRUD class is made by the
  SQL generator (the files marked "auto generated": change the definition, not the file). Other queries are SQL
  written by hand beside it. Everything runs on both databases.
- **Cryptography goes through the existing types.** Keys, IVs and envelope encryption are not handled outside them.
- **AES-GCM is preferred for encrypting data; AES-CBC stays for video streaming.**
- **A key the server must never be able to use is made in the owner's browser,** at a password login, and stored
  locked by the zero-knowledge master key. Where a new identity's keys are made, the order they are made in, and
  what to watch when adding one: [`docs/owner-keys.md`](docs/owner-keys.md), "A new identity's keys, and adding a
  key the browser makes".
- **No new password dialog.** When the browser needs the owner's password again, it asks on a page that already
  asks for it: a consent page's own password field, or the login page with a reason and a way back. The same
  section says how.
- **A file's version tag is the reliable mark that its content changed.** `updated` also moves when a reaction, the
  transfer history, the local app data or a share changes. Which of the two a client reads depends on what it is
  looking for.
- **An app's install request is its whole definition.** The server's own descriptions of the pre-installed apps are
  only for setting up a new identity: on an install, the request wins, and the server neither checks it against them
  nor fills anything in from them.
- **The server decides only for the system drives; everything else comes from the client** (2026-12-28). The system
  drives are the core apps' drives: the server defines them and makes them, or has the owner's browser make one
  that is Private from the server's definition, and no request changes what they are. Every other drive, a
  pre-installed app's included, is what its app's request says. (`Reserved.IsSystemDrive` in the code is a wider
  set, the drives the owner may not rename or delete: it also holds the pre-installed apps' drives.)
- **Which apps are pre-installed can differ per host.** The core apps are mandatory: every identity has them and
  they can't be uninstalled. The pre-installed ones are entirely optional, so nothing in the server relies on one
  being there. (Today the list is in code and the same on every host; it is to move to the host's configuration.)
- **No code for older servers,** for the time being: we run the server farm ourselves, so there are none.

## To clean up soon

Near-term clean-up of what exists, ahead of new features.

- **Every drive gets the right sharing model.** Go through all drives: many that are something else today need to be
  Private Share, and some may need to be Private.

## Being replaced

What exists today and is to go, and what takes its place.

- **The channel type drive is to be retired,** when it can be. Build nothing new for it; what it needs meanwhile is
  kept small and easy to remove (the `isCommunityChannel` mark in a contact's keys is such a thing).
- **The community moves to a Private Share drive.** There a post is one file on the host's drive, and who may edit it
  is its share row's `Write` bit.
- **The feed is a hack, to be replaced by drive subscriptions** (below). Build nothing new on the feed's own paths.
- **The V1 API is to be retired soon;** V2 takes its place. New routes go on V2.

## Where things are going

Not a roadmap: there is no order and there are no dates, and nothing here is being built until its own issue says so.
What it asks of today's work is to not build against it.

- **Drive subscriptions** (also called data subscriptions: the same thing). One feature for every drive, not one per
  kind of data.
  - They replace the feed (see "Being replaced"). The feed shows the direction: read its paths for how a subscription
    to a drive is meant to work, not as the design.
  - The profile drive is a wanted case: when your profile data changes, your connections are notified, or get a copy.
    Which of the two is not decided.
- **Post-quantum public keys.** The public-key cryptography is to be replaced by one that holds against a quantum
  computer. The issue is [#2395](https://github.com/homebase-id/odin-core/issues/2395): the findings for each
  platform, what we are waiting for, and the open questions. Michael's requirements (2026-12-25); a pick has to meet
  all of them:
  - **Both uses:** signing and public key exchange. Two algorithms are acceptable; one key would be nice.
  - **In the browser's own APIs** (Web Crypto), not a library the page brings.
  - **On every part of the platform:** C#, Kotlin Multiplatform and Rust, besides the browser.
  - **Works in YouAuth with browser redirects, and YouAuth keeps its flow** (decided 2026-12-26): the keys stay in
    the URLs, with no new endpoint and no extra round trip. Measured on a real Chat sign-in: the longest URL is about
    2,200 characters today and about 4,200 with a post-quantum key; the server's limit is 8,192 bytes.
  - **Pick the best replacement.** Not decided. Candidate so far: `MLKEM768-X25519` (or `ML-KEM-768` alone) for
    exchange and `ML-DSA-65` for signing, both made from one seed.

  New formats carrying a public key or a sealed value leave room for it: a version or algorithm mark, and no fixed
  key length. (The architect's addition, not Michael's words.)
