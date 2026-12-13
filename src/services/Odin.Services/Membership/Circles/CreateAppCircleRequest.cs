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
    /// is declared at its install only (<see cref="AssertDeclarableAtInstall"/>).  A circle every connection joins needs <c>ReadConnections</c>
    /// (<paramref name="readsConnections"/>): the app may list its own circle's members, so through it the app would
    /// learn every new connection, which that key is for.
    /// </summary>
    public void AssertKind(bool readsConnections)
    {
        AssertDesignation(Designation);
        AssertGrantOn(GrantOn, readsConnections);
    }

    /// <summary>
    /// What an install may declare: a circle that enrols in any way, Review and the app's own consent flow included.
    /// The install request is the app's definition, which the owner approves on the install screen, so a pre-installed
    /// app's install makes its circles as it defines them (Moments' enrols at the review).  A circle the app makes later
    /// by itself keeps to <see cref="AssertKind"/>.
    /// </summary>
    /// <param name="readsConnections">Whether the app holds <c>ReadConnections</c>, which a circle every connection, or
    /// every reviewed one, joins needs: through its members the app would learn of each.  One its own flow fills only
    /// holds the connections the app made.</param>
    public void AssertDeclarableAtInstall(bool readsConnections)
    {
        AssertDesignation(Designation);
        if (GrantOn is CircleGrantOn.Connect or CircleGrantOn.Review && !readsConnections)
        {
            throw new OdinSecurityException(
                $"An app's circle that every {(GrantOn == CircleGrantOn.Review ? "reviewed " : "")}connection joins lists them all, so the app needs ReadConnections");
        }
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
    public static void AssertGrantOn(CircleGrantOn grantOn, bool readsConnections)
    {
        if (grantOn is not (CircleGrantOn.None or CircleGrantOn.Connect))
        {
            throw new OdinClientException($"An app's circle enrols by hand or on connect, not {grantOn}", OdinClientErrorCode.ArgumentError);
        }

        if (grantOn == CircleGrantOn.Connect && !readsConnections)
        {
            throw new OdinSecurityException("An app's circle every connection joins lists them all, so the app needs ReadConnections");
        }
    }
}
