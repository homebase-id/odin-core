using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading.Tasks;
using Odin.Core;
using Odin.Services.Drives;
using Odin.Services.Drives.Management;
using Odin.Hosting.Controllers.OwnerToken.Drive;
using Odin.Hosting.Tests.OwnerApi.Utils;
using Refit;
using Odin.Test.Helpers;

namespace Odin.Hosting.Tests._Universal.ApiClient.Owner.DriveManagement;

public class DriveManagementApiClient
{
    private readonly TestIdentity _identity;
    private readonly OwnerApiTestUtils _ownerApi;

    public DriveManagementApiClient(OwnerApiTestUtils ownerApi, TestIdentity identity)
    {
        _ownerApi = ownerApi;
        _identity = identity;
    }

    public async Task<ApiResponse<bool>> CreateDrive(TargetDrive targetDrive, string name, string metadata, bool allowAnonymousReads,
        bool ownerOnly = false,
        bool allowSubscriptions = false, Dictionary<string, string> attributes = null,
        OdinSlug driveSlug = default, OdinSlug driveTypeSlug = default, Guid? appId = null)
    {
        var client = this._ownerApi.CreateOwnerApiHttpClient(_identity, out var ownerSharedSecret);
        {
            var svc = RefitCreator.RestServiceFor<IRefitDriveManagement>(client, ownerSharedSecret);

            if (ownerOnly && allowAnonymousReads)
            {
                throw new Exception("cannot have an owner only drive that allows anonymous reads");
            }

            var response = await svc.CreateDrive(new CreateDriveRequest()
            {
                TargetDrive = targetDrive,
                Name = name,
                Metadata = metadata,
                AllowAnonymousReads = allowAnonymousReads,
                AllowSubscriptions = allowSubscriptions,
                OwnerOnly = ownerOnly,
                Attributes = attributes,
                DriveSlug = driveSlug.HasValue ? driveSlug : TestSlug.New(),
                DriveTypeSlug = driveTypeSlug.HasValue ? driveTypeSlug : TestSlug.DriveType,
                AppId = TestDriveApp.For(targetDrive, appId)
            });

            return response;
        }
    }

    public async Task<ApiResponse<PagedResult<OwnerClientDriveData>>> GetDrives(int pageNumber = 1, int pageSize = 100)
    {
        var client = _ownerApi.CreateOwnerApiHttpClient(_identity, out var sharedSecret);

        var driveSvc = RefitCreator.RestServiceFor<IRefitDriveManagement>(client, sharedSecret);
        return await driveSvc.GetDrives(new GetDrivesRequest() { PageNumber = pageNumber, PageSize = pageSize });
    }
    
    public async Task<ApiResponse<HttpContent>> SetArchiveFlag(TargetDrive drive, bool value)
    {
        var client = _ownerApi.CreateOwnerApiHttpClient(_identity, out var sharedSecret);

        var driveSvc = RefitCreator.RestServiceFor<IRefitDriveManagement>(client, sharedSecret);
        return await driveSvc.SetArchiveDriveFlag(new UpdateDriveArchiveFlag
        {
            TargetDrive = drive,
            Archived = value
        });
    }

    public async Task<ApiResponse<HttpContent>> SetDriveOwningApp(TargetDrive drive, Guid appId,
        OdinSlug driveSlug = default, OdinSlug driveTypeSlug = default)
    {
        var client = _ownerApi.CreateOwnerApiHttpClient(_identity, out var sharedSecret);

        var driveSvc = RefitCreator.RestServiceFor<IRefitDriveManagement>(client, sharedSecret);
        return await driveSvc.SetDriveOwningApp(new SetDriveOwningAppRequest
        {
            TargetDrive = drive,
            AppId = appId,
            DriveSlug = driveSlug,
            DriveTypeSlug = driveTypeSlug
        });
    }

    public async Task<ApiResponse<HttpContent>> ReassignDriveOwningApp(TargetDrive drive, Guid appId,
        OdinSlug driveSlug = default, OdinSlug driveTypeSlug = default)
    {
        var client = _ownerApi.CreateOwnerApiHttpClient(_identity, out var sharedSecret);

        var driveSvc = RefitCreator.RestServiceFor<IRefitDriveManagement>(client, sharedSecret);
        return await driveSvc.ReassignDriveOwningApp(new SetDriveOwningAppRequest
        {
            TargetDrive = drive,
            AppId = appId,
            DriveSlug = driveSlug,
            DriveTypeSlug = driveTypeSlug
        });
    }

    public async Task<ApiResponse<HttpContent>> Defrag()
    {
        var client = _ownerApi.CreateOwnerApiHttpClient(_identity, out var sharedSecret);
        var driveSvc = RefitCreator.RestServiceFor<IRefitDriveManagement>(client, sharedSecret);
        return await driveSvc.DefragDrive();
    }
}