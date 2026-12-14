using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using NUnit.Framework;
using Odin.Services.Apps.Platform;
using Odin.Services.Drives.Management;
using Odin.Services.Membership.Circles;

namespace Odin.Services.Tests.Apps;

/// <summary>
/// The platform's app definitions are for setup and upgrades only: the app lists, and each app's definition, circles and
/// drive requests.  Code anywhere else asks <see cref="Reserved"/>, or uses an app's addresses (its id, drives and slugs).
/// </summary>
[TestFixture]
public class SetupDefinitionsFenceTests
{
    private static readonly string[] SetupFolders =
    [
        "src/services/Odin.Services/Apps/Platform/",
        "src/services/Odin.Services/Configuration/VersionUpgrade/"
    ];

    [Test]
    public void OnlySetupAndUpgradesReadTheAppDefinitions()
    {
        var root = SolutionRoot();
        var files = Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(root, f).Replace('\\', '/'))
            .Where(f => !f.Contains("/bin/") && !f.Contains("/obj/"))
            .ToList();
        Assert.That(files, Has.Count.GreaterThan(500), "the scan reads the source tree");

        var outside = files.Where(f => !SetupFolders.Any(f.StartsWith)).ToList();
        var found = outside
            .SelectMany(f => File.ReadLines(Path.Combine(root, f)).Select((line, i) => (File: f, Line: i + 1, Text: line)))
            .Where(l => ReadsADefinition(l.Text))
            .Select(l => $"{l.File}:{l.Line}: {l.Text.Trim()}")
            .ToList();

        Assert.That(found, Is.Empty,
            "Only setup and upgrades may read the app definitions; ask Reserved instead, or use the app's addresses:\n" +
            string.Join("\n", found));
    }

    [Test]
    public void TheFenceKnowsTheDefinitions()
    {
        Assert.That(ReadsADefinition("var d = ChatApp.Definition;"), Is.True);
        Assert.That(ReadsADefinition("var c = RecoveryApp.RecoveryCircle.Id;"), Is.True);
        Assert.That(ReadsADefinition("foreach (var app in PlatformApps.All)"), Is.True);
        Assert.That(ReadsADefinition("if (PreinstalledApps.Contains(appId))"), Is.True);
        Assert.That(ReadsADefinition("using static Odin.Services.Apps.Platform.ChatApp;"), Is.True);

        Assert.That(ReadsADefinition("var drive = ChatApp.ChatDrive;"), Is.False, "an address");
        Assert.That(ReadsADefinition("var id = FeedApp.AppId;"), Is.False, "an address");
        Assert.That(ReadsADefinition("    /// as PlatformApps.All says"), Is.False, "a comment");
    }

    private static bool ReadsADefinition(string line)
    {
        var code = line.TrimStart();
        return !code.StartsWith("//") && !code.StartsWith('*') && Fence.IsMatch(code);
    }

    // The app lists by name, and each app class's members that are definitions rather than addresses
    private static readonly Regex Fence = BuildFence();

    private static Regex BuildFence()
    {
        Type[] definitionTypes = [typeof(AppDefinition), typeof(CircleDefinition), typeof(CreateDriveRequest)];
        var platform = typeof(Reserved).Assembly.GetTypes()
            .Where(t => t is { IsAbstract: true, IsSealed: true } && t.Namespace == typeof(Reserved).Namespace)
            .ToList();

        var members = platform
            .Where(t => t.Name.EndsWith("App"))
            .SelectMany(t => t.GetMembers(BindingFlags.Public | BindingFlags.Static)
                .Where(m => MemberType(m) is { } type && definitionTypes.Any(d => d.IsAssignableFrom(type)))
                .Select(m => $@"\b{t.Name}\.{m.Name}\b"))
            .ToList();

        List<string> patterns =
        [
            @"\b(PlatformApps|CoreApps|PreinstalledApps|KnownApps)\b",
            $@"using static {Regex.Escape(typeof(Reserved).Namespace!)}\.",
            ..members
        ];
        return new Regex(string.Join("|", patterns), RegexOptions.Compiled);
    }

    private static Type? MemberType(MemberInfo member) => member switch
    {
        FieldInfo f => f.FieldType,
        PropertyInfo p => p.PropertyType,
        _ => null
    };

    private static string SolutionRoot()
    {
        var dir = TestContext.CurrentContext.TestDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "odin-core.sln")))
        {
            dir = Path.GetDirectoryName(dir);
        }

        return dir ?? throw new InvalidOperationException("Could not find the solution root (odin-core.sln)");
    }
}
