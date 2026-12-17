using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Odin.Core.Exceptions;
using Odin.Hosting.Controllers.Base;
using Odin.Hosting.UnifiedV2.Authentication.Policy;
using Odin.Services.Authorization.Apps;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Base;
using Odin.Services.Drives;
using Odin.Services.Drives.FileSystem.Standard;
using Odin.Services.Util;
using Swashbuckle.AspNetCore.Annotations;

namespace Odin.Hosting.UnifiedV2.Drive.Write
{
    [ApiController]
    [Route(UnifiedApiRouteConstants.FilesRoot)]
    [UnifiedV2Authorize(UnifiedPolicies.OwnerOrApp)]
    [ApiExplorerSettings(GroupName = "v2")]
    public class V2DriveCopyFileController(StandardFileStreamWriter writer, IAppRegistrationService appRegistrationService)
        : OdinControllerBase
    {
        [SwaggerOperation(
            Summary = "Create a new file by copying another file's payloads",
            Description = "Creates a new file on this drive whose payloads, with their thumbnails, are copied on the server from a " +
                          "file of the owner's on any drive; no bytes are uploaded. The new file keeps the source file's key, " +
                          "given with a new IV. sourceToken is the client token of another of the owner's apps that may read " +
                          "the source, for a caller that may not.",
            Tags = [SwaggerInfo.FileWrite]
        )]
        [HttpPost("copy")]
        public async Task<CreateFileResult> CopyFile(Guid driveId, [FromBody] CopyFileRequestV2 request)
        {
            OdinValidationUtils.AssertNotNull(request?.Source, nameof(request.Source));

            var result = await writer.CopyToNewFileAsync(driveId, new InternalDriveFileId(request!.Source.DriveId, request.Source.FileId),
                request.Payloads, request.File, await SourceContextAsync(request.SourceToken), WebOdinContext);
            return CreateFileResult.From(result);
        }

        /// <summary>
        /// Who reads the source: the caller, or the app whose token it gives.  Only an app's token, which is always the
        /// owner's and is found only among this identity's apps.
        /// </summary>
        private async Task<IOdinContext> SourceContextAsync(string sourceToken)
        {
            if (sourceToken == null)
            {
                return WebOdinContext;
            }

            if (!ClientAuthenticationToken.TryParse(sourceToken, out var token) || token.ClientTokenType != ClientTokenType.App)
            {
                throw new OdinClientException("The source token is not an app's client token", OdinClientErrorCode.InvalidAuthToken);
            }

            var app = await appRegistrationService.GetAppPermissionContextAsync(token, WebOdinContext)
                      ?? throw new OdinSecurityException("Invalid source token");

            // The cached context is shared with the app's own requests
            var source = app.Clone();
            source.SetApiVersion(WebOdinContext.ApiVersion);
            return source;
        }
    }
}
