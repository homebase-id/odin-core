using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Odin.Core;
using Odin.Core.Cryptography.Data;
using Odin.Core.Exceptions;
using Odin.Core.Identity;
using Odin.Core.Serialization;
using Odin.Core.Storage;
using Odin.Core.Storage.Database.Identity;
using Odin.Core.Storage.Database.Identity.Table;
using Odin.Core.Storage.Database.Identity.Wrappers;
using Odin.Core.Time;
using Odin.Services.Authorization;
using Odin.Services.Authorization.Apps;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Base;
using Odin.Services.EncryptionKeyService;
using Odin.Services.Membership.CircleMembership;
using Odin.Services.Membership.Connections.Requests;

namespace Odin.Services.Membership.Connections;

public class CircleNetworkStorage
{
    private readonly Guid _icrKeyStorageId = Guid.Parse("42739542-22eb-49cb-b43a-110acf2b18a1");
    private readonly CircleMembershipService _circleMembershipService;
    private readonly IdentityDatabase _db;
    private readonly ClientRegistrationStorage _clientRegistrationStorage;

    private readonly SingleKeyValueStorage _icrKeyStorage;

    public CircleNetworkStorage(CircleMembershipService circleMembershipService, IdentityDatabase db, ClientRegistrationStorage clientRegistrationStorage)
    {
        _circleMembershipService = circleMembershipService;
        _db = db;
        _clientRegistrationStorage = clientRegistrationStorage;

        const string icrKeyStorageContextKey = "9035bdfa-e25d-4449-82a5-fd8132332dea";
        _icrKeyStorage = TenantSystemStorage.CreateSingleKeyValueStorage(Guid.Parse(icrKeyStorageContextKey));

        // const string peerIcrClientStorageContextKey = "0ee6aeff-2c21-412d-8050-1a47d025af46";
        // _peerIcrClientStorage = TenantSystemStorage.CreateSingleKeyValueStorage(Guid.Parse(peerIcrClientStorageContextKey));
    }

    public async Task<IdentityConnectionRegistration> GetAsync(OdinId odinId)
    {
        var record = await _db.ConnectionsCached.GetAsync(odinId);

        if (null == record)
        {
            return null;
        }

        return await MapFromStorageAsync(record);
    }

    public async Task UpsertAsync(IdentityConnectionRegistration icr)
    {
        var icrAccessRecord = MapToStorageIcrAccessRecord(icr);
        var odinHashId = icr.OdinId.ToHashId();

        await using var tx = await _db.BeginStackedTransactionAsync();

        // A connected identity holds no YouAuth rows (#2043): its sign-in uses the connection's circles, so what its
        // YouAuth registration held goes, and can't keep the connection out of a circle.
        if (icr.IsConnected())
        {
            await _circleMembershipService.DeleteMemberFromAllCirclesAsync(icr.OdinId, DomainType.YouAuth);
        }

        // Reconcile circle grants in the table, keeping each kept row's sealed share key
        await _circleMembershipService.ReconcileMemberCirclesAsync(icr.OdinId, DomainType.Identity,
            icr.PeerKeyStore?.CircleGrants ?? []);

        // remove all app grants,
        await _db.AppGrantsCached.DeleteByIdentityAsync(odinHashId);

        // Now write the latest
        foreach (var (appId, appCircleGrantDictionary) in icr.PeerKeyStore?.AppGrants ?? [])
        {
            foreach (var (circleId, appCircleGrant) in appCircleGrantDictionary)
            {
                await _db.AppGrantsCached.UpsertAsync(new AppGrantsRecord()
                {
                    odinHashId = odinHashId,
                    appId = appId,
                    circleId = circleId,
                    data = OdinSystemSerializer.Serialize(appCircleGrant).ToUtf8ByteArray()
                });
            }
        }

        var record = ToConnectionsRecord(icr.OdinId, icr.Status, icrAccessRecord, icr.ReviewedAt);
        await _db.ConnectionsCached.UpsertAsync(record);

        tx.Commit();
    }

    public async Task UpdateKeyStoreKeyAsync(OdinId identity, ConnectionStatus status, SymmetricKeyEncryptedAes masterKeyEncryptedKsk)
    {
        var existingRecord = await GetAsync(identity);
        var icrAccessRecord = MapToStorageIcrAccessRecord(existingRecord);

        icrAccessRecord.PeerKeyStore.MasterKeyEncryptedPeerKey = masterKeyEncryptedKsk;
        icrAccessRecord.WeakKeyStoreKey = null;

        var record = ToConnectionsRecord(identity, status, icrAccessRecord, existingRecord.ReviewedAt);
        await _db.ConnectionsCached.UpdateAsync(record);
    }

    public async Task UpdateClientAccessTokenAsync(OdinId identity, ConnectionStatus status, EncryptedClientAccessToken encryptedCat)
    {
        var existingRecord = await GetAsync(identity);
        var icrAccessRecord = MapToStorageIcrAccessRecord(existingRecord);

        icrAccessRecord.EncryptedClientAccessToken = encryptedCat.EncryptedData;
        icrAccessRecord.WeakClientAccessToken = null;

        var record = ToConnectionsRecord(identity, status, icrAccessRecord, existingRecord.ReviewedAt);
        await _db.ConnectionsCached.UpdateAsync(record);
    }

    public async Task UpdateVerificationHashAsync(OdinId identity, ConnectionStatus status, byte[] hash)
    {
        var existingRecord = await GetAsync(identity);
        var icrAccessRecord = MapToStorageIcrAccessRecord(existingRecord);

        icrAccessRecord.VerificationHash64 = hash.ToBase64();
        var record = ToConnectionsRecord(identity, status, icrAccessRecord, existingRecord.ReviewedAt);
        await _db.ConnectionsCached.UpdateAsync(record);
    }

    /// <summary>
    /// Stamps (or clears) the owner's review on the connection.  Targeted write: it touches nothing but
    /// the <c>ReviewedAt</c> column, the way <see cref="UpdateVerificationHashAsync"/> touches only the
    /// hash.
    /// </summary>
    public async Task UpdateReviewedAtAsync(OdinId identity, ConnectionStatus status, UnixTimeUtc? reviewedAt)
    {
        var existingRecord = await GetAsync(identity);
        var icrAccessRecord = MapToStorageIcrAccessRecord(existingRecord);

        var record = ToConnectionsRecord(identity, status, icrAccessRecord, reviewedAt);
        await _db.ConnectionsCached.UpdateAsync(record);
    }

    public async Task DeleteAsync(OdinId odinId)
    {
        await using var tx = await _db.BeginStackedTransactionAsync();

        await _db.ConnectionsCached.DeleteAsync(odinId);
        await _db.AppGrantsCached.DeleteByIdentityAsync(odinId.ToHashId());
        await _circleMembershipService.DeleteMemberFromAllCirclesAsync(odinId, DomainType.Identity);

        // The peer notification tokens minted for this connection end with it
        var peerClients = await _clientRegistrationStorage.GetByTypeAndIssuedToAsync<PeerIcrClient>(
            new PeerIcrClient().Type, odinId.DomainName);
        if (peerClients.Count > 0)
        {
            await _clientRegistrationStorage.DeleteManyAsync(peerClients.Select(c => c.Id));
        }

        tx.Commit();
    }

    public async Task<(IEnumerable<IdentityConnectionRegistration>, string cursor)> GetListAsync(int count,
        string cursor,
        ConnectionStatus connectionStatus)
    {
        var (records, nextCursor) = await _db.ConnectionsCached.PagingByCreatedAsync(count, (int)connectionStatus, cursor);

        // NOTE: MapFromStorageAsync used to be called in parallel here, but it's using a
        // single db connection that is not thread safe.
        var mappedRecords = new List<IdentityConnectionRegistration>();
        foreach (var record in records)
        {
            mappedRecords.Add(await MapFromStorageAsync(record));
        }

        return (mappedRecords, nextCursor);
    }

    /// <summary>Who <see cref="GetListAsync"/> lists, without the record and grants of each</summary>
    public async Task<(List<OdinId>, string cursor)> GetIdentitiesAsync(int count, ConnectionStatus connectionStatus)
    {
        var (records, nextCursor) = await _db.ConnectionsCached.PagingByCreatedAsync(count, (int)connectionStatus, null);
        return (records.Select(record => record.identity).ToList(), nextCursor);
    }

    /// <summary>
    /// Creates a new icr key; fails if one already exists
    /// </summary>
    /// <param name="masterKey"></param>
    /// <exception cref="OdinClientException"></exception>
    public async Task CreateIcrKeyAsync(SensitiveByteArray masterKey)
    {
        var existingKey = await _icrKeyStorage.GetAsync<IcrKeyRecord>(_db.KeyValueCached, _icrKeyStorageId);
        if (null != existingKey)
        {
            throw new OdinClientException("IcrKey already exists");
        }

        var icrKey = ByteArrayUtil.GetRndByteArray(16).ToSensitiveByteArray();

        var record = new IcrKeyRecord()
        {
            MasterKeyEncryptedIcrKey = new SymmetricKeyEncryptedAes(masterKey, icrKey),
            Created = UnixTimeUtc.Now()
        };

        await _icrKeyStorage.UpsertAsync(_db.KeyValueCached, _icrKeyStorageId, record);
    }

    public async Task<SymmetricKeyEncryptedAes> GetMasterKeyEncryptedIcrKeyAsync()
    {
        var key = await _icrKeyStorage.GetAsync<IcrKeyRecord>(_db.KeyValueCached, _icrKeyStorageId);
        return key?.MasterKeyEncryptedIcrKey;
    }


    public async Task SavePeerIcrClientAsync(PeerIcrClient client)
    {
        await _clientRegistrationStorage.SaveAsync(client);
    }

    /// <summary>The peer client registered under <paramref name="accessRegId"/>; null when none is, or the row is another kind of client's.</summary>
    public async Task<PeerIcrClient> GetPeerIcrClientAsync(Guid accessRegId)
    {
        var (client, row) = await _clientRegistrationStorage.GetWithRowAsync<PeerIcrClient>(accessRegId);
        if (client == null || row == null || row.catType != client.Type)
        {
            return null;
        }

        await _clientRegistrationStorage.ExtendLife(row);
        return client;
    }
    
    private async Task<IdentityConnectionRegistration> MapFromStorageAsync(ConnectionsRecord record)
    {
        var json = record.data.ToStringFromUtf8Bytes();
        var data = OdinSystemSerializer.Deserialize<IcrAccessRecord>(json);

        var odinHashId = record.identity.ToHashId();

        var circleGrants = await _circleMembershipService.GetCirclesGrantsByDomainAsync(record.identity, DomainType.Identity);
        foreach (var circleGrant in circleGrants)
        {
            data.PeerKeyStore.CircleGrants.Add(circleGrant.CircleId, circleGrant);
        }

        var allAppGrants = await _db.AppGrantsCached.GetByOdinHashIdAsync(odinHashId);

        foreach (var appGrantRecord in allAppGrants)
        {
            var appCircleGrant = OdinSystemSerializer.Deserialize<AppCircleGrant>(appGrantRecord.data.ToStringFromUtf8Bytes());
            data.PeerKeyStore.AddUpdateAppCircleGrant(appCircleGrant);
        }

        ConnectionRequestOrigin connectionOrigin = string.IsNullOrEmpty(data.ConnectionOrigin)
            ? ConnectionRequestOrigin.IdentityOwner
            : Enum.Parse<ConnectionRequestOrigin>(data.ConnectionOrigin);

        OdinId? introducerOdinId = string.IsNullOrEmpty(data.IntroducerOdinId?.Trim()) ? null : (OdinId)data.IntroducerOdinId;

        // data.AccessGrant.AppGrants
        return new IdentityConnectionRegistration()
        {
            OdinId = record.identity,
            Status = (ConnectionStatus)record.status,
            Created = record.created.milliseconds,
            LastUpdated = record.modified,
            PeerKeyStore = data.PeerKeyStore,
            OriginalContactData = data.OriginalContactData,
            EncryptedClientAccessToken = data.EncryptedClientAccessToken == null
                ? null
                : new EncryptedClientAccessToken()
                {
                    EncryptedData = data.EncryptedClientAccessToken
                },

            TemporaryWeakClientAccessToken = string.IsNullOrEmpty(data.WeakClientAccessToken)
                ? null
                : OdinSystemSerializer.Deserialize<EccEncryptedPayload>(data.WeakClientAccessToken),

            TempWeakKeyStoreKey = string.IsNullOrEmpty(data.WeakKeyStoreKey)
                ? null
                : OdinSystemSerializer.Deserialize<EccEncryptedPayload>(data.WeakKeyStoreKey),

            ConnectionRequestOrigin = connectionOrigin,
            IntroducerOdinId = introducerOdinId,
            VerificationHash = data.VerificationHash64?.FromBase64() ?? [],

            // From the column, never the blob -- see IdentityConnectionRegistration.ReviewedAt.
            ReviewedAt = record.ReviewedAt
        };
    }

    private static ConnectionsRecord ToConnectionsRecord(OdinId odinId, ConnectionStatus status, IcrAccessRecord icrAccessRecord,
        UnixTimeUtc? reviewedAt)
    {
        // Clearing these so they are not serialized on
        // the connections record.  Instead, we give them
        // each their own table
        icrAccessRecord.PeerKeyStore?.AppGrants?.Clear();
        icrAccessRecord.PeerKeyStore?.CircleGrants?.Clear();

        var record = new ConnectionsRecord()
        {
            identity = odinId,
            status = (int)status,
            modified = UnixTimeUtc.Now(),
            displayName = "",
            data = OdinSystemSerializer.Serialize(icrAccessRecord).ToUtf8ByteArray(),

            // Every write of this record is a full-row write, so the caller must carry the current value
            // forward or the stamp is silently lost.
            ReviewedAt = reviewedAt
        };
        return record;
    }

    private static IcrAccessRecord MapToStorageIcrAccessRecord(IdentityConnectionRegistration icr)
    {
        var icrAccessRecord = new IcrAccessRecord
        {
            PeerKeyStore = icr.PeerKeyStore,
            OriginalContactData = icr.OriginalContactData,
            IntroducerOdinId = icr.IntroducerOdinId,
            VerificationHash64 = icr.VerificationHash?.ToBase64(),
            ConnectionOrigin = Enum.GetName(icr.ConnectionRequestOrigin),
            EncryptedClientAccessToken = icr.EncryptedClientAccessToken?.EncryptedData,
            WeakClientAccessToken = icr.TemporaryWeakClientAccessToken == null
                ? ""
                : OdinSystemSerializer.Serialize(icr.TemporaryWeakClientAccessToken),
            WeakKeyStoreKey = icr.TempWeakKeyStoreKey == null ? "" : OdinSystemSerializer.Serialize(icr.TempWeakKeyStoreKey)
        };
        return icrAccessRecord;
    }
}

public class IcrKeyRecord
{
    public SymmetricKeyEncryptedAes MasterKeyEncryptedIcrKey { get; set; }
    public UnixTimeUtc Created { get; set; }
}

public class IcrAccessRecord
{
    /// <summary>
    /// The drives and permissions granted to this connection
    /// </summary>
    [JsonPropertyName("accessGrant")]
    public PeerKeyStore PeerKeyStore { get; set; }

    // public byte[] EncryptedClientAccessToken { get; set; }
    public SymmetricKeyEncryptedAes EncryptedClientAccessToken { get; set; }

    public string WeakClientAccessToken { get; set; }

    public string WeakKeyStoreKey { get; set; }

    public ContactRequestData OriginalContactData { get; set; }
    public string IntroducerOdinId { get; init; }

    public string VerificationHash64 { get; set; }
    public string ConnectionOrigin { get; init; }
}