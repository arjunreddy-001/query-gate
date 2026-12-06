using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using DbAccessManager.Data;
using DbAccessManager.Security;
using DbAccessManager.Services;
using DbAccessManager.Tests.Fixtures;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Testcontainers.MariaDb;
using Testcontainers.MsSql;
using Testcontainers.MySql;
using Testcontainers.PostgreSql;

const string LabelKey = "query-gate-test";
const string LabelVal = "true";
const string StrongPassword = "Test_Password_123!";
const string AdminEmail = "e2e-admin@querygate.test";
const string AdminPassword = "E2eAdmin!Pass1234";
const string AnalystEmail = "e2e-analyst@querygate.test";
const string AnalystPassword = "E2eAnalyst!Pass1234";

var strictDocker = args.Contains("--strict-docker", StringComparer.OrdinalIgnoreCase);
var runAll = args.Contains("--all", StringComparer.OrdinalIgnoreCase);
var runTour = runAll || args.Contains("--tour", StringComparer.OrdinalIgnoreCase);
var runWorkspace = runAll || args.Contains("--workspace", StringComparer.OrdinalIgnoreCase) || !runTour;
var headed = false;
string? slowMoOverride = null;

for (var i = 0; i < args.Length; i++)
{
    var arg = args[i];
    if (string.Equals(arg, "--headed", StringComparison.OrdinalIgnoreCase))
    {
        headed = true;
    }
    else if (string.Equals(arg, "--slow-mo", StringComparison.OrdinalIgnoreCase))
    {
        if (i + 1 >= args.Length)
        {
            Console.Error.WriteLine("[E2EHarness] Missing value for --slow-mo.");
            return 1;
        }
        if (!int.TryParse(args[++i], out var ms) || ms < 0)
        {
            Console.Error.WriteLine($"[E2EHarness] Invalid --slow-mo value \"{args[i]}\". Expected a non-negative integer in milliseconds.");
            return 1;
        }
        slowMoOverride = ms.ToString();
    }
    else if (arg.StartsWith("--slow-mo=", StringComparison.OrdinalIgnoreCase))
    {
        var raw = arg["--slow-mo=".Length..];
        if (!int.TryParse(raw, out var ms) || ms < 0)
        {
            Console.Error.WriteLine($"[E2EHarness] Invalid --slow-mo value \"{raw}\". Expected a non-negative integer in milliseconds.");
            return 1;
        }
        slowMoOverride = ms.ToString();
    }
}

var envHeaded = (Environment.GetEnvironmentVariable("HEADED") ?? "").Trim();
var isHeaded = headed || string.Equals(envHeaded, "1", StringComparison.OrdinalIgnoreCase) || string.Equals(envHeaded, "true", StringComparison.OrdinalIgnoreCase);
if (slowMoOverride is not null && !isHeaded)
{
    Console.Error.WriteLine("[E2EHarness] --slow-mo requires --headed (or HEADED=1). Normal tests always run headless with no slow-mo.");
    return 1;
}
var repoRoot = FindRepoRoot();
var scratchDir = Path.Combine(Path.GetTempPath(), "qg-e2e-" + Guid.NewGuid().ToString("N")[..10]);
var buildDir = Path.Combine(scratchDir, "app");
var dpKeyDir = Path.Combine(scratchDir, "dpkeys");

Directory.CreateDirectory(buildDir);
Directory.CreateDirectory(dpKeyDir);

var containers = new List<IContainer>();
Process? appProcess = null;
var cleanupDone = 0;

async Task CleanupAsync()
{
    if (Interlocked.Exchange(ref cleanupDone, 1) != 0) return;

    Console.WriteLine("[E2EHarness] Cleaning up app process, containers, and scratch directories...");
    if (appProcess is not null)
    {
        try
        {
            if (!appProcess.HasExited)
            {
                appProcess.Kill(entireProcessTree: true);
                await appProcess.WaitForExitAsync(new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token);
            }
        }
        catch { }
        finally
        {
            appProcess.Dispose();
        }
    }

    var disposeTasks = containers.Select(async c =>
    {
        try { await c.DisposeAsync(); }
        catch (Exception ex) { Console.Error.WriteLine($"[E2EHarness] Container dispose warning: {ex.Message}"); }
    });
    await Task.WhenAll(disposeTasks);
    containers.Clear();

    try
    {
        if (Directory.Exists(scratchDir)) Directory.Delete(scratchDir, recursive: true);
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"[E2EHarness] Scratch dir cleanup warning: {ex.Message}");
    }
}

Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    CleanupAsync().GetAwaiter().GetResult();
    Environment.Exit(130);
};

try
{
    if (!await IsDockerAvailableAsync())
    {
        const string msg = "[E2EHarness] Docker daemon is unavailable; skipping containerized E2E workspace suite.";
        if (strictDocker)
        {
            Console.Error.WriteLine(msg);
            return 1;
        }
        Console.WriteLine(msg);
        return 0;
    }

    Console.WriteLine("[E2EHarness] Building DbAccessManager into isolated scratch folder...");
    var buildExit = await RunCommandAsync(
        "dotnet",
        $"build \"{Path.Combine(repoRoot, "DbAccessManager.csproj")}\" -o \"{buildDir}\" --nologo",
        repoRoot,
        new Dictionary<string, string?> { ["DOTNET_CLI_HOME"] = Environment.GetEnvironmentVariable("HOME") ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) });

    if (buildExit != 0)
    {
        Console.Error.WriteLine($"[E2EHarness] Build failed with exit code {buildExit}.");
        return buildExit;
    }

    Console.WriteLine(runWorkspace
        ? "[E2EHarness] Starting 5 isolated Testcontainers (App Postgres + 4 target DBs)..."
        : "[E2EHarness] Starting isolated App Postgres Testcontainer for tour E2E...");

    var appPg = new PostgreSqlBuilder("postgres:16-alpine")
        .WithDatabase("querygate_e2e")
        .WithUsername("postgres")
        .WithPassword(StrongPassword)
        .WithLabel(LabelKey, LabelVal)
        .Build();
    containers.Add(appPg);

    PostgreSqlContainer? targetPg = null;
    MySqlContainer? targetMySql = null;
    MariaDbContainer? targetMariaDb = null;
    MsSqlContainer? targetMsSql = null;

    if (runWorkspace)
    {
        targetPg = new PostgreSqlBuilder("postgres:16-alpine")
            .WithDatabase("test_db")
            .WithUsername("test_user")
            .WithPassword(StrongPassword)
            .WithLabel(LabelKey, LabelVal)
            .Build();
        containers.Add(targetPg);

        targetMySql = new MySqlBuilder("mysql:8.4")
            .WithDatabase("test_db")
            .WithUsername("root")
            .WithPassword(StrongPassword)
            .WithLabel(LabelKey, LabelVal)
            .Build();
        containers.Add(targetMySql);

        targetMariaDb = new MariaDbBuilder("mariadb:11")
            .WithDatabase("test_db")
            .WithUsername("root")
            .WithPassword(StrongPassword)
            .WithLabel(LabelKey, LabelVal)
            .Build();
        containers.Add(targetMariaDb);

        var msSqlImage = Environment.GetEnvironmentVariable("TEST_MSSQL_IMAGE");
        if (string.IsNullOrWhiteSpace(msSqlImage))
        {
            msSqlImage = RuntimeInformation.ProcessArchitecture == Architecture.Arm64
                ? "mcr.microsoft.com/azure-sql-edge:latest"
                : "mcr.microsoft.com/mssql/server:2022-latest";
        }

        var msSqlBuilder = new MsSqlBuilder(msSqlImage)
            .WithPassword(StrongPassword)
            .WithLabel(LabelKey, LabelVal);
        if (msSqlImage.Contains("azure-sql-edge", StringComparison.OrdinalIgnoreCase))
        {
            msSqlBuilder = msSqlBuilder.WithWaitStrategy(Wait.ForUnixContainer().UntilInternalTcpPortIsAvailable(1433));
        }
        targetMsSql = msSqlBuilder.Build();
        containers.Add(targetMsSql);
    }

    await Task.WhenAll(containers.Select(c => c.StartAsync()));

    var appPgConn = appPg.GetConnectionString();
    string? targetPgConn = null;
    string? targetMySqlConn = null;
    string? targetMariaConn = null;
    string? targetMsSqlConn = null;

    if (runWorkspace)
    {
        targetPgConn = targetPg!.GetConnectionString();
        targetMySqlConn = targetMySql!.GetConnectionString();
        targetMariaConn = targetMariaDb!.GetConnectionString();
        targetMsSqlConn = new SqlConnectionStringBuilder(targetMsSql!.GetConnectionString())
        {
            InitialCatalog = "test_db",
            TrustServerCertificate = true
        }.ConnectionString;

        Console.WriteLine("[E2EHarness] Seeding all 4 target database containers...");
        await Task.WhenAll(
            EngineSchemaSeeder.SeedAsync(DatabaseEngine.PostgreSql, targetPgConn),
            EngineSchemaSeeder.SeedAsync(DatabaseEngine.MySql, targetMySqlConn),
            EngineSchemaSeeder.SeedAsync(DatabaseEngine.MariaDb, targetMariaConn),
            SeedSqlServerWithRetryAsync(targetMsSqlConn));
    }

    var encryptionKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
    var port = GetFreePort();
    var baseUrl = $"http://127.0.0.1:{port}";

    Console.WriteLine($"[E2EHarness] Starting Query Gate web app at {baseUrl}...");
    var startInfo = new ProcessStartInfo("dotnet", $"\"{Path.Combine(buildDir, "DbAccessManager.dll")}\"")
    {
        WorkingDirectory = repoRoot,
        UseShellExecute = false,
        RedirectStandardOutput = true,
        RedirectStandardError = true
    };
    startInfo.Environment["ASPNETCORE_URLS"] = baseUrl;
    startInfo.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";
    startInfo.Environment["ConnectionStrings__DefaultConnection"] = appPgConn;
    startInfo.Environment["Database__ApplyMigrationsOnStartup"] = "true";
    startInfo.Environment["Encryption__Key"] = encryptionKey;
    startInfo.Environment["DataProtection__KeyPath"] = dpKeyDir;
    startInfo.Environment["BootstrapAdmin__Email"] = AdminEmail;
    startInfo.Environment["BootstrapAdmin__Password"] = AdminPassword;

    appProcess = Process.Start(startInfo) ?? throw new InvalidOperationException("Failed to start DbAccessManager process.");
    appProcess.OutputDataReceived += (_, e) => { if (!string.IsNullOrEmpty(e.Data)) Console.WriteLine($"[App] {e.Data}"); };
    appProcess.ErrorDataReceived += (_, e) => { if (!string.IsNullOrEmpty(e.Data)) Console.Error.WriteLine($"[App:Err] {e.Data}"); };
    appProcess.BeginOutputReadLine();
    appProcess.BeginErrorReadLine();

    await WaitForHealthAsync(baseUrl, appProcess, TimeSpan.FromSeconds(60));

    if (runWorkspace)
    {
        Console.WriteLine("[E2EHarness] Registering target databases, analyst user, permissions, and masking config...");
        await SeedAppDatabaseAsync(
            appPgConn,
            encryptionKey,
            targetPgConn!,
            targetMySqlConn!,
            targetMariaConn!,
            targetMsSqlConn!);
    }

    var testEnv = new Dictionary<string, string?>
    {
        ["QUERY_GATE_URL"] = baseUrl,
        ["E2E_ADMIN_EMAIL"] = AdminEmail,
        ["E2E_ADMIN_PASSWORD"] = AdminPassword,
        ["E2E_ANALYST_EMAIL"] = AnalystEmail,
        ["E2E_ANALYST_PASSWORD"] = AnalystPassword
    };
    if (headed)
    {
        testEnv["HEADED"] = "1";
    }
    if (slowMoOverride is not null)
    {
        testEnv["SLOW_MO"] = slowMoOverride;
    }

    var suiteFiles = new List<string>();
    if (runTour) suiteFiles.Add("e2e/tour.test.cjs");
    if (runWorkspace) suiteFiles.Add("e2e/query-workspace.test.cjs");

    Console.WriteLine($"[E2EHarness] Running Playwright E2E suite(s): {string.Join(", ", suiteFiles)}...");
    var nodeArgs = isHeaded
        ? $"--test --test-concurrency=1 {string.Join(" ", suiteFiles)}"
        : $"--test {string.Join(" ", suiteFiles)}";
    var e2eExit = await RunCommandAsync(
        "node",
        nodeArgs,
        Path.Combine(repoRoot, "tests"),
        testEnv);

    return e2eExit;
}
finally
{
    await CleanupAsync();
}

static string FindRepoRoot()
{
    var dir = new DirectoryInfo(Directory.GetCurrentDirectory());
    while (dir is not null)
    {
        if (File.Exists(Path.Combine(dir.FullName, "DbAccessManager.csproj"))) return dir.FullName;
        dir = dir.Parent;
    }
    throw new DirectoryNotFoundException("Could not locate repository root containing DbAccessManager.csproj.");
}

static int GetFreePort()
{
    var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    var port = ((IPEndPoint)listener.LocalEndpoint).Port;
    listener.Stop();
    return port;
}

static async Task<bool> IsDockerAvailableAsync()
{
    try
    {
        var psi = new ProcessStartInfo("docker", "info --format '{{.ServerVersion}}'")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        using var proc = Process.Start(psi);
        if (proc is null) return false;
        await proc.WaitForExitAsync(new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token);
        return proc.ExitCode == 0;
    }
    catch
    {
        return false;
    }
}

static async Task WaitForHealthAsync(string baseUrl, Process appProcess, TimeSpan timeout)
{
    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
    var deadline = DateTime.UtcNow.Add(timeout);
    while (DateTime.UtcNow < deadline)
    {
        if (appProcess.HasExited)
        {
            throw new InvalidOperationException($"DbAccessManager exited prematurely with code {appProcess.ExitCode}.");
        }
        try
        {
            var resp = await http.GetAsync($"{baseUrl}/health");
            if (resp.IsSuccessStatusCode) return;
        }
        catch { }
        await Task.Delay(500);
    }
    throw new TimeoutException($"Query Gate app did not become healthy within {timeout.TotalSeconds}s.");
}

static async Task<int> RunCommandAsync(string fileName, string arguments, string workingDir, Dictionary<string, string?>? env = null)
{
    var psi = new ProcessStartInfo(fileName, arguments)
    {
        WorkingDirectory = workingDir,
        UseShellExecute = false
    };
    if (env is not null)
    {
        foreach (var (k, v) in env)
        {
            if (v is not null) psi.Environment[k] = v;
        }
    }
    using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to launch {fileName}");
    await proc.WaitForExitAsync();
    return proc.ExitCode;
}

static async Task SeedAppDatabaseAsync(
    string appPgConn,
    string encryptionKey,
    string pgConn,
    string mySqlConn,
    string mariaConn,
    string msSqlConn)
{
    var config = new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { ["Encryption:Key"] = encryptionKey })
        .Build();
    var crypto = new CryptoService(config);

    var bootstrapOptions = new DbContextOptionsBuilder<ApplicationDbContext>()
        .UseNpgsql(appPgConn)
        .Options;

    Guid defaultTenantId;
    await using (var bootstrapDb = new ApplicationDbContext(bootstrapOptions))
    {
        var defaultTenant = await bootstrapDb.Tenants.IgnoreQueryFilters().FirstAsync(t => t.Slug == "default");
        defaultTenantId = defaultTenant.Id;
    }

    var tenantCtx = new TenantContext();
    tenantCtx.SetTenant(defaultTenantId, "default", "Default Workspace");

    await using var db = new ApplicationDbContext(bootstrapOptions, tenantCtx);

    var admin = await db.Users.FirstAsync(u => u.Email == AdminEmail);
    var analyst = await db.Users.FirstOrDefaultAsync(u => u.Email == AnalystEmail);
    if (analyst is null)
    {
        var hasher = new BcryptPasswordHasher<ApplicationUser>();
        analyst = new ApplicationUser
        {
            UserName = AnalystEmail,
            NormalizedUserName = AnalystEmail.ToUpperInvariant(),
            Email = AnalystEmail,
            NormalizedEmail = AnalystEmail.ToUpperInvariant(),
            EmailConfirmed = true,
            DisplayName = "E2E Analyst",
            IsActive = true,
            SecurityStamp = Guid.NewGuid().ToString("N")
        };
        analyst.PasswordHash = hasher.HashPassword(analyst, AnalystPassword);
        db.Users.Add(analyst);
        await db.SaveChangesAsync();

        db.UserTenantMemberships.Add(new UserTenantMembership
        {
            UserId = analyst.Id,
            TenantId = defaultTenantId,
            Role = Roles.Developer
        });
    }

    var targets = new[]
    {
        new ManagedDatabase
        {
            TenantId = defaultTenantId,
            Name = "E2E-Postgres",
            Environment = "Development",
            Engine = DatabaseEngine.PostgreSql,
            Description = "E2E PostgreSQL Container",
            EncryptedConnectionString = crypto.Encrypt(pgConn),
            IsActive = true
        },
        new ManagedDatabase
        {
            TenantId = defaultTenantId,
            Name = "E2E-MySQL",
            Environment = "Development",
            Engine = DatabaseEngine.MySql,
            Description = "E2E MySQL Container",
            EncryptedConnectionString = crypto.Encrypt(mySqlConn),
            IsActive = true
        },
        new ManagedDatabase
        {
            TenantId = defaultTenantId,
            Name = "E2E-MariaDB",
            Environment = "QA",
            Engine = DatabaseEngine.MariaDb,
            Description = "E2E MariaDB Container",
            EncryptedConnectionString = crypto.Encrypt(mariaConn),
            IsActive = true
        },
        new ManagedDatabase
        {
            TenantId = defaultTenantId,
            Name = "E2E-SqlServer",
            Environment = "Production",
            Engine = DatabaseEngine.SqlServer,
            Description = "E2E SQL Server Production Container",
            EncryptedConnectionString = crypto.Encrypt(msSqlConn),
            IsActive = true
        }
    };

    db.ManagedDatabases.AddRange(targets);

    var analystPerms = new[]
    {
        Perm.Select, Perm.Insert, Perm.Update, Perm.Delete,
        Perm.Create, Perm.Alter, Perm.Drop, Perm.Truncate,
        Perm.Execute, Perm.Export
    };
    var adminPerms = analystPerms.Concat([Perm.Unmask]).ToArray();

    foreach (var target in targets)
    {
        foreach (var p in adminPerms)
        {
            db.PermissionGrants.Add(new PermissionGrant
            {
                TenantId = defaultTenantId,
                UserId = admin.Id,
                DatabaseId = target.Id,
                PermissionCode = p,
                Effect = PermissionEffect.Allow
            });
        }
        foreach (var p in analystPerms)
        {
            db.PermissionGrants.Add(new PermissionGrant
            {
                TenantId = defaultTenantId,
                UserId = analyst.Id,
                DatabaseId = target.Id,
                PermissionCode = p,
                Effect = PermissionEffect.Allow
            });
        }
    }

    db.Settings.Add(new SettingEntry
    {
        TenantId = defaultTenantId,
        Key = DataMaskingService.SettingsKeyEnabled,
        Value = "true"
    });

    await db.SaveChangesAsync();
}

static async Task SeedSqlServerWithRetryAsync(string connStr)
{
    var deadline = DateTime.UtcNow.AddSeconds(45);
    Exception? lastEx = null;
    while (DateTime.UtcNow < deadline)
    {
        try
        {
            await EngineSchemaSeeder.SeedAsync(DatabaseEngine.SqlServer, connStr);
            return;
        }
        catch (Exception ex)
        {
            lastEx = ex;
            await Task.Delay(1000);
        }
    }
    throw lastEx ?? new TimeoutException("SQL Server container did not become ready for seeding.");
}
