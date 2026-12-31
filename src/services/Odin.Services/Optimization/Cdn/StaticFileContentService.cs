using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Mime;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Odin.Core;
using Odin.Core.Cryptography;
using Odin.Core.Exceptions;
using Odin.Core.Serialization;
using Odin.Core.Storage;
using Odin.Core.Storage.Database.Identity;
using Odin.Core.Storage.Database.Identity.Wrappers;
using Odin.Core.Time;
using Odin.Services.Apps;
using Odin.Services.Authorization.Acl;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Base;
using Odin.Services.Drives;
using Odin.Services.Drives.DriveCore.Query;
using Odin.Services.Drives.DriveCore.Storage;
using Odin.Services.Drives.FileSystem.Standard;

namespace Odin.Services.Optimization.Cdn;

// Filenames (now used as db keys):
// - sitedata.json: https://frodo.dotyou.cloud
// - public_image.json: https://frodo.dotyou.cloud/pub/image
// - public_profile.json: https://frodo.dotyou.cloud/pub/profile
// - free_page.html: https://frodo.dotyou.cloud, when the homepage is a free page
// - public.json: ???

public enum CrossOriginBehavior
{
    /// <summary>
    /// Make no changes to the Access-Control-Allow-Origin header
    /// </summary>
    Default = 0,

    /// <summary>
    /// Updates Access-Control-Allow-Origin header to * when the corresponding file is served.
    /// </summary>
    AllowAllOrigins = 1,

    //Whitelist = 2,
}

public class StaticFileContentService(
    StandardFileSystem fileSystem,
    IdentityDatabase db,
    ILogger<StaticFileContentService> logger)
{
    internal const Int64 MaxEmbeddedPayloadBytes = 5 * 1024 * 1024;

    private static readonly SingleKeyValueStorage StaticFileConfigStorage =
        TenantSystemStorage.CreateSingleKeyValueStorage(Guid.Parse("3609449a-2f7f-4111-b300-3408a920aa2e"));

    public async Task<StaticFilePublishResult> PublishAsync(
        string filename,
        StaticFileConfiguration config,
        List<QueryParamSection> sections,
        IOdinContext odinContext)
    {
        

        //
        //TODO: optimize we need update this method to serialize in small chunks and write to stream instead of building a huge array of everything then serialization
        //

        //Note: I need to add a permission that better describes that we only wnt this done when the owner is in full
        //admin mode, not just from an app.  master key indicates you're in full admin mode
        odinContext.PermissionsContext.AssertHasPermission(PermissionKeys.PublishStaticContent);
        if (IsOnlyThePage(filename))
        {
            throw new OdinClientException("The file name is reserved", OdinClientErrorCode.ArgumentError);
        }

        foreach (var s in sections)
        {
            s.AssertIsValid();
        }

        var result = new StaticFilePublishResult()
        {
            Filename = filename,
            SectionResults = new List<SectionPublishResult>()
        };

        var sectionOutputList = new List<SectionOutput>();

        // var timestamp = new SectionOutput
        // {
        //     Name = "_ts:" + DateTimeOffset.Now.ToString("O"),
        //     Files = []
        // };
        // sectionOutputList.Add(timestamp);

        foreach (var section in sections)
        {
            var qp = section.QueryParams;
            var driveId = qp.DriveId;

            var options = new QueryBatchResultOptions()
            {
                IncludeHeaderContent = section.ResultOptions.IncludeHeaderContent,
                ExcludePreviewThumbnail = section.ResultOptions.ExcludePreviewThumbnail,
                Cursor = null, //TODO?
                MaxRecords = int.MaxValue //TODO: Consider
            };

            var results = await fileSystem.Query.GetBatch(driveId, qp, options,odinContext);
            var filteredHeaders = Filter(results.SearchResults);

            var sectionOutput = new SectionOutput()
            {
                Name = section.Name,
                Files = new List<StaticFile>()
            };
            sectionOutputList.Add(sectionOutput);

            foreach (var fileHeader in filteredHeaders)
            {
                var thumbnails = new List<ThumbnailContent>();
                var internalFileId = new InternalDriveFileId()
                {
                    FileId = fileHeader.FileId,
                    DriveId = driveId
                };

                var payloads = new List<PayloadStaticFileResponse>();
                if (section.ResultOptions.PayloadKeys?.Any() ?? false)
                {
                    foreach (var pd in fileHeader.FileMetadata.Payloads)
                    {
                        if (pd.Key == null || !section.ResultOptions.PayloadKeys.Contains(pd.Key))
                        {
                            continue;
                        }

                        using var ps = await fileSystem.Storage.GetPayloadStreamAsync(internalFileId, pd.Key, null,odinContext);

                        // The static file embeds payloads whole; skip big ones (by stored size) rather than hold them
                        // in memory. Error, not Warning: the published page silently lacks content, and the cap is a
                        // stopgap (#1917)
                        var bytes = await ps.TryReadAllBytesAsync(MaxEmbeddedPayloadBytes);
                        if (bytes == null)
                        {
                            logger.LogError(
                                "Static file {Filename}: payload {Key} of file {FileId} is {Bytes} bytes, over {Max}; not embedded (#1917)",
                                filename, pd.Key, fileHeader.FileId, ps.ContentLength, MaxEmbeddedPayloadBytes);
                            continue;
                        }

                        payloads.Add(new PayloadStaticFileResponse()
                        {
                            Key = ps.Key,
                            ContentType = ps.ContentType,
                            Data = bytes.ToBase64()
                        });
                    }
                }

                sectionOutput.Files.Add(new StaticFile()
                {
                    Header = fileHeader,
                    AdditionalThumbnails = thumbnails,
                    Payloads = payloads
                });
            }

            result.SectionResults.Add(new SectionPublishResult()
            {
                Name = sectionOutput.Name,
                FileCount = sectionOutput.Files.Count
            });
        }

        var data = OdinSystemSerializer.Serialize(sectionOutputList);

        config.ContentType = MediaTypeNames.Application.Json;
        config.LastModified = UnixTimeUtc.Now();

        await using (var tx = await db.BeginStackedTransactionAsync())
        {
            await StaticFileConfigStorage.UpsertAsync(db.KeyValueCached, GetConfigKey(filename), config);
            await StaticFileConfigStorage.UpsertBytesAsync(db.KeyValueCached, GetDataKey(filename), data.ToUtf8ByteArray());
            tx.Commit();
        }

        return result;
    }

    public async Task PublishProfileImageAsync(string image64, string contentType)
    {
        var filename = StaticFileConstants.ProfileImageFileName;
        var imageBytes = Convert.FromBase64String(image64);

        var config = new StaticFileConfiguration
        {
            ContentType = contentType,
            LastModified = UnixTimeUtc.Now(),
            CrossOriginBehavior = CrossOriginBehavior.AllowAllOrigins
        };

        await using var tx = await db.BeginStackedTransactionAsync();
        await StaticFileConfigStorage.UpsertAsync(db.KeyValueCached, GetConfigKey(filename), config);
        await StaticFileConfigStorage.UpsertBytesAsync(db.KeyValueCached, GetDataKey(filename), imageBytes);
        tx.Commit();
    }

    /// <summary>
    /// Removes a previously-published static artifact entirely (both its <see cref="StaticFileConfiguration"/>
    /// and data) so a subsequent <see cref="GetStaticFileStreamAsync"/> reports it as not found, rather than
    /// continuing to serve stale bytes from before. Used by <see cref="Odin.Services.Profile.ProfilePublishService"/>
    /// when a republish is triggered but the source content (e.g. the Anonymous-tier Photo attribute) no longer
    /// exists -- unlike <see cref="PublishAsync"/>'s section-based artifacts, which naturally self-correct to an
    /// empty result when rebuilt, single-value artifacts like the profile image have nothing to rebuild *from*
    /// once their source is gone, so they must be explicitly cleared instead.
    /// </summary>
    public async Task ClearStaticFileAsync(string filename)
    {
        await using var tx = await db.BeginStackedTransactionAsync();
        await StaticFileConfigStorage.DeleteAsync(db.KeyValueCached, GetConfigKey(filename));
        await StaticFileConfigStorage.DeleteAsync(db.KeyValueCached, GetDataKey(filename));
        tx.Commit();
    }

    public async Task PublishProfileCardAsync(string json)
    {
        var filename = StaticFileConstants.PublicProfileCardFileName;

        var config = new StaticFileConfiguration
        {
            LastModified = UnixTimeUtc.Now(),
            ContentType = MediaTypeNames.Application.Json,
            CrossOriginBehavior = CrossOriginBehavior.AllowAllOrigins
        };

        await using var tx = await db.BeginStackedTransactionAsync();
        await StaticFileConfigStorage.UpsertAsync(db.KeyValueCached, GetConfigKey(filename), config);
        await StaticFileConfigStorage.UpsertBytesAsync(db.KeyValueCached, GetDataKey(filename), json.ToUtf8ByteArray());
        tx.Commit();
    }

    /// <param name="html">The page as <see cref="Odin.Services.PublicPage.FreePage.FreePageCleaner"/> made it</param>
    public async Task PublishFreePageAsync(string html)
    {
        var filename = StaticFileConstants.FreePageFileName;

        var config = new StaticFileConfiguration
        {
            LastModified = UnixTimeUtc.Now(),
            ContentType = "text/html; charset=utf-8",
            CrossOriginBehavior = CrossOriginBehavior.Default
        };

        await using var tx = await db.BeginStackedTransactionAsync();
        await StaticFileConfigStorage.UpsertAsync(db.KeyValueCached, GetConfigKey(filename), config);
        await StaticFileConfigStorage.UpsertBytesAsync(db.KeyValueCached, GetDataKey(filename), html.ToUtf8ByteArray());
        tx.Commit();
    }

    /// <summary>
    /// Whether a file name is the free page's. Only the server writes that file, cleaned, and it only leaves as the
    /// homepage, with its content policy; so no route that takes a file name may read or write it.
    /// </summary>
    public static bool IsOnlyThePage(string filename) => filename.ToLower() == StaticFileConstants.FreePageFileName; // as the keys below

    private GuidId GetConfigKey(string filename)
    {
        return new GuidId(ByteArrayUtil.ReduceSHA256Hash(filename.ToLower()));
    }

    private GuidId GetDataKey(string filename)
    {
        return new GuidId(ByteArrayUtil.ReduceSHA256Hash(filename.ToLower() + "_data"));
    }


    public async Task<(StaticFileConfiguration config, bool fileExists, byte[] bytes)> GetStaticFileStreamAsync(
        string filename,
        UnixTimeUtc? ifModifiedSince = null)
    {
        var config = await StaticFileConfigStorage.GetAsync<StaticFileConfiguration>(db.KeyValueCached, GetConfigKey(filename));

        if (config == null)
        {
            return (null, false, null);
        }

        if (ifModifiedSince != null) //I was asked to check...
        {
            bool wasModified = config.LastModified > ifModifiedSince;
            if (!wasModified)
            {
                return (config, fileExists: true, null);
            }
        }

        var bytes = await StaticFileConfigStorage.GetBytesAsync(db.KeyValueCached, GetDataKey(filename));
        if (bytes == null)
        {
            return (config, false, null);
        }

        return (config, fileExists: true, bytes);
    }

    /// <summary>
    /// The "is this content actually public" rule for anything this service publishes: active, unencrypted,
    /// and Anonymous-visibility. Internal (not private) so other publishers of public static content --
    /// e.g. <see cref="Odin.Services.Profile.ProfilePublishService"/>, which queries the ProfileDrive itself
    /// for shapes this service's own <see cref="PublishAsync"/> section pipeline doesn't produce -- apply the
    /// same rule instead of maintaining their own copy that could drift from this one.
    /// </summary>
    internal IEnumerable<SharedSecretEncryptedFileHeader> Filter(IEnumerable<SharedSecretEncryptedFileHeader> headers)
    {
        return headers.Where(r =>
            r.FileState == FileState.Active &&
            r.FileMetadata.IsEncrypted == false &&
            // A file with a Ttl must never be baked into a static blob: the blob is permanent, so
            // publishing one would copy the content somewhere the expiry cannot reach and quietly
            // outlive the file it came from.
            FileTtl.IsNever(r.FileMetadata.Ttl) &&
            r.ServerMetadata.AccessControlList.RequiredSecurityGroup == SecurityGroupType.Anonymous);
    }
}