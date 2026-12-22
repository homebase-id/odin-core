using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading.Tasks;
using Odin.Core.Identity;
using Odin.Hosting.Tests._Universal.ApiClient.Factory;
using Odin.Services.Contacts;
using Refit;

namespace Odin.Hosting.Tests._V2.ApiClient;

public class V2ContactsClient(OdinId identity, IApiClientFactory factory)
{
    public async Task<ApiResponse<ContactWriteResponse>> CreateAsync(CreateContactRequest request)
    {
        var client = factory.CreateHttpClient(identity, out var sharedSecret);
        var svc = RefitCreator.RestServiceFor<IContactsHttpClientApiV2>(client, sharedSecret);
        return await svc.Create(request);
    }

    public async Task<ApiResponse<ContactWriteResponse>> UpdateAsync(Guid uniqueId, UpdateContactRequest request)
    {
        var client = factory.CreateHttpClient(identity, out var sharedSecret);
        var svc = RefitCreator.RestServiceFor<IContactsHttpClientApiV2>(client, sharedSecret);
        return await svc.Update(uniqueId, request);
    }

    public async Task<ApiResponse<ContactWriteResponse>> SetImageAsync(Guid uniqueId, SetContactImageRequest request)
    {
        var client = factory.CreateHttpClient(identity, out var sharedSecret);
        var svc = RefitCreator.RestServiceFor<IContactsHttpClientApiV2>(client, sharedSecret);
        return await svc.SetImage(uniqueId, request);
    }

    public async Task<ApiResponse<ContactWriteResponse>> DeleteImageAsync(Guid uniqueId, Guid versionTag)
    {
        var client = factory.CreateHttpClient(identity, out var sharedSecret);
        var svc = RefitCreator.RestServiceFor<IContactsHttpClientApiV2>(client, sharedSecret);
        return await svc.DeleteImage(uniqueId, versionTag);
    }

    public async Task<ApiResponse<ContactWriteResponse>> SetAppDataAsync(Guid uniqueId, SetContactAppDataRequest request)
    {
        var client = factory.CreateHttpClient(identity, out var sharedSecret);
        var svc = RefitCreator.RestServiceFor<IContactsHttpClientApiV2>(client, sharedSecret);
        return await svc.SetAppData(uniqueId, request);
    }

    public async Task<ApiResponse<ContactWriteResponse>> DeleteAppDataAsync(Guid uniqueId, Guid versionTag)
    {
        var client = factory.CreateHttpClient(identity, out var sharedSecret);
        var svc = RefitCreator.RestServiceFor<IContactsHttpClientApiV2>(client, sharedSecret);
        return await svc.DeleteAppData(uniqueId, versionTag);
    }

    public async Task<ApiResponse<ContactWriteResponse>> SetAppExtDataAsync(Guid uniqueId, SetContactAppExtDataRequest request)
    {
        var client = factory.CreateHttpClient(identity, out var sharedSecret);
        var svc = RefitCreator.RestServiceFor<IContactsHttpClientApiV2>(client, sharedSecret);
        return await svc.SetAppExtData(uniqueId, request);
    }

    public async Task<ApiResponse<ContactWriteResponse>> DeleteAppExtDataAsync(Guid uniqueId, Guid versionTag)
    {
        var client = factory.CreateHttpClient(identity, out var sharedSecret);
        var svc = RefitCreator.RestServiceFor<IContactsHttpClientApiV2>(client, sharedSecret);
        return await svc.DeleteAppExtData(uniqueId, versionTag);
    }

    public async Task<ApiResponse<HttpContent>> DeleteAsync(Guid uniqueId)
    {
        var client = factory.CreateHttpClient(identity, out var sharedSecret);
        var svc = RefitCreator.RestServiceFor<IContactsHttpClientApiV2>(client, sharedSecret);
        return await svc.Delete(uniqueId);
    }

    public async Task<ApiResponse<HttpContent>> SyncAsync(string odinId)
    {
        var client = factory.CreateHttpClient(identity, out var sharedSecret);
        var svc = RefitCreator.RestServiceFor<IContactsHttpClientApiV2>(client, sharedSecret);
        return await svc.Sync(odinId);
    }

    public async Task<ApiResponse<StoredKeys>> GetKeysAsync(string odinId)
    {
        var client = factory.CreateHttpClient(identity, out var sharedSecret);
        var svc = RefitCreator.RestServiceFor<IContactsHttpClientApiV2>(client, sharedSecret);
        return await svc.GetKeys(odinId);
    }
}
