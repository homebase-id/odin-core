#nullable enable

using System;
using System.Threading.Tasks;
using Odin.Core;
using Odin.Core.Storage.Database.Identity;
using Odin.Core.Storage.Database.Identity.Wrappers;
using Odin.Services.Base;

namespace Odin.Services.PublicPage.FreePage;

/// <summary>
/// The active free page as <see cref="FreePageCleaner"/> made it, ready to be sent. No static file
/// (<see cref="Odin.Services.Optimization.Cdn.StaticFileContentService"/>): those are read, and written by apps, by
/// name, and this page is only sent as the homepage, with its content policy.
/// </summary>
public class FreePageStore(IdentityDatabase db)
{
    /// <summary>The biggest page: what a KeyValue row holds beside the id of its file</summary>
    public const int MaxPageBytes = 1024 * 1024 - FileIdBytes;

    private const int FileIdBytes = 16;

    private static readonly SingleKeyValueStorage Storage =
        TenantSystemStorage.CreateSingleKeyValueStorage(Guid.Parse("86c38dac-8b41-4f64-a506-aa655f82b1df"));

    private static readonly Guid ActivePageKey = Guid.Parse("a74df60d-e0b8-4843-8144-f82a50612fd7");

    /// <summary>The page made from file <paramref name="fileId"/>, or null when there is none. Both answers are cached.</summary>
    public async Task<ReadOnlyMemory<byte>?> GetAsync(Guid fileId)
    {
        var row = await Storage.GetBytesAsync(db.KeyValueCached, ActivePageKey);
        if (row == null || new Guid(row.AsSpan(0, FileIdBytes)) != fileId)
        {
            return null;
        }

        return row.AsMemory(FileIdBytes);
    }

    public Task SaveAsync(Guid fileId, string html) =>
        Storage.UpsertBytesAsync(db.KeyValueCached, ActivePageKey, [.. fileId.ToByteArray(), .. html.ToUtf8ByteArray()]);

    public Task ClearAsync() => Storage.DeleteAsync(db.KeyValueCached, ActivePageKey);
}
