using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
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

    // A post's JSON is parsed whole, and clients set no bound on it
    private const Int64 MaxPostPayloadBytes = 1024 * 1024;

    public async Task<ChannelPost> GetPost(
        string channelKey,
        string postKey,
        IOdinContext odinContext,
        CancellationToken cancellationToken)
    {
        var targetDrive = await GetChannelDrive(channelKey, odinContext);
        var postFile = await FindPostFile(postKey, odinContext, targetDrive);
        if (null == postFile)
        {
            return null;
        }

        var post = await ParsePostFile(postFile, targetDrive, odinContext, cancellationToken, readsPayload: true);
        var channelFile = await QueryBatchFirstFile(targetDrive, odinContext, fileType: ChannelDefinitionFileType);
        var channel = channelFile == null
            ? null
            : OdinSystemSerializer.Deserialize<ChannelDefinition>(channelFile.FileMetadata.AppData.Content);
        post.ChannelName = channel?.Name;
        post.ChannelSlug = channel?.Slug;
        return post;
    }

    /// <summary>
    /// Gets a list of channels
    /// </summary>
    public async Task<List<ChannelDefinition>> GetChannels(IOdinContext odinContext)
    {
        // get all channels drives
        var permissibleChannels = await GetPermissibleChannelDrives(odinContext);

        var results = new List<ChannelDefinition>();

        foreach (var channel in permissibleChannels)
        {
            var targetDrive = channel.TargetDriveInfo;
            var file = await QueryBatchFirstFile(targetDrive, odinContext, fileType: ChannelDefinitionFileType);
            if (null != file)
            {
                var definition = OdinSystemSerializer.Deserialize<ChannelDefinition>(file.FileMetadata.AppData.Content);
                definition.DriveAlias = targetDrive.Alias;
                results.Add(definition);
            }
        }

        return results;
    }

    /// <summary>The channel with this slug or drive alias, as <see cref="GetPost"/> takes them; null when there is none</summary>
    public async Task<ChannelDefinition> GetChannel(string channelKey, IOdinContext odinContext)
    {
        var channels = await GetChannels(odinContext);
        return Guid.TryParse(channelKey, out var driveAlias)
            ? channels.FirstOrDefault(c => c.DriveAlias == driveAlias)
            : channels.FirstOrDefault(c => string.Equals(c.Slug, channelKey, StringComparison.InvariantCultureIgnoreCase));
    }

    /// <summary>
    /// The channel's newest posts, newest first, as their headers have them: no payload is read, so a long one is without
    /// its full text, and an old one can be without any (<see cref="ChannelPost.IsWithoutText"/>). One that can't be read is
    /// left out.
    /// </summary>
    /// <param name="dataType">Only posts with this appData.dataType, e.g. <see cref="ArticleDataType"/>; null for all</param>
    /// <param name="readsOldPosts">Reads the payload of an old post after all, for a list that can't do without its text</param>
    public async Task<List<ChannelPost>> GetChannelPosts(
        Guid driveAlias,
        IOdinContext odinContext,
        int maxPosts = 10,
        CancellationToken cancellationToken = default,
        int? dataType = null,
        bool readsOldPosts = false)
    {
        var targetDrive = GetReadableChannelDrive(driveAlias, odinContext);

        var channelPosts = new List<ChannelPost>();
        foreach (var sr in await QueryNewestPosts(targetDrive, maxPosts, dataType, odinContext))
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

        return channelPosts;
    }

    public async Task<List<(string id, UnixTimeUtc modified)>> GetChannelPostIds(Guid driveAlias, IOdinContext odinContext, int maxPosts)
    {
        var targetDrive = GetReadableChannelDrive(driveAlias, odinContext);

        logger.LogDebug("Processing posts for channel: [{ck}]", driveAlias);

        var list = new List<(string, UnixTimeUtc Updated)>();
        foreach (var postHeader in await QueryNewestPosts(targetDrive, maxPosts, dataType: null, odinContext))
        {
            // logger.LogDebug("Raw post content for fileId:{fid} [{pc}]", postHeader.FileId, content);
            if (!HasItsTextInAPayload(postHeader, out var id))
            {
                id = OdinSystemSerializer.Deserialize<PostContent>(postHeader.FileMetadata.AppData.Content)?.UrlKey;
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

    private async Task<IEnumerable<SharedSecretEncryptedFileHeader>> QueryNewestPosts(TargetDrive targetDrive, int maxPosts, int? dataType,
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
            ExcludePreviewThumbnail = true,
            ExcludeServerMetaData = true,
            IncludeTransferHistory = false,
            Sorting = QueryBatchSortField.UserDate,
            Ordering = QueryBatchSortOrder.NewestFirst
        };

        return (await fileSystem.Query.GetBatch(driveId: targetDrive.Alias, qp, options, odinContext)).SearchResults;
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
            ExcludePreviewThumbnail = true,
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
                ExcludePreviewThumbnail = true,
                ExcludeServerMetaData = true,
                IncludeTransferHistory = false
            };

            postFile = await fileSystem.Query.GetFileByClientUniqueId(driveId: targetDrive.Alias, uid, options, odinContext);
        }

        return postFile;
    }

    private async Task<TargetDrive> GetChannelDrive(string channelKey, IOdinContext odinContext)
    {
        TargetDrive targetDrive = null;
        if (Guid.TryParse(channelKey, out var channelId))
        {
            return GetReadableChannelDrive(channelId, odinContext);
        }

        //look up slug
        // get the channel drive on all drives of type SystemDriveConstants.ChannelDriveType
        //chnl.fileMetadata.appData.content.slug === channelKey

        var channelDrivesPage = await driveManager.GetDrivesAsync(
            SystemDriveConstants.ChannelDriveType, PageOptions.All, odinContext);

        foreach (var drive in channelDrivesPage.Results)
        {
            var file = await QueryBatchFirstFile(drive.TargetDriveInfo, odinContext, fileType: ChannelDefinitionFileType);
            if (null != file)
            {
                var postContent = OdinSystemSerializer.Deserialize<PostContent>(file.FileMetadata.AppData.Content);
                if (channelKey!.Equals(postContent.Slug, StringComparison.InvariantCultureIgnoreCase))
                {
                    targetDrive = file.TargetDrive;
                    break;
                }
            }
        }

        // slug was not found
        if (targetDrive == null)
        {
            throw new OdinClientException($"Could not find drive by channel key ({channelKey})");
        }

        return targetDrive;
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
        async Task<T> LoadPayload<T>(string key)
        {
            var fileId = new InternalDriveFileId { DriveId = channelDrive.Alias, FileId = postFile.FileId };
            using var payloadStream = await fileSystem.Storage.GetPayloadStreamAsync(fileId, key, null, odinContext);
            payloadStream.AssertAtMost(MaxPostPayloadBytes);
            return await OdinSystemSerializer.DeserializeOrThrow<T>(payloadStream.Stream, cancellationToken);
        }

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

        var hasDefaultPayload = payloads.Any(p => p.KeyEquals(DefaultPayloadKey));
        // what the header has is served when its payload can't be, unless that is next to nothing
        var isLostWithoutPayload = content == null || (hasDefaultPayload && string.IsNullOrWhiteSpace(content.Caption));
        try
        {
            if (readsPayload && hasDefaultPayload)
            {
                // as odin-js getPostFileFromHeaderOrPayload: what the payload has goes before what the header has
                var merged = content == null ? new JsonObject() : JsonNode.Parse(header)!.AsObject();
                foreach (var (name, value) in await LoadPayload<JsonObject>(DefaultPayloadKey))
                {
                    merged[name] = value?.DeepClone();
                }

                content = merged.Deserialize<PostContent>(OdinSystemSerializer.JsonSerializerOptions);
            }
            else if (readsPayload && content != null && payloads.Any(p => p.KeyEquals(PostFullTextPayloadKey)))
            {
                var bodyFromPayload = await LoadPayload<PostContent>(PostFullTextPayloadKey);
                content.Body = bodyFromPayload.Body;
                // bodyDoc travels with body: its hash only matches the body it was written with
                content.BodyDoc = bodyFromPayload.BodyDoc;
            }
        }
        catch (OdinPayloadTooLargeException e)
        {
            // Not a failure to read it: it is over MaxPostPayloadBytes
            logger.LogError("Post {FileId}: payload not loaded, it is over the cap: {Message}", postFile.FileId, e.Message);
            if (isLostWithoutPayload)
            {
                throw;
            }
        }
        catch (Exception e) when (e is not OperationCanceledException && !isLostWithoutPayload)
        {
            logger.LogError(e, "Failed reading the payload of post {FileId}", postFile.FileId);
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
            ReactionSummary = postFile.FileMetadata.ReactionPreview
        };

        return post;
    }

    private static Guid ToGuidId(string input)
    {
        using MD5 md5 = MD5.Create();
        byte[] hashBytes = md5.ComputeHash(Encoding.UTF8.GetBytes(input));

        var b = BitConverter.ToString(hashBytes).Replace("-", "").ToLower();
        return new Guid(b);
    }
}