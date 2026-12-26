using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using NUnit.Framework;
using Odin.Core;
using Odin.Core.Cryptography.Data;
using Odin.Core.Identity;

namespace Odin.Signatures.Tests
{
    /// <summary>
    /// The test vectors of src/apps/Odin.Signatures/vectors, which the build copies beside the tests.
    /// </summary>
    public static class Vectors
    {
        public static string Folder => Path.Combine(TestContext.CurrentContext.TestDirectory, "vectors");

        /// <summary>The folder in the source tree, for the generator: found from the solution file upwards.</summary>
        public static string SourceFolder
        {
            get
            {
                var folder = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
                while (folder != null && !File.Exists(Path.Combine(folder.FullName, "odin-core.sln")))
                    folder = folder.Parent;
                if (folder == null)
                    throw new Exception("odin-core.sln not found above the test folder");
                return Path.Combine(folder.FullName, "src", "apps", "Odin.Signatures", "vectors");
            }
        }

        public static JsonDocument Read(params string[] path)
        {
            return JsonDocument.Parse(File.ReadAllText(Path.Combine(new[] { Folder }.Concat(path).ToArray())));
        }

        /// <summary>The names of the vector files of a folder ("valid", "invalid"), for TestCaseSource.</summary>
        public static IEnumerable<string> Files(string folder)
        {
            // TestCaseSource runs before any test has a context
            var root = Path.Combine(AppContext.BaseDirectory, "vectors", folder);
            return Directory.Exists(root)
                ? Directory.GetFiles(root, "*.json").Select(Path.GetFileName).OrderBy(n => n, StringComparer.Ordinal).ToList()
                : new List<string>();
        }

        /// <summary>The fixed test keys of keys.json: each identity's signing key, private half included.</summary>
        public static Dictionary<string, (SensitiveByteArray pwd, EccFullKeyData key)> Keys()
        {
            var pwd = new SensitiveByteArray(Guid.Empty.ToByteArray());
            using var keys = Read("keys.json");
            return keys.RootElement.GetProperty("keys").EnumerateArray().ToDictionary(
                k => k.GetProperty("identity").GetString(),
                k => (pwd, EccFullKeyData.FromJwkPrivateKey(pwd, k.GetProperty("privateKeyJwk").GetRawText(), hours: 24 * 365)));
        }

        /// <summary>Answers "is this the identity's signing key" from keys.json.</summary>
        public static SigningKeyCheck KeyCheck()
        {
            using var keys = Read("keys.json");
            var known = keys.RootElement.GetProperty("keys").EnumerateArray().ToDictionary(
                k => k.GetProperty("identity").GetString(),
                k => k.GetProperty("publicKeyJwkBase64Url").GetString());

            return (OdinId identity, string publicKeyJwkBase64Url) => System.Threading.Tasks.Task.FromResult(
                known.TryGetValue(identity.DomainName, out var key) && Es384.IsSameKey(key, publicKeyJwkBase64Url));
        }
    }
}
