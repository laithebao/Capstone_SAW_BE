namespace SAW.Domain.Entities;

public sealed class ContractIssueRequest
{
    public long Id { get; set; }
    public long SupplyContractId { get; set; }
    public long ContractRevisionId { get; set; }
    public long? PreviousRequestId { get; set; }
    public int SubmittedByAccountId { get; set; }
    public string IssueType { get; set; } = "";
    public DateOnly OccurredOn { get; set; }
    public decimal ExpectedQuantityKg { get; set; }
    public string Reason { get; set; } = "";
    public string Description { get; set; } = "";
    public string ProposedResolution { get; set; } = "";
    public string State { get; set; } = "PENDING_REVIEW";
    public DateTime CreatedAt { get; set; }
    public int? ReviewedByAccountId { get; set; }
    public DateTime? ReviewedAt { get; set; }
    public string? ReviewReason { get; set; }
    public bool? WaiveShortfall { get; set; }
    public bool? AcceptRemaining { get; set; }
    public decimal WaivedQuantityKg { get; set; }
    public decimal? PermittedDeliveryKg { get; set; }
    public string? NextAction { get; set; }
    public ICollection<ContractIssueEvidence> Evidence { get; set; } = [];
}

public sealed class ContractIssueEvidence
{
    public Guid Id { get; set; }
    public long ContractIssueRequestId { get; set; }
    public ContractIssueRequest Request { get; set; } = null!;
    public string FileName { get; set; } = "";
    public string StorageName { get; set; } = "";
    public string ContentType { get; set; } = "";
    public long Size { get; set; }
    public string Checksum { get; set; } = "";
}
