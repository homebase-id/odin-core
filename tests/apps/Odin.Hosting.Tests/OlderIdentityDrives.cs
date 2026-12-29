#nullable enable
using System;
using System.Threading.Tasks;
using Autofac;
using Odin.Services.Apps.Platform;
using Odin.Services.Base;
using Odin.Services.Drives.Management;

namespace Odin.Hosting.Tests;

/// <summary>
/// The drives an identity made before they were defined zero knowledge has, and keeps: Server Share, created by the
/// server at setup with its own key, with the circles and registrations of their apps.  An identity made now has none
/// of them until its owner's browser creates the drive (<see cref="PlatformApps.BrowserMadeDrives"/>).  For a test that
/// stands for such an older identity: it uses the Chat drive as a Server Share drive (#2418), or upgrades or converts a
/// Vault or Email drive.
/// </summary>
/// <remarks>
/// Product paths only, the ones setup took then: the drive manager creates the drive, and <see cref="Provisioner"/> the
/// circles and registrations that waited for it.
/// </remarks>
public static class OlderIdentityDrives
{
    /// <summary>The Chat drive alone.</summary>
    public static Task GiveChatAsync(ILifetimeScope tenantScope, IOdinContext ownerContext) =>
        GiveAsync(tenantScope, ownerContext, d => d.TargetDrive == ChatApp.ChatDrive);

    /// <summary><paramref name="definition"/> as a request that names no sharing model, which is Server Share.</summary>
    public static CreateDriveRequest ServerShare(CreateDriveRequest definition) => new()
    {
        Name = definition.Name, TargetDrive = definition.TargetDrive, Metadata = definition.Metadata, AppId = definition.AppId,
        DriveSlug = definition.DriveSlug, DriveTypeSlug = definition.DriveTypeSlug, AllowAnonymousReads = definition.AllowAnonymousReads,
        OwnerOnly = definition.OwnerOnly
    };

    /// <summary>
    /// Creates each browser-made drive <paramref name="which"/> picks that isn't there, Server Share, then the circles
    /// and registrations that waited for it.  <paramref name="ownerContext"/> carries the master key, which locks the
    /// drive's key.
    /// </summary>
    public static async Task GiveAsync(ILifetimeScope tenantScope, IOdinContext ownerContext, Func<CreateDriveRequest, bool> which)
    {
        var driveManager = tenantScope.Resolve<IDriveManager>();
        foreach (var drive in PlatformApps.BrowserMadeDrives)
        {
            if (!which(drive) || await driveManager.GetDriveAsync(drive.TargetDrive.Alias) != null)
            {
                continue;
            }

            await driveManager.CreateDriveAsync(ServerShare(drive), ownerContext);
        }

        var provisioner = tenantScope.Resolve<Provisioner>();
        await provisioner.EnsureCirclesAsync(ownerContext);
        await provisioner.EnsureAppsAsync(ownerContext);
    }
}
