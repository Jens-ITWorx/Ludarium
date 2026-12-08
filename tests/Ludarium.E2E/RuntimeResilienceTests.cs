using Ludarium.Api;
using Ludarium.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;

namespace Ludarium.E2E;

public sealed class RuntimeResilienceTests
{
    private const string ValidToken = "0123456789abcdef0123456789abcdef-runtime";
    private const string ValidConnection = "Host=127.0.0.1;Database=ludarium;Username=ludarium;Password=synthetic";

    [Fact]
    public void AValidProductionConfigurationPassesWithoutTouchingTheDatabase()
    {
        // Host 127.0.0.1 has no database in the test process; validation must not try to connect.
        Assert.Empty(StartupConfiguration.Validate(Configuration(ValidConnection, ValidToken), isDevelopment: false));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("short")]
    [InlineData("change-me-to-a-longer-placeholder-token")]
    public void ProductionRejectsAWeakAdminTokenWithoutEchoingIt(string? token)
    {
        var errors = StartupConfiguration.Validate(Configuration(ValidConnection, token), isDevelopment: false);

        Assert.Equal([StartupConfiguration.UnacceptableAdminToken], errors);
        if (!string.IsNullOrEmpty(token))
            Assert.DoesNotContain(errors, error => error.Contains(token, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(null, StartupConfiguration.MissingConnectionString)]
    [InlineData("  ", StartupConfiguration.MissingConnectionString)]
    [InlineData("Database=ludarium;Username=ludarium", StartupConfiguration.InvalidConnectionString)]
    [InlineData("Not a connection string", StartupConfiguration.InvalidConnectionString)]
    [InlineData("Host=127.0.0.1;Port=not-a-number", StartupConfiguration.InvalidConnectionString)]
    public void ProductionRejectsAMissingOrMalformedConnectionString(string? connection, string expected)
    {
        Assert.Equal([expected], StartupConfiguration.Validate(Configuration(connection, ValidToken), isDevelopment: false));
    }

    [Fact]
    public void ProductionRefusesADataRootInsideTheSourceCheckout()
    {
        var data = Path.Combine(Path.GetTempPath(), "ludarium-data-root", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(data);
        try
        {
            var configuration = Configuration(ValidConnection, ValidToken);
            Assert.Empty(StartupConfiguration.Validate(configuration, isDevelopment: false, data));

            File.WriteAllText(Path.Combine(data, StartupConfiguration.SourceCheckoutMarker), "marker");
            Assert.Equal([StartupConfiguration.DataRootInsideSource], StartupConfiguration.Validate(configuration, isDevelopment: false, data));
            // A developer running from the checkout is not refused.
            Assert.Empty(StartupConfiguration.Validate(configuration, isDevelopment: true, data));
        }
        finally { Directory.Delete(data, recursive: true); }
    }

    [Fact]
    public void TheRepositoryCommitsTheSourceCheckoutMarker()
    {
        var root = AppContext.BaseDirectory;
        while (root is not null && !File.Exists(Path.Combine(root, "Ludarium.slnx"))) root = Path.GetDirectoryName(root);
        Assert.NotNull(root);
        Assert.True(File.Exists(Path.Combine(root, "deploy", "data", "app", StartupConfiguration.SourceCheckoutMarker)));
    }

    [Fact]
    public void DevelopmentFallsBackToTheLocalDatabaseAndSkipsTheTokenPolicy()
    {
        var configuration = Configuration(null, null);

        Assert.Empty(StartupConfiguration.Validate(configuration, isDevelopment: true));
        Assert.StartsWith("Host=localhost", StartupConfiguration.ResolveConnectionString(configuration, isDevelopment: true), StringComparison.Ordinal);
    }

    [Fact]
    public void EveryProblemIsReportedAtOnceAndTheValidationSwitchNeverReachesTheHost()
    {
        Assert.Equal(2, StartupConfiguration.Validate(Configuration(null, null), isDevelopment: false).Count);
        Assert.True(StartupConfiguration.IsValidationRequest(["--validate-config"]));
        Assert.False(StartupConfiguration.IsValidationRequest(["--urls", "http://0.0.0.0:8734"]));
        Assert.Equal(["--urls", "x"], StartupConfiguration.HostArguments(["--validate-config", "--urls", "x"]));
        Assert.Equal(78, StartupConfiguration.ConfigurationErrorExitCode);
    }

    [Theory]
    [InlineData(28, null, true)]
    [InlineData(27, null, true)]
    [InlineData(26, null, false)]
    [InlineData(0, null, false)]
    [InlineData(29, null, false)]
    [InlineData(29, 28, true)]
    [InlineData(29, 27, true)]
    [InlineData(29, 29, false)]
    [InlineData(30, 29, false)]
    public void ReadinessAcceptsCompatibleSchemasSoARollbackDoesNotHang(int applied, int? recordedMinimum, bool ready)
    {
        Assert.Equal(ready, new SchemaCompatibilityState(applied, recordedMinimum).IsReadyFor(currentVersion: 28, minimumCompatibleVersion: 27));
    }

    [Fact]
    public void TheDeclaredCompatibilityWindowIsCoherent()
    {
        Assert.InRange(PostgresStore.MinimumCompatibleSchemaVersion, 1, PostgresStore.CurrentSchemaVersion);
        Assert.True(new SchemaCompatibilityState(PostgresStore.CurrentSchemaVersion, null).IsReady);
    }

    [Theory]
    [InlineData("GET", "/health/ready", 200, true)]
    [InlineData("GET", "/health/live", 200, true)]
    [InlineData("GET", "/api/v1/system/status", 200, true)]
    [InlineData("GET", "/api/v1/system/playability", 200, true)]
    [InlineData("GET", "/api/v1/scans", 200, true)]
    [InlineData("GET", "/api/v1/scans/00000000-0000-0000-0000-000000000001", 200, true)]
    [InlineData("GET", "/api/v1/jobs", 200, true)]
    [InlineData("GET", "/health/ready", 503, false)]
    [InlineData("GET", "/api/v1/system/status", 401, false)]
    [InlineData("POST", "/api/v1/scans", 202, false)]
    [InlineData("GET", "/api/v1/system/capabilities", 200, false)]
    [InlineData("GET", "/api/v1/scans-archive", 200, false)]
    [InlineData("GET", "/api/v1/games", 200, false)]
    public void OnlySuccessfulRoutinePollsAreDemotedToDebug(string method, string path, int status, bool routine)
    {
        Assert.Equal(routine, RequestLogPolicy.IsRoutinePoll(method, new PathString(path), status));
    }

    [Fact]
    public void TheAppDataProbeDetectsAWritableDirectoryAndLeavesNothingBehind()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"ludarium-ready-{Guid.NewGuid():N}");
        try
        {
            var probe = new AppDataWriteProbe(directory);
            Assert.True(probe.IsWritable());
            Assert.True(probe.IsWritable());
            Assert.Empty(Directory.EnumerateFileSystemEntries(directory));
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void TheAppDataProbeFailsWhenTheDirectoryCannotBeCreated()
    {
        var blocker = Path.Combine(Path.GetTempPath(), $"ludarium-ready-file-{Guid.NewGuid():N}");
        File.WriteAllText(blocker, "not a directory");
        try
        {
            Assert.False(new AppDataWriteProbe(Path.Combine(blocker, "data")).IsWritable());
        }
        finally
        {
            File.Delete(blocker);
        }
    }

    private static IConfiguration Configuration(string? connection, string? token)
    {
        var values = new Dictionary<string, string?>();
        if (connection is not null) values["ConnectionStrings:Ludarium"] = connection;
        if (token is not null) values["LUDARIUM_ADMIN_TOKEN"] = token;
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }
}
