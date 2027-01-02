using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Odin.Core;
using Odin.Core.Exceptions;
using Odin.Core.Serialization;
using Odin.Core.Storage;
using Odin.Core.Storage.Database.Identity.Abstractions;
using Odin.Core.Time;
using Odin.Services.Apps;
using Odin.Services.Base;
using Odin.Services.Drives;
using Odin.Services.Drives.DriveCore.Query;
using Odin.Services.Drives.DriveCore.Storage;
using Odin.Services.Drives.FileSystem.Standard;
using Odin.Services.Drives.Management;

namespace Odin.Services.PublicPage.Posts;

/// <summary>No channel has the key that was asked for, but there is one that can't be read, and it may be that</summary>
public class UnreadableChannelException() : OdinSystemException("The channel is unknown or can't be read");

/// <summary>
/// Loads content from the /home app for channels, posts, articles. (duplicates logic from the Frontend,
/// so we can work w/ the content server side)
/// </summary>
public class HomebaseChannelContentService(
    IHttpContextAccessor httpContextAccessor,
    StandardFileSystem fileSystem,
    IDriveManager driveManager,
    ILogger<HomebaseChannelContentService> logger)
{
    private const string DefaultPayloadKey = "dflt_key";
    private const int PostFileType = 101;

    /// <summary>The appData.dataType the post editor gives an article</summary>
    public const int ArticleDataType = 300;
    private const int ChannelDefinitionFileType = 103;
    private const string PostFullTextPayloadKey = "pst_text";

    // The JSON of a post or a channel is parsed whole, and clients set no bound on it
    private const Int64 MaxPostPayloadBytes = 1024 * 1024;

    public async Task<ChannelPost> GetPost(
        string channelKey,
        string postKey,
        IOdinContext odinContext,
        CancellationToken cancellationToken)
    {
        var (targetDrive, channel) = await GetChannelDrive(channelKey, odinContext);
        var postFile = await FindPostFile(postKey, odinContext, targetDrive);
        if (null == postFile)
        {
            return null;
        }

        var post = await ParsePostFile(postFile, targetDrive, odinContext, cancellationToken, readsPayload: true);
        try
        {
            post.Channel = channel ?? await ReadDefinition(targetDrive, odinContext);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            LogUnreadable(e, targetDrive);
        }

        return post;
    }

    /// <summary>The channels this caller may read; one whose definition can't be read is left out</summary>
    public async Task<List<ChannelDefinition>> GetChannels(IOdinContext odinContext) => (await ReadChannels(odinContext)).Channels;

    /// <returns>As <see cref="GetChannels"/>, and whether none was left out</returns>
    public async Task<(List<ChannelDefinition> Channels, bool AreAll)> ReadChannels(IOdinContext odinContext)
    {
        var channels = new List<ChannelDefinition>();
        var areAll = true;
        foreach (var drive in await GetPermissibleChannelDrives(odinContext))
        {
            try
            {
                if (await ReadDefinition(drive.TargetDriveInfo, odinContext) is { } definition)
                {
                    channels.Add(definition);
                }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                LogUnreadable(e, drive.TargetDriveInfo);
                areAll = false;
            }
        }

        return (channels, areAll);
    }

    private void LogUnreadable(Exception e, TargetDrive channelDrive) =>
        logger.LogError(e, "Failed reading the definition of channel {DriveAlias}; the channel is left out", channelDrive.Alias);

    /// <summary>A channel's definition, from its payload when it is too long for the header; null when there is none</summary>
    private async Task<ChannelDefinition> ReadDefinition(TargetDrive targetDrive, IOdinContext odinContext)
    {
        var file = await QueryBatchFirstFile(targetDrive, odinContext, fileType: ChannelDefinitionFileType);
        if (file == null)
        {
            return null;
        }

        var payloads = new Dictionary<string, JsonElement>();
        var content = file.FileMetadata.AppData.Content;
        if (file.FileMetadata.Payloads?.Any(p => p.KeyEquals(DefaultPayloadKey)) == true)
        {
            payloads[DefaultPayloadKey] = await LoadPayload<JsonElement>(targetDrive, file.FileId, DefaultPayloadKey, odinContext);
            content = payloads[DefaultPayloadKey].GetRawText();
        }

        var definition = OdinSystemSerializer.DeserializeOrThrow<ChannelDefinition>(content);
        definition.DriveAlias = targetDrive.Alias;
        definition.File = new PublicFile(file, payloads);
        return definition;
    }

    /// <summary>
    /// The channel with this slug or drive alias, as <see cref="GetPost"/> takes them; null when there is none. Throws
    /// <see cref="UnreadableChannelException"/> when it may be one that can't be read, so that its page isn't taken for one
    /// that doesn't exist.
    /// </summary>
    public async Task<ChannelDefinition> GetChannel(string channelKey, IOdinContext odinContext)
    {
        var (channels, areAll) = await ReadChannels(odinContext);
        var channel = Guid.TryParse(channelKey, out var driveAlias)
            ? channels.FirstOrDefault(c => c.DriveAlias == driveAlias)
            : channels.FirstOrDefault(c => string.Equals(c.Slug, channelKey, StringComparison.InvariantCultureIgnoreCase));
        return channel == null && !areAll
            ? throw new UnreadableChannelException()
            : channel;
    }

    /// <summary>
    /// The channel's newest posts, newest first, as their headers have them: no payload is read, so a long one is without
    /// its full text, and an old one can be without any (<see cref="ChannelPost.IsWithoutText"/>). One that can't be read is
    /// left out.
    /// </summary>
    /// <param name="dataType">Only posts with this appData.dataType, e.g. <see cref="ArticleDataType"/>; null for all</param>
    /// <param name="readsOldPosts">Reads the payload of an old post after all, for a list that can't do without its text</param>
    public async Task<ChannelPage> GetChannelPosts(
        Guid driveAlias,
        IOdinContext odinContext,
        int maxPosts = 10,
        CancellationToken cancellationToken = default,
        int? dataType = null,
        bool readsOldPosts = false)
    {
        var targetDrive = GetReadableChannelDrive(driveAlias, odinContext);

        var channelPosts = new List<ChannelPost>();
        var result = await QueryNewestPosts(targetDrive, maxPosts, dataType, odinContext);
        foreach (var sr in result.SearchResults)
        {
            try
            {
                var isOld = HasItsTextInAPayload(sr, out var key);
                if (!isOld || readsOldPosts)
                {
                    channelPosts.Add(await ParsePostFile(sr, targetDrive, odinContext, cancellationToken, readsPayload: isOld));
                }
                else if (key != null)
                {
                    channelPosts.Add(new ChannelPost
                    {
                        FileId = sr.FileId,
                        DriveAlias = driveAlias,
                        IsWithoutText = true,
                        HasPicture = IsPictureFirst(sr.FileMetadata.Payloads),
                        Content = new PostContent { Id = key, UserDate = sr.FileMetadata.AppData.UserDate },
                        Created = sr.FileMetadata.Created,
                        Modified = sr.FileMetadata.Updated
                    });
                }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogError(e, "Failed reading post {FileId}; it is left out of its channel's list", sr.FileId);
            }
        }

        return new ChannelPage(driveAlias, result, channelPosts);
    }

    /// <summary>Whether a picture comes before any video, as js-lib dsrToListedPostFile takes the first of them</summary>
    private static bool IsPictureFirst(IEnumerable<PayloadDescriptor> payloads) => payloads
        .Select(p => p.ContentType ?? "")
        .FirstOrDefault(type => type.StartsWith("image/", StringComparison.Ordinal) || type.StartsWith("video/", StringComparison.Ordinal))
        ?.StartsWith("image/", StringComparison.Ordinal) == true;

    public async Task<List<(string id, UnixTimeUtc modified)>> GetChannelPostIds(Guid driveAlias, IOdinContext odinContext, int maxPosts)
    {
        var targetDrive = GetReadableChannelDrive(driveAlias, odinContext);

        logger.LogDebug("Processing posts for channel: [{ck}]", driveAlias);

        var list = new List<(string, UnixTimeUtc Updated)>();
        foreach (var postHeader in (await QueryNewestPosts(targetDrive, maxPosts, dataType: null, odinContext)).SearchResults)
        {
            // logger.LogDebug("Raw post content for fileId:{fid} [{pc}]", postHeader.FileId, content);
            string id;
            try
            {
                if (!HasItsTextInAPayload(postHeader, out id))
                {
                    id = OdinSystemSerializer.Deserialize<PostContent>(postHeader.FileMetadata.AppData.Content)?.UrlKey;
                }
            }
            catch (Exception e) when (e is JsonException or ArgumentNullException)
            {
                logger.LogError(e, "Failed reading post {FileId}; it is left out of its channel's list", postHeader.FileId);
                continue;
            }

            if (string.IsNullOrEmpty(id))
            {
                continue;
            }

            logger.LogDebug("For fileId: {fix}; using Id:{id} ", postHeader.FileId, id);
            list.Add((id, postHeader.FileMetadata.Updated));
        }

        return list;
    }

    /// <summary>
    /// Whether this is a post as older versions of the app saved a long one: all of it in the default payload, and in the
    /// header its channel at most
    /// </summary>
    /// <param name="urlKey">The key in such a post's URL: its id, which the file is tagged with; null when it isn't</param>
    private static bool HasItsTextInAPayload(SharedSecretEncryptedFileHeader post, out string urlKey)
    {
        urlKey = null;
        if (post.FileMetadata.Payloads?.Any(p => p.KeyEquals(DefaultPayloadKey)) != true)
        {
            return false;
        }

        PostContent header = null;
        try
        {
            var content = post.FileMetadata.AppData.Content;
            header = string.IsNullOrWhiteSpace(content) ? null : OdinSystemSerializer.Deserialize<PostContent>(content);
        }
        catch (JsonException)
        {
            // as one with nothing in it
        }

        if (!string.IsNullOrWhiteSpace(header?.Caption))
        {
            return false;
        }

        urlKey = header?.UrlKey ?? post.FileMetadata.AppData.Tags?.Select(tag => tag.ToString("N")).FirstOrDefault();
        return true;
    }

    private async Task<QueryBatchResult> QueryNewestPosts(TargetDrive targetDrive, int maxPosts, int? dataType,
        IOdinContext odinContext)
    {
        var qp = new FileQueryParamsV1
        {
            TargetDrive = targetDrive,
            FileType = [PostFileType],
            DataType = dataType == null ? null : [dataType.Value],
            // a soft-deleted post leaves a tombstone (empty content, null payloads) that still matches the file type
            FileState = [FileState.Active]
        };

        var options = new QueryBatchResultOptions
        {
            MaxRecords = maxPosts,
            IncludeHeaderContent = true,
            ExcludePreviewThumbnail = false,
            ExcludeServerMetaData = true,
            IncludeTransferHistory = false,
            Sorting = QueryBatchSortField.UserDate,
            Ordering = QueryBatchSortOrder.NewestFirst
        };

        return await fileSystem.Query.GetBatch(driveId: targetDrive.Alias, qp, options, odinContext);
    }

    private async Task<SharedSecretEncryptedFileHeader> QueryBatchFirstFile(TargetDrive targetDrive, IOdinContext odinContext,
        Guid? postIdAsTag = null, int? fileType = null)
    {
        var qp = new FileQueryParamsV1
        {
            TargetDrive = targetDrive,
            TagsMatchAtLeastOne = postIdAsTag == null ? default : [postIdAsTag.GetValueOrDefault()],
            FileType = fileType == null ? default : [fileType.GetValueOrDefault()],
            FileState = [FileState.Active]
        };

        var options = new QueryBatchResultOptions
        {
            MaxRecords = 1,
            IncludeHeaderContent = true,
            ExcludePreviewThumbnail = false,
            ExcludeServerMetaData = true,
            IncludeTransferHistory = false,
        };

        var result = await fileSystem.Query.GetBatch(driveId: targetDrive.Alias, qp, options, odinContext);
        return result.SearchResults.FirstOrDefault();
    }

    private async Task<SharedSecretEncryptedFileHeader> FindPostFile(string postKey, IOdinContext odinContext, TargetDrive targetDrive)
    {
        SharedSecretEncryptedFileHeader postFile;
        // if post is a guid, it is the Tag on a file
        if (Guid.TryParse(postKey, out var postIdAsTag))
        {
            postFile = await QueryBatchFirstFile(targetDrive, odinContext, postIdAsTag);
            // logger.LogDebug("Searching for post with key [{pk}] using postIdAsTag: [{tag}] result:  {result}",
            //     postKey,
            //     postIdAsTag,
            //     postFile == null ? "not found" : "found");
        }
        else
        {
            // postKey is a slug so we need to md5
            var uid = ToGuidId(postKey);
            var options = new ResultOptions
            {
                MaxRecords = 1,
                IncludeHeaderContent = true,
                ExcludePreviewThumbnail = false,
                ExcludeServerMetaData = true,
                IncludeTransferHistory = false
            };

            postFile = await fileSystem.Query.GetFileByClientUniqueId(driveId: targetDrive.Alias, uid, options, odinContext);
        }

        return postFile;
    }

    /// <returns>With the channel's definition, when the drive was found by it</returns>
    private async Task<(TargetDrive, ChannelDefinition)> GetChannelDrive(string channelKey, IOdinContext odinContext)
    {
        if (Guid.TryParse(channelKey, out var channelId))
        {
            return (GetReadableChannelDrive(channelId, odinContext), null);
        }

        var channel = await GetChannel(channelKey, odinContext) ??
                      throw new OdinClientException($"Could not find drive by channel key ({channelKey})");
        return (GetReadableChannelDrive(channel.DriveAlias, odinContext), channel);
    }

    private static TargetDrive GetReadableChannelDrive(Guid driveAlias, IOdinContext odinContext)
    {
        odinContext.PermissionsContext.AssertHasDrivePermission(driveAlias, DrivePermission.Read);
        return new TargetDrive { Alias = driveAlias, Type = SystemDriveConstants.ChannelDriveType };
    }

    private async Task<IEnumerable<StorageDrive>> GetPermissibleChannelDrives(IOdinContext odinContext)
    {
        var channelDrivesPage = await driveManager.GetDrivesAsync(
            SystemDriveConstants.ChannelDriveType, PageOptions.All, odinContext);

        var permissibleChannels = channelDrivesPage.Results.Where(
            d => odinContext.PermissionsContext.HasDrivePermission(d.Id, DrivePermission.Read));
        return permissibleChannels;
    }

    private async Task<ChannelPost> ParsePostFile(
        SharedSecretEncryptedFileHeader postFile,
        TargetDrive channelDrive,
        IOdinContext odinContext,
        CancellationToken cancellationToken,
        bool readsPayload)
    {
        PostContent content = null;
        var payloads = postFile.FileMetadata.Payloads ?? [];
        var header = postFile.FileMetadata.AppData.Content;

        try
        {
            content = string.IsNullOrWhiteSpace(header) ? null : OdinSystemSerializer.Deserialize<PostContent>(header);
        }
        catch (JsonException e)
        {
            logger.LogError(e, "Failed deserializing post content from header. json: [{json}]", header);
        }

        var payloadsRead = new Dictionary<string, JsonElement>();
        foreach (var key in readsPayload ? [DefaultPayloadKey, PostFullTextPayloadKey] : Array.Empty<string>())
        {
            if (!payloads.Any(p => p.KeyEquals(key)))
            {
                continue;
            }

            // without the default payload there is next to nothing of such a post, and the caller is told
            var isLostWithout = content == null || (key == DefaultPayloadKey && string.IsNullOrWhiteSpace(content.Caption));
            try
            {
                var payload = await LoadPayload<JsonElement>(channelDrive, postFile.FileId, key, odinContext, cancellationToken);
                (header, content) = Merge(content == null ? null : header, payload);
                payloadsRead[key] = payload;
            }
            catch (Exception e) when (e is not OperationCanceledException && !isLostWithout)
            {
                logger.LogError(e, "Failed reading payload {Key} of post {FileId}", key, postFile.FileId);
            }
        }

        if (null == content)
        {
            throw new OdinSystemException("Could not parse post content");
        }

        content.UserDate = postFile.FileMetadata.AppData.UserDate;

        var context = httpContextAccessor.HttpContext;

        const int minThumbWidth = 200;
        const int minThumbHeight = 200;

        string imageUrl = null;
        ThumbnailDescriptor theThumbnail = null;

        if (content.PrimaryMediaFile?.FileKey != null)
        {
            var mediaPayload = payloads
                .SingleOrDefault(p => p.Key == content.PrimaryMediaFile.FileKey);

            theThumbnail = mediaPayload?.Thumbnails.OrderBy(t => t.PixelWidth)
                .LastOrDefault(t => t.PixelHeight > minThumbHeight
                                    && t.PixelWidth > minThumbWidth);

            if (theThumbnail != null)
            {
                // logger.LogDebug("Post has usable thumbnail");

                StringBuilder b = new StringBuilder(100);
                b.Append($"&alias={channelDrive.Alias}");
                b.Append($"&type={channelDrive.Type}");
                b.Append($"&fileId={postFile.FileId}");
                b.Append($"&payloadKey={content.PrimaryMediaFile.FileKey}");
                // its own size, so the thumbnail served is this one and its size is known
                b.Append($"&width={theThumbnail.PixelWidth}&height={theThumbnail.PixelHeight}");
                b.Append($"&lastModified={mediaPayload?.LastModified.milliseconds}");
                b.Append($"&xfst=Standard"); // note: No comment support
                b.Append($"&iac=true");

                var extension = MimeTypeHelper.GetFileExtensionFromMimeType(theThumbnail.ContentType) ?? ".jpg";

                var builder = new UriBuilder(context.Request.Scheme, context.Request.Host.Host)
                {
                    Port = context.Request.Host.Port ?? -1,
                    Path = $"api/guest/v1/drive/files/thumb{extension}",
                    Query = b.ToString()
                };

                imageUrl = builder.ToString();
            }
        }

        var post = new ChannelPost()
        {
            FileId = postFile.FileId,
            DriveAlias = channelDrive.Alias,
            Content = content,
            ImageUrl = imageUrl,
            ImageWidth = imageUrl == null ? null : theThumbnail.PixelWidth,
            ImageHeight = imageUrl == null ? null : theThumbnail.PixelHeight,
            Created = postFile.FileMetadata.Created,
            Modified = postFile.FileMetadata.Updated,
            File = new PublicFile(postFile, payloadsRead),
            ReactionSummary = postFile.FileMetadata.ReactionPreview
        };

        return post;
    }

    /// <summary>
    /// A post with what one of its payloads has, in the place of what its header has: as odin-js
    /// getPostFileFromHeaderOrPayload, and then hydratePostWithFullTextIfAvailable
    /// </summary>
    internal static (string Json, PostContent Content) Merge(string post, JsonElement payload)
    {
        var merged = post == null ? [] : OdinSystemSerializer.DeserializeOrThrow<Dictionary<string, JsonElement>>(post);
        foreach (var property in payload.EnumerateObject())
        {
            merged[property.Name] = property.Value;
        }

        // each value as it was written: the hash of a bodyDoc is of the very characters of its body
        var json = $"{{{string.Join(',', merged.Select(p => $"{JsonSerializer.Serialize(p.Key)}:{p.Value.GetRawText()}"))}}}";
        return (json, OdinSystemSerializer.DeserializeOrThrow<PostContent>(json));
    }

    private async Task<T> LoadPayload<T>(TargetDrive drive, Guid fileId, string key, IOdinContext odinContext,
        CancellationToken cancellationToken = default)
    {
        var file = new InternalDriveFileId { DriveId = drive.Alias, FileId = fileId };
        using var payloadStream = await fileSystem.Storage.GetPayloadStreamAsync(file, key, null, odinContext);
        payloadStream.AssertAtMost(MaxPostPayloadBytes);
        return await OdinSystemSerializer.DeserializeOrThrow<T>(payloadStream.Stream, cancellationToken);
    }

    private static Guid ToGuidId(string input)
    {
        using MD5 md5 = MD5.Create();
        byte[] hashBytes = md5.ComputeHash(Encoding.UTF8.GetBytes(input));

        var b = BitConverter.ToString(hashBytes).Replace("-", "").ToLower();
        return new Guid(b);
    }
}