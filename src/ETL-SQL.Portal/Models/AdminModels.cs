namespace ETL_SQL.Portal.Models;

public record CreateUserRequest(
    string Username,
    string Email,
    string? Password,
    string Role,
    string? FirstName,
    string? LastName,
    string? Provider = null);

public record ResetPasswordRequest(string NewPassword);

public record AdminRoleOptionDto(string Name);

public record AdminReportDto(
    int Id, string Name, string? Description, string ScriptPath,
    int FolderId, string FolderName, string FolderPath,
    DateTime CreatedAt, DateTime UpdatedAt, long Version, string? LastRefreshStatus, string? LastRefreshError);

public record UserDto(
    int Id,
    string Username,
    string? Email,
    string? FirstName,
    string? LastName,
    bool IsActive,
    bool MustChangePassword,
    DateTime CreatedAt,
    IList<string> Roles,
    IList<string> Groups,
    string? Provider = null,
    long Version = 1);

public record UpdateUserRequest(
    string? Email,
    string? FirstName,
    string? LastName,
    string? Role,
    bool? IsActive);

public record VersionedResourceRequest(int Id, long Version);

public record BulkUserStatusRequest(IList<VersionedResourceRequest>? Users, bool IsActive)
{
    public IList<int> UserIds => (Users ?? []).Select(x => x.Id).ToList();
}

public record CreateGroupRequest(string Name, string? Description, string? Provider = null, string? AdGroup = null);
public record UpdateGroupRequest(string? Name, string? Description, string? Provider = null, string? AdGroup = null);

public record GroupDto(int Id, string Name, string? Description, int MemberCount, string? Provider = null, string? AdGroup = null, long Version = 1);
public record GroupMemberDto(int Id, string Username, string? Email, bool IsActive);
public record GroupMemberCatalogResponse(
    int GroupId, long Version, IList<GroupMemberDto> Items, int Total, int Page, int PageSize);
public record GroupMembershipResponse(int GroupId, int UserId, long Version);
public record BulkAddGroupMembersResponse(
    int GroupId, int Added, long Version, IReadOnlyList<int> ChangedUserIds, IReadOnlyList<int> SkippedUserIds);
public record BulkRemoveGroupMembersResponse(
    int GroupId, int Removed, long Version, IReadOnlyList<int> ChangedUserIds, IReadOnlyList<int> SkippedUserIds);

public record AddUserToGroupRequest(string? Username, int? UserId);
public record BulkGroupMembershipRequest(IList<int> UserIds);
public record BulkDeleteGroupsRequest(IList<VersionedResourceRequest>? Groups, bool Cascade = false)
{
    public IList<int> GroupIds => (Groups ?? []).Select(x => x.Id).ToList();
}

public record BulkMutationResult(
    int Id,
    string Status,
    long? CurrentVersion = null,
    string? Error = null);

public record BulkUserStatusResponse(int Updated, IReadOnlyList<BulkMutationResult> Results);
public record BulkDeleteGroupsResponse(int Deleted, IReadOnlyList<BulkMutationResult> Results);

public record AuditLogDto(
    int Id,
    int? UserId,
    string? Username,
    string Action,
    string? ResourceType,
    string? ResourceId,
    DateTime Timestamp,
    string? Detail,
    string? CorrelationId = null,
    /// <summary>The Studio capability that authorized the mutation, when one did.</summary>
    string? StudioCapability = null);

public record PagedResult<T>(IList<T> Items, int Total, int Page, int PageSize);

public sealed record AdminServiceRunSummary(
    string Outcome, DateTime StartedAtUtc, DateTime? CompletedAtUtc,
    int Attempts, string? NodeName, string? Detail);

public sealed record AdminServiceStatus(
    string Name, bool Enabled, int IntervalHours, string? SmtpAlias,
    string Recipients, AdminServiceRunSummary? LastRun);

/// <param name="Available">Every capability name, so an administrator does not have to guess them.</param>
public record GroupStudioCapabilitiesDto(
    int GroupId,
    IReadOnlyList<string> Capabilities,
    IReadOnlyList<string> Available);

public record SetGroupStudioCapabilitiesRequest(IReadOnlyList<string>? Capabilities);

public record EffectivePermissionEntryDto(
    string ResourceType,
    int ResourceId,
    string Name,
    string Path,
    string Permission,
    IReadOnlyList<string> Sources);

/// <param name="Roles">Role names, since Studio capabilities are resolved from them.</param>
/// <param name="StudioMode">
/// Deployment mode. Capabilities mean nothing when Studio is <c>Disabled</c>, so reporting the
/// grants without the mode would overstate what the user can do.
/// </param>
/// <param name="StudioCapabilities">
/// Resolved from the configured role mapping. Studio authority is separate from resource
/// permission — folder <c>Manage</c> does not imply the right to publish or push — so an
/// administrator answering "why can they do that?" needs both halves in one place.
/// </param>
public record EffectiveUserPermissionsDto(
    int UserId,
    string Username,
    IReadOnlyList<string> Groups,
    IReadOnlyList<EffectivePermissionEntryDto> Folders,
    IReadOnlyList<EffectivePermissionEntryDto> Reports,
    IReadOnlyList<string> Roles,
    string StudioMode,
    IReadOnlyList<string> StudioCapabilities);

public record EffectivePrincipalPermissionDto(
    int UserId,
    string Username,
    IReadOnlyList<string> Groups,
    string Permission,
    IReadOnlyList<string> Sources);

public record PortalUsageMetricsDto(
    int TotalViews,
    int UniqueViewers,
    int ReportsViewed,
    int RefreshFailureCount,
    double? AverageRefreshDurationMs,
    int SubscriptionDeliveryFailureCount,
    IReadOnlyList<ReportUsageMetricDto> Reports);

public record ReportUsageMetricDto(
    int ReportId,
    string ReportName,
    string FolderPath,
    int ViewCount,
    int UniqueViewers,
    DateTime? LastViewedAt,
    string? LastRefreshStatus,
    long? LastRefreshDurationMs,
    string? LastRefreshError,
    int SubscriptionFailureCount);
