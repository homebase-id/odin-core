using Odin.Services.Apps;
using Odin.Services.Drives;

namespace Odin.Test.Helpers;

/// <summary>
/// The app a test drive belongs to when the test names none.
/// </summary>
public static class TestDriveApp
{
    /// <summary>
    /// <paramref name="appId"/>, else the feed app for a drive of the channel type: both clients create every channel
    /// drive in the feed app, and the server knows a channel by that, not by its type (#2009). Null leaves the drive
    /// to the owner console.
    /// </summary>
    public static Guid? For(TargetDrive drive, Guid? appId) =>
        appId ?? (drive?.Type == SystemDriveConstants.ChannelDriveType ? SystemAppConstants.FeedAppId : null);
}
