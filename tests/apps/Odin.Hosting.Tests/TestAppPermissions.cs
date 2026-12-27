using System.Collections.ObjectModel;
using System.Linq;
using Odin.Services.Authorization.Permissions;

namespace Odin.Hosting.Tests;

/// <summary>
/// Every permission an app may hold but the one to sign documents: the server gives that one only on an identity
/// whose browser has stored a signing key, which a test that is not about signing has not.
/// </summary>
public static class TestAppPermissions
{
    public static ReadOnlyCollection<int> AllButSigning { get; } =
        PermissionKeyAllowance.Apps.Where(k => k != PermissionKeys.SignDocuments).ToList().AsReadOnly();
}
