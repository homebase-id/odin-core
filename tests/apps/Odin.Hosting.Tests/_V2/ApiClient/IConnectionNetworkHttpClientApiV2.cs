using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading.Tasks;
using Odin.Core.Identity;
using Odin.Hosting.Controllers;
using Odin.Hosting.Controllers.Base.Membership.Connections;
using Odin.Hosting.UnifiedV2;
using Odin.Hosting.UnifiedV2.Connections;
using Odin.Services.Membership.Circles;
using Odin.Services.Membership.Connections;
using Refit;

namespace Odin.Hosting.Tests._V2.ApiClient;

public interface IConnectionNetworkHttpClientApiV2
{
    private const string Root = UnifiedApiRouteConstants.Connections;

    [Get(Root + "/circles/with-members")]
    Task<ApiResponse<List<CircleWithMembers>>> GetCirclesWithMembers(bool includeSystemCircle = true);

    [Post(Root + "/block")]
    Task<ApiResponse<HttpContent>> Block([Body] OdinIdRequest request);

    [Post(Root + "/unblock")]
    Task<ApiResponse<HttpContent>> Unblock([Body] OdinIdRequest request);

    [Post(Root + "/remove-blocked-connection")]
    Task<ApiResponse<HttpContent>> RemoveBlockedConnection([Body] OdinIdRequest request);

    [Post(Root + "/disconnect")]
    Task<ApiResponse<HttpContent>> Disconnect([Body] OdinIdRequest request);

    [Post(Root + "/review")]
    Task<ApiResponse<HttpContent>> MarkReviewed([Body] MarkConnectionReviewedRequest request);

    [Post(Root + "/review/clear")]
    Task<ApiResponse<HttpContent>> ClearReview([Body] OdinIdRequest request);

    [Get(Root + "/circles/pending")]
    Task<ApiResponse<List<PendingCircleMember>>> GetPendingCircleMembers(Guid circleId);

    [Get(Root + "/circles")]
    Task<ApiResponse<List<OdinId>>> GetCircleMembers(Guid circleId);

    [Get(Root + "/status")]
    Task<ApiResponse<RedactedIdentityConnectionRegistration>> GetConnectionInfo(string odinId);

    [Post(Root + "/circles/add")]
    Task<ApiResponse<HttpContent>> GrantCircle([Body] AddCircleMembershipRequest request);

    [Get(Root + "/circles/enrollment-candidates")]
    Task<ApiResponse<List<CircleEnrollmentCandidates>>> GetEnrollmentCandidates(Guid appId);

    [Post(Root + "/circles/enrollment-candidates-for-circle")]
    Task<ApiResponse<CircleEnrollmentCandidates>> GetEnrollmentCandidatesForCircle([Body] Guid circleId);

    [Post(Root + "/circles/add-many")]
    Task<ApiResponse<EnrollmentResult>> GrantCircleToMany([Body] AddManyCircleMembershipRequest request);

    [Post(Root + "/enrollments/process")]
    Task<ApiResponse<PendingEnrollmentProcessingResult>> ProcessPendingEnrollments();

    [Post(Root + "/circles/disable")]
    Task<ApiResponse<HttpContent>> DisableCircle([Body] Guid circleId);

    [Post(Root + "/circles/enable")]
    Task<ApiResponse<HttpContent>> EnableCircle([Body] Guid circleId);

    [Post(Root + "/circles/create")]
    Task<ApiResponse<Guid>> CreateCircle([Body] CreateAppCircleRequest request);

    [Post(Root + "/circles/definitions/update")]
    Task<ApiResponse<bool>> UpdateCircleDefinition([Body] CircleDefinition definition);

    [Post(Root + "/circles/delete")]
    Task<ApiResponse<HttpContent>> DeleteCircle([Body] Guid circleId, [Query] bool removeMembers = false);

    [Post(Root + "/circles/revoke")]
    Task<ApiResponse<HttpContent>> RevokeCircle([Body] RevokeCircleMembershipRequest request);
}
