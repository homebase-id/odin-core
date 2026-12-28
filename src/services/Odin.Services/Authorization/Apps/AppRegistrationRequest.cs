using System;
using System.Collections.Generic;
using Odin.Core;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Base;
using Odin.Services.Membership.Circles;
using Odin.Services.Apps.Platform;
using Odin.Services.Drives.Management;

namespace Odin.Services.Authorization.Apps
{
    public class AppRegistrationRequest
    {
        public GuidId AppId { get; set; }

        public string Name { get; set; }

        /// <summary>
        /// The app's wire address -- the segment other identities resolve against
        /// (<c>/apps/{appSlug}/drives/{driveSlug}</c>).  Required.
        /// </summary>
        /// <remarks>
        /// A slug is a package name, not a role: a second chat implementation picks its own
        /// (<c>chatty</c>) rather than occupying <c>chat</c>.  Registration is first-come and the slug is
        /// immutable once written, because other identities may already hold it; the slugs of the apps
        /// that ship with an identity are reserved for them whether or not they are registered here.
        /// <para>
        /// Required for every app, built-ins included (#1901): omitting it is a 400.  A built-in's slug is
        /// defined in its tree entry (<c>AppDefinition.AppSlug</c>), which provisioning sends.
        /// Validated in <c>AppRegistrationService.AssignSlugAsync</c> rather than in <see cref="IsValid"/>,
        /// which cannot see which slugs the built-ins reserve.
        /// </para>
        /// </remarks>
        public OdinSlug AppSlug { get; set; }

        /// <summary>
        /// The host name used for CORS to allow the app to access the identity from a browser
        /// </summary>
        public string CorsHostName { get; set; }

        /// <summary>
        /// Permissions to be granted to this app
        /// </summary>
        public PermissionSet PermissionSet { get; set; }

        /// <summary>
        /// The list of drives of which this app should receive access
        /// </summary>
        public List<DriveGrantRequest> Drives { get; set; }

        /// <summary>
        /// List of circles defining whose members can work with your identity via this app
        /// </summary>
        public List<Guid> AuthorizedCircles { get; set; }

        /// <summary>
        /// Permissions being granted to all members of the <see cref="AuthorizedCircles"/>
        /// </summary>
        public PermissionSetGrantRequest CircleMemberPermissionGrant { get; set; }

        /// <summary>
        /// Circles the app declares, created with it and owned by it (#1939).  Optional.
        /// </summary>
        /// <remarks>
        /// Each may grant only what this registration grants the app.  All are checked before the app is saved
        /// and created after, so a refused circle refuses the install rather than leaving an app without it.
        /// </remarks>
        public List<CreateAppCircleRequest> Circles { get; set; }

        /// <summary>
        /// The drives the app owns, as the app defines them: created with it, before it and its circles are granted them,
        /// when they aren't there yet.  One that is there is left as it is.  A Private or Private Share drive carries its
        /// keys, made in the owner's browser.  Optional.
        /// </summary>
        /// <remarks>
        /// The request is the app's definition, a pre-installed app's included: the install makes what it says and fills
        /// in nothing from a definition of the server's, which may be older than the app.  (Provisioning, at an identity's
        /// setup and its upgrades, still makes a provisioned app's server-made drives and circles from those.)  But a
        /// core app's drive, which the server decides for: an install never creates one, and a request naming one that
        /// isn't there is refused (<c>AppRegistrationService.CreateOwnDrivesAsync</c>).
        /// </remarks>
        public List<CreateDriveRequest> OwnDrives { get; set; }

        public bool IsValid()
        {
            var driveGrantsValid = this.Drives == null || this.Drives.Count == 0 || this.Drives.TrueForAll(dgr => dgr.PermissionedDrive.Drive.IsValid());
            var authorizedCirclesValid = this.AuthorizedCircles == null || this.AuthorizedCircles.Count == 0 ||
                                         this.AuthorizedCircles!.TrueForAll(c => c != Guid.Empty);
            // var circleGrantRequestValid = this.CircleMemberPermissionGrant?.IsValid() ?? true;
            var corsHeaderValid = string.IsNullOrEmpty(this.CorsHostName) || AppUtil.IsValidCorsHeader(this.CorsHostName);

            var isValid = this.AppId != Guid.Empty &&
                          !string.IsNullOrEmpty(this.Name) &&
                          !string.IsNullOrWhiteSpace(this.Name) &&
                          driveGrantsValid &&
                          authorizedCirclesValid &&
                          // circleGrantRequestValid &&
                          corsHeaderValid;

            return isValid;
        }
    }

    public class UpdateAuthorizedCirclesRequest
    {
        public GuidId AppId { get; set; }

        /// <summary>
        /// List of circles defining whose members can work with your identity via this app
        /// </summary>
        public List<Guid> AuthorizedCircles { get; set; }

        /// <summary>
        /// Permissions granted to members of the <see cref="AuthorizedCircles"/>
        /// </summary>
        public PermissionSetGrantRequest CircleMemberPermissionGrant { get; set; }
    }

    public class UpdateAppPermissionsRequest
    {
        public GuidId AppId { get; set; }

        /// <summary>
        /// Permissions to be granted to this app
        /// </summary>
        public PermissionSet PermissionSet { get; set; }

        /// <summary>
        /// The list of drives of which this app should receive access
        /// </summary>
        public IEnumerable<DriveGrantRequest> Drives { get; set; }
    }
}