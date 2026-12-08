using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SAW.Infrastructure.Persistence;

namespace SAW.Infrastructure.Contracts;

/// <summary>Only old, unreferenced staged GUID files are eligible. A database outage preserves all files.</summary>
public sealed class ContractEvidenceCleanupWorker(IServiceScopeFactory scopes, IConfiguration config,
    ILogger<ContractEvidenceCleanupWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
        do {
            try { await ReconcileAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception error) { logger.LogWarning(error, "Không thể đối chiếu file bằng chứng tạm; giữ nguyên file để kiểm tra sau."); }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
    private async Task ReconcileAsync(CancellationToken ct)
    {
        var root = Path.GetFullPath(config["SupplyContracts:Evidence:RootPath"] ?? Path.Combine(AppContext.BaseDirectory,"App_Data","ContractEvidence"));
        if (!Directory.Exists(root)) return;
        var cutoff = DateTime.UtcNow.AddHours(-48);
        using var scope = scopes.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        // Fail closed before considering deletion, including during initial deployment/migration.
        var referenced = (await db.ContractIssueEvidence.AsNoTracking().Select(e => e.StorageName).ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
        foreach (var path in Directory.EnumerateFiles(root,"*",SearchOption.TopDirectoryOnly)) {
            ct.ThrowIfCancellationRequested();
            var full = Path.GetFullPath(path); var info = new FileInfo(full); var name = info.Name;
            if (Path.GetDirectoryName(full) != root || !Regex.IsMatch(name,@"\A[a-f0-9]{32}\.(png|jpg|jpeg|pdf|mp4)\z",RegexOptions.CultureInvariant)
                || info.Attributes.HasFlag(FileAttributes.ReparsePoint) || info.CreationTimeUtc >= cutoff || info.LastWriteTimeUtc >= cutoff || referenced.Contains(name)) continue;
            // Recheck each candidate against SQL. No retry deletes a referenced evidence file.
            if (!await db.ContractIssueEvidence.AnyAsync(e => e.StorageName == name,ct)) info.Delete();
        }
    }
}
