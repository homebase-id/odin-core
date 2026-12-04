using System;
using System.Collections.Generic;
using System.Data;
using System.Threading.Tasks;
using Odin.Core.Identity;
using Odin.Core.Storage.Database.Identity.Connection;
using Odin.Core.Storage.Exceptions;

namespace Odin.Core.Storage.Database.Identity.Table;

public class TableClientRegistrations(
    ScopedIdentityConnectionFactory scopedConnectionFactory,
    OdinIdentity odinIdentity)
    : TableClientRegistrationsCRUD(scopedConnectionFactory)
{
    private readonly ScopedIdentityConnectionFactory _scopedConnectionFactory = scopedConnectionFactory;

    public async Task<ClientRegistrationsRecord> GetAsync(Guid catId)
    {
        return await base.GetAsync(odinIdentity, catId);
    }

    internal new async Task<int> InsertAsync(ClientRegistrationsRecord item)
    {
        item.identityId = odinIdentity;
        return await base.InsertAsync(item);
    }

    public new async Task<int> UpsertAsync(ClientRegistrationsRecord item)
    {
        item.identityId = odinIdentity;
        return await base.UpsertAsync(item);
    }
    
    /// <summary>
    /// Sets the row's value to <paramref name="value"/> while it is still <paramref name="expectedValue"/>, and nothing
    /// else: a lifetime written meanwhile stays, and a row deleted meanwhile is not made again.  1 when written, 0 when
    /// the row is gone or its value changed.
    /// </summary>
    public async Task<int> UpdateValueAsync(Guid catId, string expectedValue, string value)
    {
        // As the generated writes check it (ClientRegistrationsRecord.Validate)
        if (value.Length > 65535)
        {
            throw new OdinDatabaseValidationException($"Too long value, was {value.Length} (max 65535)");
        }

        await using var cn = await _scopedConnectionFactory.CreateScopedConnectionAsync();
        await using var cmd = cn.CreateCommand();
        cmd.CommandText = "UPDATE ClientRegistrations " +
                          $"SET value = @value, modified = {cmd.SqlMax()}(ClientRegistrations.modified+1,{cmd.SqlNow()}) " +
                          "WHERE identityId = @identityId AND catId = @catId AND value = @expectedValue;";
        cmd.AddParameter("@identityId", DbType.Binary, odinIdentity.IdentityId);
        cmd.AddParameter("@catId", DbType.Binary, catId);
        cmd.AddParameter("@expectedValue", DbType.String, expectedValue);
        cmd.AddParameter("@value", DbType.String, value);
        return await cmd.ExecuteNonQueryAsync();
    }

    public async Task<int> DeleteAsync(Guid catId)
    {
        return await base.DeleteAsync(odinIdentity, catId);
    }

    public async Task<List<ClientRegistrationsRecord>> GetCatsByTypeAsync(int catType)
    {
        return await base.GetByTypeAsync(odinIdentity, catType);
    }
    public async Task<List<ClientRegistrationsRecord>> GetByTypeAndCategoryIdAsync(int catType, Guid categoryId)
    {
        return await base.GetByTypeAndCategoryIdAsync(odinIdentity, catType, categoryId);
    }

    public async Task<List<ClientRegistrationsRecord>> GetByTypeAndIssuedToAsync(int catType, string issuedTo)
    {
        return await base.GetByTypeAndIssuedToAsync(odinIdentity, catType, issuedTo);
    }

    public async Task<(List<ClientRegistrationsRecord>, Int64? nextCursor)> PagingByRowIdAsync(int count, Int64? inCursor)
    {
        return await base.PagingByRowIdAsync(count, odinIdentity.IdentityId, inCursor);
    }
}