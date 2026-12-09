using System;

namespace Odin.Services.Email;

#nullable enable

public static class EmailAddresses
{
    /// <summary>True for an address at exactly <paramref name="domain"/>, not at a subdomain of it.</summary>
    public static bool IsAt(string? address, string domain) =>
        address != null && address.EndsWith("@" + domain, StringComparison.OrdinalIgnoreCase);
}
