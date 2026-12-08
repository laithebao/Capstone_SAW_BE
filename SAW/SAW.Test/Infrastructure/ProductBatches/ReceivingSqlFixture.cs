using System.Diagnostics;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using SAW.Infrastructure.Migrations;
using SAW.Domain.Entities;
using SAW.Infrastructure.Persistence;

namespace SAW.Test.Infrastructure.ProductBatches;

// Opt in with SAW_TEST_SQL_CONNECTION. Only the server/login are used: every run creates
// and drops its own GUID-named DB. Never migrate, seed or delete rows in the supplied DB.
[Xunit.Sdk.TraitDiscoverer("SAW.Test.SqlTraitDiscoverer", "SAW.Test")]
public sealed class ReceivingSqlFactAttribute : FactAttribute, Xunit.Sdk.ITraitAttribute
{
    public ReceivingSqlFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SAW_TEST_SQL_CONNECTION")))
            Skip = "Set SAW_TEST_SQL_CONNECTION to run isolated SQL Server tests.";
    }
}

public sealed class ReceivingSqlFixture : IAsyncLifetime
{
    private readonly bool useMigrationBaseline;
    public ReceivingSqlFixture() { }
    internal ReceivingSqlFixture(bool useMigrationBaseline) => this.useMigrationBaseline = useMigrationBaseline;
    private readonly string _database = "SAW_UC28_Test_" + Guid.NewGuid().ToString("N");
    public string DeliveryRefusalStoragePath => Path.Combine(Path.GetTempPath(), _database + "-DeliveryRefusals");
    public string SupplierStoragePath => Path.Combine(Path.GetTempPath(), _database + "-SupplierFiles");
    internal Dictionary<string,string> ApiEnvironmentOverrides { get; } = new();
    private string _master = "";
    private bool _created;
    private Process? _api;
    private Uri? _apiAddress;
    private readonly ConcurrentQueue<string> _apiLog = new();
    public string ApiLog => string.Join(Environment.NewLine, _apiLog);
    public string ConnectionString { get; private set; } = "";
    public int ActorId { get; private set; }
    public int SupplierId { get; private set; }
    public int CropTypeId { get; private set; }
    public int AreaId { get; private set; }
    public long VersionId { get; private set; }
    public const string JwtKey = "UC28-isolated-integration-test-key-only-123456789";

    public AppDbContext Context(DbCommandInterceptor? interceptor = null, bool retry = true)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlServer(ConnectionString,
            sql => { if (retry) sql.EnableRetryOnFailure(3, TimeSpan.FromSeconds(2), null); });
        if (interceptor is not null) options.AddInterceptors(interceptor);
        return new AppDbContext(options.Options);
    }

    public async Task InitializeAsync()
    {
        var supplied = Environment.GetEnvironmentVariable("SAW_TEST_SQL_CONNECTION");
        if (string.IsNullOrEmpty(supplied)) return;
        var builder = new SqlConnectionStringBuilder(supplied) { InitialCatalog = "master" };
        _master = new SqlConnectionStringBuilder(builder.ConnectionString) { Pooling = false }.ConnectionString;
        await using var master = new SqlConnection(_master);
        await master.OpenAsync();
        await ExecuteAsync(master, $"CREATE DATABASE [{_database}]");
        _created = true;
        builder.InitialCatalog = _database;
        ConnectionString = builder.ConnectionString;
        try
        {
            await using var db = Context();
            // EF's full model contains multiple cascade paths. This isolated schema retains
            // every FK but uses NO ACTION on delete; these tests never delete entities.
            await using var connection = new SqlConnection(ConnectionString);
            await connection.OpenAsync();
            if (useMigrationBaseline)
            {
                // Supported external legacy baseline, followed by the REAL migration chain.
                // InitialCreate.Up is empty; do not invent migration history or alter shared migrations.
                var model = db.GetService<IModelRuntimeInitializer>().Initialize(new InitialCreate().TargetModel, designTime: true);
                var changes = db.GetService<IMigrationsModelDiffer>().GetDifferences(null, model.GetRelationalModel());
                foreach (var command in db.GetService<IMigrationsSqlGenerator>().Generate(changes, model))
                    await ExecuteAsync(connection, command.CommandText.Replace("ON DELETE CASCADE", "ON DELETE NO ACTION"));
                await ExecuteAsync(connection, """
                    ALTER TABLE INVENTORY DROP COLUMN AvailableQuantity;
                    ALTER TABLE INVENTORY ADD AvailableQuantity AS (QuantityOnHand-ReservedQuantity) PERSISTED;
                    ALTER TABLE ORDER_DETAIL DROP COLUMN LineSubtotal,LineTotal;
                    ALTER TABLE ORDER_DETAIL ADD LineSubtotal AS CONVERT(decimal(18,2),RequestedQuantity*UnitPrice) PERSISTED;
                    ALTER TABLE ORDER_DETAIL ADD LineTotal AS CONVERT(decimal(18,2),RequestedQuantity*UnitPrice+TaxAmount) PERSISTED;
                    ALTER TABLE STOCK_ADJUSTMENT DROP COLUMN DifferenceQuantity,VariancePercent;
                    ALTER TABLE STOCK_ADJUSTMENT ADD DifferenceQuantity AS (ActualQuantity-SystemQuantity) PERSISTED;
                    ALTER TABLE STOCK_ADJUSTMENT ADD VariancePercent AS (CASE WHEN SystemQuantity=0 THEN NULL ELSE CONVERT(decimal(9,2),ABS((ActualQuantity-SystemQuantity)*100/SystemQuantity)) END) PERSISTED;
                    """);
                await db.GetService<IMigrator>().MigrateAsync();
            }
            else
            {
                var script = db.Database.GenerateCreateScript().Replace("ON DELETE CASCADE", "ON DELETE NO ACTION");
                foreach (var command in Regex.Split(script, @"^\s*GO\s*$", RegexOptions.Multiline))
                    if (!string.IsNullOrWhiteSpace(command)) await ExecuteAsync(connection, command);
            }
            // Match the dev DB's timestamp precision and existing QC batch/date index.
            await ExecuteAsync(connection, """
                ALTER TABLE PRODUCT_BATCH ALTER COLUMN CreatedAt datetime2(0) NOT NULL;
                ALTER TABLE PRODUCT_BATCH ALTER COLUMN UpdatedAt datetime2(0) NULL;
                CREATE INDEX IX_QC_INSPECTION_Batch_Date ON QC_INSPECTION(ProductBatchID, StartedAt);
                """);
            var role = new Role { RoleCode = "UC28_TEST", RoleName = "Test", IsActive = true };
            var account = new Account { Role = role, Username = "uc28-test", Email = "uc28@test.invalid",
                FullName = "UC28 Test", PasswordHash = "unused-test-account", AccountStatus = "ACTIVE" };
            var supplier = new Supplier { Account = account, SupplierCode = "UC28", SupplierName = "Test supplier",
                TaxCode = "TEST", ContactPerson = "Test", Address = "Test" };
            var crop = new CropType { CropCode = "UC28", CropName = "Test crop", CategoryName = "Test", IsActive = true };
            var area = new GrowingArea { AreaName = "Test", Region = "Test", Province = "Test", District = "Test", Ward = "Test" };
            var version = new InspectionStandardVersion { VersionNo = 1, VersionStatus = "PUBLISHED",
                InspectionStandardSet = new InspectionStandardSet { CropType = crop, StandardCode = "UC28",
                    StandardName = "Test standard", IsActive = true } };
            db.AddRange(supplier, area, version);
            await db.SaveChangesAsync();
            ActorId = account.AccountId; SupplierId = supplier.SupplierId;
            CropTypeId = crop.CropTypeId; AreaId = area.GrowingAreaId;
            VersionId = version.InspectionStandardVersionId;
        }
        catch (Exception error) { await CleanupAfterInitializationFailureAsync(error); throw; }
    }

    // Keep the initialization error as the primary exception if SQL is also unavailable during cleanup.
    internal async Task CleanupAfterInitializationFailureAsync(Exception error)
    {
        try { await DisposeAsync(); }
        catch (Exception cleanupError) { error.Data["SqlFixtureCleanupError"] = cleanupError; }
    }

    public async Task<ProductBatch> BatchAsync()
    {
        await using var db = Context();
        var batch = new ProductBatch { BatchCode = "UC28-" + Guid.NewGuid().ToString("N")[..16],
            SupplierId = SupplierId, CropTypeId = CropTypeId, GrowingAreaId = AreaId,
            ProductName = "Test batch", HarvestDate = new DateOnly(2026, 1, 1),
            DeclaredQuantity = 10, WeightInKg = 100, Unit = "Box", PackagingType = "Supplier box",
            PackageCount = 10, PackageUnitWeightKg = 10, Note = "Supplier note",
            VerifiedQuantity = 10, VerifiedWeightInKg = 100, VerifiedPackagingType = "Received box",
            VerifiedPackageCount = 10, VerifiedPackageUnitWeightKg = 10, ReceivingNote = "Received",
            BatchStatus = "PENDING_QC", CreatedAt = new DateTime(2026, 1, 2), UpdatedAt = new DateTime(2026, 1, 3) };
        if (useMigrationBaseline && await db.Database.SqlQueryRaw<bool>("SELECT CONVERT(bit,CASE WHEN COL_LENGTH('dbo.NOTIFICATION','PopupHandledAt') IS NULL THEN 1 ELSE 0 END) AS Value").SingleAsync())
        {
            await using var historical = await HistoricalSeedContext.ForAppliedSchemaAsync(db);
            historical.Add(batch); await historical.SaveChangesAsync(); return batch;
        }
        db.ProductBatches.Add(batch);
        await db.SaveChangesAsync();
        return batch;
    }

    public QcInspection Inspection(long batchId, string status = "DRAFT") => new()
    {
        ProductBatchId = batchId, InspectionCode = "TEST-" + Guid.NewGuid().ToString("N"),
        InspectionStandardVersionId = VersionId, QcAccountId = ActorId,
        InspectionStatus = status, StartedAt = DateTime.UtcNow
    };

    public async Task<int> SessionIdAsync(AppDbContext db)
    {
        await db.Database.OpenConnectionAsync();
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = "SELECT @@SPID";
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    public async Task AssertBlockedAsync(int waiter, int blocker)
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync();
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromSeconds(15))
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT blocking_session_id FROM sys.dm_exec_requests WHERE session_id=@id";
            command.Parameters.AddWithValue("@id", waiter);
            if (Convert.ToInt32(await command.ExecuteScalarAsync()) == blocker) return;
            await Task.Delay(50);
        }
        Assert.Fail($"SQL session {waiter} did not block on session {blocker}.");
    }

    public async Task<HttpClient> ApiAsync()
    {
        if (_api is { HasExited: false } && _apiAddress is not null)
            return new HttpClient { BaseAddress = _apiAddress, Timeout = TimeSpan.FromSeconds(20) };
        var solution = new DirectoryInfo(AppContext.BaseDirectory);
        while (solution is not null && !File.Exists(Path.Combine(solution.FullName, "SAW.sln"))) solution = solution.Parent;
        Assert.NotNull(solution);
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        var apiDir = Path.Combine(solution.FullName, "SAW.API");
        var dll = Path.Combine(apiDir, "bin", configuration, "net8.0", "SAW.API.dll");
        Assert.True(File.Exists(dll), "Build the whole solution before running HTTP tests.");
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        var start = new ProcessStartInfo("dotnet") { WorkingDirectory = apiDir, UseShellExecute = false,
            CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(dll);
        start.Environment["ASPNETCORE_URLS"] = $"http://127.0.0.1:{port}";
        start.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";
        start.Environment["ConnectionStrings__DefaultConnection"] = ConnectionString;
        start.Environment["QrCode__Enabled"] = "false"; // HTTP read tests must never upload real assets.
        start.Environment["Email__DeliveryMode"] = "Log";
        start.Environment["OpenAI__ApiKey"] = "";
        start.Environment["Qdrant__Endpoint"] = "";
        start.Environment["DeliveryRefusalFiles__StoragePath"] = DeliveryRefusalStoragePath;
        start.Environment["SupplierFiles__StoragePath"] = SupplierStoragePath;
        start.Environment["SupplyContracts__Evidence__RootPath"] = Path.Combine(SupplierStoragePath,"ContractEvidence");
        start.Environment["Jwt__Key"] = JwtKey;
        start.Environment["Jwt__Issuer"] = "uc28-test";
        start.Environment["Jwt__Audience"] = "uc28-test";
        foreach (var pair in ApiEnvironmentOverrides) start.Environment[pair.Key] = pair.Value;
        _api = Process.Start(start)!;
        _api.OutputDataReceived += (_, e) => CaptureApiLog(e.Data);
        _api.ErrorDataReceived += (_, e) => CaptureApiLog(e.Data);
        _api.BeginOutputReadLine(); _api.BeginErrorReadLine();
        _apiAddress = new Uri($"http://127.0.0.1:{port}");
        var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}"), Timeout = TimeSpan.FromSeconds(20) };
        for (var i = 0; i < 100; i++)
        {
            if (_api.HasExited) throw new InvalidOperationException($"Isolated API failed to start.\n{ApiLog}");
            try { using var response = await client.GetAsync("/api/operation/product-batches/1"); return client; }
            catch (HttpRequestException) { await Task.Delay(100); }
        }
        throw new TimeoutException($"Isolated API did not start.\n{ApiLog}");
    }

    private void CaptureApiLog(string? line)
    {
        if (line is null) return;
        _apiLog.Enqueue(line);
        while (_apiLog.Count > 200) _apiLog.TryDequeue(out _);
    }

    public async Task DisposeAsync()
    {
        if (_api is { HasExited: false }) { _api.Kill(entireProcessTree: true); await _api.WaitForExitAsync(); }
        _api?.Dispose();
        _api = null;
        _apiAddress = null;
        if (!_created) return;
        // Only this fixture's GUID-named database is eligible for cleanup.
        if (!Regex.IsMatch(_database, "^SAW_UC28_Test_[a-f0-9]{32}$")) throw new InvalidOperationException();
        var evidenceRoot = Path.GetFullPath(DeliveryRefusalStoragePath);
        var expectedRoot = Path.GetFullPath(Path.Combine(Path.GetTempPath(), _database + "-DeliveryRefusals"));
        if (evidenceRoot != expectedRoot) throw new InvalidOperationException("Unexpected test evidence path.");
        if (Directory.Exists(evidenceRoot)) Directory.Delete(evidenceRoot, recursive: true);
        var supplierRoot = Path.GetFullPath(SupplierStoragePath);
        if (supplierRoot != Path.GetFullPath(Path.Combine(Path.GetTempPath(), _database + "-SupplierFiles")))
            throw new InvalidOperationException("Unexpected test supplier upload path.");
        if (Directory.Exists(supplierRoot)) Directory.Delete(supplierRoot, recursive: true);
        // Other fixtures may still be using their pools. Clear only this database's pool.
        using (var pool = new SqlConnection(ConnectionString)) SqlConnection.ClearPool(pool);
        await using var master = new SqlConnection(_master);
        await master.OpenAsync();
        await ExecuteAsync(master, $"ALTER DATABASE [{_database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{_database}]");
        _created = false;
    }

    private static async Task ExecuteAsync(SqlConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql; command.CommandTimeout = 60;
        await command.ExecuteNonQueryAsync();
    }
}
