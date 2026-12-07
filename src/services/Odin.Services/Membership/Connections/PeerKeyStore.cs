using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using Odin.Core.Cryptography.Data;
using Odin.Services.Authorization.Apps;
using Odin.Services.Authorization.ExchangeGrants;

namespace Odin.Services.Membership.Connections;

/// <summary>
/// Bundles the exchange grant and access registration given to a single <see cref="IdentityConnectionRegistration"/>
/// </summary>
public class PeerKeyStore
{
    [JsonPropertyName("masterKeyEncryptedKeyStoreKey")]
    public SymmetricKeyEncryptedAes MasterKeyEncryptedPeerKey { get; set; }

    /// <summary>
    /// The permissions granted from a given circle.  The key is the circle Id.
    /// </summary>
    public Dictionary<Guid, CircleGrant> CircleGrants { get; set; } = new();

    /// <summary>
    /// The permissions granted from being with-in a circle that has been authorized by an App.  The main key is the AppId.  The second key is the CircleId
    /// </summary>
    public Dictionary<Guid, Dictionary<Guid, AppCircleGrant>> AppGrants { get; set; } = new();

    [JsonPropertyName("accessRegistration")]
    public ServerHalfOfClientKey PeerClientKey { get; set; }

    /// <summary>
    /// if true, revokes access while remaining connected.
    /// </summary>
    public bool IsRevoked { get; set; }

    /// <summary>
    /// The store's write-without-read keypair: public key in clear, private key escrowed
    /// under this store's key store key (the Peer Key). Lets a caller without the Peer Key
    /// (e.g. an app) deposit grants it cannot read back. Null on stores created before this
    /// existed; provisioned the next time the owner grants a circle on this connection.
    /// </summary>
    public EccFullKeyData WriteOnlyKeyPair { get; set; }

    /// <summary>
    /// Grants deposited via <see cref="WriteOnlyKeyPair"/>, awaiting conversion into normal
    /// Peer-Key-encrypted circle grants when the key store key is next in scope.
    /// </summary>
    public List<DepositedGrant> DepositedGrants { get; set; } = new();

    /// <summary>
    /// Circles the owner chose that the caller could not grant at all, awaiting the app that can.
    /// </summary>
    /// <remarks>
    /// The third state a circle can be in for a connection, and the furthest from granted:
    /// <see cref="CircleGrants"/> are in effect, <see cref="DepositedGrants"/> hold real key material and
    /// only await the Peer Key, and these hold nothing and await an app that can source the keys.
    /// </remarks>
    public List<PendingEnrollment> PendingEnrollments { get; set; } = new();

    [JsonIgnore]
    public bool HasPendingDeposits => DepositedGrants?.Count > 0;

    /// <summary>
    /// Deposits for circles the member is not in yet.  A <see cref="DepositedGrant.Regrant"/> is left out: its circle
    /// is held already, so it is not a pending membership.
    /// </summary>
    [JsonIgnore]
    public IEnumerable<DepositedGrant> PendingDeposits => DepositedGrants?.Where(d => !d.Regrant) ?? [];

    [JsonIgnore]
    public bool HasPendingEnrollments => PendingEnrollments?.Count > 0;

    /// <summary>Takes a circle off this connection: its grant, the app grants made through it, and its deposit.</summary>
    public bool RemoveCircle(Guid circleId)
    {
        var removed = CircleGrants.Remove(circleId);
        removed |= DepositedGrants?.RemoveAll(d => d.CircleId == circleId) > 0;
        foreach (var appCircleGrants in AppGrants.Values)
        {
            removed |= appCircleGrants.Remove(circleId);
        }

        return removed;
    }

    /// <summary>Takes an app off this connection: its grants, the grants it deposited, the enrollments it owns or asked for.</summary>
    public bool RemoveApp(Guid appId)
    {
        var removed = AppGrants.Remove(appId);
        removed |= DepositedGrants?.RemoveAll(d => d.DepositingAppId == appId) > 0;
        removed |= PendingEnrollments?.RemoveAll(e => e.OwningAppId == appId || e.RequestedByAppId == appId) > 0;
        return removed;
    }

    /// <summary>Takes an app off this connection along with the circles it owns.</summary>
    public bool RemoveAppAndCircles(Guid appId, IEnumerable<Guid> ownedCircleIds) =>
        ownedCircleIds.Aggregate(RemoveApp(appId), (removed, circleId) => RemoveCircle(circleId) | removed);

    public bool RemoveDriveFromDeposits(Guid driveId) =>
        DepositedGrants?.Sum(d => d.DriveGrants.RemoveAll(g => g.DriveId == driveId)) > 0;

    /// <summary>
    /// Takes a drive out of every grant this store carries: circle grants, app grants and deposits.  A connection's
    /// circle and app grants live in their own tables and are stripped there; this is for a store that keeps its
    /// own copy, as a sent connection request does until it is accepted.
    /// </summary>
    public bool RemoveDrive(Guid driveId) =>
        RemoveDriveFromDeposits(driveId) | UpdateOwnDriveGrants(grants => grants?.RemoveAll(g => g.DriveId == driveId) > 0);

    /// <summary>
    /// Takes a drive's storage key off every grant this store carries, keeping the permission: the drive went zero
    /// knowledge and kept its key (docs/zero-knowledge-drive-api-plan.md, 3.3).  As <see cref="RemoveDrive"/>, this is
    /// for a store that keeps its own copy of its circle and app grants.
    /// </summary>
    public bool RemoveStorageKey(Guid driveId) =>
        RemoveStorageKeyFromDeposits(driveId) | UpdateOwnDriveGrants(grants => DriveGrant.RemoveStorageKey(grants, driveId));

    /// <summary>Applies <paramref name="update"/> to the drive grants of each circle and app grant this store carries.</summary>
    private bool UpdateOwnDriveGrants(Func<List<DriveGrant>, bool> update)
    {
        var changed = false;
        foreach (var grants in CircleGrants.Values.Select(g => g.KeyStoreKeyEncryptedDriveGrants)
                     .Concat(AppGrants.Values.SelectMany(g => g.Values).Select(g => g.KeyStoreKeyEncryptedDriveGrants)))
        {
            changed |= update(grants);
        }

        return changed;
    }

    /// <summary>Takes a drive's sealed storage key off this store's deposits, keeping the permission.</summary>
    public bool RemoveStorageKeyFromDeposits(Guid driveId)
    {
        var removed = false;
        foreach (var grant in DepositedGrants?.SelectMany(d => d.DriveGrants)
                                 .Where(g => g.DriveId == driveId && g.SealedStorageKey != null) ?? [])
        {
            grant.SealedStorageKey = null;
            removed = true;
        }

        return removed;
    }

    public void AddUpdateAppCircleGrant(AppCircleGrant appCircleGrant)
    {
        var appKey = appCircleGrant.AppId;
        if (!this.AppGrants.Remove(appKey, out var appCircleGrantsDictionary))
        {
            appCircleGrantsDictionary = new();
        }

        appCircleGrantsDictionary[appCircleGrant.CircleId] = appCircleGrant;
        this.AppGrants[appKey] = appCircleGrantsDictionary;
    }

    public bool IsValid()
    {
        return !IsRevoked && !this.PeerClientKey.IsRevoked;
    }

    public RedactedPeerKeyStore Redacted()
    {
        return new RedactedPeerKeyStore()
        {
            IsRevoked = this.IsRevoked,
            CircleGrants = this.CircleGrants.Values.Select(cg => cg.Redacted()).ToList(),
            AppGrants = this.AppGrants.ToDictionary(k => k.Key, pair => pair.Value.Values.Select(v => v.Redacted())),
            PendingCircleIds = this.PendingDeposits.Select(d => d.CircleId.Value).ToList(),
            // Ids only here; the names need lookups this type has no business doing. CircleNetworkService
            // fills them in on the way out.
            AwaitingApps = (this.PendingEnrollments ?? [])
                .Select(p => new AwaitingAppEnrollment { CircleId = p.CircleId.Value, AppId = p.OwningAppId })
                .ToList()
        };
    }

    public bool RequiresMasterKeyEncryptionUpgrade()
    {
        return MasterKeyEncryptedPeerKey == null;
    }
}

public class RedactedPeerKeyStore
{
    public bool IsRevoked { get; set; }
    public List<RedactedCircleGrant> CircleGrants { get; set; }
    public Dictionary<Guid, IEnumerable<RedactedAppCircleGrant>> AppGrants { get; set; }

    /// <summary>
    /// Circles deposited via an app's write-only grant but not yet converted into a real
    /// <see cref="CircleGrant"/> — the identity is not yet a member of these, but will be as
    /// soon as the Peer Key is next in scope (owner grant touch or peer CAT auth).
    /// </summary>
    public List<Guid> PendingCircleIds { get; set; }

    /// <summary>
    /// Circles the owner asked for that nothing has been able to grant yet, because the caller could not
    /// source their drives' storage keys — they wait on the owning app running, or on the owner.  Also
    /// not a member of these, but further away than <see cref="PendingCircleIds"/>: those hold real key
    /// material and need only the Peer Key.
    /// </summary>
    public List<AwaitingAppEnrollment> AwaitingApps { get; set; }
}

/// <summary>
/// A circle waiting on the app that owns it, named well enough for a person to read.
/// </summary>
/// <remarks>
/// Ids alone let a client say "waiting" and nothing more, because there is no app-id-to-name lookup on
/// the client side; the names are here so it can say <i>waiting on Moments</i>.  They are resolved when
/// the connection is read rather than stored on the entry, so a renamed circle or app reads correctly
/// instead of showing whatever it was called when the review happened.
/// </remarks>
public class AwaitingAppEnrollment
{
    public Guid CircleId { get; set; }

    /// <summary>Null if the circle has been deleted since the review.</summary>
    public string CircleName { get; set; }

    /// <summary>The app that owns the circle and is the only one that can complete this.</summary>
    public Guid? AppId { get; set; }

    /// <summary>Null for an owner circle, which has no app, or for an app since deleted.</summary>
    public string AppName { get; set; }
}