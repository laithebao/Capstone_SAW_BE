namespace SAW.Domain.Entities;

public sealed class ContractConfirmation
{
    public long Id { get; set; }
    public long SupplyContractId { get; set; }
    public long ContractRevisionId { get; set; }
    public string PartyType { get; set; } = "";
    public int AccountId { get; set; }
    public string ConfirmerName { get; set; } = "";
    public string RepresentativeCapacity { get; set; } = "";
    public string AuthorityBasis { get; set; } = "";
    public string VerifiedEmail { get; set; } = "";
    public string Method { get; set; } = "EMAIL_OTP";
    public string ConsentVersion { get; set; } = "SAW-PROCUREMENT-CONSENT-2";
    public string ContentHash { get; set; } = "";
    public Guid ChallengeId { get; set; }
    public DateTime ConfirmedAt { get; set; }
}
