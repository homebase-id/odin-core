#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Odin.Core.Storage;
using Odin.Core.Time;
using Odin.Services.Drives;

namespace Odin.Services.PublicPage.Posts;

/// <summary>A channel's newest posts, newest first: read, and as the API answers the same query</summary>
/// <param name="Posts">Without the ones that can't be read</param>
public sealed record ChannelPage(Guid DriveAlias, QueryBatchResult Result, IReadOnlyList<ChannelPost> Posts)
{
    /// <summary>
    /// The answer as if only the posts up to <paramref name="last"/> were asked for, so that its cursor goes on right after
    /// that one; for null it has none, and the cursor starts at the newest
    /// </summary>
    internal QueryBatchResponse AnswerUntil(ChannelPost? last)
    {
        var files = Result.SearchResults.ToList();
        var count = files.FindIndex(file => file.FileId == last?.FileId) + 1;
        var cursor = Result.Cursor;
        if (count < files.Count)
        {
            cursor = new QueryBatchCursor();
            if (count > 0)
            {
                var file = files[count - 1];
                cursor.pagingCursor = new TimeRowCursor(file.FileMetadata.AppData.UserDate ?? UnixTimeUtc.ZeroTime, Result.RowIds[file.FileId]);
            }
        }

        return new QueryBatchResponse
        {
            Name = DriveAlias.ToString("N"),
            QueryTime = Result.QueryTime,
            IncludeMetadataHeader = Result.IncludeMetadataHeader,
            SearchResults = files.Take(count).ToList(),
            CursorState = cursor.ToJson(),
            HasMoreRows = count < files.Count || Result.HasMoreRows
        };
    }
}
