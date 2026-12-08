using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SAW.Application.Exceptions;
using SAW.Application.Features.SupplyContracts;
using SAW.Application.Repositories;
using SAW.Domain.Entities;
using SAW.Infrastructure.Authentication;
using SAW.Infrastructure.Notifications;
using SAW.Infrastructure.Persistence;

namespace SAW.Infrastructure.Contracts;

public sealed class ContractConsentService(AppDbContext db, IConfiguration config, IEmailSender sender, TimeProvider? clock = null)
{
    public async Task SendEmailVerificationAsync(long id, int actorId, string role, CancellationToken ct)
    {
        if (sender is LogEmailSender) throw new ConflictException("Cần cấu hình SMTP để gửi liên kết xác thực email.");
        if (role is not ("WAREHOUSE_MANAGER" or "SUPPLIER")) throw new ForbiddenException();
        var raw = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)));
        var address = await db.Database.CreateExecutionStrategy().ExecuteAsync(async () => {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var account = await db.Accounts.FromSqlInterpolated($"SELECT * FROM ACCOUNT WITH (UPDLOCK,HOLDLOCK) WHERE AccountID={actorId}").Include(a => a.Role).SingleOrDefaultAsync(ct);
            if (account == null || account.AccountStatus != "ACTIVE" || account.Role.RoleCode != role || !account.Role.IsActive)
                throw new ForbiddenException();
            if (!await db.SupplyContracts.AnyAsync(c => c.SupplyContractId == id && (role == "WAREHOUSE_MANAGER" ? c.WarehouseManagerAccountId == actorId : c.Supplier.AccountId == actorId), ct))
                throw new NotFoundException("Không tìm thấy hợp đồng.");
            var now = Now;
            var committed = await db.EmailVerificationTokens.AnyAsync(t => t.TokenHash == hash && t.AccountId == actorId, ct);
            if (!committed && (await db.EmailVerificationTokens.AnyAsync(t => t.AccountId == actorId && t.CreatedAt > now.AddSeconds(-60), ct)
                || await db.EmailVerificationTokens.CountAsync(t => t.AccountId == actorId && t.CreatedAt >= now.AddHours(-1), ct) >= 5))
                throw new ConflictException("Vui lòng chờ 60 giây; tối đa 5 liên kết xác thực mỗi giờ.");
            if (!committed) db.EmailVerificationTokens.Add(new EmailVerificationToken { AccountId = actorId, EmailSnapshot = account.Email,
                TokenHash = hash, CreatedAt = now, ExpiresAt = now.AddHours(1) });
            await db.SaveChangesAsync(ct); await tx.CommitAsync(ct); return account.Email;
        });
        try {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromSeconds(30));
            await sender.SendEmailVerificationAsync(address, raw, timeout.Token);
        } catch {
            await db.EmailVerificationTokens.Where(t => t.TokenHash == hash).ExecuteUpdateAsync(u => u.SetProperty(t => t.ExpiresAt, Now), CancellationToken.None);
            throw new ConflictException("Không gửi được liên kết xác thực. Vui lòng kiểm tra lại sau.");
        }
    }
    private DateTime Now => (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime;
    private byte[] Key()
    {
        byte[] bytes;
        try { bytes = Convert.FromBase64String(config["SupplyContracts:Otp:HmacSecret"] ?? ""); }
        catch (FormatException) { throw new ConflictException("Dịch vụ xác nhận hợp đồng chưa được cấu hình."); }
        if (bytes.Length < 32) throw new ConflictException("Dịch vụ xác nhận hợp đồng chưa được cấu hình.");
        return bytes;
    }
    public static bool HasValidHash(SupplyContractRevision revision) =>
        string.Equals(revision.ContentHash, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(revision.Content))), StringComparison.OrdinalIgnoreCase);

    private string Hmac(ContractOtpChallenge c, string code) => Convert.ToHexString(HMACSHA256.HashData(Key(),
        Encoding.UTF8.GetBytes(string.Join('|', c.Id.ToString("N"), c.SupplyContractId.ToString(CultureInfo.InvariantCulture),
            c.ContractRevisionId.ToString(CultureInfo.InvariantCulture), c.ContentHash, c.AccountId.ToString(CultureInfo.InvariantCulture),
            c.PartyType, c.VerifiedEmail, c.Purpose, code))));

    private async Task<(SupplyContract Contract, SupplyContractRevision Revision, Account Account, string Party)> LockAsync(
        long id, int actorId, string role, string hash, bool consent, CancellationToken ct)
    {
        if (!consent) throw new BadRequestException("Bạn cần xác nhận đã đọc, đồng ý nội dung và có thẩm quyền đại diện.");
        if (role is not ("WAREHOUSE_MANAGER" or "SUPPLIER")) throw new ForbiddenException();
        var contract = await db.SupplyContracts.FromSqlInterpolated($"SELECT * FROM SUPPLY_CONTRACT WITH (UPDLOCK,HOLDLOCK) WHERE SupplyContractID={id}")
            .SingleOrDefaultAsync(ct) ?? throw new NotFoundException("Không tìm thấy hợp đồng.");
        var owner = role == "WAREHOUSE_MANAGER" ? contract.WarehouseManagerAccountId == actorId
            : await db.Suppliers.AnyAsync(s => s.SupplierId == contract.SupplierId && s.AccountId == actorId && s.ProfileStatus == "ACTIVE", ct);
        if (!owner) throw new NotFoundException("Không tìm thấy hợp đồng.");
        if (contract.ContractMode != "PREHARVEST_V2" || contract.ContractStatus != (role == "WAREHOUSE_MANAGER" ? "PENDING_WAREHOUSE" : "PENDING_SUPPLIER"))
            throw new ConflictException("Hợp đồng không còn ở bước chờ xác nhận của bạn.");
        var account = await db.Accounts.Include(a => a.Role).SingleAsync(a => a.AccountId == actorId, ct);
        if (account.AccountStatus != "ACTIVE" || account.Role.RoleCode != role
            || !account.Role.IsActive || !await db.Accounts.Where(VerifiedEmail.CurrentEligible).AnyAsync(a => a.AccountId == actorId, ct))
            throw new ForbiddenException("Cần xác thực đúng email hiện tại. Dùng nút Gửi liên kết xác thực email, mở liên kết rồi quay lại hợp đồng.");
        var revision = await db.SupplyContractRevisions.SingleAsync(r => r.SupplyContractId == id && r.Revision == contract.Revision, ct);
        if (!HasValidHash(revision) || revision.ContentHash != hash)
            throw new ConflictException("Nội dung hợp đồng đã thay đổi. Hãy mở và đọc lại phiên bản mới.");
        if (role == "SUPPLIER" && !await db.ContractConfirmations.AnyAsync(c => c.ContractRevisionId == revision.Id && c.PartyType == "BUYER" && c.ContentHash == hash, ct))
            throw new ConflictException("Bên thu mua chưa xác nhận phiên bản này.");
        return (contract, revision, account, role == "WAREHOUSE_MANAGER" ? "BUYER" : "SUPPLIER");
    }

    public async Task<ContractOtpReceipt> SendAsync(long id, int actorId, string role, ContractOtpSendRequest request, CancellationToken ct)
    {
        _ = Key();
        if (sender is LogEmailSender) throw new ConflictException("Cần cấu hình SMTP thật để gửi mã xác nhận hợp đồng.");
        var code = RandomNumberGenerator.GetInt32(1000000).ToString("D6", CultureInfo.InvariantCulture);
        var challenge = await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var (_, revision, account, party) = await LockAsync(id, actorId, role, request.ContentHash, request.Consent, ct);
            var now = Now;
            var previous = await db.ContractOtpChallenges.Where(c => c.AccountId == actorId && c.SupplyContractId == id && c.CreatedAt >= now.AddHours(-1)).ToListAsync(ct);
            if (previous.Any(c => c.CreatedAt > now.AddSeconds(-60)) || previous.Count >= 5
                || await db.ContractOtpChallenges.CountAsync(c => c.AccountId == actorId && c.CreatedAt >= now.AddHours(-1), ct) >= 10)
                throw new ConflictException("Vui lòng chờ 60 giây giữa các lần gửi; tối đa 5 mã/hợp đồng và 10 mã/tài khoản mỗi giờ.");
            await db.ContractOtpChallenges.Where(c => c.SupplyContractId == id && c.AccountId == actorId && c.ConsumedAt == null && c.InvalidatedAt == null)
                .ExecuteUpdateAsync(u => u.SetProperty(c => c.InvalidatedAt, now), ct);
            var c = new ContractOtpChallenge { Id = Guid.NewGuid(), SupplyContractId = id, ContractRevisionId = revision.Id,
                AccountId = actorId, PartyType = party, VerifiedEmail = account.Email, ContentHash = revision.ContentHash,
                CreatedAt = now, ExpiresAt = now.AddMinutes(5) };
            c.OtpHmac = Hmac(c, code); db.ContractOtpChallenges.Add(c);
            db.AuditLogs.Add(new AuditLog { AccountId = actorId, EntityName = "SUPPLY_CONTRACT", EntityId = id.ToString(),
                ActionType = "CONTRACT_OTP_REQUESTED", Description = "Yêu cầu xác nhận điện tử phiên bản " + revision.Revision, CreatedAt = now });
            await db.SaveChangesAsync(ct); await tx.CommitAsync(ct); return c;
        });
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromSeconds(30));
            await sender.SendBusinessAsync(challenge.VerifiedEmail, "Mã xác nhận giao kết hợp đồng SAW",
                $"Mã xác nhận của bạn: {code}\nCó hiệu lực 5 phút, chỉ dùng cho hợp đồng đang xem. Không chia sẻ mã này.\nMã kiểm tra nội dung: {challenge.ContentHash}",
                "contract-consent-" + challenge.Id.ToString("N"), timeout.Token);
            var delivered = await db.ContractOtpChallenges.Where(c => c.Id == challenge.Id && c.InvalidatedAt == null && c.ExpiresAt > Now)
                .ExecuteUpdateAsync(u => u.SetProperty(c => c.DeliveredAt, Now), ct);
            if (delivered != 1) throw new ConflictException("Mã đã hết hiệu lực; hãy yêu cầu mã mới.");
        }
        catch
        {
            await db.ContractOtpChallenges.Where(c => c.Id == challenge.Id).ExecuteUpdateAsync(u => u.SetProperty(c => c.InvalidatedAt, Now), CancellationToken.None);
            throw new ConflictException("Không gửi được email xác nhận. Vui lòng thử lại sau; hợp đồng chưa được xác nhận.");
        }
        var at = challenge.VerifiedEmail.IndexOf('@');
        var masked = at > 0 ? challenge.VerifiedEmail[..1] + "***" + challenge.VerifiedEmail[at..] : "***";
        return new(challenge.Id, masked, DateTime.SpecifyKind(challenge.ExpiresAt, DateTimeKind.Utc), DateTime.SpecifyKind(challenge.CreatedAt.AddSeconds(60), DateTimeKind.Utc));
    }

    public async Task VerifyAsync(long id, int actorId, string role, ContractOtpVerifyRequest request, CancellationToken ct)
    {
        _ = Key();
        if (request.Code is null || request.Code.Length != 6 || request.Code.Any(c => c is < '0' or > '9'))
            throw new BadRequestException("Mã OTP phải gồm 6 chữ số.");
        var valid = await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var (contract, revision, account, party) = await LockAsync(id, actorId, role, request.ContentHash, request.Consent, ct);
            var c = await db.ContractOtpChallenges.FromSqlInterpolated($"SELECT * FROM CONTRACT_OTP_CHALLENGE WITH (UPDLOCK,HOLDLOCK) WHERE Id={request.ChallengeId}")
                .SingleOrDefaultAsync(ct);
            if (c is null || c.SupplyContractId != id || c.AccountId != actorId || c.ContractRevisionId != revision.Id
                || c.PartyType != party || c.ContentHash != revision.ContentHash || c.VerifiedEmail != account.Email || c.Purpose != "PROCUREMENT_CONSENT_V2"
                || c.DeliveredAt == null || c.ConsumedAt != null || c.InvalidatedAt != null || c.ExpiresAt <= Now || c.FailedAttempts >= 5)
                throw new ConflictException("Mã không còn hiệu lực hoặc không thuộc phiên bản/tài khoản hiện tại.");
            if (!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(c.OtpHmac), Convert.FromHexString(Hmac(c, request.Code))))
            {
                c.FailedAttempts++; if (c.FailedAttempts >= 5) c.InvalidatedAt = Now;
                await db.SaveChangesAsync(ct); await tx.CommitAsync(ct); return false;
            }
            c.ConsumedAt = Now;
            var terms = JsonSerializer.Deserialize<ProcurementTerms>(contract.ProcurementTermsJson!)!;
            db.ContractConfirmations.Add(new ContractConfirmation { SupplyContractId = id, ContractRevisionId = revision.Id,
                AccountId = actorId, PartyType = party, ConfirmerName = account.FullName, VerifiedEmail = account.Email,
                ContentHash = revision.ContentHash, ChallengeId = c.Id, ConfirmedAt = Now,
                RepresentativeCapacity = party == "BUYER" ? (string.IsNullOrWhiteSpace(terms.BuyerRepresentativeCapacity) ? "Quản lý kho" : terms.BuyerRepresentativeCapacity)
                    : (string.IsNullOrWhiteSpace(terms.SupplierRepresentativeCapacity) ? "Bên cung cấp" : terms.SupplierRepresentativeCapacity),
                AuthorityBasis = (party == "BUYER" ? terms.BuyerAuthorityBasis : terms.SupplierAuthorityBasis) is { Length: > 0 } basis
                    ? basis : "Tài khoản thực hiện xác nhận Email OTP của phiên bản hợp đồng; không thay thế hồ sơ ủy quyền." });
            contract.ContractStatus = party == "BUYER" ? "PENDING_SUPPLIER" : "PENDING_ADMIN";
            if (party == "SUPPLIER") contract.SupplierRespondedAt = Now;
            contract.UpdatedAt = Now;
            db.AuditLogs.Add(new AuditLog { AccountId = actorId, EntityName = "SUPPLY_CONTRACT", EntityId = id.ToString(),
                ActionType = "CONTRACT_CONSENT_CONFIRMED", Description = "Xác nhận Email OTP phiên bản " + revision.Revision + " — " + party, CreatedAt = Now });
            await db.SaveChangesAsync(ct); await tx.CommitAsync(ct); return true;
        });
        if (!valid) throw new BadRequestException("Mã xác nhận không đúng. Tối đa 5 lần nhập sai.");
    }
}
