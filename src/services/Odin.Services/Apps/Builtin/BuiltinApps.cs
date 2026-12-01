using System;
using System.Collections.Generic;
using System.Linq;
using Odin.Core;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Drives;
using Odin.Services.Drives.Management;
using Odin.Services.Membership.Circles;

namespace Odin.Services.Apps.Builtin;

/// <summary>
/// The apps that ship with an identity, each with the drives and circles it owns.
/// </summary>
/// <remarks>
/// <b>Nothing reads this yet.</b>  It is the target shape, built alongside the lists that currently
/// express the same facts separately -- <c>EnsureSystemDrivesExist</c>, <c>EnsureBuiltInApps</c>,
/// <c>SystemDrives</c> and the circle constants.  Each becomes a projection of
/// <see cref="All"/>.
///
/// <para>
/// Not every app here is built-in: <see cref="WellknownAppDefinitionBuiltIn"/> says which are
/// configured when an identity is initialized.  The rest own drives and circles but arrive only when
/// the owner installs them.
/// </para>
///
/// </remarks>
public static class BuiltinApps
{
    // ============================================================================================
    // THE TREE
    // ============================================================================================
    //
    /// <summary>
    /// The apps an identity is configured with: registered, their drives created, their circles
    /// provisioned.  <see cref="BuiltinProvisioner"/> walks exactly this list.
    /// </summary>
    public static readonly IReadOnlyList<WellknownAppDefinition> Builtin =
    [
        new(SystemAppConstants.ChatAppId, "Chat", (OdinSlug)"chat",
            Drives:
            [
                BuiltinDrives.ChatDrive,
                BuiltinDrives.StickerDrive
            ],
            Circles: [BuiltinCircles.ChatCircle],
            Permissions: new PermissionSet(
                PermissionKeys.ReadConnections,
                PermissionKeys.SendPushNotifications,
                PermissionKeys.ReadConnectionRequests,
                PermissionKeys.SendIntroductions,
                PermissionKeys.UseTransitRead,
                PermissionKeys.UseTransitWrite,
                PermissionKeys.ManageContacts,
                PermissionKeys.ManageProfile,
                PermissionKeys.ReadCircleMembership,
                // Kept for Chat alone: see SystemAppConstants.ChatAppRegistrationRequest.
                PermissionKeys.ManageCircleMembership),
            Uninstallable: false),

        new(SystemAppConstants.ContactsAppId, "Contacts", (OdinSlug)"contacts",
            Drives:
            [
                BuiltinDrives.ContactDrive,
                BuiltinDrives.ProfileDrive
            ],
            Circles: [BuiltinCircles.FriendsCircle],
            Permissions: new PermissionSet(),
            Uninstallable: false),

        new(SystemAppConstants.EmailAppId, "Email", (OdinSlug)"email",
            Drives: [BuiltinDrives.EmailDrive],
            Circles: [BuiltinCircles.EmailCircle],
            Permissions: new PermissionSet(),
            Uninstallable: true),
        
        new(SystemAppConstants.LocationAppId, "Location", (OdinSlug)"location",
            Drives: [BuiltinDrives.LocationDrive],
            Circles: [BuiltinCircles.EmergencyLocationAccessCircle],
            Permissions: new PermissionSet(),
            Uninstallable: true),

        new(SystemAppConstants.FeedAppId, "Feed", (OdinSlug)"feed",
            Drives:
            [
                BuiltinDrives.FeedDrive,
                BuiltinDrives.PublicPostsChannelDrive
            ],
            Circles: [BuiltinCircles.FeedCircle],
            Permissions: new PermissionSet(
                PermissionKeys.ReadConnections,
                PermissionKeys.ReadConnectionRequests,
                PermissionKeys.ReadCircleMembership,
                PermissionKeys.ReadWhoIFollow,
                PermissionKeys.ReadMyFollowers,
                PermissionKeys.ManageFeed,
                PermissionKeys.UseTransitWrite,
                PermissionKeys.UseTransitRead,
                PermissionKeys.PublishStaticContent,
                PermissionKeys.SendPushNotifications),
            Uninstallable: false),

        new(SystemAppConstants.HomePageAppId, "HomePage", (OdinSlug)"homepage",
            Drives: [BuiltinDrives.HomePageConfigDrive],
            Circles: [BuiltinCircles.HomePageCircle],
            Permissions: new PermissionSet(),
            Uninstallable: false),


        new(SystemAppConstants.RecoveryAppId, "Recovery", (OdinSlug)"recovery",
            Drives: [BuiltinDrives.ShardRecoveryDrive],
            Circles: [BuiltinCircles.RecoveryCircle],
            Permissions: new PermissionSet(),
            Uninstallable: false),

        // Owns the transient drive.

        new(SystemAppConstants.SystemAppId, "System", (OdinSlug)"system",
            Drives: [BuiltinDrives.TransientTempDrive],
            Circles: [],
            Permissions: new PermissionSet(),
            Uninstallable: false),

        new(SystemAppConstants.MomentsAppId, "Moments", (OdinSlug)"moments",
            Drives: [BuiltinDrives.MomentsDrive],
            Circles: [BuiltinCircles.MomentsCircle],
            Permissions: new PermissionSet(),
            Uninstallable: true),
        
        new(SystemAppConstants.WebdropAppId, "Webdrop", (OdinSlug)"webdrop",
            Drives: [BuiltinDrives.WebDropDrive],
            Circles: [BuiltinCircles.WebdropCircle],
            Permissions: new PermissionSet(
                PermissionKeys.ReadConnections,
                PermissionKeys.SendPushNotifications,
                PermissionKeys.ReadConnectionRequests,
                PermissionKeys.SendIntroductions,
                PermissionKeys.UseTransitRead,
                PermissionKeys.UseTransitWrite,
                PermissionKeys.ManageContacts,
                PermissionKeys.ManageProfile,
                PermissionKeys.ReadCircleMembership),
            Uninstallable: true),
        
        new(SystemAppConstants.VaultAppId, "Vault", (OdinSlug)"vault",
            Drives: [BuiltinDrives.VaultDrive],
            Circles: [BuiltinCircles.VaultCircle],
            Permissions: new PermissionSet(),
            Uninstallable: true),

        new(SystemAppConstants.FilesyncAppId, "Homebase Filesync", (OdinSlug)"filesync",
            Drives: [BuiltinDrives.FilesyncDrive],
            Circles: [BuiltinCircles.FilesyncCircle],
            Permissions: new PermissionSet(),
            Uninstallable: true),

        new(SystemAppConstants.PhotobaseAppId, "Homebase Photos", (OdinSlug)"photobase",
            Drives: [BuiltinDrives.PhotobaseDrive],
            Circles: [BuiltinCircles.PhotobaseCircle],
            Permissions: new PermissionSet(),
            Uninstallable: true),
    ];

    /// <summary>
    /// Apps we know about that an identity does not start with.  They own drives and circles, but those
    /// arrive only when the owner installs the app.
    /// </summary>
    /// <remarks>
    /// Three of them own a drive that every identity already has, because it was seeded before ownership
    /// existed -- Lists, Moments and Vault.  A migration has to stamp those, which is the one reason
    /// this list is not simply inert.
    /// </remarks>
    public static readonly IReadOnlyList<WellknownAppDefinition> Wellknown =
    [
        new(SystemAppConstants.CommunityAppId, "Community", (OdinSlug)"community",
            Drives: [BuiltinDrives.CommunityDrive],
            Circles: [BuiltinCircles.CommunityCircle],
            Permissions: new PermissionSet(),
            Uninstallable: true),
        
        new(SystemAppConstants.SocialSyncAppId, "Social Sync", (OdinSlug)"social-sync",
            Drives: [],
            Circles: [BuiltinCircles.SocialSyncCircle],
            Permissions: new PermissionSet(),
            Uninstallable: true),
        
        // BuiltinDrives.ListsDrive is seeded despite its app not being built-in, because Chat's circle-member
        // grant names it and issuing a grant for an absent drive throws (BuiltinProvisioner.CarryOverDrives).
        //
        // new(SystemAppConstants.ListsAppId, "Lists", (OdinSlug)"lists",
        //     Drives: [BuiltinDrives.ListsDrive],
        //     Circles: [BuiltinCircles.ListsCircle],
        //     Permissions: new PermissionSet()),
    ];

    /// <summary>Every app we know about, built-in or not.</summary>
    public static readonly IReadOnlyList<WellknownAppDefinition> All = [..Builtin, ..Wellknown];

    //

    //
    // Projections. Each replaces a list that currently states the same facts independently.
    //
    /// <summary>Drives a new identity is configured with.</summary>
    public static IEnumerable<CreateDriveRequest> SeededDrives => Builtin.SelectMany(a => a.Drives);

    /// <summary>Circles a new identity is configured with.</summary>
    public static IEnumerable<CircleDefinition> SeededCircles => Builtin.SelectMany(a => a.Circles);

    /// <summary>
    /// The seeded drives defined Private or SelectiveShare (Vault, Email, Filesync, Photos): setup never creates one, since the server would make
    /// its key; the owner's browser creates it at a password login (docs/zero-knowledge-drive-api-plan.md, 4.7).
    /// </summary>
    public static IEnumerable<CreateDriveRequest> BrowserMadeDrives => SeededDrives.Where(d => d.SharingModel.IsZeroKnowledgeDrive());

    /// <summary>What a new identity has before its owner's first password login: everything seeded but those drives.</summary>
    public static IEnumerable<CreateDriveRequest> DrivesMadeAtSetup => SeededDrives.Where(d => !d.SharingModel.IsZeroKnowledgeDrive());

    public static IEnumerable<Guid> BuiltinAppIds => Builtin.Select(a => a.AppId);

    /// <summary>Every drive any app owns, whether or not it is seeded.</summary>
    public static IEnumerable<CreateDriveRequest> AllDrives => All.SelectMany(a => a.Drives);

    /// <summary>Every circle any app owns, whether or not it is seeded.</summary>
    public static IEnumerable<CircleDefinition> AllCircles => All.SelectMany(a => a.Circles);

    /// <summary>Apps an owner could install before they became built-in, so their declared circle may sit under another id.</summary>
    public static bool BecameBuiltinAfterInstall(Guid appId) => AppsBuiltinAfterInstall.Contains(appId);

    private static readonly HashSet<Guid> AppsBuiltinAfterInstall = [SystemAppConstants.FilesyncAppId, SystemAppConstants.PhotobaseAppId];

    private static readonly HashSet<Guid> DeclaredCircleIds =
        AllCircles.Select(c => c.Id.Value).ToHashSet();

    private static readonly HashSet<(Guid AppId, OdinSlug Slug)> DeclaredCircleAddresses =
        SeededCircles.Where(c => AppsBuiltinAfterInstall.Contains(c.AppId!.Value)).Select(c => (c.AppId!.Value, c.Slug)).ToHashSet();

    /// <summary>
    /// True when the app tree declares this circle.  Known by its id, when the tree re-applies its owner, grant rule
    /// and designation on version upgrades; or, for Filesync and Photos, by its address: an app that became built-in after
    /// the owner installed it holds its declared circle under the id it was created with, which the upgrades, looking
    /// circles up by id, leave as the install made it (#2136).
    /// </summary>
    /// <remarks>
    /// The distinction a client needs before offering to edit any of those: a change to a declared
    /// circle is undone by the next upgrade without saying so (one found by its address, Filesync's or Photos', has its
    /// grants set to the tree's once, when its drive is made), while an app's runtime circle -- the
    /// feed app minting one per channel, say -- is owned by an app but named by nobody and stays as
    /// the owner leaves it.  App ownership alone does not separate the two, which is the mistake
    /// this exists to stop a client making.
    /// <para>
    /// Built once: the tree is static, and this is asked per circle on a page that lists them.
    /// </para>
    /// </remarks>
    public static bool IsTreeDeclaredCircle(CircleDefinition circle) =>
        DeclaredCircleIds.Contains(circle.Id.Value) ||
        (circle.AppId is { } appId && circle.Slug.HasValue && DeclaredCircleAddresses.Contains((appId, circle.Slug)));

    /// <summary>The app whose tree entry declares this circle, whatever app the stored circle now names; null for any other.</summary>
    public static Guid? TreeOwnerOfCircle(Guid circleId) => TreeCircleOwners.TryGetValue(circleId, out var appId) ? appId : null;

    /// <summary>
    /// As <see cref="TreeOwnerOfCircle(Guid)"/>, and for a Filesync or Photos circle an install made under its own id,
    /// found by its address (<see cref="IsTreeDeclaredCircle"/>), the app the address names.
    /// </summary>
    public static Guid? TreeOwnerOfCircle(CircleDefinition circle) =>
        TreeOwnerOfCircle(circle.Id.Value) ??
        (circle.AppId is { } appId && circle.Slug.HasValue && DeclaredCircleAddresses.Contains((appId, circle.Slug)) ? appId : null);

    private static readonly Dictionary<Guid, Guid> TreeCircleOwners =
        All.SelectMany(a => a.Circles.Select(c => (CircleId: c.Id.Value, a.AppId))).ToDictionary(x => x.CircleId, x => x.AppId);

    /// <summary>
    /// True when the id names an app the platform ships, whether or not it is registered here.
    /// </summary>
    /// <remarks>
    /// The exemption circle creation applies before consulting the registration table
    /// (<c>CircleDefinitionService.AssertOwningAppExistsAsync</c>): a tree app the identity has not
    /// installed may still own a circle the console makes for it.  Provisioning does not need this -- it
    /// creates its circles with validation skipped -- so the only caller is a person naming an app.
    /// <para>
    /// Read off the tree, plus the two apps that own a provisioned drive without a tree entry.  Those
    /// two are named because they are exceptions and have to be seen as such -- the alternative, taking
    /// every <c>Guid</c> declared in <see cref="SystemAppConstants"/>, makes the rule "is a constant in
    /// that file" and quietly grants ownership to the next Guid anyone adds there for any purpose.
    /// </para>
    /// </remarks>
    public static bool IsPlatformApp(Guid appId) => PlatformAppIds.Contains(appId);

    /// <remarks>
    /// Lists and Mail own <c>BuiltinDrives.ListsDrive</c> and <c>BuiltinDrives.MailDrive</c>, which
    /// <c>BuiltinProvisioner.CarryOverDrives</c> creates because the Chat and Mail registrations grant
    /// them -- while neither app is on the tree (Lists is commented out below; Mail left
    /// <c>Builtin</c> and was never added to <c>Wellknown</c>).  Both entries retire with that
    /// carry-over list.
    /// </remarks>
    private static readonly HashSet<Guid> PlatformAppIds =
    [
        ..All.Select(a => a.AppId),
        SystemAppConstants.ListsAppId,
        SystemAppConstants.MailAppId,
    ];

    /// <summary>
    /// True when the owner may uninstall this known app (#2138): every app on the tree that says so, every
    /// <see cref="Wellknown"/> one, and Lists and Mail, which own a provisioned drive without a tree entry.
    /// False for the core of the platform, and for any id the platform doesn't know (a third-party app is not
    /// built-in at all).
    /// </summary>
    public static bool IsUninstallable(Guid appId) => UninstallableAppIds.Contains(appId);

    private static readonly HashSet<Guid> UninstallableAppIds =
    [
        ..All.Where(a => a.Uninstallable).Select(a => a.AppId),
        SystemAppConstants.ListsAppId,
        SystemAppConstants.MailAppId,
    ];

    public static IEnumerable<AppDriveGrant> GrantsFor(Guid appId) =>
        BuiltinAppDriveGrants.DriveGrants.Where(g => g.AppId == appId);
}
