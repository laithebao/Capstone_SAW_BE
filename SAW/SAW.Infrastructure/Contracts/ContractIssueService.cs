using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SAW.Application.Exceptions;
using SAW.Application.Features.SupplyContracts;
using SAW.Domain.Entities;
using SAW.Infrastructure.Persistence;

namespace SAW.Infrastructure.Contracts;

public sealed class ContractIssueService(AppDbContext db, IConfiguration config)
{
    public const int MaxFiles = 6;
    public const int MaxFileBytes = 20 * 1024 * 1024;
    private string Root => Path.GetFullPath(config["SupplyContracts:Evidence:RootPath"] ?? Path.Combine(AppContext.BaseDirectory, "App_Data", "ContractEvidence"));
    private static readonly string[] Types = ["WEATHER", "PEST", "LOW_YIELD", "HARVEST_DELAY", "TRANSPORT", "OTHER"];
    private IQueryable<SupplyContract> Visible(int actor, string role) => role switch
    {
        "SUPPLIER" => db.SupplyContracts.Where(c => c.Supplier.AccountId == actor && c.ContractStatus != "PENDING_WAREHOUSE"),
        "WAREHOUSE_MANAGER" => db.SupplyContracts.Where(c => c.WarehouseManagerAccountId == actor),
        "ADMINISTRATOR" => db.SupplyContracts,
        _ => throw new ForbiddenException()
    };
    private async Task<SupplyContract> Contract(long id, int actor, string role, CancellationToken ct)
    {
        if (!await db.Accounts.AnyAsync(a => a.AccountId == actor && a.AccountStatus == "ACTIVE" && a.Role.IsActive && a.Role.RoleCode == role, ct))
            throw new ForbiddenException("Tài khoản không còn quyền truy cập hồ sơ này.");
        return await Visible(actor, role).AsNoTracking().SingleOrDefaultAsync(c => c.SupplyContractId == id, ct)
            ?? throw new NotFoundException("Không tìm thấy hợp đồng.");
    }

    public async Task<IReadOnlyList<ContractIssueInfo>> ListAsync(long id, int actor, string role, CancellationToken ct)
    {
        var contract = await Contract(id, actor, role, ct);
        var terms = contract.ProcurementTermsJson is null ? null : JsonSerializer.Deserialize<ProcurementTerms>(contract.ProcurementTermsJson);
        var rows = await db.ContractIssueRequests.AsNoTracking().Include(r => r.Evidence).Where(r => r.SupplyContractId == id).OrderByDescending(r => r.Id).ToListAsync(ct);
        var actors = await db.Accounts.Where(a => rows.Select(r => r.ReviewedByAccountId).Contains(a.AccountId)).ToDictionaryAsync(a => a.AccountId, a => a.FullName, ct);
        return rows.Select(r => new ContractIssueInfo(r.Id, r.PreviousRequestId, r.IssueType, r.OccurredOn, r.ExpectedQuantityKg,
            terms?.Classify(contract.DeliveryQuantityKg, r.ExpectedQuantityKg) ?? "LEGACY", r.Reason, r.Description, r.ProposedResolution,
            r.State, DateTime.SpecifyKind(r.CreatedAt, DateTimeKind.Utc), r.ReviewedByAccountId is { } reviewer ? actors.GetValueOrDefault(reviewer) : null,
            r.ReviewedAt is { } at ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : null, r.ReviewReason,
            r.WaiveShortfall, r.AcceptRemaining, r.WaivedQuantityKg, r.PermittedDeliveryKg, r.NextAction,
            r.Evidence.Select(e => new ContractEvidenceInfo(e.Id, e.FileName, e.ContentType, e.Size, e.Checksum)).ToList())).ToList();
    }

    public static string ValidateFile(ContractEvidenceUpload file)
    {
        var ext = Path.GetExtension(file.FileName).ToLowerInvariant(); var bytes = file.Content;
        if (bytes.Length == 0 || bytes.Length > MaxFileBytes || file.FileName.Length > 255 || file.FileName.Any(char.IsControl))
            throw new BadRequestException("Bằng chứng phải có dữ liệu, tối đa 20 MB/file và tên file hợp lệ.");
        string? detected = bytes.Length >= 8 && bytes.AsSpan(0, 8).SequenceEqual(new byte[] {137,80,78,71,13,10,26,10}) ? "image/png"
            : bytes.Length >= 3 && bytes[0] == 255 && bytes[1] == 216 && bytes[2] == 255 ? "image/jpeg"
            : bytes.Length >= 5 && Encoding.ASCII.GetString(bytes, 0, 5) == "%PDF-" ? "application/pdf"
            : bytes.Length >= 12 && Encoding.ASCII.GetString(bytes, 4, 4) == "ftyp" && new[] {"isom","iso2","mp41","mp42","avc1","M4V "}.Contains(Encoding.ASCII.GetString(bytes, 8, 4)) ? "video/mp4" : null;
        var expected = ext switch { ".png" => "image/png", ".jpg" or ".jpeg" => "image/jpeg", ".pdf" => "application/pdf", ".mp4" => "video/mp4", _ => null };
        if (detected is null || detected != expected || detected != file.ContentType)
            throw new BadRequestException("Chỉ nhận JPG, PNG, PDF hoặc MP4 với nội dung và định dạng file khớp nhau.");
        if (detected.StartsWith("image/")) {
            using var codec = SkiaSharp.SKCodec.Create(new SkiaSharp.SKMemoryStream(bytes));
            if (codec == null || codec.Info.Width <= 0 || codec.Info.Height <= 0 || (long)codec.Info.Width * codec.Info.Height > 25_000_000)
                throw new BadRequestException("Ảnh không đọc được hoặc vượt giới hạn 25 triệu điểm ảnh.");
            using var image = new SkiaSharp.SKBitmap(codec.Info);
            if (codec.GetPixels(codec.Info, image.GetPixels()) != SkiaSharp.SKCodecResult.Success)
                throw new BadRequestException("Ảnh bị hỏng hoặc thiếu nội dung.");
        }
        return detected;
    }

    public async Task<long> SubmitAsync(long id, int actor, ContractIssueSubmission request, IReadOnlyList<ContractEvidenceUpload> files, CancellationToken ct)
    {
        if (!Types.Contains(request.IssueType) || string.IsNullOrWhiteSpace(request.Reason) || request.Reason.Length > 1000
            || string.IsNullOrWhiteSpace(request.Description) || request.Description.Length > 4000
            || string.IsNullOrWhiteSpace(request.ProposedResolution) || request.ProposedResolution.Length > 2000
            || request.OccurredOn > DateOnly.FromDateTime(DateTime.UtcNow.AddHours(7)) || files.Count is < 1 or > MaxFiles)
            throw new BadRequestException("Cần loại sự cố, thời điểm hợp lệ, lý do, mô tả, đề xuất và từ 1 đến 6 bằng chứng.");
        foreach (var file in files) ValidateFile(file);
        await Contract(id, actor, "SUPPLIER", ct); // Authorize before writing any private file.
        var saved = new List<string>();
        var evidence = new List<ContractIssueEvidence>();
        try
        {
            Directory.CreateDirectory(Root);
            foreach (var file in files) {
                var key = Guid.NewGuid(); var name = key.ToString("N") + Path.GetExtension(file.FileName).ToLowerInvariant();
                var path = Path.Combine(Root, name); saved.Add(path); await File.WriteAllBytesAsync(path, file.Content, ct);
                evidence.Add(new ContractIssueEvidence { Id = key, StorageName = name, FileName = Path.GetFileName(file.FileName),
                    ContentType = file.ContentType, Size = file.Content.LongLength, Checksum = Convert.ToHexString(SHA256.HashData(file.Content)) });
            }
            return await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
                await db.SupplyContracts.FromSqlInterpolated($"SELECT * FROM SUPPLY_CONTRACT WITH (UPDLOCK,HOLDLOCK) WHERE SupplyContractID={id}").LoadAsync(ct);
                var contract = await Contract(id, actor, "SUPPLIER", ct);
                var firstEvidence = evidence[0].Id;
                var committed = await db.ContractIssueEvidence.Where(e => e.Id == firstEvidence && e.Request.SupplyContractId == id
                    && e.Request.SubmittedByAccountId == actor).Select(e => (long?)e.ContractIssueRequestId).SingleOrDefaultAsync(ct);
                if (committed is { } prior) { await tx.CommitAsync(ct); return prior; }
                if (contract.ContractMode != "PREHARVEST_V2" || contract.ContractStatus is not ("APPROVED" or "CANCELLATION_REJECTED"))
                    throw new ConflictException("Chỉ báo cáo sự cố cho hợp đồng thu mua mới đã được phê duyệt và còn nghĩa vụ.");
                if (await db.ContractIssueRequests.AnyAsync(r => r.SupplyContractId == id && r.State == "PENDING_REVIEW", ct))
                    throw new ConflictException("Hợp đồng đang có một báo cáo chờ xử lý.");
                var terms = JsonSerializer.Deserialize<ProcurementTerms>(contract.ProcurementTermsJson!)!;
                _ = terms.Classify(contract.DeliveryQuantityKg, request.ExpectedQuantityKg);
                var received = await db.GoodsReceipts.Where(r => r.ProductBatch.SupplyContractId == id && r.ReceiptStatus == "COMMITTED").SumAsync(r => (decimal?)r.WeightInKg, ct) ?? 0m;
                if (request.ExpectedQuantityKg < received) throw new ConflictException("Sản lượng tổng dự kiến không được thấp hơn lượng đã nhập kho.");
                if (request.PreviousRequestId is { } previous && !await db.ContractIssueRequests.AnyAsync(r => r.Id == previous && r.SupplyContractId == id && (r.State == "REJECTED" || r.State == "NEED_MORE_EVIDENCE"), ct))
                    throw new ConflictException("Báo cáo trước không thuộc hợp đồng hoặc không ở trạng thái cho phép bổ sung.");
                var revision = await db.SupplyContractRevisions.SingleAsync(r => r.SupplyContractId == id && r.Revision == contract.Revision, ct);
                var row = new ContractIssueRequest { SupplyContractId = id, ContractRevisionId = revision.Id, PreviousRequestId = request.PreviousRequestId,
                    SubmittedByAccountId = actor, IssueType = request.IssueType, OccurredOn = request.OccurredOn, ExpectedQuantityKg = request.ExpectedQuantityKg,
                    Reason = request.Reason.Trim(), Description = request.Description.Trim(), ProposedResolution = request.ProposedResolution.Trim(), CreatedAt = DateTime.UtcNow };
                foreach (var item in evidence) row.Evidence.Add(new ContractIssueEvidence { Id = item.Id, StorageName = item.StorageName,
                    FileName = item.FileName, ContentType = item.ContentType, Size = item.Size, Checksum = item.Checksum });
                db.ContractIssueRequests.Add(row); await db.SaveChangesAsync(ct);
                await NotifyAsync(contract.WarehouseManagerAccountId, row, "Có báo cáo sự cố hợp đồng " + contract.ContractCode, row.Reason, ct);
                await db.SaveChangesAsync(ct); await tx.CommitAsync(ct); return row.Id;
            });
        }
        catch {
            // Unknown commit outcomes must never delete a successfully submitted file.
            // If SQL is unavailable, retain the private staged files for later orphan reconciliation.
            try {
                db.ChangeTracker.Clear(); var keys = evidence.Select(e => e.Id).ToArray();
                if (!await db.ContractIssueEvidence.AnyAsync(e => keys.Contains(e.Id), CancellationToken.None))
                    foreach (var path in saved) if (File.Exists(path)) File.Delete(path);
            } catch { /* Preserve evidence when the database cannot establish the outcome. */ }
            throw;
        }
    }

    public async Task ReviewAsync(long id, long requestId, int actor, ContractIssueReview request, CancellationToken ct)
    {
        if (request.Decision is not ("APPROVED" or "REJECTED" or "NEED_MORE_EVIDENCE") || string.IsNullOrWhiteSpace(request.Reason) || request.Reason.Trim().Length > 2000
            || request.NextAction is not ("DELIVER" or "SUPPLEMENT" or "DISCUSS_EXTENSION" or "DISCUSS_TERMINATION" or "REMEDY"))
            throw new BadRequestException("Cần quyết định, lý do/nội dung bổ sung và hành động tiếp theo hợp lệ.");
        if (request.Decision != "NEED_MORE_EVIDENCE" && (request.WaiveShortfall is null || request.AcceptRemaining is null)
            || request.Decision != "APPROVED" && request.WaiveShortfall == true)
            throw new BadRequestException("Cần quyết định riêng về miễn nghĩa vụ và tiếp nhận; chỉ miễn khi chấp thuận bằng chứng.");
        await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            await db.SupplyContracts.FromSqlInterpolated($"SELECT * FROM SUPPLY_CONTRACT WITH (UPDLOCK,HOLDLOCK) WHERE SupplyContractID={id}").LoadAsync(ct);
            var contract = await Contract(id, actor, "WAREHOUSE_MANAGER", ct);
            if (contract.ContractStatus is not ("APPROVED" or "CANCELLATION_REJECTED")) throw new ConflictException("Hợp đồng không còn ở trạng thái được xử lý.");
            var row = await db.ContractIssueRequests.Include(r => r.Evidence).SingleOrDefaultAsync(r => r.Id == requestId && r.SupplyContractId == id, ct) ?? throw new NotFoundException("Không tìm thấy báo cáo.");
            if (row.State != "PENDING_REVIEW") throw new ConflictException("Báo cáo đã được xử lý; vui lòng tải lại.");
            var revision = await db.SupplyContractRevisions.SingleAsync(r => r.Id == row.ContractRevisionId, ct);
            if (revision.Revision != contract.Revision) throw new ConflictException("Báo cáo thuộc phiên bản hợp đồng cũ.");
            if (row.ExpectedQuantityKg > contract.DeliveryQuantityKg && (request.WaiveShortfall == true || request.AcceptRemaining == true))
                throw new ConflictException("Mua sản lượng vượt cam kết cần thỏa thuận sửa đổi được hai bên xác nhận; không thể duyệt như miễn thiếu hụt.");
            if (row.ExpectedQuantityKg == 0 && request.AcceptRemaining == true)
                throw new BadRequestException("Không có hàng để tiếp nhận; cần thảo luận gia hạn hoặc chấm dứt, không tạo lô 0 kg.");
            if (request.Decision == "APPROVED") {
                if (row.Evidence.Count == 0) throw new ConflictException("Hồ sơ thiếu bằng chứng gốc.");
                foreach (var item in row.Evidence) await EvidencePathAsync(item, ct);
            }
            row.State = request.Decision; row.ReviewedAt = DateTime.UtcNow; row.ReviewedByAccountId = actor;
            row.ReviewReason = request.Reason.Trim(); row.NextAction = request.NextAction;
            row.WaiveShortfall = request.Decision == "NEED_MORE_EVIDENCE" ? null : request.WaiveShortfall;
            row.AcceptRemaining = request.Decision == "NEED_MORE_EVIDENCE" ? null : request.AcceptRemaining;
            row.WaivedQuantityKg = row.WaiveShortfall == true ? Math.Max(0, contract.DeliveryQuantityKg - row.ExpectedQuantityKg) : 0;
            row.PermittedDeliveryKg = row.AcceptRemaining == true ? row.ExpectedQuantityKg : null;
            var supplier = await db.Suppliers.SingleAsync(s => s.SupplierId == contract.SupplierId, ct);
            await NotifyAsync(supplier.AccountId, row, "Kết quả xem xét sự cố hợp đồng " + contract.ContractCode,
                $"{(request.Decision == "APPROVED" ? "Chấp thuận bằng chứng" : request.Decision == "REJECTED" ? "Từ chối bằng chứng" : "Cần bổ sung bằng chứng")}: {row.ReviewReason}\nMiễn phần thiếu: {row.WaivedQuantityKg} kg. Tiếp nhận phần hàng còn lại: {(row.AcceptRemaining == true ? "Đồng ý theo khối lượng đã xem xét, vẫn cần kiểm nhận và QC" : row.AcceptRemaining == false ? "Không đồng ý" : "Chưa quyết định")}. Hành động tiếp theo: {NextActionLabel(row.NextAction)}.", ct);
            await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        });
    }

    private async Task NotifyAsync(int account, ContractIssueRequest row, string title, string text, CancellationToken ct)
    {
        var key = $"CONTRACT_ISSUE:{row.Id}:{row.State}";
        db.Notifications.Add(new Notification { AccountId = account, NotificationType = "CONTRACT_ISSUE", Priority = "HIGH", Title = title, Message = text,
            RelatedEntityType = "SUPPLY_CONTRACT", RelatedEntityId = row.SupplyContractId.ToString(), CreatedAt = DateTime.UtcNow });
        await db.QueueBusinessEmailAsync(account, key, title, text, ct);
    }

    public async Task<(string Path, string ContentType, string FileName)> FileAsync(long id, Guid fileId, int actor, string role, CancellationToken ct)
    {
        await Contract(id, actor, role, ct);
        var file = await db.ContractIssueEvidence.AsNoTracking().SingleOrDefaultAsync(e => e.Id == fileId && e.Request.SupplyContractId == id, ct)
            ?? throw new NotFoundException("Không tìm thấy bằng chứng.");
        var path = await EvidencePathAsync(file, ct);
        return (path, file.ContentType, file.FileName);
    }
    private static string NextActionLabel(string? action) => action switch {
        "DELIVER" => "Giao phần hàng được tiếp nhận", "SUPPLEMENT" => "Bổ sung hồ sơ / sản lượng theo thỏa thuận",
        "DISCUSS_EXTENSION" => "Thảo luận gia hạn", "DISCUSS_TERMINATION" => "Thảo luận chấm dứt", "REMEDY" => "Làm việc về biện pháp khắc phục", _ => "Chưa thống nhất" };
    private async Task<string> EvidencePathAsync(ContractIssueEvidence file, CancellationToken ct)
    {
        var path = Path.GetFullPath(Path.Combine(Root, file.StorageName));
        if (!path.StartsWith(Root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
            throw new NotFoundException("Không tìm thấy bằng chứng.");
        await using var stream = File.OpenRead(path);
        if (stream.Length != file.Size || Convert.ToHexString(await SHA256.HashDataAsync(stream,ct)) != file.Checksum)
            throw new ConflictException("Bằng chứng lưu trữ không còn khớp bản đã nộp. Cần khôi phục bản gốc và rà soát trước khi sử dụng.");
        return path;
    }
}
