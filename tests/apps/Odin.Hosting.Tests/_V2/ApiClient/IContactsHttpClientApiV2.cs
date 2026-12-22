using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading.Tasks;
using Odin.Hosting.UnifiedV2;
using Odin.Services.Contacts;
using Refit;

namespace Odin.Hosting.Tests._V2.ApiClient;

public interface IContactsHttpClientApiV2
{
    private const string Root = UnifiedApiRouteConstants.Contacts;

    [Post(Root)]
    Task<ApiResponse<ContactWriteResponse>> Create([Body] CreateContactRequest request);

    [Put(Root + "/{uniqueId}")]
    Task<ApiResponse<ContactWriteResponse>> Update(Guid uniqueId, [Body] UpdateContactRequest request);

    [Put(Root + "/{uniqueId}/image")]
    Task<ApiResponse<ContactWriteResponse>> SetImage(Guid uniqueId, [Body] SetContactImageRequest request);

    [Delete(Root + "/{uniqueId}/image")]
    Task<ApiResponse<ContactWriteResponse>> DeleteImage(Guid uniqueId, Guid versionTag);

    [Put(Root + "/{uniqueId}/app-data")]
    Task<ApiResponse<ContactWriteResponse>> SetAppData(Guid uniqueId, [Body] SetContactAppDataRequest request);

    [Delete(Root + "/{uniqueId}/app-data")]
    Task<ApiResponse<ContactWriteResponse>> DeleteAppData(Guid uniqueId, Guid versionTag);

    [Put(Root + "/{uniqueId}/app-ext-data")]
    Task<ApiResponse<ContactWriteResponse>> SetAppExtData(Guid uniqueId, [Body] SetContactAppExtDataRequest request);

    [Delete(Root + "/{uniqueId}/app-ext-data")]
    Task<ApiResponse<ContactWriteResponse>> DeleteAppExtData(Guid uniqueId, Guid versionTag);

    [Delete(Root + "/{uniqueId}")]
    Task<ApiResponse<HttpContent>> Delete(Guid uniqueId);

    [Get(Root + "/attribute-types")]
    Task<ApiResponse<List<ProfileAttributeType>>> GetAttributeTypes();

    [Post(Root + "/sync/{odinId}")]
    Task<ApiResponse<HttpContent>> Sync(string odinId);

    [Get(Root + "/{odinId}/keys")]
    Task<ApiResponse<StoredKeys>> GetKeys(string odinId);
}
