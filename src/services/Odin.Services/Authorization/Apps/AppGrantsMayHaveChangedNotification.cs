using System;
using Odin.Services.Mediator;

namespace Odin.Services.Authorization.Apps;

/// <summary>
/// An app's grants may have changed, once committed: its registration, or what it owns.  The sockets carrying the app read
/// them again.  Null <see cref="AppId"/>: any app's.
/// </summary>
public class AppGrantsMayHaveChangedNotification : MediatorNotificationBase
{
    public Guid? AppId { get; init; }
}
