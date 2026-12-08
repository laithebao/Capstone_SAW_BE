using System.Text.Json.Serialization;
namespace SAW.Application.Features.SupplyContracts;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ContractIssueSubmission(string IssueType, DateOnly OccurredOn, decimal ExpectedQuantityKg,
    string Reason, string Description, string ProposedResolution, long? PreviousRequestId = null);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ContractIssueReview(string Decision, bool? WaiveShortfall = null, bool? AcceptRemaining = null,
    string Reason = "", string? NextAction = null);
public sealed record ContractEvidenceUpload(string FileName, string ContentType, byte[] Content);
public sealed record ContractEvidenceInfo(Guid Id, string FileName, string ContentType, long Size, string Checksum);
public sealed record ContractIssueInfo(long Id, long? PreviousRequestId, string IssueType, DateOnly OccurredOn,
    decimal ExpectedQuantityKg, string Classification, string Reason, string Description, string ProposedResolution,
    string State, DateTime CreatedAt, string? Reviewer, DateTime? ReviewedAt, string? ReviewReason,
    bool? WaiveShortfall, bool? AcceptRemaining, decimal WaivedQuantityKg, decimal? PermittedDeliveryKg,
    string? NextAction, IReadOnlyList<ContractEvidenceInfo> Evidence);
