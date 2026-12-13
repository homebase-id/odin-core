using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using Odin.Core;
using Odin.Core.Time;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Drives;
using Odin.Services.Apps.Platform;

namespace Odin.Services.Membership.Circles
{
    public class CircleDefinition : IEquatable<CircleDefinition>
    {
        public GuidId Id { get; set; }

        public UnixTimeUtc Created { get; set; }

        public UnixTimeUtc LastUpdated { get; set; }

        public string Name { get; set; }

        public string Description { get; set; }

        public bool Disabled { get; set; }

        /// <summary>
        /// The app that owns this circle; null means an owner circle.  An app may create, modify and
        /// delete only its own circles.
        /// </summary>
        /// <remarks>
        /// Promoted from the <c>Circle.AppId</c> column, along with <see cref="GrantOn"/>,
        /// <see cref="Designation"/> and <see cref="Emoji"/>.  The column is the only at-rest home:
        /// <c>CircleDefinitionService.ToRecord</c> clears all four before serializing the blob, because a
        /// second copy in there would let a query on the column disagree with the hydrated object.
        /// <para>
        /// Deliberately not <c>[JsonIgnore]</c>.  This same type is the wire shape -- the circle
        /// definition API serves it and accepts it as an update body -- so hiding the fields from JSON
        /// would both starve clients and make every client-side update reset them to their defaults.
        /// One attribute cannot make one type be both the wire shape and the stored shape; excluding
        /// them from the blob is done at the single place that writes the blob instead.
        /// </para>
        /// </remarks>
        public Guid? AppId { get; set; }

        /// <summary>
        /// The circle's address within its owning app: unique per app, <c>OdinSlug</c> rules, immutable
        /// once written (#1939).
        /// </summary>
        /// <remarks>
        /// Stored only in the <c>Circle.CircleSlug</c> column and kept out of the blob, like
        /// <see cref="AppId"/>, and not <c>[JsonIgnore]</c> for the same reason.  Set when the circle is
        /// created -- by the caller, or made from the name -- and never taken from an update.  Null only for
        /// a circle still in the pre-v13 blob store, which has no column.
        /// </remarks>
        public OdinSlug Slug { get; set; }

        /// <summary>
        /// True when the platform declares this circle for one of its apps.
        /// </summary>
        /// <remarks>
        /// Derived at read time from <see cref="Apps.Platform.PlatformApps.IsTreeDeclaredCircle"/>, never
        /// stored -- <c>CircleDefinitionService.ToRecord</c> clears it along with the promoted columns,
        /// for a related reason: the tree changes with the build, not with the row, so a copy at rest
        /// could disagree with the catalogue it came from.
        /// <para>
        /// The app it is declared for may change and delete it as any circle it owns, and the owner may delete it
        /// when that app is an optional one; a system app's declared circle is not the owner's to delete.  Any declared
        /// circle moved onto another app keeps its kind.  Some earlier version upgrades (v13 -&gt; v14, v17 -&gt; v18)
        /// re-applied the platform's owner, grant rule and designation; nothing does now.
        /// <see cref="AppId"/> alone does not tell a declared circle from an app's runtime one.
        /// </para>
        /// </remarks>
        public bool IsTreeDeclared { get; set; }

        /// <summary>
        /// True when the owner may delete this circle, members aside: any but a system app's declared circle
        /// (<c>CircleDefinitionService.AssertDeletableAsync</c>).  Derived at read time, never stored, as
        /// <see cref="IsTreeDeclared"/> is; for the owner console to offer delete where it would succeed.
        /// </summary>
        public bool OwnerMayDelete { get; set; }

        /// <summary>
        /// When the owning app wants members enrolled.  See <see cref="CircleGrantOn"/>.
        /// </summary>
        public CircleGrantOn GrantOn { get; set; } = CircleGrantOn.None;

        /// <summary>
        /// What kind of relationship this circle represents.  Presentation only.
        /// </summary>
        public CircleDesignation Designation { get; set; } = CircleDesignation.Personal;

        /// <summary>
        /// Optional user-chosen emoji.  Stored as the full string -- these are frequently multi-codepoint
        /// ZWJ sequences and must never be substringed.
        /// </summary>
        public string Emoji { get; set; }

        /// <summary>
        /// The drives granted to members of this Circle
        /// </summary>
        public IEnumerable<DriveGrantRequest> DriveGrants { get; set; }

        /// <summary>
        /// The permissions to be granted to members of this Circle
        /// </summary>
        public PermissionSet Permissions { get; set; }

        /// <summary>Whether a grant here carries Read on <paramref name="drive"/>.</summary>
        public bool GrantsRead(TargetDrive drive) =>
            DriveGrants?.Any(g => g.PermissionedDrive.Drive == drive &&
                                  g.PermissionedDrive.Permission.HasFlag(DrivePermission.Read)) ?? false;

        public bool Equals(CircleDefinition other)
        {
            if (ReferenceEquals(null, other)) return false;
            if (ReferenceEquals(this, other)) return true;
            return Equals(Id, other.Id) && Created == other.Created && LastUpdated == other.LastUpdated && Name == other.Name &&
                   Description == other.Description && Disabled == other.Disabled && MatchDriveGrants(other.DriveGrants.ToList()) &&
                   Equals(Permissions, other.Permissions) &&
                   Nullable.Equals(AppId, other.AppId) && Slug == other.Slug && GrantOn == other.GrantOn &&
                   Designation == other.Designation && Emoji == other.Emoji;
        }

        public override bool Equals(object obj)
        {
            if (ReferenceEquals(null, obj)) return false;
            if (ReferenceEquals(this, obj)) return true;
            if (obj.GetType() != this.GetType()) return false;
            return Equals((CircleDefinition)obj);
        }

        public override int GetHashCode()
        {
            return HashCode.Combine(Id, Created, LastUpdated, Name, Description, Disabled, DriveGrants, Permissions) ^
                   HashCode.Combine(AppId, Slug, GrantOn, Designation, Emoji);
        }
        
        private bool MatchDriveGrants(List<DriveGrantRequest> otherDriveGrants)
        {
            return !DriveGrants.Except(otherDriveGrants).Any() &&
                   !otherDriveGrants.Except(DriveGrants).Any();
        }

        /// <summary>Client-safe view: the permission set is redacted (keys only).</summary>
        public RedactedCircleDefinition Redacted()
        {
            return new RedactedCircleDefinition
            {
                Id = Id,
                Created = Created,
                LastUpdated = LastUpdated,
                Name = Name,
                Description = Description,
                Disabled = Disabled,
                AppId = AppId,
                Slug = Slug,
                IsTreeDeclared = IsTreeDeclared,
                OwnerMayDelete = OwnerMayDelete,
                GrantOn = GrantOn,
                Designation = Designation,
                Emoji = Emoji,
                DriveGrants = DriveGrants,
                Permissions = Permissions?.Redacted()
            };
        }
    }

    public class RedactedCircleDefinition
    {
        public GuidId Id { get; set; }
        public UnixTimeUtc Created { get; set; }
        public UnixTimeUtc LastUpdated { get; set; }
        public string Name { get; set; }
        public string Description { get; set; }
        public bool Disabled { get; set; }

        /// <summary>The app that owns this circle; null means an owner circle.</summary>
        public Guid? AppId { get; set; }

        /// <summary>The circle's address within its owning app; unique per app, immutable.</summary>
        public OdinSlug Slug { get; set; }

        /// <summary>
        /// True when the platform declares this circle for one of its apps.  Derived, never stored.
        /// </summary>
        public bool IsTreeDeclared { get; set; }

        /// <summary>True when the owner may delete this circle, members aside.  Derived, never stored.</summary>
        public bool OwnerMayDelete { get; set; }

        /// <summary>When the owning app wants members enrolled.</summary>
        public CircleGrantOn GrantOn { get; set; }

        /// <summary>What kind of relationship this circle represents.  Drives client presentation.</summary>
        public CircleDesignation Designation { get; set; }

        /// <summary>Optional user-chosen emoji; may be a multi-codepoint ZWJ sequence.</summary>
        public string Emoji { get; set; }

        public IEnumerable<DriveGrantRequest> DriveGrants { get; set; }
        public RedactedPermissionSet Permissions { get; set; }
    }
}