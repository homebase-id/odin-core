using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Odin.Core.Serialization;
using Odin.Services.PublicPage.PersonMetadata;
using Odin.Services.PublicPage.PersonMetadata.SchemaDotOrg;
using Odin.Services.PublicPage.Posts;
using Odin.Services.Optimization.Cdn;

namespace Odin.Services.PublicPage.Profile;

/// <summary>
/// Loads information about this tenant and their profile information for server side rendering requirements
/// </summary>
public class HomebaseProfileContentService(
    StaticFileContentService staticFileContentService,
    IHttpContextAccessor httpContextAccessor)
{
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

        // a file published before the publisher made it plain text still holds rich text
        var bio = PlateRichTextParser.ToPlainText(profile?.Bio);

        var person = new PersonSchema
        {
            Name = profile?.Name,
            GivenName = profile?.GiveName,
            FamilyName = profile?.FamilyName,
            Email = null,
            Description = string.IsNullOrEmpty(profile?.BioSummary) ? bio : profile.BioSummary,
            DisambiguatingDescription = $"The domain {odinId} is a Homebase.id identity: this person's own. The addresses under " +
                                        "identifier are for checking it: WebFinger, and a DID document with the public keys.",
            Bio = bio,
            BioSummary = profile?.BioSummary,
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
}
