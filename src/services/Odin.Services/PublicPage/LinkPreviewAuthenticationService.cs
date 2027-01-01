using System.Threading.Tasks;
using Odin.Core;
using Odin.Services.Authorization;
using Odin.Services.Base;
using Odin.Services.Drives.Management;

namespace Odin.Services.PublicPage;

public class LinkPreviewAuthenticationService(IDriveManager driveManager, TenantContext tenantContext)
{
    /// <summary>
    /// What an anonymous visitor may see, whoever asks: the drives are looked up as that visitor too, since the owner gets
    /// the archived ones
    /// </summary>
    public async Task<IOdinContext> GetAnonymousContextAsync()
    {
        var anonymous = new OdinContext { Tenant = tenantContext.HostOdinId, Caller = AnonymousPermissions.Caller() };
        var drives = await driveManager.GetAnonymousDrivesAsync(PageOptions.All, anonymous);
        anonymous.SetPermissionContext(AnonymousPermissions.Create(drives.Results, tenantContext.Settings, useTransitRead: false));
        // the files in a page's data are answered as the browser app would get them, which asks V2
        anonymous.SetApiVersion(2);
        return anonymous;
    }
}
