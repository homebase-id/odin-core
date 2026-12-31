using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Odin.Core.Serialization;
using Odin.Core.Storage.Database.Identity.Abstractions;
using Odin.Services.Authorization.Acl;
using Odin.Services.Apps;
using Odin.Services.Base;
using Odin.Services.Contacts;
using Odin.Services.Drives;
using Odin.Services.Drives.DriveCore.Query;
using Odin.Services.Drives.FileSystem.Standard;
using Odin.Services.Drives.Management;
using Odin.Services.PublicPage.PersonMetadata;
using Odin.Services.PublicPage.PersonMetadata.SchemaDotOrg;
using Odin.Services.PublicPage.Posts;
using Odin.Services.Optimization.Cdn;
using Odin.Services.Profile;
using Odin.Services.Apps.Platform;

namespace Odin.Services.PublicPage.Profile;

/// <summary>
/// Loads information about this tenant and their profile information for server side rendering requirements
/// </summary>
public class HomebaseProfileContentService(
    StaticFileContentService staticFileContentService,
    StandardFileSystem fileSystem,
    IHttpContextAccessor httpContextAccessor,
    IDriveManager driveManager,
    ILogger<HomebaseProfileContentService> logger)
{
    private const string DefaultPayloadKey = "dflt_key";
    private const int MaxAttributePayloadBytes = 1024 * 1024;

    public string GetPublicImageUrl()
    {
        var request = httpContextAccessor.HttpContext.Request;
        return $"{request.Scheme}://{request.Host.ToUriComponent()}/{LinkPreviewDefaults.PublicImagePath}";
    }

    public async Task<PersonSchema> LoadPersonSchema()
    {
        // read the profile file.
        var (_, fileExists, bytes) = await staticFileContentService
            .GetStaticFileStreamAsync(StaticFileConstants.PublicProfileCardFileName);

        FrontEndProfile profile = null;

        if (fileExists && bytes is { Length: > 0 })
        {
            var s = Encoding.UTF8.GetString(bytes);
            profile = OdinSystemSerializer.DeserializeOrThrow<FrontEndProfile>(s);
        }

        var context = httpContextAccessor.HttpContext;
        string odinId = context.Request.Host.Host;

        // a file published before the publisher made these plain text still holds rich text
        var bio = PlateRichTextParser.ToPlainText(profile?.Bio);
        var bioSummary = PlateRichTextParser.ToPlainText(profile?.BioSummary);

        var person = new PersonSchema
        {
            Name = profile?.Name,
            GivenName = profile?.GiveName,
            FamilyName = profile?.FamilyName,
            Email = null,
            Description = bioSummary ?? bio,
            Bio = bio,
            BioSummary = bioSummary,
            BirthDate = null,
            JobTitle = null,
            Image = AppendJpgIfNoExtension(profile?.Image ?? ""),
            Status = profile?.Status,
            SameAs = profile?.SameAs?.Select(s => s.Url).ToList() ?? [],
            Identifier =
            [
                $"{context.Request.Scheme}://{odinId}/.well-known/webfinger?resource=acct:@{odinId}",
                $"{context.Request.Scheme}://{odinId}/.well-known/did.json"
            ]
        };
        return person;
    }

    public async Task<List<FrontEndProfileLink>> LoadLinks()
    {
        // read the profile file.
        var (_, fileExists, bytes) = await staticFileContentService.GetStaticFileStreamAsync(
            StaticFileConstants.PublicProfileCardFileName);

        FrontEndProfile profile = null;

        if (fileExists && bytes is { Length: > 0 })
        {
            var s = Encoding.UTF8.GetString(bytes);
            profile = OdinSystemSerializer.DeserializeOrThrow<FrontEndProfile>(s);
        }

        return profile?.Links ?? [];
    }

    private static string AppendJpgIfNoExtension(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri uri))
        {
            return url;
        }

        string path = uri.AbsolutePath;

        if (string.IsNullOrEmpty(Path.GetExtension(path)))
        {
            string newPath = path + ".jpg";

            UriBuilder builder = new UriBuilder(uri)
            {
                Path = newPath
            };

            return builder.Uri.ToString();
        }

        return url;
    }

    public async Task<AboutSection> LoadAboutSection(IOdinContext odinContext)
    {
        var theDrive = await driveManager.GetDriveAsync(ContactsApp.ProfileDrive.Alias);
        if (null == theDrive)
        {
            return null;
        }

        var qp = new FileQueryParamsV1
        {
            TargetDrive = ContactsApp.ProfileDrive,
            FileType = [ProfileAttributeService.AttributeFileType],
            // By type, as the browser and sitedata.json pick them: an attribute's section is where the owner filed
            // it, and Experience entries are found under Personal Info too, as Status always is
            TagsMatchAtLeastOne =
            [
                BuiltInProfileAttributes.BioSummary, BuiltInProfileAttributes.Bio, BuiltInProfileAttributes.Experience,
                BuiltInProfileAttributes.Status
            ]
        };

        var options = new QueryBatchResultOptions
        {
            MaxRecords = 100,
            IncludeHeaderContent = true,
            ExcludePreviewThumbnail = true,
            ExcludeServerMetaData = true,
            IncludeTransferHistory = false,
            Ordering = QueryBatchSortOrder.Default,
            Sorting = QueryBatchSortField.FileId
        };

        var batch = await fileSystem.Query.GetBatch(ContactsApp.ProfileDrive.Alias, qp, options, odinContext);
        var section = new AboutSection();

        var targetDrive = ContactsApp.ProfileDrive;
        foreach (var s in batch.SearchResults)
        {
            try
            {
                // a connected caller or the owner also gets the encrypted attributes; the page shows the public ones
                if (s.FileMetadata.IsEncrypted)
                {
                    continue;
                }

                var content = await LoadAttributeContent(s, odinContext);
                if (string.IsNullOrEmpty(content))
                {
                    continue;
                }

                if (TryDeserialize(content, out var attribute) && Guid.TryParse(attribute.Type, out var type))
                {
                    if (type == BuiltInProfileAttributes.BioSummary)
                    {
                        if (attribute.Data.TryGetValue("short_bio", out var data))
                        {
                            section.ShortBio.Add(Convert.ToString(data));
                        }
                    }

                    if (type == BuiltInProfileAttributes.Status)
                    {
                        if (attribute.Data.TryGetValue("status", out var data))
                        {
                            section.Status.Add(Convert.ToString(data));
                        }
                    }

                    if (type == BuiltInProfileAttributes.Experience)
                    {
                        // The owner console saves only the fields typed in, so any of them may be missing,
                        // and the browser shows the entry anyway
                        var exp = new ExperienceAttribute
                        {
                            Title = attribute.Data.GetValueOrDefault("short_bio")?.ToString(),
                            Description = attribute.Data.GetValueOrDefault("full_bio")?.ToString(),
                            Link = attribute.Data.GetValueOrDefault("experience_link")?.ToString()
                        };

                        if (attribute.Data.TryGetValue("experience_image", out var imageKey))
                        {
                            StringBuilder b = new StringBuilder();
                            b.Append($"&alias={targetDrive.Alias}");
                            b.Append($"&type={targetDrive.Type}");
                            b.Append($"&fileId={s.FileId}");
                            b.Append($"&key={Uri.EscapeDataString(Convert.ToString(imageKey) ?? "")}");
                            b.Append($"&width={400}&height={400}");
                            b.Append($"&lastModified={s.FileMetadata.Updated.milliseconds}");
                            b.Append($"&xfst=Standard"); // note: No comment support
                            b.Append($"&iac=true");

                            var builder = new UriBuilder("https", odinContext.Tenant)
                            {
                                Path = $"api/guest/v1/drive/files/payload",
                                Query = b.ToString()
                            };

                            exp.ImageUrl = builder.ToString();
                        }

                        section.Experience.Add(exp);
                    }

                    if (type == BuiltInProfileAttributes.Bio)
                    {
                        if (attribute.Data.TryGetValue("short_bio", out var data))
                        {
                            section.Bio.Add(Convert.ToString(data));
                        }
                    }
                }
                // else
                // {
                //     // dump raw
                //     logger.LogDebug("Could not deserialize ssr about section profile attribute.  content:[{content}]",
                //         s.FileMetadata.AppData.Content);
                // }
            }
            catch (Exception e)
            {
                logger.LogError(e, "could not deserialize ssr about section profile attribute");
            }
        }

        return section;
    }

    /// <summary>
    /// The attribute's JSON: in the header, or, when too big for it, in the default payload (odin-js
    /// ManageAttributeProvider saves it there and leaves the header content empty)
    /// </summary>
    private async Task<string> LoadAttributeContent(SharedSecretEncryptedFileHeader file, IOdinContext odinContext)
    {
        var content = file.FileMetadata.AppData.Content;
        if (!string.IsNullOrEmpty(content) || file.FileMetadata.Payloads?.Any(p => p.KeyEquals(DefaultPayloadKey)) != true)
        {
            return content;
        }

        var fileId = new InternalDriveFileId(ContactsApp.ProfileDrive.Alias, file.FileId);
        using var payload = await fileSystem.Storage.GetPayloadStreamAsync(fileId, DefaultPayloadKey, null, odinContext);
        if (payload == null)
        {
            return null;
        }

        payload.AssertAtMost(MaxAttributePayloadBytes);
        using var reader = new StreamReader(payload.Stream);
        return await reader.ReadToEndAsync();
    }

    private bool TryDeserialize(string content, out ProfileBlock profile)
    {
        try
        {
            profile = OdinSystemSerializer.Deserialize<ProfileBlock>(content);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Failed to deserialize profile block");
            profile = null;
        }

        return profile?.Data != null && !string.IsNullOrEmpty(profile.Type);
    }
}