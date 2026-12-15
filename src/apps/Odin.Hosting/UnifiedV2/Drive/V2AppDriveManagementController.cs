using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Odin.Hosting.Controllers.Base;
using Odin.Hosting.Controllers.ClientToken.Shared.Drive;
using Odin.Hosting.Controllers.OwnerToken.Drive;
using Odin.Hosting.UnifiedV2.Authentication.Policy;
using Odin.Services.Authorization.Apps;
using Odin.Services.Drives;
using Odin.Services.Drives.Management;
using Odin.Services.Security.ZeroKnowledge;
using Odin.Services.Util;
using Swashbuckle.AspNetCore.Annotations;

namespace Odin.Hosting.UnifiedV2.Drive;

/// <summary>
/// An app's own drives, without the owner console (#2248): it creates one, and changes one it owns -- settings,
/// metadata, attributes, archive, empty and delete; it gives up its grants on drives it doesn't own
/// (<see cref="DropGrants"/>); and it widens its grants on drives it owns to its definition (<see cref="RestoreGrants"/>).  Request shapes as the owner console's drive management
/// (<see cref="V2DriveManagementController"/>), which stays the owner console's.
/// </summary>
/// <remarks>
/// The rule is the services': the owner console may change any drive, an app only a non-system drive it owns
/// (<see cref="DriveManager.AssertCallerMayManage"/>).  Moving a drive to another app stays the owner console's; making one
/// zero knowledge the app asks for (<see cref="RequestConversion"/>) and the owner's browser does.  A drive an app creates has no master-key copy of its key until the owner's next session
/// (<see cref="AppDriveService"/>).
/// </remarks>
[ApiController]
[Route(UnifiedApiRouteConstants.AppDriveManagement)]
[UnifiedV2Authorize(UnifiedPolicies.OwnerOrApp)]
[ApiExplorerSettings(GroupName = "v2")]
public class V2AppDriveManagementController(
    AppDriveService appDriveService,
    DriveManager driveManager,
    DriveDeletionService driveDeletionService,
    ZkDriveConversionService driveConversionService) : OdinControllerBase
{
    /// <summary>
    /// The calling app asks for a drive it owns to become zero knowledge: a ticket, valid for
    /// <see cref="ZkDriveConversionService.TicketLifetime"/>, which the app puts on the link that sends the owner to confirm
    /// (`/owner/login?redeal=drive-private&amp;drive=..&amp;model=..&amp;ticket=..`).  Refused for another app's drive and a
    /// system drive.
    /// </summary>
    [HttpPost("conversion-request")]
    [SwaggerOperation(Tags = [SwaggerInfo.NewStuff])]
    public async Task<DriveConversionRequestResponse> RequestConversion([FromBody] DriveConversionRequest request)
    {
        OdinValidationUtils.AssertNotNull(request, nameof(request));
        var ticket = await driveConversionService.RequestConversionAsync(request, WebOdinContext);
        return new DriveConversionRequestResponse
        {
            Ticket = ticket, ExpiresInSeconds = (int)ZkDriveConversionService.TicketLifetime.TotalSeconds
        };
    }

    /// <summary>
    /// Creates a drive owned by the calling app, granted to it with every permission.  The drive slug is unique within
    /// the app.  A zero-knowledge sharing model is refused.
    /// </summary>
    [HttpPost("create")]
    [SwaggerOperation(Tags = [SwaggerInfo.NewStuff])]
    public async Task<ClientDriveData> CreateDrive([FromBody] CreateDriveRequest request)
    {
        return ClientDriveData.From(await appDriveService.CreateDriveAsync(request, WebOdinContext));
    }

    [HttpPost("update-metadata")]
    public async Task<IActionResult> UpdateDriveMetadata([FromBody] UpdateDriveDefinitionRequest request)
    {
        await driveManager.UpdateMetadataAsync(ValidDriveId(request, request?.TargetDrive), request.Metadata, WebOdinContext);
        return Ok();
    }

    [HttpPost("update-attributes")]
    public async Task<IActionResult> UpdateDriveAttributes([FromBody] UpdateDriveDefinitionRequest request)
    {
        await driveManager.UpdateAttributesAsync(ValidDriveId(request, request?.TargetDrive), request.Attributes, WebOdinContext);
        return Ok();
    }

    [HttpPost("set-drive-read-mode")]
    public async Task<IActionResult> SetDriveReadMode([FromBody] UpdateDriveReadModeRequest request)
    {
        await driveManager.SetDriveReadModeAsync(ValidDriveId(request, request?.TargetDrive), request.AllowAnonymousReads, WebOdinContext);
        return Ok();
    }

    [HttpPost("set-allow-subscriptions")]
    public async Task<IActionResult> SetDriveAllowSubscriptions([FromBody] UpdateDriveAllowSubscriptionsRequest request)
    {
        await driveManager.SetDriveAllowSubscriptionsAsync(ValidDriveId(request, request?.TargetDrive), request.AllowSubscriptions,
            WebOdinContext);
        return Ok();
    }

    /// <summary>
    /// The calling app gives up its grants on these drives (aliases).  Skipped: one it holds none on, one it owns, the
    /// transient drive, and one a circle of its own grants.
    /// </summary>
    [HttpPost("drop-grants")]
    [SwaggerOperation(Tags = [SwaggerInfo.NewStuff])]
    public async Task<IActionResult> DropGrants([FromBody] DropDriveGrantsRequest request)
    {
        OdinValidationUtils.AssertNotNull(request?.DriveIds, nameof(request.DriveIds));
        await appDriveService.DropGrantsAsync(request.DriveIds, WebOdinContext);
        return Ok();
    }

    /// <summary>
    /// The calling app widens its grants on the drives it owns to what its definition declares, and says what it widened
    /// and what only the owner can grant (<see cref="AppRegistrationService.RestoreOwnDriveGrantsAsync"/>).
    /// </summary>
    [HttpPost("restore-grants")]
    [SwaggerOperation(Tags = [SwaggerInfo.NewStuff])]
    public async Task<RestoreDriveGrantsResult> RestoreGrants()
    {
        return await appDriveService.RestoreGrantsAsync(WebOdinContext);
    }

    [HttpPost("set-allow-cdn")]
    public async Task<IActionResult> SetDriveAllowCdn([FromBody] UpdateDriveAllowCdnRequest request)
    {
        await driveManager.SetDriveAllowCdnAsync(ValidDriveId(request, request?.TargetDrive), request.AllowCdn, WebOdinContext);
        return Ok();
    }

    [HttpPost("set-block-enumeration")]
    public async Task<IActionResult> SetDriveBlockEnumeration([FromBody] UpdateDriveBlockEnumerationRequest request)
    {
        await driveManager.SetDriveBlockEnumerationAsync(ValidDriveId(request, request?.TargetDrive), request.BlockEnumeration,
            WebOdinContext);
        return Ok();
    }

    [HttpPost("set-require-payload-hashes")]
    public async Task<IActionResult> SetDriveRequirePayloadHashes([FromBody] UpdateDriveRequirePayloadHashesRequest request)
    {
        await driveManager.SetDriveRequirePayloadHashesAsync(ValidDriveId(request, request?.TargetDrive), request.RequirePayloadHashes,
            WebOdinContext);
        return Ok();
    }

    [HttpPost("set-archive-drive")]
    public async Task<IActionResult> SetArchiveDriveFlag([FromBody] UpdateDriveArchiveFlag request)
    {
        await driveManager.SetArchiveDriveFlagAsync(ValidDriveId(request, request?.TargetDrive), request.Archived, WebOdinContext);
        return Ok();
    }

    /// <summary>Accepted, not done: the files go in the background.  The drive must be archived first.</summary>
    [HttpPost("empty")]
    public async Task<IActionResult> EmptyDrive([FromBody] TargetDriveRequest request)
    {
        await driveDeletionService.EmptyDriveAsync(ValidDriveId(request, request?.TargetDrive), WebOdinContext);
        return Accepted();
    }

    /// <summary>Accepted, not done: the drive is gone at once, its files go in the background.  The drive must be archived first.</summary>
    [HttpPost("delete")]
    public async Task<IActionResult> DeleteDrive([FromBody] TargetDriveRequest request)
    {
        await driveDeletionService.DeleteDriveAsync(ValidDriveId(request, request?.TargetDrive), WebOdinContext);
        return Accepted();
    }

    /// <summary>The drive a request names; a missing body or drive is a client error.</summary>
    private static Guid ValidDriveId(object request, TargetDrive targetDrive)
    {
        OdinValidationUtils.AssertNotNull(request, nameof(request));
        OdinValidationUtils.AssertIsValidTargetDriveValue(targetDrive);
        return targetDrive.Alias;
    }
}

/// <summary>The drives (aliases) an app gives up its grants on.</summary>
public class DropDriveGrantsRequest
{
    public List<Guid> DriveIds { get; set; }
}
