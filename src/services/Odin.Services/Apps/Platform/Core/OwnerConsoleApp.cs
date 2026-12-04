using System;

namespace Odin.Services.Apps.Platform;

/// <summary>
/// The owner console: the owner acting as themselves.  Core, never uninstalled, but not on <see cref="CoreApps"/>: it
/// has no definition, registration, drive or circle of its own, and is told apart by its id alone.
/// </summary>
public static class OwnerConsoleApp
{
    /// <summary>
    /// The owner acting as themselves: drives and circles the owner console creates for the identity
    /// rather than for an app -- the wallet drive, ad-hoc drives, the owner's own circles.
    /// </summary>
    /// <remarks>
    /// Every drive and circle carries an <c>AppId</c>, so "the owner's own" is a real owner rather than a
    /// null.  That is what makes <c>UNIQUE(identityId, AppId, DriveSlug)</c> cover every slug: NULLs do not
    /// collide in a unique index in either dialect, so an ownerless row's slug would be unconstrained.
    /// This is the one statement of that rule; the places that rely on it point here rather than repeat it.
    /// <para>
    /// The same id as <see cref="SystemApp.AppId"/>, which already owns what ships with an identity.  Named
    /// separately because the two readings are different -- "the platform made this" and "the owner made
    /// this, as themselves" -- and a later split would otherwise have to find every call site again.
    /// </para>
    /// </remarks>
    public static readonly Guid AppId = SystemApp.AppId;

    /// <summary>True when the drive or circle belongs to the owner rather than to an app.</summary>
    /// <remarks>
    /// A null reads the same way.  Rows predating the "every drive and circle has an owner" rule carry no
    /// <c>AppId</c>, which has always meant the owner's own, and the migration that stamps them runs after
    /// the code is deployed -- so both spellings are live at once and both answer true here.  Call sites
    /// then say what they mean ("is this the owner's?") instead of testing for a null and having to be
    /// found again when the nulls are gone.
    /// </remarks>
    public static bool IsOwnerConsole(Guid? appId) => !appId.HasValue || appId == AppId;
}
