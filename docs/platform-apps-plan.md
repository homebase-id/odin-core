# Platform apps: one definition per app, in three lists

Status: built in #2256, stacked on #2252. Decisions 1-6 are built; the open questions keep their defaults (below).

Builds on #2251 (core and pre-installed apps) and #2252 (the combined v21 → v22 data upgrade).

## The problem

"Built-in" meant two different things:
- the app is on the list every identity gets;
- the app can't be uninstalled.

#2251 splits these into `CoreApps`, `PreinstalledApps` and `KnownApps`. One problem remains: an app's facts are spread over six files, even though an app now owns its drives and circles. Chat, for example, is spread over:

| File | Holds |
|---|---|
| `SystemAppConstants` | the app id |
| `WellKnownAppDrives` | the drive ids |
| `BuiltinDrives` | the drive definitions |
| `BuiltinCircles` | the circle definition |
| `BuiltinAppDriveGrants` | grants on other apps' drives |
| `BuiltinApps` | the list that ties them together |

Read on branch `preinstalled-builtin-apps`: 72 references in 18 source files use `BuiltinDrives`/`BuiltinCircles`, and `WellKnownAppDrives` and `SystemAppConstants` are used widely.

## The terms

- **Core app:** every identity has it, and the owner can't uninstall it. It's defined in code.
- **Pre-installed app:** every identity gets it, and the owner may uninstall it, for good. These are defined in code for now and move to configuration later.
- **Known app:** the platform knows it, but an identity gets it only when the owner installs it.
- **Retired app:** no longer on any list. Existing identities keep its data as it is. That data isn't protected any more, so the owner can delete it like any app's.

"Built-in" isn't used for any of these.

## The structure

One definition per app holds its id, slug, name, permissions, drives, circles, and grants on other apps' drives. The three lists are plain lists of those definitions. Everything else (protected drives, all circles, block-enumeration defaults) is worked out from the lists, not kept by hand.

```
Odin.Services/Apps/Platform/
├─ AppDefinition.cs          one shape for every app
├─ CoreApps.cs               list of core apps
├─ PreinstalledApps.cs       list of pre-installed apps (later: configuration)
├─ KnownApps.cs              list of known apps
├─ PlatformApps.cs           projections only: All, Provisioned, ProtectedDrives,
│                            AllCircles, Find(appId)
├─ Provisioner.cs            walks CoreApps + PreinstalledApps (was BuiltinProvisioner)
├─ OrphanDrives.cs           drives with no app (none, if Vault takes Wallet)
│
├─ Core/
│  ├─ OwnerConsole.cs
│  ├─ System.cs              └─ drives: TransientTemp
│  ├─ Chat.cs                ├─ drives: Chat, Sticker, Lists
│  │                         ├─ circles: Chat
│  │                         └─ grants: Feed, Public Posts, Contacts, Profile, Moments, WebDrop, Vault,
│  │                                    Email, Filesync, Photos, Location (each once its browser makes it)
│  ├─ Contacts.cs            ├─ drives: Contacts, Profile
│  │                         └─ circles: Friends
│  ├─ Feed.cs                ├─ drives: Feed, PublicPosts
│  │                         ├─ circles: Feed
│  │                         └─ grants: Sticker, Contacts, Profile, HomePageConfig
│  ├─ HomePage.cs            ├─ drives: HomePageConfig
│  │                         └─ circles: HomePage
│  └─ Recovery.cs            ├─ drives: ShardRecovery
│                            └─ circles: Recovery
├─ Preinstalled/
│  ├─ Email.cs               ├─ drives: Email (zero knowledge, made by the owner's browser)
│  │                         └─ circles: Email
│  ├─ Location.cs            ├─ drives: Location
│  │                         └─ circles: Emergency Location Access
│  ├─ Moments.cs             ├─ drives: Moments
│  │                         └─ circles: Moments
│  ├─ WebDrop.cs             ├─ drives: WebDrop
│  │                         └─ circles: Webdrop
│  ├─ Vault.cs               ├─ drives: Vault (zero knowledge, made by the owner's browser), Wallet
│  │                         └─ circles: Vault
│  ├─ Filesync.cs            ├─ drives: Filesync (made by the owner's browser)
│  │                         └─ circles: filesync
│  └─ Photos.cs              ├─ drives: Photos (made by the owner's browser)
│                            └─ circles: photobase
└─ Known/
   ├─ Community.cs           ├─ drives: Community
   │                         └─ circles: Community
   └─ SocialSync.cs          └─ circles: SocialSync
```

An app file, sketched:

```csharp
public static class Chat
{
    public static readonly Guid AppId = ...;
    public static readonly TargetDrive ChatDrive = ...;      // was WellKnownAppDrives.ChatDrive

    public static readonly AppDefinition Definition = new(
        AppId, "Chat", (OdinSlug)"chat",
        Drives:  [new CreateDriveRequest { Name = "Chat Drive", TargetDrive = ChatDrive, ... }],
        Circles: [new CircleDefinition { Name = "Chat", ... }],
        Grants:  [Grant(Feed.Drive, ...), Grant(Contacts.Drive, ...), ...],
        Permissions: new PermissionSet(...));
}
```

These fold into the per-app files and go away: `SystemAppConstants` (the app ids), `WellKnownAppDrives`, `BuiltinDrives`, `BuiltinCircles` and `BuiltinAppDriveGrants`.

## Decisions

1. **Two lists, not a flag.** Core and pre-installed are separate lists, and being on a list decides whether an app can be uninstalled. `PreinstalledApps` doesn't depend on `CoreApps`, so it can move to configuration on its own. (Done in #2251.)
2. **Chat owns the Lists drive.** It moves from the Lists app to Chat, and the Lists app goes away. Chat no longer needs a grant on someone else's drive for it, and the drive is no longer carried over without its app.
   - **The Lists circle is removed.** Nothing creates or uses `BuiltinCircles.ListsCircle`, so its definition is deleted. The old circle table migration keeps its frozen copy of the id, and any Lists circle an old identity still has is left alone.
3. **The old Mail app is retired**, the way the old Photo app was (#2214, in #2251):
   - Mail (`MailAppId`, `6e8ecfff…`) is the old Homebase Mail web app. Nothing registers it, and odin-js has no mail-app package left.
   - New identities no longer get the Mail drive, the Mail circle or Mail's grants. The server stops treating Mail as a known app.
   - Existing Mail drives and circles stay as they are and are no longer protected; the owner may delete them.
   - Email (`EmailAppId`, the zero-knowledge Email drive) isn't affected. It stays a pre-installed app.
4. **The old Photo app is retired.** (Done in #2251.)
5. **Chat stays core.** No server code outside Chat needs its drives or circle, so the reason is a product one: every identity always has messaging. This can change later.
   - **Chat's grants (#2259), since narrowed by the next item:** Read and Write on the Contacts drive (Feed and Mail stay Read only, #1614); Read on the Profile drive, which carries its storage key, since profile edits go through the Profile attribute API (`ManageProfile`); its keys as they were, `ManageContacts` and `ManageCircleMembership` included; and its circle members get the Chat drive alone, Write and React. An existing identity keeps what it holds beyond this (Profile Write, circle-member grants on Lists and Moments): no upgrade or startup check takes them away. But nothing gives them back either: a Moments uninstall takes the members' Moments grant off Chat, and reinstalling it restores only what `ChatApp` declares.
   - **Chat without the other apps' drives:** a new identity's Chat gets neither the Contact and Profile drives nor the mini apps' drives (Location, Vault, Email, WebDrop, Filesync, Photos). Each of those apps acts on its own token, and on an existing identity Chat's client gives up what it still holds (`app-drive-management/drop-grants`).
6. **Restructure before renaming.** The remaining "Builtin" names (`BuiltinApps`, `BuiltinDrives`, `BuiltinCircles`, `BuiltinProvisioner`, `BuiltinAppDriveGrants`, the `Apps.Builtin` namespace) go away with the restructure, not in a separate rename.

## Data changes (for the combined upgrade, #2252)

- **Lists drive → Chat:** every existing Lists drive is recorded as owned by the Lists app and has to be re-assigned to Chat. Grants that named the Lists app's ownership follow it.
- **Mail:** no data change; existing data is left alone.
- **Contacts drive Read-only phase (#2194, in #2252):** this phase names Mail's registration. With Mail retired it must still be safe on an old identity that has a Mail registration, and on one that has none. It cuts Feed and Mail to Read, not Chat.
- **Chat's new grants, and Photos members react and comment (phase 7, in #2252):** an existing identity gets Chat's Read and Write on the Contacts drive, its grants on Public Posts, WebDrop, Vault, Email, Filesync and Photos where those drives exist, its four feed keys, and React and Comment on the Photos circle's grant. Only adds. A new identity got the same from `ChatApp` and `PhotosApp` until Chat stopped being given the other apps' drives (Photos' grants are unchanged).

## As built

- **The app files are named `ChatApp`, `ContactsApp`, `SystemApp`, …** rather than `Chat`, `Contacts`, `System`: a class named `System` hides the `System` namespace, and `Contacts` and `Email` are namespaces of `Odin.Services` already.
- **The registration is derived from the definition** (`AppDefinition.Registration`): its grants, permission keys and circle-member grants are the definition's. The core and pre-installed apps set `RegisteredName` ("Homebase - Chat", …); a known app, which its own install registers, has none.
- **Wallet sits in Vault's file but not in its `Drives`.** Listing it there would make it provisioned and protected again, which v14 deliberately stopped. So nothing is orphaned and `OrphanDrives.cs` isn't needed.
- **`PlatformApps.ProtectedDrives` is the provisioned apps' drives**, worked out, not listed. It's the old hand-kept list without Mail's drive.
- **Mail's id is kept only as frozen copies** in the migrations that read it (v8 → v9, v21 → v22), which run unchanged.
- **The Lists drive moved in #2252**, with the code that gives a new identity the drive under Chat, so an identity made between the two PRs needs no later phase.

## Open questions

- **Wallet:** built as a drive in Vault's file that Vault's definition doesn't provision (see As built); confirm, or retire it.
- **`RedactedAppRegistration.IsBuiltIn`:** this field is in the API response, so renaming it (it now means "core") breaks clients. Kept as is for now; rename it with an odin-js and chat-kmp follow-up?
- **Pre-installed apps as configuration:** where the configuration lives, and who can change it (per server or per identity).
- **The owner console:** for now a special case outside the lists (`OwnerConsoleApp.IsOwnerConsole`, counted as core); a definition like the others later?

## Order

1. #2251: core, pre-installed and known lists (done), plus retiring Mail.
2. #2252: the combined data upgrade, plus the Lists drive re-assignment.
3. The restructure PR: one definition per app, with the remaining "Builtin" names going away.
4. Later: pre-installed apps move to configuration.
