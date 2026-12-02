using Microsoft.EntityFrameworkCore;
using SAW.Application.Exceptions;

namespace SAW.Infrastructure.Persistence;

// Call inside the inventory-locked transaction shared by capacity edits and receiving.
public static class WarehouseCapacityGuard
{
    public static async Task<(decimal Allocated, bool HasUnconfigured)> AllocationAsync(
        AppDbContext db, int? excludedLocationId, CancellationToken ct)
    {
        var capacities = await db.WarehouseLocations.AsNoTracking()
            .Where(x => x.LocationStatus == "ACTIVE" && (!excludedLocationId.HasValue || x.WarehouseLocationId != excludedLocationId))
            .Select(x => x.MaxWeightKg).ToListAsync(ct);
        return (capacities.Sum(x => x ?? 0m), capacities.Any(x => !x.HasValue));
    }

    public static async Task EnsureTotalAsync(AppDbContext db, decimal proposedTotal, CancellationToken ct)
    {
        var allocation = await AllocationAsync(db, null, ct);
        if (allocation.HasUnconfigured)
            throw new ConflictException("Cần thiết lập sức chứa cho tất cả khu lưu trữ đang hoạt động trước khi đặt giới hạn toàn kho.");
        if (proposedTotal < allocation.Allocated)
            throw new ConflictException($"Sức chứa toàn kho không thể nhỏ hơn tổng sức chứa các khu lưu trữ ({allocation.Allocated:N3} kg).");
    }

    public static async Task EnsureLocationAsync(AppDbContext db, int? excludedLocationId, decimal capacity, CancellationToken ct)
    {
        var settings = await db.WarehouseSettings.AsNoTracking().Take(2).ToListAsync(ct);
        if (settings.Count > 1) throw new ConflictException("Có nhiều cấu hình kho. Vui lòng kiểm tra dữ liệu trước khi chỉnh sức chứa.");
        if (settings.SingleOrDefault()?.MaxCapacityKg is not { } total) return;
        var allocation = await AllocationAsync(db, excludedLocationId, ct);
        // Existing legacy locations must remain repairable one at a time, even
        // when several other locations still have no configured capacity.
        if (allocation.HasUnconfigured && !excludedLocationId.HasValue)
            throw new ConflictException("Cần thiết lập sức chứa cho các khu lưu trữ chưa cấu hình trước.");
        if (allocation.Allocated + capacity > total)
            throw new ConflictException($"Tổng sức chứa các khu lưu trữ không được vượt sức chứa toàn kho ({total:N3} kg). Khu này còn được phân bổ tối đa {Math.Max(0m, total - allocation.Allocated):N3} kg.");
    }
}
