using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using NUnit.Framework;
using Odin.Services.Apps.Platform;
using Odin.Core;
using Odin.Services.Drives;
using Odin.Test.Helpers;

namespace Odin.Services.Tests.Apps;

/// <summary>
/// The platform's app definitions are for setup and upgrades only: the app lists, and every member of an app class that
/// isn't an address (its id, drives, circle ids and slugs).  Code anywhere else asks <see cref="Reserved"/>, or uses the
/// addresses; that includes runtime code next to the definitions, such as the Feed circle's channel grants.  Provisioning
/// counts as setup even where it runs at a login: it makes what the definitions declare (the browser-made drives, an
/// installed app's grants).
/// </summary>
[TestFixture]
public class SetupDefinitionsFenceTests
{
    private const string Platform = "src/services/Odin.Services/Apps/Platform/";

    // Setup (the definitions, the lists, provisioning and Reserved) and the version upgrades
    private static readonly string[] Setup =
    [
        Platform + "Core/", Platform + "Preinstalled/", Platform + "Known/",
        Platform + "AppDefinition.cs", Platform + "PlatformApps.cs", Platform + "CoreApps.cs", Platform + "PreinstalledApps.cs",
        Platform + "KnownApps.cs", Platform + "Provisioner.cs", Platform + "Reserved.cs",
        "src/services/Odin.Services/Configuration/VersionUpgrade/"
    ];

    [Test]
    public void OnlySetupAndUpgradesReadTheAppDefinitions()
    {
        var root = SourceTree.Root();
        var files = Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(root, f).Replace('\\', '/'))
            .Where(f => !f.Contains("/bin/") && !f.Contains("/obj/"))
            .ToList();
        Assert.That(files, Has.Count.GreaterThan(500), "the scan reads the source tree");

        var outside = files.Where(f => !Setup.Any(f.StartsWith)).ToList();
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
        Assert.That(ReadsADefinition("var c = FeedApp.FeedCircle.Id;"), Is.True);
        Assert.That(ReadsADefinition("foreach (var app in PlatformApps.All)"), Is.True);
        Assert.That(ReadsADefinition("if (PreinstalledApps.Contains(appId))"), Is.True);
        Assert.That(ReadsADefinition("using static Odin.Services.Apps.Platform.ChatApp;"), Is.True);
        Assert.That(ReadsADefinition("using F = Odin.Services.Apps.Platform.FeedApp;"), Is.True);

        Assert.That(ReadsADefinition("var drive = ChatApp.ChatDrive;"), Is.False, "an address");
        Assert.That(ReadsADefinition("var id = FeedApp.FeedCircleId;"), Is.False, "an address");
        Assert.That(ReadsADefinition("var slug = RecoveryApp.ShardRecoveryDriveSlug;"), Is.False, "an address");
        Assert.That(ReadsADefinition("    /// as PlatformApps.All says"), Is.False, "a comment");
        Assert.That(ReadsADefinition("using static Odin.Services.Apps.Platform.Reserved;"), Is.False, "what code asks instead");
        Assert.That(ReadsADefinition("if (OwnerConsoleApp.IsOwnerConsole(appId))"), Is.False, "a question, not a definition");
    }

    private static bool ReadsADefinition(string line)
    {
        var code = line.TrimStart();
        return !code.StartsWith("//") && !code.StartsWith('*') && Fence.IsMatch(code);
    }

    // The app lists by name, and every public member of an app class that isn't an address
    private static readonly Regex Fence = BuildFence();

    private static Regex BuildFence()
    {
        Type[] addresses = [typeof(Guid), typeof(TargetDrive), typeof(OdinSlug), typeof(bool), typeof(void)];
        var members = typeof(Reserved).Assembly.GetTypes()
            .Where(t => t is { IsAbstract: true, IsSealed: true } && t.Namespace == typeof(Reserved).Namespace && t.Name.EndsWith("App"))
            .SelectMany(t => t.GetMembers(BindingFlags.Public | BindingFlags.Static)
                .Where(m => MemberType(m) is { } type && !addresses.Contains(type))
                .Select(m => $@"\b{t.Name}\.{m.Name}\b"));

        List<string> patterns =
        [
            @"\b(PlatformApps|CoreApps|PreinstalledApps|KnownApps)\b",
            $@"using static {Regex.Escape(typeof(Reserved).Namespace!)}\.(?!{nameof(Reserved)};)",
            $@"using \w+ = {Regex.Escape(typeof(Reserved).Namespace!)}\.\w+App;",
            ..members
        ];
        return new Regex(string.Join("|", patterns), RegexOptions.Compiled);
    }

    private static Type? MemberType(MemberInfo member) => member switch
    {
        FieldInfo f => f.FieldType,
        PropertyInfo p => p.PropertyType,
        MethodInfo m when !m.IsSpecialName => m.ReturnType,
        _ => null
    };
}
