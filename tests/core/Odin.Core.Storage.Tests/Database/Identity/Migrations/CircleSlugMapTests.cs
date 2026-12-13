using System;
using System.Linq;
using NUnit.Framework;
using Odin.Core;
using Odin.Core.Storage.Database.Identity.Migrations;
using Odin.Services.Apps.Platform;
using Odin.Services.Membership.Circles;

namespace Odin.Core.Storage.Tests.Database.Identity.Migrations;

/// <summary>
/// The Circle table migration slugged existing built-in circles from a frozen map; new identities get
/// theirs from the app definitions (<see cref="PlatformApps"/>).  The two must agree, or one identity's chat circle is
/// <c>chat</c> and another's something else (#1939).
/// </summary>
public class CircleSlugMapTests
{
    [Test]
    public void TheMigrationsBuiltinSlugsMatchTheLiveDeclarations()
    {
        var live = PlatformApps.AllCircles.ToDictionary(c => c.Id.Value, c => c.Slug);

        // The migration's frozen map also slugs the two system circles, which v19 -> v20 deletes (#1809), and the old
        // photo-app's circle, retired from the tree (#2136), the Lists circle, which nothing made, and the retired Mail app's
        var retired = new[]
        {
            Guid.Parse("bb2683fa402aff866e771a6495765a15"),
            Guid.Parse("9e22b42952f74d2580e11250b651d343"),
            Guid.Parse("d9471317728a431c94d9842118acb676"),
            Guid.Parse("ff158d5eef354b4d9a7f08bd9c224b09"),
            Guid.Parse("34cd48d94fe446c4a92e1b525b942071")
        };
        var frozen = TableCircleMigrationV202610140701.KnownCircleSlugs
            .Where(kv => !retired.Contains(kv.Key))
            .ToDictionary(kv => kv.Key, kv => kv.Value);

        // Declared after the migration ran, so no existing row needed slugging (#2136)
        var addedSince = new[] { FilesyncApp.FilesyncCircle.Id.Value, PhotosApp.PhotosCircle.Id.Value };
        var liveThen = live.Where(kv => !addedSince.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value);

        Assert.That(frozen, Is.EquivalentTo(liveThen));
    }

    [Test]
    public void EveryBuiltinSlugIsValidAndUnique()
    {
        var slugs = PlatformApps.AllCircles.Select(c => c.Slug.Value).ToList();
        Assert.That(slugs, Is.All.Matches<string>(Odin.Core.OdinSlug.IsValid));
        Assert.That(slugs, Is.Unique);
    }
}
