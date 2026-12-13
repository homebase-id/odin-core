using System;
using System.Collections.Generic;
using Odin.Core;
using Odin.Core.Time;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Base;

using Odin.Services.Apps.Platform;

namespace Odin.Services.Authorization.Apps
{
    public class RedactedAppRegistration
    {
        public GuidId AppId { get; set; }

        /// <summary>The app's wire address; see <see cref="AppRegistration.AppSlug"/>.</summary>
        public OdinSlug AppSlug { get; set; }

        public string Name { get; set; }

        public bool IsRevoked { get; set; }

        /// <summary>
        /// A core app: it can be neither revoked nor uninstalled (<see cref="Reserved.IsSystemApp"/>).  The wire name
        /// stays as clients read it.
        /// </summary>
        public bool IsBuiltIn { get; set; }

        public UnixTimeUtc Created { get; set; }

        public UnixTimeUtc Modified { get; set; }

        public RedactedExchangeGrant Grant { get; set; }
        public List<Guid> AuthorizedCircles { get; set; }
        public PermissionSetGrantRequest CircleMemberPermissionSetGrantRequest { get; set; }
        public string CorsHostName { get; set; }
    }
}