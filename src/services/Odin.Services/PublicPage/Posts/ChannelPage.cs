#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Odin.Core.Storage;
using Odin.Services.Drives;

namespace Odin.Services.PublicPage.Posts;

/// <summary>A channel's newest posts, newest first: read, and as the API answers the same query</summary>
/// <param name="Posts">Without the ones that can't be read</param>
public sealed record ChannelPage(Guid DriveAlias, QueryBatchResult Result, IReadOnlyList<ChannelPost> Posts)
{
    internal QueryBatchResponse Answer()
    {
        var answer = QueryBatchResponse.FromResult(Result);
        answer.Name = DriveAlias.ToString("N");
        return answer;
    }

    /// <summary>
    /// The answer as if only the posts up to <paramref name="last"/> were asked for, so that its cursor goes on right after
    /// that one; for null it has none, and the cursor starts at the newest
    /// </summary>
    internal QueryBatchResponse AnswerUntil(ChannelPost? last)
    {
        var answer = Answer();
        var files = answer.SearchResults.ToList();
        var count = files.FindIndex(file => file.FileId == last?.FileId) + 1;
        if (count == files.Count) return answer;

        var row = count == 0 ? null : Result.Records.First(record => record.fileId == last!.FileId);
        answer.SearchResults = files.Take(count).ToList();
        answer.CursorState = new QueryBatchCursor { pagingCursor = row == null ? null : new TimeRowCursor(row.userDate, row.rowId) }.ToJson();
        answer.HasMoreRows = true;
        return answer;
    }
}
