namespace SAW.Domain.Entities;

public sealed class ContractOtpChallenge
{
    public Guid Id { get; set; }
    public long SupplyContractId { get; set; }
    public long ContractRevisionId { get; set; }
    public int AccountId { get; set; }
    public string PartyType { get; set; } = "";
    public string Purpose { get; set; } = "PROCUREMENT_CONSENT_V2";
    public string VerifiedEmail { get; set; } = "";
    public string ContentHash { get; set; } = "";
    public string OtpHmac { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
    public DateTime? DeliveredAt { get; set; }
    public DateTime? ConsumedAt { get; set; }
    public DateTime? InvalidatedAt { get; set; }
    public int FailedAttempts { get; set; }
}
