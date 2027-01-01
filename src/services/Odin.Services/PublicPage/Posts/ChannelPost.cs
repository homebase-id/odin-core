using System;
using Odin.Core.Time;
using Odin.Services.Drives;

namespace Odin.Services.PublicPage.Posts;

public class ChannelPost
{
    public Guid FileId { get; init; }
    public string ImageUrl { get; init; }
    public int? ImageWidth { get; init; }
    public int? ImageHeight { get; init; }
    /// <summary>The name of the post's channel; set only where the post is loaded alone</summary>
    public string ChannelName { get; set; }
    /// <summary>As <see cref="ChannelName"/></summary>
    public string ChannelSlug { get; set; }
    /// <summary>The drive of the post's channel</summary>
    public Guid DriveAlias { get; init; }
    public PostContent Content { get; init; }
    public UnixTimeUtc Created { get; init; }
    public UnixTimeUtc Modified { get; set; }

    /// <summary>The date the author gave the post, or when it was created</summary>
    public UnixTimeUtc PublishedDate => Content?.UserDate ?? Created;
    public ReactionSummary ReactionSummary { get; init; }
}
