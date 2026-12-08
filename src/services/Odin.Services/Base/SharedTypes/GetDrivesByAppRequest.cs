using System;

namespace Odin.Services.Base.SharedTypes;

/// <summary>Asks an identity for the drives an app owns there that the caller may read.</summary>
/// <remarks>
/// By <c>AppId</c>, not slug: the id is what is the same on every identity, and a well-known app's drives (the feed
/// app's channels) are owned under it however the app was registered.
/// </remarks>
public class GetDrivesByAppRequest
{
    public Guid AppId { get; set; }
}
