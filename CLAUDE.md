# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

# How we work

## Reporting findings

When reporting a bug, review finding, or any analysis of this codebase, explicitly separate what was verified by reading code/tests from what was inferred or assumed. If a conclusion depends on an assumption about behavior outside this repo (external scripts, ops/ansible playbooks, infra config, runtime environment, etc.) or on unverified reasoning, say so directly in the same sentence as the claim -- do not state inferred conclusions as confirmed facts.

## Issues

Read [`ISSUES.md`](ISSUES.md) before working on an issue or filing one: how to read one, what to write on screen, how to weigh the options before following the fix an issue prescribes, how to stay with the problem, how its PR starts, and how to file one.

## Opening a PR

One PR solves one problem. Unrelated fixes are separate PRs, however small; no "Small fixes: …" grab-bags. If the title needs "and" or a list to say what the PR does, it is probably two PRs. Two issues share a PR only when the same change fixes both.

### Simplify, then code review

Before opening a PR that changes real code, run both passes, always in this order, each started with exactly
this prompt (`<target>` is the branch, the PR or the commit range):

```
/simplify <target>. Follow SIMPLIFY.md.
/code-review high --max-findings 15 <target>. Check the diff against CODE_REVIEW.md.
```

Read [`SIMPLIFY.md`](SIMPLIFY.md) and [`CODE_REVIEW.md`](CODE_REVIEW.md) before their passes: what each
looks for, what it may fix, and its commit. Each pass ends in a commit of its own with its counts, even one
that changes nothing; the weekly team data reads them.

A PR changes real code when `scripts/pass-stats.py <base>...HEAD`, after `git fetch origin`, reports any
line added or removed; `<base>` is `origin/` and the PR's base branch: `origin/main`, or for a stacked PR
the branch below. Real code is source, build and config files, not docs, tests, translations, resources or
comments. A PR that changes none skips both passes, and its description says so in one line.

### The description

End the description with this block, one line each, before the attribution lines. The weekly team data reads it.

```
Type: feature | fix | refactor | speed-up | docs | tests
Part of: #<tracking issue>
Fixes a problem from: #<merged PR>
Verified: <what ran: unit tests, integration tests, a local host run, bleeding edge>
```

Leave out `Part of` when there is no tracking issue, and `Fixes a problem from` unless the PR fixes something a merged PR got wrong. `Verified` names what actually ran, not what CI will run.

## Branches

Do NOT use slash (/) in Git branch names.

# The project

## Project Overview

ODIN-CORE (Homebase.ID) is a decentralized identity platform providing self-sovereign identity, encrypted storage, and peer-to-peer communication. Each identity owns a domain and runs its own server. Built on .NET 10.0 targeting both SQLite and PostgreSQL.

## Layer Structure

```
src/core/       -> Odin.Core, Odin.Core.Cryptography, Odin.Core.Storage
src/services/   -> Odin.Services (business logic)
src/apps/       -> Odin.Hosting (main web server), Odin.Cli, and supporting services
```

Dependencies flow downward: Hosting -> Services -> Core. Never reference upward.

## Multi-Tenancy

One tenant = one identity (domain). Tenant resolution happens from the HTTP host header. Per-tenant DI containers via `MultiTenantServiceProviderFactory`. All service methods receive `IOdinContext` which carries tenant, caller, and permission information -- never use `HttpContext` directly in services.

## Database

No ORM. Raw SQL with a code-first table definition pattern. Tables are classes with CRUD methods (e.g., `TableAppNotificationsCRUD.cs`). Database factories: `SqliteIdentityDbConnectionFactory` or `PgsqlIdentityDbConnectionFactory`. Migrations use `AbstractMigrator`. Both SQLite and PostgreSQL are tested in CI.

## Authentication & API Versions

Four auth schemes, each with its own controller directory:
- **Owner** (`/OwnerToken/`) -- identity owner logged into console
- **YouAuth/App** (`/ClientToken/App/`) -- owner logged into an app
- **Guest** (`/ClientToken/Guest/`) -- connected peer browsing
- **Peer CAPI** (`/PeerIncoming/`) -- server-to-server via client certificates

**V1 API** controllers live in `Controllers/{Base,OwnerToken,ClientToken}/` with route prefix `/api/owner/v1/`, `/api/apps/v1/`, etc.

**V2 API** (unified) lives in `UnifiedV2/` with route prefix `/api/v2/`. V2 uses `IAuthPathHandler` to unify auth behind a single endpoint.

## Drives & File System

The core storage abstraction. Each identity has drives containing files. `IDriveFileSystem` composes `DriveQueryServiceBase` (reads) and `DriveStorageServiceBase` (writes). File identity: `InternalDriveFileId = (DriveId: Guid, FileId: Guid)`. Two file system types: `Standard` and `Comment`.

## Peer-to-Peer

Identities connect via **Circles** (connection groups). Transit system handles encrypted file/message transport. Outgoing requests go through `PeerOutgoingTransferService` -> outbox -> background workers -> HTTP to peer. Incoming requests land in transit inbox -> `PeerInboxProcessor`. Read receipts, file transfers, and delete notifications all use this pattern.

## Events

MediatR for in-process pub/sub. Key notifications: `DriveFileAddedNotification`, `DriveFileChangedNotification`, `DriveFileDeletedNotification`. Handlers update caches, propagate to peers, and push WebSocket notifications.

## DI Registration

Autofac + Microsoft DI. System-level services registered in `Odin.Hosting/SystemServices.cs`. Tenant-level services in `TenantServices.ConfigureTenantServices`.

## Cryptography

Custom crypto layer in `Odin.Core.Cryptography`. AES-GCM (preferred) and AES-CBC (legacy). Key exchange via ECC. BIP39 mnemonic generation for recovery keys.

## Key Types

- `OdinId` -- value type wrapping a domain name (e.g., `frodo.dotyou.cloud`)
- `IOdinContext` -- request context with tenant, caller, permissions
- `InternalDriveFileId` -- `(DriveId, FileId)` tuple identifying a file
- `UnixTimeUtc` -- millisecond-precision UTC timestamp used throughout
- `ServerFileHeader` -- encrypted file header with metadata
- `LocalAppMetadata` -- per-file metadata that stays local (never sent to peers)

# Rules by topic

## Security model

**Read `docs/security-model.md` before adding, changing or centralizing any permission check.** It covers callers and their keys, circles, drive permissions and options, file ACLs, comments and reactions, envelope encryption, and the built-in system APIs (Shamir, introductions, connections, contacts) that deliberately bypass the regular checks.

It is the root of the reference docs; each of these goes deeper, and is the one to read first when the work touches its subject:

| Read | Before touching |
|---|---|
| `docs/terminology.md` | any doc or comment about drives, keys or files: the one meaning of each term (Server Share, Private, Private Share, zero knowledge, community channel, deposit, share, key-header kinds) |
| `docs/file-access.md` | who may see or change a file: a file's ACL, the `DriveAclIndex` rows, the query's ACL filter, the read rule (`CallerMayReadAsync`), shares, community channels |
| `docs/owner-keys.md` | any key or key header: what each key is called, what locks what, where it is stored |
| `docs/zero-knowledge-drives.md` | a drive's sharing model (Server Share, Private, Private Share), client-locked files, deposits |
| `docs/selective-share-plan.md` | Private Share: share rows, circle keys, the PR order and its open decisions |

## Database work in parallel

`ScopedConnectionFactory` is registered per IOC lifetime scope and holds a single connection/transaction for that scope. It is **not** safe for concurrent use: if two tasks touch the DB through the same scope at once, it throws `OdinDatabaseException: "Parallelism detected (CreateScopedConnectionAsync)"`. The request scope is one such scope, so you cannot fan out DB work across `Task.WhenAll` / `Parallel.ForEach` / `Task.Run` while sharing the ambient services.

When running DB work in parallel, give each parallel branch its own child scope and resolve the DB-touching services from it:

```csharp
await using var childScope = _lifetimeScope.BeginLifetimeScope($"MyWork:{Guid.NewGuid()}");
var svc = childScope.Resolve<SomeDbService>();
await svc.DoWorkAsync(...);
```

Inject `ILifetimeScope` to get the owning scope (Autofac supplies it automatically). Reference patterns: `PeerOutboxProcessorBackgroundService.ProcessItemThread` and `CircleNetworkIntroductionService.ProbeRecipientAsync`. `IOdinContext` is plain data and is safe to pass into a child scope; only resolved services are scope-bound. If parallelism isn't worth the scope plumbing, run the work sequentially instead.

## Building and testing

Before building, running or testing, or writing an integration test, read [`BUILD.md`](BUILD.md). A Release build always
gets `--warnaserror`: CI builds that way, and a warning fails it before any test runs.

**Flaky tests:** `docs/flakytests.md` is the register of tests that fail intermittently or only in certain environments. Check it before concluding a red test is caused by your change, and **add an entry every time you find a new one** — including ones that "just need a re-run". Confirm a failure is pre-existing by running it on a clean tree (a worktree, not `git stash`) and by checking recent `main` runs, and record that evidence in the entry.

## Releasing

Release only when asked. Before releasing to bleeding edge or production, read [`RELEASING.md`](RELEASING.md).
