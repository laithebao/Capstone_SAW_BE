using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using SAW.Test.Infrastructure.ProductBatches;

namespace SAW.Test.Infrastructure.ProcurementAndWeight;

public sealed class ProcurementAndWeightMigrationTests
{
    [ReceivingSqlFact]
    public async Task Additive_migration_up_down_up_preserves_legacy_rows_and_model_has_no_pending_changes()
    {
        var fixture = new ReceivingSqlFixture(useMigrationBaseline: true); await fixture.InitializeAsync();
        try {
            await using var db = fixture.Context();
            Assert.False(db.Database.HasPendingModelChanges());
            var migrator = db.GetService<IMigrator>();
            var migrations = db.Database.GetMigrations().ToArray();
            const string target = "20261207192302_ProcurementAndWeightPurchasing";
            Assert.Contains(target,migrations); var previous = migrations[Array.IndexOf(migrations,target)-1];
            var accounts = await db.Accounts.Select(a=>a.AccountId).OrderBy(id=>id).ToArrayAsync();
            var supplier = await db.Suppliers.Select(s=>s.SupplierId).OrderBy(id=>id).ToArrayAsync();
            var auditCount = await db.AuditLogs.CountAsync();
            await migrator.MigrateAsync(previous);
            Assert.DoesNotContain(target,await db.Database.GetAppliedMigrationsAsync());
            await migrator.MigrateAsync(target); await migrator.MigrateAsync(target); await migrator.MigrateAsync();
            Assert.Equal(accounts,await db.Accounts.Select(a=>a.AccountId).OrderBy(id=>id).ToArrayAsync());
            Assert.Equal(supplier,await db.Suppliers.Select(s=>s.SupplierId).OrderBy(id=>id).ToArrayAsync());
            Assert.Equal(auditCount,await db.AuditLogs.CountAsync());
            Assert.Empty(await db.ContractConfirmations.ToListAsync());
            Assert.Empty(await db.ContractOtpChallenges.ToListAsync());
            await using var fresh = fixture.Context();
            Assert.False(fresh.Database.HasPendingModelChanges());
        } finally { await fixture.DisposeAsync(); }
    }
}
