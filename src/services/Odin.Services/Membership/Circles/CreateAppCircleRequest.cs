using System;
using System.Collections.Generic;
using Odin.Core;
using Odin.Core.Exceptions;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Authorization.Permissions;

namespace Odin.Services.Membership.Circles;

/// <summary>
/// A circle an app creates for itself.  No id or owning app: the server picks the id, and the caller is the owner.
/// </summary>
/// <remarks>
/// Also the shape of a circle an app declares in its install request (<c>AppRegistrationRequest.Circles</c>,
/// #1939), where <see cref="Slug"/> is required and the grants are bounded by the registration rather than the
/// caller.  Declaring one does not make it reach every device: only the first install shows the install screen,
/// so an app that needs its circle everywhere still calls <c>circles/create</c> with the same slug.
/// </remarks>
public class CreateAppCircleRequest
{
    /// <summary>
    /// The id the app wants its circle to have, declared in its install request: kept when the circle is made again
    /// (a reinstall), so other identities that address it by id (Location's emergency contacts) still find it.  Without
    /// one the server makes one.  Not taken by a later <c>circles/create</c>, which an app finds its circle by slug with.
    /// </summary>
    public Guid? Id { get; set; }

    public string Name { get; set; }

    /// <summary>
    /// The circle's address within the calling app (#1939).  When the app already holds a circle with this slug,
    /// the create returns that circle's id and changes nothing -- so setup on a second device, with no local
    /// state, finds the circle the first one made.  Optional: without it every call makes a new circle, with a
    /// slug made from <see cref="Name"/>.
    /// </summary>
    public OdinSlug Slug { get; set; }

    public string Description { get; set; }

    public string Emoji { get; set; }

    /// <summary>
    /// Only access the calling app holds itself, and on a drive it does not own, only Read with the storage key.
    /// </summary>
    public IEnumerable<DriveGrantRequest> DriveGrants { get; set; }

    /// <summary>Only permission keys the calling app holds.</summary>
    public PermissionSet Permissions { get; set; }

    /// <summary>
    /// What kind of circle it is; <see cref="CircleDesignation.Personal"/> when left out.  An app sharing a file with
    /// one person makes them an <see cref="CircleDesignation.Individual"/> circle, which grants nothing
    /// (docs/file-access.md, "Sharing with one person").
    /// </summary>
    public CircleDesignation Designation { get; set; } = CircleDesignation.Personal;

    /// <summary>
    /// Who joins it: the ones the app adds (<see cref="CircleGrantOn.None"/>, when left out), or every connection as it
    /// connects (<see cref="CircleGrantOn.Connect"/>), held to the deposit-only rule as every such circle
    /// (<c>CircleDefinitionService.AssertDepositOnlyIfAmbientAsync</c>): how a sharer reaches a member's drive to leave
    /// a marker (docs/file-access.md, "Telling someone you shared with them: markers").  Connections made before it are
    /// the app's to add (<c>enrollment-candidates</c>, <c>circles/add-many</c>).
    /// </summary>
    public CircleGrantOn GrantOn { get; set; } = CircleGrantOn.None;

    /// <summary>
    /// An app makes <see cref="CircleDesignation.Personal"/> circles, as it always has, and individual ones; the other
    /// kinds change how the owner reviews a connection (<c>CircleNetworkService.ClearReviewAsync</c>), so they stay
    /// the owner's.  It enrols by hand or on connect; enrolling through its own consent flow or at the owner's review
    /// is declared at its install only (<c>atInstall</c>).  A circle every connection joins needs <c>ReadConnections</c>
    /// (<paramref name="readsConnections"/>): the app may list its own circle's members, so through it the app would
    /// learn every new connection, which that key is for.
    /// </summary>
    /// <param name="atInstall">Declared in the app's install request, which is the app's definition and which the owner
    /// approves on the install screen: then it may enrol in any way, at the review and through the app's own flow
    /// included, as a pre-installed app's circle does (Moments' enrols at the review).</param>
    public void AssertKind(bool readsConnections, bool atInstall = false)
    {
        AssertDesignation(Designation);
        AssertGrantOn(GrantOn, readsConnections, atInstall);
    }

    /// <summary>The designation half of <see cref="AssertKind"/>, for an update that changes it.</summary>
    public static void AssertDesignation(CircleDesignation designation)
    {
        if (designation is not (CircleDesignation.Personal or CircleDesignation.Individual))
        {
            throw new OdinClientException($"An app's circle is Personal or Individual, not {designation}", OdinClientErrorCode.ArgumentError);
        }
    }

    /// <summary>The enrolment half of <see cref="AssertKind"/>, for an update that changes it.</summary>
    public static void AssertGrantOn(CircleGrantOn grantOn, bool readsConnections, bool atInstall = false)
    {
        if (!Enum.IsDefined(grantOn))
        {
            throw new OdinClientException($"An app's circle enrols in a way there is none of: {(int)grantOn}", OdinClientErrorCode.ArgumentError);
        }

        if (!atInstall && grantOn is not (CircleGrantOn.None or CircleGrantOn.Connect))
        {
            throw new OdinClientException($"An app's circle enrols by hand or on connect, not {grantOn}", OdinClientErrorCode.ArgumentError);
        }

        // One its own flow fills holds only the connections the app made
        if (grantOn is CircleGrantOn.Connect or CircleGrantOn.Review && !readsConnections)
        {
            throw new OdinSecurityException("An app's circle every connection joins lists them all, so the app needs ReadConnections");
        }
    }
}
