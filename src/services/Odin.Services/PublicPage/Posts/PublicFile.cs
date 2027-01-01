#nullable enable
using System.Collections.Generic;
using System.Text.Json;
using Odin.Services.Apps;

namespace Odin.Services.PublicPage.Posts;

/// <summary>A post or channel as the API answers it: its header, and the JSON of each payload its text is in, by key</summary>
public sealed record PublicFile(SharedSecretEncryptedFileHeader Header, IReadOnlyDictionary<string, JsonElement> Payloads);
