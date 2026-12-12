using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Autofac;
using NUnit.Framework;
using Odin.Core.Exceptions;
using Odin.Core.Storage;
using Odin.Core.Storage.Database.Identity.Table;
using Odin.Hosting.Tests._Universal.DriveTests;
using Odin.Hosting.Tests.OwnerApi.ApiClient.Drive;
using Odin.Hosting.Tests.V2.Api;
using Odin.Services.Base;
using Odin.Services.Drives;
using Odin.Services.Drives.FileSystem.Base.Upload;
using Refit;

namespace Odin.Hosting.Tests.V2.Ported.DriveWrite;

/// <summary>
/// Reading a payload version that has since been replaced is a client error, not a server one (#1772).
/// </summary>
/// <remarks>
/// A read is two steps -- resolve the header, open the file it names -- and a writer landing between
/// them deletes what the header named. That answered 500 with an <c>OdinSystemException</c>, which told
/// the caller the server had broken when the truth was that the version they asked for was gone.
/// <para>
/// The race itself is what <c>HammerTimeLocalUpdateBatchTests</c> drives, roughly one run in eight.
/// This fixture asks the same question deterministically: hand the read the uid of a payload that has
/// already been replaced, which is exactly the state the losing reader is in, and require the answer
/// that says so.
/// </para>
/// </remarks>
[TestFixture]
public class PayloadVersionGoneTests : V2Fixture
{
    [Test]
    public async Task ReadingAReplacedPayloadVersionSaysItIsGone_RatherThanFailing()
    {
        var owner = await LoginAsOwner();
        var targetDrive = TargetDrive.NewTargetDrive();
        await owner.Admin.CreateDrive(targetDrive, "version-gone", allowAnonymousReads: true);

        var metadata = SampleMetadataData.Create(fileType: 100);
        var payload = SamplePayloadDefinitions.GetPayloadDefinitionWithThumbnail1();

        var upload = await owner.V1.Drive.UploadNewFile(targetDrive, metadata,
            new UploadManifest { PayloadDescriptors = [payload.ToPayloadDescriptor()] }, [payload]);
        Assert.That(upload.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        var file = upload.Content!.File;

        var firstHeader = await owner.V1.Drive.GetFileHeader(file);
        var replacedUid = firstHeader.Content!.FileMetadata.GetPayloadDescriptor(payload.Key)!.Uid;

        // Replace the payload. The file is fine afterwards -- it is the version above that is gone.
        var reupload = await owner.V1.Drive.UploadPayloads(file,
            firstHeader.Content.FileMetadata.VersionTag,
            new UploadManifest { PayloadDescriptors = [payload.ToPayloadDescriptor()] },
            [payload]);
        Assert.That(reupload.StatusCode, Is.EqualTo(HttpStatusCode.OK), "replacing the payload failed");

        var currentHeader = await owner.V1.Drive.GetFileHeader(file);
        var currentUid = currentHeader.Content!.FileMetadata.GetPayloadDescriptor(payload.Key)!.Uid;
        Assert.That(currentUid.uniqueTime, Is.Not.EqualTo(replacedUid.uniqueTime),
            "precondition: replacing the payload must move its uid, or there is no stale version to ask for");

        var (scope, context) = await MigrationContextAsync(owner);
        var fs = scope.Resolve<FileSystemResolver>().ResolveFileSystem(FileSystemType.Standard);
        var internalFile = new InternalDriveFileId
        {
            DriveId = targetDrive.Alias,
            FileId = file.FileId
        };
        var thumbnail = payload.Thumbnails.First();

        // The losing reader's position: holding a uid whose file has already been deleted.
        Assert.That(async () => await fs.Storage.GetThumbnailPayloadStreamAsync(
                internalFile, thumbnail.PixelWidth, thumbnail.PixelHeight, payload.Key, replacedUid, context),
            Throws.InstanceOf<OdinPayloadVersionGoneException>(),
            "a version that has been replaced is gone -- a client error, not a server fault");

        // And the current version is still served, so this did not trade one wrong answer for another.
        var current = await owner.V1.Drive.GetThumbnail(file, thumbnail.PixelWidth, thumbnail.PixelHeight, payload.Key);
        Assert.That(current.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            "the version the header names must still read cleanly");
    }

    /// <summary>
    /// A stale cached header naming a replaced, deleted payload answers 404 (replaced), not 410 (gone), for the payload
    /// and its thumbnail, as the stored header has moved on; the stale entry is dropped, so the next read gets the current one.
    /// </summary>
    [Test]
    public async Task AStaleCachedHeaderNamingAReplacedPayloadAnswersReplacedNotGone()
    {
        var owner = await LoginAsOwner();
        var (targetDrive, file, payload, beforeTheReplace) = await UploadThenReplaceThePayloadAsync(owner);

        var thumbnail = payload.Thumbnails.First();
        var reads = new (string what, Func<Task<IApiResponse>> read)[]
        {
            ("V1 payload", async () => await owner.V1.Drive.GetPayload(file, payload.Key)),
            ("V1 thumbnail", async () => await owner.V1.Drive.GetThumbnail(file, thumbnail.PixelWidth, thumbnail.PixelHeight, payload.Key)),
            ("V2 payload", async () => await owner.Drives.Reader.GetPayloadAsync(targetDrive.Alias, file.FileId, payload.Key)),
            ("V2 thumbnail", async () => await owner.Drives.Reader.GetThumbnailAsync(targetDrive.Alias, file.FileId, payload.Key,
                thumbnail.PixelWidth, thumbnail.PixelHeight)),
        };
        var answered = new List<(string what, HttpStatusCode stale, HttpStatusCode next, string content)>();
        foreach (var (what, read) in reads)
        {
            // The server reads the header as it was before the replace
            await ServeStaleHeaderRowAsync(owner, beforeTheReplace);
            var stale = await read();
            var next = await read();
            answered.Add((what, stale.StatusCode, next.StatusCode, stale.Error?.Content ?? next.Error?.Content ?? ""));
        }

        Assert.That(answered.Select(a => (a.stale, a.next)), Is.All.EqualTo((HttpStatusCode.NotFound, HttpStatusCode.OK)),
            "through the stale header, then the read after it: " +
            string.Join("; ", answered.Select(a => $"{a.what}: {a.stale}, then {a.next} {a.content}")));
    }

    /// <summary>
    /// A read that finds the cached header stale drops it under every key it sits under, not only the stored header's
    /// ids: a stale copy carrying a unique id and a global transit id the file no longer has is not served by them after.
    /// </summary>
    [Test]
    public async Task AStaleCachedHeaderIsDroppedUnderIdsTheFileNoLongerHas()
    {
        var owner = await LoginAsOwner();
        var (targetDrive, file, payload, beforeTheReplace) = await UploadThenReplaceThePayloadAsync(owner);

        // The cached copy is from before the replace, and from when the file had other ids
        var (earlierUniqueId, earlierGlobalTransitId) = (Guid.NewGuid(), Guid.NewGuid());
        await ServeStaleHeaderRowAsync(owner, targetDrive.Alias, file.FileId,
            beforeTheReplace with { uniqueId = earlierUniqueId, globalTransitId = earlierGlobalTransitId }, byItsOtherIdsToo: true);

        var stale = await owner.Drives.Reader.GetPayloadAsync(targetDrive.Alias, file.FileId, payload.Key);
        Assert.That(stale.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), $"through the stale header: {stale.Error?.Content}");

        await using var scope = Host.GetTenantScope(owner.Identity.DomainName).BeginLifetimeScope();
        var table = scope.Resolve<TableDriveMainIndexCached>();
        var byEarlierUniqueId = await table.GetByUniqueIdAsync(targetDrive.Alias, earlierUniqueId);
        var byEarlierGlobalTransitId = await table.GetByGlobalTransitIdAsync(targetDrive.Alias, earlierGlobalTransitId);
        Assert.That((byEarlierUniqueId?.fileId, byEarlierGlobalTransitId?.fileId), Is.EqualTo(((Guid?)null, (Guid?)null)),
            "the stale copy, by the unique id and the global transit id the file no longer has");
    }

    /// <summary>
    /// A file with one payload whose payload was then replaced: the stored header has moved on, and the replaced version's
    /// files are deleted. Returns the file's header row from before the replace.
    /// </summary>
    private async Task<(TargetDrive drive, ExternalFileIdentifier file, TestPayloadDefinition payload, DriveMainIndexRecord beforeTheReplace)>
        UploadThenReplaceThePayloadAsync(OwnerSession owner)
    {
        var targetDrive = TargetDrive.NewTargetDrive();
        await owner.Admin.CreateDrive(targetDrive, "version-gone-stale-cache", allowAnonymousReads: true);

        var payload = SamplePayloadDefinitions.GetPayloadDefinitionWithThumbnail1();
        var upload = await owner.V1.Drive.UploadNewFile(targetDrive, SampleMetadataData.Create(fileType: 100),
            new UploadManifest { PayloadDescriptors = [payload.ToPayloadDescriptor()] }, [payload]);
        Assert.That(upload.StatusCode, Is.EqualTo(HttpStatusCode.OK), upload.Error?.Content);
        var file = upload.Content!.File;
        var beforeTheReplace = await HeaderRowAsync(owner, targetDrive.Alias, file.FileId);
        var replacedPath = await StoredPayloadPathAsync(owner, targetDrive, file.FileId, payload.Key);

        var reupload = await owner.V1.Drive.UploadPayloads(file, upload.Content.NewVersionTag,
            new UploadManifest { PayloadDescriptors = [payload.ToPayloadDescriptor()] }, [payload]);
        Assert.That(reupload.StatusCode, Is.EqualTo(HttpStatusCode.OK), reupload.Error?.Content);
        Assert.That(File.Exists(replacedPath), Is.False, $"precondition: the replaced payload is deleted: {replacedPath}");
        return (targetDrive, file, payload, beforeTheReplace);
    }
}
