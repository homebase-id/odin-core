#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Threading.Tasks;
using NUnit.Framework;
using Odin.Core;
using Odin.Core.Exceptions;
using Odin.Hosting.Tests._Universal.DriveTests;
using Odin.Hosting.Tests.OwnerApi.ApiClient.Drive;
using Odin.Hosting.Tests.V2.Api;
using Odin.Hosting.Tests.V2.ZeroKnowledge;
using Odin.Hosting.UnifiedV2.Drive.Write;
using Odin.Services.Apps;
using Odin.Services.Apps.Platform;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Base;
using Odin.Services.Drives;
using Odin.Services.Drives.DriveCore.Storage;
using Odin.Services.Drives.FileSystem.Base;
using Odin.Services.Drives.FileSystem.Base.Upload;
using Odin.Services.Peer.Encryption;
using Odin.Services.Peer.Outgoing.Drive;
using Refit;

namespace Odin.Hosting.Tests.V2.DriveWrite;

/// <summary>
/// The copy chat makes of a moment's photo or video into Photos: from the Chat drive (Server Share) to the Photos drive
/// (Private Share), reopened as a client opens it, with the key header stored with the copy.  The Photos app makes it with
/// the Chat app's token for reading the source (<see cref="CopyFileRequestV2.SourceToken"/>), as neither app may do both.
/// </summary>
[TestFixture]
public class CopyMomentsIntoPhotosTests : V2Fixture
{
    protected override string[] HostIdentities => [Identities.Frodo, Identities.Sam];

    [Test]
    public async Task AMomentCopiedIntoPhotosOpensWithTheKeyStoredWithTheCopy()
    {
        var (owner, _, photosKey) = await OwnerWithPhotosAsync();
        var moment = await UploadMomentAsync(owner, [Photo()]);

        var copy = await CopyIntoPhotosAsync(owner, moment, photosKey);

        await AssertOpensAsCopyAsync(owner, copy, moment, photosKey);
    }

    [Test]
    public async Task AMomentsCopyInPhotosStillOpensOnceTheMomentIsDeleted()
    {
        var (owner, _, photosKey) = await OwnerWithPhotosAsync();
        var moment = await UploadMomentAsync(owner, [Photo()]);
        var copy = await CopyIntoPhotosAsync(owner, moment, photosKey);

        var delete = await owner.Drives.Writer.SoftDeleteFile(ChatApp.ChatDrive.Alias, moment.FileId);
        Assert.That(delete.StatusCode, Is.EqualTo(HttpStatusCode.OK), delete.Error?.Content);

        await AssertOpensAsCopyAsync(owner, copy, moment, photosKey);
    }

    [Test]
    public async Task AVideosPayloadsAndThumbnailsCopyIntoOneFile_AndARangeOfItOpens()
    {
        var (owner, _, photosKey) = await OwnerWithPhotosAsync();
        var video = Video();
        var moment = await UploadMomentAsync(owner, [video, Photo()]);

        var copy = await CopyIntoPhotosAsync(owner, moment, photosKey);

        var fileKey = await AssertOpensAsCopyAsync(owner, copy, moment, photosKey);
        var iv = (await HeaderAsync(owner, PhotosApp.PhotosDrive, copy)).FileMetadata.GetPayloadDescriptor(video.Key).Iv;

        // AES-CBC: a range opens from the 16 stored bytes before it, so a player asks for those too
        const int start = 2 * 1024 * 1024, length = 64 * 1024;
        var middle = await ReadRangeAsync(owner, copy, video.Key, start - 16, length + 16);
        Assert.That(DecryptRange(fileKey, middle[16..], middle[..16], PaddingMode.None),
            Is.EqualTo(video.Content[start..(start + length)]));

        var tailStart = video.Content.Length / 16 * 16 - 32;
        var tail = await ReadRangeAsync(owner, copy, video.Key, tailStart - 16, null);
        Assert.That(DecryptRange(fileKey, tail[16..], tail[..16], PaddingMode.PKCS7), Is.EqualTo(video.Content[tailStart..]));

        var head = await ReadRangeAsync(owner, copy, video.Key, 0, 4096);
        Assert.That(DecryptRange(fileKey, head, iv, PaddingMode.None), Is.EqualTo(video.Content[..4096]));
    }

    [Test]
    public async Task AnAppGrantedChatAndPhotosCopiesAMomentIntoPhotos()
    {
        var (owner, zkMasterKey, photosKey) = await OwnerWithPhotosAsync();
        var moment = await UploadMomentAsync(owner, [Photo()]);
        var registered = await AppSession.SetupAsync(owner, new PermissionSetGrantRequest
        {
            Drives =
            [
                new DriveGrantRequest { PermissionedDrive = new PermissionedDrive { Drive = ChatApp.ChatDrive, Permission = DrivePermission.Read } },
                new DriveGrantRequest { PermissionedDrive = new PermissionedDrive { Drive = PhotosApp.PhotosDrive, Permission = DrivePermission.ReadWrite } }
            ],
            PermissionSet = new PermissionSet()
        });
        var (app, _) = await ZkAppSteps.SignInAsync(owner, registered.AppId, zkMasterKey);

        var copy = await CopyIntoPhotosAsync(app, moment, photosKey);

        await AssertOpensAsCopyAsync(app, copy, moment, photosKey);
    }

    [Test]
    public async Task PhotosCopiesAMomentIntoPhotosWithChatsTokenForTheSource()
    {
        var (owner, zkMasterKey, photosKey) = await OwnerWithPhotosAsync();
        var moment = await UploadMomentAsync(owner, [Photo()]);
        var (chat, _) = await ZkAppSteps.SignInAsync(owner, ChatApp.AppId, zkMasterKey);
        var (photos, _) = await ZkAppSteps.SignInAsync(owner, PhotosApp.AppId, zkMasterKey);

        var copy = await CopyAsync(photos, moment, photosKey, await SourceKeyAsync(chat, moment), TokenOf(chat));

        Assert.That(copy.StatusCode, Is.EqualTo(HttpStatusCode.OK), copy.Error?.Content);
        await AssertOpensAsCopyAsync(photos, copy.Content!.FileId, moment, photosKey);
    }

    [Test]
    public async Task ASourceTokenThatCannotReadTheSourceIsRefused()
    {
        var (owner, zkMasterKey, photosKey) = await OwnerWithPhotosAsync();
        var moment = await UploadMomentAsync(owner, [Photo()]);
        var (photos, _) = await ZkAppSteps.SignInAsync(owner, PhotosApp.AppId, zkMasterKey);
        var (otherPhotos, _) = await ZkAppSteps.SignInAsync(owner, PhotosApp.AppId, zkMasterKey);

        var copy = await CopyAsync(photos, moment, photosKey, moment.FileKey, TokenOf(otherPhotos));

        Assert.That(copy.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), copy.Error?.Content);
        Assert.That(copy.Error!.Content, Does.Contain($"read to drive [{ChatApp.ChatDrive.Alias.Value}]"));
    }

    [Test]
    public async Task ASourceTokenOfAnotherIdentityIsRefused()
    {
        // Sam's app may read his Chat drive, whose alias is Frodo's too
        var (owner, zkMasterKey, photosKey) = await OwnerWithPhotosAsync();
        var moment = await UploadMomentAsync(owner, [Photo()]);
        var (photos, _) = await ZkAppSteps.SignInAsync(owner, PhotosApp.AppId, zkMasterKey);
        var samsApp = await AppSession.SetupAsync(await LoginAsOwner(Identities.Sam), ChatApp.ChatDrive, DrivePermission.Read);

        var copy = await CopyAsync(photos, moment, photosKey, moment.FileKey, TokenOf(samsApp));

        Assert.That(copy.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), copy.Error?.Content);
        Assert.That(copy.Error!.Content, Does.Contain("Invalid token"));
    }

    [Test]
    public async Task OnlyAnAppsTokenIsASourceToken()
    {
        var (owner, zkMasterKey, photosKey) = await OwnerWithPhotosAsync();
        var moment = await UploadMomentAsync(owner, [Photo()]);
        var (photos, _) = await ZkAppSteps.SignInAsync(owner, PhotosApp.AppId, zkMasterKey);
        var guest = await GuestSession.SetupAsync(owner, await ZkTestFiles.CreateServerShareDriveAsync(owner), DrivePermission.Read);

        foreach (var token in new[] { owner.Token, guest.Token })
        {
            var copy = await CopyAsync(photos, moment, photosKey, moment.FileKey, token.ToPortableBytes64());
            Assert.That(copy.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), $"{token.ClientTokenType}: {copy.Error?.Content}");
            Assert.That(WebScaffold.GetErrorCode(copy.Error!), Is.EqualTo(OdinClientErrorCode.InvalidAuthToken));
        }
    }

    [Test]
    public async Task ACallerThatMayNotWriteToTheTargetIsRefused_WhateverTheSourceToken()
    {
        var (owner, zkMasterKey, photosKey) = await OwnerWithPhotosAsync();
        var moment = await UploadMomentAsync(owner, [Photo()]);
        var (chat, _) = await ZkAppSteps.SignInAsync(owner, ChatApp.AppId, zkMasterKey);
        var (otherChat, _) = await ZkAppSteps.SignInAsync(owner, ChatApp.AppId, zkMasterKey);

        var copy = await CopyAsync(chat, moment, photosKey, await SourceKeyAsync(chat, moment), TokenOf(otherChat));

        Assert.That(copy.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), copy.Error?.Content);
        Assert.That(copy.Error!.Content, Does.Contain($"write to drive [{PhotosApp.PhotosDrive.Alias.Value}]"));
    }

    [Test]
    public async Task ASourceTokenThatIsNoTokenIsRefused()
    {
        var (owner, zkMasterKey, photosKey) = await OwnerWithPhotosAsync();
        var moment = await UploadMomentAsync(owner, [Photo()]);
        var (photos, _) = await ZkAppSteps.SignInAsync(owner, PhotosApp.AppId, zkMasterKey);
        var madeUp = new ClientAuthenticationToken
        {
            Id = Guid.NewGuid(),
            AccessTokenHalfKey = ByteArrayUtil.GetRndByteArray(16).ToSensitiveByteArray(),
            ClientTokenType = ClientTokenType.App
        };
        var (chat, _) = await ZkAppSteps.SignInAsync(owner, ChatApp.AppId, zkMasterKey);
        var wrongHalfKey = new ClientAuthenticationToken
        {
            Id = chat.Token.Id,
            AccessTokenHalfKey = ByteArrayUtil.GetRndByteArray(16).ToSensitiveByteArray(),
            ClientTokenType = ClientTokenType.App
        };

        foreach (var (token, status, refusal) in new[]
                 {
                     ("not a token", HttpStatusCode.BadRequest, "The source token is not an app"),
                     ("", HttpStatusCode.BadRequest, "The source token is not an app"),
                     (madeUp.ToPortableBytes64(), HttpStatusCode.Forbidden, "Invalid token"),
                     (wrongHalfKey.ToPortableBytes64(), HttpStatusCode.Forbidden, "")
                 })
        {
            var copy = await CopyAsync(photos, moment, photosKey, moment.FileKey, token);
            Assert.That(copy.StatusCode, Is.EqualTo(status), $"'{token}': {copy.Error?.Content}");
            Assert.That(copy.Error!.Content, Does.Contain(refusal));
        }
    }

    [Test]
    public async Task NeitherChatsNorPhotosOwnTokenCopiesAMomentIntoPhotos()
    {
        // Chat isn't granted the Photos drive, nor Photos the Chat drive: each acts on its own token
        var (owner, zkMasterKey, photosKey) = await OwnerWithPhotosAsync();
        var moment = await UploadMomentAsync(owner, [Photo()]);

        foreach (var (appId, refusal) in new[]
                 {
                     (ChatApp.AppId, $"write to drive [{PhotosApp.PhotosDrive.Alias.Value}]"),
                     (PhotosApp.AppId, $"read to drive [{ChatApp.ChatDrive.Alias.Value}]")
                 })
        {
            var (app, _) = await ZkAppSteps.SignInAsync(owner, appId, zkMasterKey);
            var copy = await CopyAsync(app, moment, photosKey, moment.FileKey);
            Assert.That(copy.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), $"{appId}: {copy.Error?.Content}");
            Assert.That(copy.Error!.Content, Does.Contain(refusal));
        }
    }

    //

    internal record Moment(Guid FileId, KeyHeader FileKey, List<TestPayloadDefinition> Payloads);

    private static UploadFileMetadata Metadata() => SampleMetadataData.CreateWithContent(fileType: 100, "a moment's content");

    /// <summary>The owner, zero knowledge, with the Photos drive made by their browser; and its drive key.</summary>
    private async Task<(OwnerSession Owner, byte[] ZkMasterKey, byte[] PhotosKey)> OwnerWithPhotosAsync()
    {
        var (owner, zkMasterKey) = await ZeroKnowledgeFrodoAsync();
        return (owner, zkMasterKey, await CreatePhotosDriveAsync(owner, zkMasterKey));
    }

    internal static async Task<byte[]> CreatePhotosDriveAsync(OwnerSession owner, byte[] zkMasterKey) =>
        (await ZkOwnerSteps.CreateMissingDrivesAsync(owner, zkMasterKey))[PhotosApp.PhotosDrive.Alias].DriveKey;

    internal static TestPayloadDefinition Photo()
    {
        var photo = SamplePayloadDefinitions.GetPayloadDefinitionWithThumbnail1();
        photo.Key = "photo_pic";
        photo.Iv = ByteArrayUtil.GetRndByteArray(16);
        return photo;
    }

    internal static TestPayloadDefinition Video(int length = 5 * 1024 * 1024 + 17)
    {
        var bytes = new byte[length];
        Random.Shared.NextBytes(bytes);
        return new TestPayloadDefinition
        {
            Key = "video_mov",
            Iv = ByteArrayUtil.GetRndByteArray(16),
            ContentType = "video/mp4",
            Content = bytes,
            PreviewThumbnail = new ThumbnailContent { PixelWidth = 100, PixelHeight = 100, ContentType = "image/png", Content = TestMedia.PreviewPngThumbnailBytes },
            Thumbnails =
            [
                new ThumbnailContent { PixelWidth = 200, PixelHeight = 200, ContentType = "image/png", Content = TestMedia.ThumbnailBytes200 },
                new ThumbnailContent { PixelWidth = 300, PixelHeight = 300, ContentType = "image/png", Content = TestMedia.ThumbnailBytes300 },
                new ThumbnailContent { PixelWidth = 400, PixelHeight = 400, ContentType = "image/png", Content = TestMedia.ThumbnailBytes400 }
            ]
        };
    }

    internal static async Task<Moment> UploadMomentAsync(OwnerSession owner, List<TestPayloadDefinition> payloads)
    {
        var fileKey = KeyHeader.NewRandom16();
        var (upload, _, _, _) = await owner.Drives.Writer.CreateEncryptedFile(ChatApp.ChatDrive.Alias, Metadata(), new TransitOptions(),
            new UploadManifest { PayloadDescriptors = payloads.Select(p => p.ToPayloadDescriptor()).ToList() }, payloads, keyHeader: fileKey);
        Assert.That(upload.StatusCode, Is.EqualTo(HttpStatusCode.OK), upload.Error?.Content);
        return new Moment(upload.Content!.FileId, fileKey, payloads);
    }

    /// <summary>
    /// As a client copies: the moment's file key read from its header with the caller's shared secret, given a new IV, and
    /// locked with the Photos drive's key.
    /// </summary>
    internal static async Task<Guid> CopyIntoPhotosAsync(IV2Caller caller, Moment moment, byte[] photosKey)
    {
        var copy = await CopyAsync(caller, moment, photosKey, await SourceKeyAsync(caller, moment));

        Assert.That(copy.StatusCode, Is.EqualTo(HttpStatusCode.OK), copy.Error?.Content);
        return copy.Content!.FileId;
    }

    /// <summary>The moment's file key, read from its header by <paramref name="reader"/> with its shared secret</summary>
    private static async Task<KeyHeader> SourceKeyAsync(IV2Caller reader, Moment moment)
    {
        var source = await HeaderAsync(reader, ChatApp.ChatDrive, moment.FileId);
        var sharedSecret = SharedSecretOf(reader);
        return source.SharedSecretEncryptedKeyHeader.DecryptAesToKeyHeader(ref sharedSecret);
    }

    private static string TokenOf(AppSession app) => app.Token.ToPortableBytes64();

    private static Task<ApiResponse<CreateFileResult>> CopyAsync(IV2Caller caller, Moment moment, byte[] photosKey,
        KeyHeader sourceKey, string? sourceToken = null)
    {
        var fileKey = ZkTestFiles.WithNewIv(sourceKey);
        return caller.Drives.Writer.CopyFile(PhotosApp.PhotosDrive.Alias, Metadata(),
            new CopyFileSourceV2 { DriveId = ChatApp.ChatDrive.Alias, FileId = moment.FileId },
            moment.Payloads.Select(p => new PayloadCopy { SourcePayloadKey = p.Key, TargetPayloadKey = p.Key }).ToList(),
            fileKey, ZkBrowser.LockFileKey(fileKey, photosKey), sourceToken);
    }

    /// <summary>
    /// Opens the copy only from what the Photos drive gives back: its header's key header, opened with the drive's key, and
    /// each payload's IV from the copy's own descriptor.  Returns the copy's file key.
    /// </summary>
    internal static async Task<KeyHeader> AssertOpensAsCopyAsync(IV2Caller caller, Guid copyId, Moment moment, byte[] photosKey)
    {
        var header = await HeaderAsync(caller, PhotosApp.PhotosDrive, copyId);
        var fileKey = ZkBrowser.OpenFileKey(header.SharedSecretEncryptedKeyHeader, photosKey);

        Assert.That(fileKey.AesKey.GetKey(), Is.EqualTo(moment.FileKey.AesKey.GetKey()), "the moment's file key");
        Assert.That(fileKey.Iv, Is.Not.EqualTo(moment.FileKey.Iv), "with an IV of its own");
        Assert.That(fileKey.Decrypt(header.FileMetadata.AppData.Content.FromBase64()).ToStringFromUtf8Bytes(),
            Is.EqualTo("a moment's content"));
        Assert.That(header.FileMetadata.Payloads.Select(p => p.Key), Is.EquivalentTo(moment.Payloads.Select(p => p.Key)));

        foreach (var expected in moment.Payloads)
        {
            var descriptor = header.FileMetadata.GetPayloadDescriptor(expected.Key);
            var payloadKey = new KeyHeader { Iv = descriptor.Iv, AesKey = fileKey.AesKey };

            var payload = await caller.Drives.Reader.GetPayloadAsync(PhotosApp.PhotosDrive.Alias, copyId, expected.Key);
            Assert.That(payload.StatusCode, Is.EqualTo(HttpStatusCode.OK), payload.Error?.Content);
            Assert.That(payloadKey.Decrypt(await payload.Content!.ReadAsByteArrayAsync()), Is.EqualTo(expected.Content), expected.Key);

            Assert.That(descriptor.Thumbnails.Select(t => (t.PixelWidth, t.PixelHeight)),
                Is.EquivalentTo(expected.Thumbnails.Select(t => (t.PixelWidth, t.PixelHeight))));
            foreach (var size in expected.Thumbnails)
            {
                var thumbnail = await caller.Drives.Reader.GetThumbnailAsync(PhotosApp.PhotosDrive.Alias, copyId, expected.Key,
                    size.PixelWidth, size.PixelHeight, directMatchOnly: true);
                Assert.That(thumbnail.StatusCode, Is.EqualTo(HttpStatusCode.OK), thumbnail.Error?.Content);
                Assert.That(payloadKey.Decrypt(await thumbnail.Content!.ReadAsByteArrayAsync()), Is.EqualTo(size.Content),
                    $"{expected.Key} {size.PixelWidth}x{size.PixelHeight}");
            }
        }

        return fileKey;
    }

    private static async Task<SharedSecretEncryptedFileHeader> HeaderAsync(IV2Caller caller, TargetDrive drive, Guid fileId)
    {
        var header = await caller.Drives.Reader.GetFileHeaderAsync(drive.Alias, fileId);
        Assert.That(header.StatusCode, Is.EqualTo(HttpStatusCode.OK), header.Error?.Content);
        return header.Content!;
    }

    private static SensitiveByteArray SharedSecretOf(IV2Caller caller) => caller switch
    {
        OwnerSession owner => owner.SharedSecret,
        AppSession app => app.SharedSecret.ToSensitiveByteArray(),
        _ => throw new ArgumentException($"no shared secret for {caller.GetType().Name}")
    };

    internal static async Task<byte[]> ReadRangeAsync(IV2Caller caller, Guid copyId, string key, long start, long? length)
    {
        var range = await caller.Drives.Reader.GetPayloadAsync(PhotosApp.PhotosDrive.Alias, copyId, key,
            new FileChunk { Start = start, Length = length });
        Assert.That(range.IsSuccessStatusCode, Is.True, range.Error?.Content);
        return await range.Content!.ReadAsByteArrayAsync();
    }

    internal static byte[] DecryptRange(KeyHeader fileKey, byte[] cipher, byte[] iv, PaddingMode padding)
    {
        using var aes = Aes.Create();
        aes.Key = fileKey.AesKey.GetKey();
        return aes.DecryptCbc(cipher, iv, padding);
    }
}
