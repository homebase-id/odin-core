#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Odin.Services.Contacts;
using Odin.Services.Profile;

namespace Odin.Services.PublicPage.Sites;

/// <summary>
/// The owner's profile as anyone sees it: read from the published sitedata.json as the browser reads it (odin-js
/// useSiteData, useBiography, useLinks and useSocials), so the text is of the same entries in the same order
/// </summary>
/// <param name="Name">Empty when the browser shows none, null when it shows the identity in its place</param>
/// <param name="Bio">Formatted text, or a plain one that was saved as such</param>
internal sealed record SiteProfile(
    string? Name,
    string? Status,
    string? BioSummary,
    JsonElement? Bio,
    IReadOnlyList<ProfileExperience> Experience,
    IReadOnlyList<ProfileLink> Links,
    IReadOnlyList<ProfileSocial> Socials)
{
    /// <summary>The channels the browser lists, by their drive</summary>
    public IReadOnlyList<Guid> Channels { get; init; } = [];

    private const string DefaultPayloadKey = "dflt_key";
    private const int ChannelDefinitionFileType = 103;

    internal static readonly SiteProfile Empty = new(null, null, null, null, [], [], []);

    internal static SiteProfile Read(ReadOnlyMemory<byte> siteData)
    {
        using var json = JsonDocument.Parse(siteData);
        var sections = new Dictionary<string, List<JsonElement>>();
        var channels = new List<Guid>();
        if (json.RootElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var section in json.RootElement.EnumerateArray())
            {
                if (SiteReader.String(section, "name") is { } name && section.TryGetProperty("files", out var files) &&
                    files.ValueKind == JsonValueKind.Array)
                {
                    sections[name] = files.EnumerateArray().Select(AttributeOf).OfType<JsonElement>().ToList();
                    channels.AddRange(files.EnumerateArray().Select(ChannelOf).OfType<Guid>());
                }
            }
        }

        List<JsonElement> Section(string name) => sections.GetValueOrDefault(name) ?? [];

        var bio = First("short-bio") is { } entry && entry.TryGetProperty(ProfileAttributeFields.ShortBio, out var text) ? text.Clone() : (JsonElement?)null;
        return new SiteProfile(
            Section("name").Select(attribute => Text(attribute, ProfileAttributeFields.DisplayName)).FirstOrDefault() ??
            (Section("name").Count > 0 && Section("photo").Count > 0 ? "" : null),
            Section("status").Select(attribute => Text(attribute, ProfileAttributeFields.Status)).FirstOrDefault(),
            First("short-bio-summary") is { } summary ? SiteReader.String(summary, ProfileAttributeFields.ShortBio) : null,
            bio,
            Section("long-bio").OrderBy(Priority).Select(DataOf).Select(data => new ProfileExperience(
                SiteReader.String(data, ProfileAttributeFields.ShortBio),
                data.TryGetProperty("full_bio", out var body) ? body.Clone() : null,
                SiteReader.String(data, "experience_link"))).ToList(),
            // as the browser has them, before it puts links and socials in one order: links last one first
            Section("link").OrderByDescending(Priority).Select(attribute => new ProfileLink(
                Text(attribute, ProfileAttributeFields.LinkText), Text(attribute, ProfileAttributeFields.LinkTarget), Priority(attribute))).ToList(),
            Section("socials").OrderBy(Priority).Select(SocialOf).OfType<ProfileSocial>().ToList())
        {
            Channels = channels
        };

        JsonElement? First(string name) => Section(name).OrderBy(Priority).Select(a => (JsonElement?)DataOf(a)).FirstOrDefault();
    }

    private static JsonElement? AppDataOf(JsonElement file) =>
        file.TryGetProperty("header", out var header) && header.TryGetProperty("fileMetadata", out var metadata) &&
        metadata.TryGetProperty("appData", out var appData)
            ? appData
            : null;

    private static Guid? ChannelOf(JsonElement file) =>
        AppDataOf(file) is { } appData && appData.TryGetProperty("fileType", out var type) && type.ValueKind == JsonValueKind.Number &&
        type.GetInt32() == ChannelDefinitionFileType && Guid.TryParse(SiteReader.String(appData, "uniqueId"), out var id)
            ? id
            : null;

    /// <summary>The attribute in a published file, with its data: in the header, or in the payload when there is one</summary>
    private static JsonElement? AttributeOf(JsonElement file)
    {
        var content = AppDataOf(file) is { } appData ? SiteReader.String(appData, "content") : null;
        if (file.TryGetProperty("payloads", out var payloads) && payloads.ValueKind == JsonValueKind.Array)
        {
            foreach (var payload in payloads.EnumerateArray())
            {
                if (SiteReader.String(payload, "key") == DefaultPayloadKey && SiteReader.String(payload, "contentType") == "application/json" &&
                    payload.TryGetProperty("data", out var data) && data.TryGetBytesFromBase64(out var bytes))
                {
                    content = System.Text.Encoding.UTF8.GetString(bytes);
                }
            }
        }

        try
        {
            using var attribute = JsonDocument.Parse(content ?? "");
            return attribute.RootElement.ValueKind == JsonValueKind.Object &&
                   attribute.RootElement.TryGetProperty("data", out var values) && values.ValueKind == JsonValueKind.Object
                ? attribute.RootElement.Clone()
                : null;
        }
        catch (JsonException)
        {
            return null; // one entry that can't be read doesn't take the others with it
        }
    }

    private static JsonElement DataOf(JsonElement attribute) => attribute.GetProperty("data");

    private static string? Text(JsonElement attribute, string name) => SiteReader.String(DataOf(attribute), name);

    private static double Priority(JsonElement attribute) =>
        attribute.TryGetProperty("priority", out var priority) && priority.ValueKind == JsonValueKind.Number ? priority.GetDouble() : 0;

    /// <summary>The network and the name there are the one field of the attribute's data</summary>
    private static ProfileSocial? SocialOf(JsonElement attribute)
    {
        var field = DataOf(attribute).EnumerateObject().FirstOrDefault();
        if (field.Value.ValueKind == JsonValueKind.Undefined || SiteReader.StringOf(field.Value) is not { Length: > 0 } user)
        {
            return null;
        }

        var account = field.Name == "tiktok" && !user.StartsWith('@') ? $"@{user}" : user;
        return new ProfileSocial(field.Name, user, ProfilePublishService.GetSocialLink(field.Name, account), Priority(attribute));
    }
}

/// <param name="Body">Formatted text, or a plain one that was saved as such</param>
internal sealed record ProfileExperience(string? Title, JsonElement? Body, string? Link);

internal sealed record ProfileLink(string? Text, string? Target, double Priority);

/// <param name="Link">Null for a network without a page for each user</param>
internal sealed record ProfileSocial(string Network, string User, string? Link, double Priority);
