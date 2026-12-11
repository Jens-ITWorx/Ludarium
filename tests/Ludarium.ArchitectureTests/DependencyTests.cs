using Ludarium.Application;
using Ludarium.Domain;

namespace Ludarium.ArchitectureTests;

public sealed class DependencyTests
{
    [Fact]
    public void DomainHasNoInfrastructureDependencies()
    {
        var references = typeof(LibraryRoot).Assembly.GetReferencedAssemblies().Select(x => x.Name).ToArray();
        Assert.DoesNotContain(references, x => x is not null && (x.StartsWith("Npgsql", StringComparison.Ordinal) || x.StartsWith("Microsoft.AspNetCore", StringComparison.Ordinal)));
    }

    [Fact]
    public void ApplicationDoesNotReferenceInfrastructure()
    {
        var references = typeof(IScanCoordinator).Assembly.GetReferencedAssemblies().Select(x => x.Name).ToArray();
        Assert.DoesNotContain("Ludarium.Infrastructure", references);
    }

    [Fact]
    public void ContainerSupervisorAndHealthProbeFailClosedOnDatabaseLoss()
    {
        var root = FindRepositoryRoot();
        var entrypoint = File.ReadAllText(Path.Combine(root, "deploy", "ludarium-entrypoint.sh"));
        var healthProbe = File.ReadAllText(Path.Combine(root, "src", "Ludarium.HealthCheck", "Program.cs"));

        Assert.Contains("wait -n \"$postgres_pid\" \"$app_pid\"", entrypoint, StringComparison.Ordinal);
        Assert.Contains("PostgreSQL exited unexpectedly", entrypoint, StringComparison.Ordinal);
        Assert.Contains("terminate_children", entrypoint, StringComparison.Ordinal);
        Assert.Contains("/health/ready", healthProbe, StringComparison.Ordinal);
        Assert.DoesNotContain("/health/live", healthProbe, StringComparison.Ordinal);
    }

    [Fact]
    public void ContainerSupervisorStopsTheApiBeforeAFastPostgresShutdown()
    {
        var root = FindRepositoryRoot();
        var entrypoint = File.ReadAllText(Path.Combine(root, "deploy", "ludarium-entrypoint.sh")).ReplaceLineEndings("\n");
        var compose = File.ReadAllText(Path.Combine(root, "deploy", "compose.yml"));
        var program = File.ReadAllText(Path.Combine(root, "src", "Ludarium.Api", "Program.cs"));

        var terminate = Function(entrypoint, "terminate_children");
        Assert.True(terminate.IndexOf("stop_app", StringComparison.Ordinal) < terminate.IndexOf("stop_postgres", StringComparison.Ordinal),
            "The API must stop before PostgreSQL so its connections close first.");
        Assert.Contains("readonly api_stop_seconds=25", entrypoint, StringComparison.Ordinal);
        Assert.Contains("readonly postgres_stop_seconds=30", entrypoint, StringComparison.Ordinal);
        // SIGINT is PostgreSQL's fast shutdown. SIGTERM (smart) waits for pooled connections and was
        // followed by a SIGKILL that left the cluster "not properly shut down".
        var postgresStop = Function(entrypoint, "stop_postgres");
        Assert.Contains("kill -INT \"$postgres_pid\"", postgresStop, StringComparison.Ordinal);
        Assert.DoesNotContain("kill -TERM \"$postgres_pid\"", entrypoint, StringComparison.Ordinal);
        Assert.True(postgresStop.IndexOf("kill -INT", StringComparison.Ordinal) < postgresStop.IndexOf("kill -KILL", StringComparison.Ordinal));
        // A stop request during startup must not fall through into starting the API.
        Assert.Contains("exit 0", Function(entrypoint, "shutdown"), StringComparison.Ordinal);

        // The orchestrator must wait longer than API stop + fast stop + immediate stop.
        Assert.Contains("stop_grace_period: 90s", compose, StringComparison.Ordinal);
        foreach (var template in new[] { Path.Combine(root, "deploy", "unraid", "my-Ludarium.xml"), Path.Combine(root, "deploy", "ludarium-unraid.xml") })
            Assert.Contains("--stop-timeout=90", File.ReadAllText(template), StringComparison.Ordinal);
        Assert.Contains("ShutdownTimeout = TimeSpan.FromSeconds(20)", program, StringComparison.Ordinal);
    }

    [Fact]
    public void ContainerSupervisorValidatesConfigurationBeforeStartingPostgres()
    {
        var entrypoint = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "deploy", "ludarium-entrypoint.sh"));

        var validation = entrypoint.IndexOf("/app/Ludarium.Api.dll --validate-config", StringComparison.Ordinal);
        var postgresStart = entrypoint.IndexOf("/usr/local/bin/docker-entrypoint.sh postgres", StringComparison.Ordinal);
        Assert.True(validation >= 0 && postgresStart > validation, "Configuration must be validated before PostgreSQL starts.");
        Assert.Contains("exit 78", entrypoint[validation..postgresStart], StringComparison.Ordinal);
    }

    [Fact]
    public void EmbeddedPostgresIsReachableOnlyFromInsideTheContainer()
    {
        var entrypoint = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "deploy", "ludarium-entrypoint.sh")).ReplaceLineEndings("\n");

        Assert.Contains("-c listen_addresses=127.0.0.1", entrypoint, StringComparison.Ordinal);
        Assert.Contains("docker-entrypoint.sh postgres \"${postgres_settings[@]}\"", entrypoint, StringComparison.Ordinal);
        var hba = Function(entrypoint, "enforce_local_only_hba");
        var rules = hba.Split('\n').Where(line => line.TrimStart().StartsWith("printf '", StringComparison.Ordinal) &&
            (line.Contains("'local ", StringComparison.Ordinal) || line.Contains("'host ", StringComparison.Ordinal))).ToArray();
        Assert.NotEmpty(rules);
        // Every host rule names a loopback address; the inherited `host all all all` rule is gone.
        Assert.All(rules.Where(rule => rule.Contains("'host ", StringComparison.Ordinal)), rule =>
            Assert.True(rule.Contains("127.0.0.1/32", StringComparison.Ordinal) || rule.Contains("::1/128", StringComparison.Ordinal), rule));
        Assert.DoesNotContain("0.0.0.0/0", hba, StringComparison.Ordinal);
        Assert.DoesNotContain("samenet", hba, StringComparison.Ordinal);
        Assert.Contains("mv -f \"$candidate\" \"$hba\"", hba, StringComparison.Ordinal);
        // Enforced before the server starts and again after a first-start initdb, followed by a reload.
        var postgresStart = entrypoint.IndexOf("/usr/local/bin/docker-entrypoint.sh postgres", StringComparison.Ordinal);
        Assert.True(entrypoint.IndexOf("enforce_local_only_hba >/dev/null", StringComparison.Ordinal) < postgresStart);
        var afterStart = entrypoint[postgresStart..];
        Assert.Contains("\"$(enforce_local_only_hba)\" == \"changed\"", afterStart, StringComparison.Ordinal);
        Assert.Contains("kill -HUP \"$postgres_pid\"", afterStart, StringComparison.Ordinal);
    }

    [Fact]
    public void EmbeddedPostgresIsSizedForASharedHostAboveTheApiPool()
    {
        var root = FindRepositoryRoot();
        var entrypoint = File.ReadAllText(Path.Combine(root, "deploy", "ludarium-entrypoint.sh"));
        var injection = File.ReadAllText(Path.Combine(root, "src", "Ludarium.Infrastructure", "DependencyInjection.cs"));

        foreach (var setting in new[] { "shared_buffers=256MB", "work_mem=8MB", "log_min_duration_statement=1000", "log_autovacuum_min_duration=1000" })
            Assert.Contains($"-c {setting}", entrypoint, StringComparison.Ordinal);
        var maxConnections = int.Parse(System.Text.RegularExpressions.Regex.Match(entrypoint, @"-c max_connections=(\d+)").Groups[1].Value,
            System.Globalization.CultureInfo.InvariantCulture);
        var maxPool = int.Parse(System.Text.RegularExpressions.Regex.Match(injection, @"MaxPoolSize = (\d+)").Groups[1].Value,
            System.Globalization.CultureInfo.InvariantCulture);
        // Headroom for operator sessions, pg_dump during promotion backups and superuser reserved slots.
        Assert.True(maxPool + 10 <= maxConnections, $"Npgsql MaxPoolSize {maxPool} must stay well below max_connections {maxConnections}.");
        // Each idle connection is a PostgreSQL process with its own memory. Fifty were kept open at
        // rest on production; the pool now returns idle ones after a minute instead of five.
        Assert.True(maxPool <= 32, $"Npgsql MaxPoolSize {maxPool} keeps more PostgreSQL processes than the workload needs.");
        Assert.Matches(@"ConnectionIdleLifetime = (?:[1-5]\d|60),", injection);
    }

    [Theory]
    [InlineData("compose.yml", "/library/games")]
    [InlineData("compose.yml", "/library/ps4")]
    [InlineData("compose.yml", "/library/ps5")]
    [InlineData("compose.switch.yml", "/games")]
    [InlineData("compose.sidecars.yml", "/games")]
    [InlineData("compose.sidecars.yml", "/games/gamecube")]
    [InlineData("compose.sidecars.yml", "/games/wii")]
    public void LibraryBindMountsRequireExistingReadOnlySources(string file, string target)
    {
        var compose = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "deploy", file)).ReplaceLineEndings("\n");
        Assert.Contains($"target: {target}\n        read_only: true\n        bind:\n          create_host_path: false", compose, StringComparison.Ordinal);
    }

    [Fact]
    public void ComposeGovernsLudariumResourcesOnASharedHost()
    {
        var compose = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "deploy", "compose.yml")).ReplaceLineEndings("\n");

        foreach (var expected in new[]
                 {
                     "    mem_limit: 3g\n", "    cpus: 2\n", "    pids_limit: 512\n", "    shm_size: 256m\n",
                     "      driver: json-file\n", "        max-size: 10m\n", "        max-file: \"5\"\n",
                 })
            Assert.Contains(expected, compose, StringComparison.Ordinal);
    }

    [Fact]
    public void ImageReleaseIdentityIsDeclaredAfterEveryCacheableLayer()
    {
        var root = FindRepositoryRoot();
        foreach (var name in new[] { "Dockerfile", "Dockerfile.unraid" })
        {
            var dockerfile = File.ReadAllText(Path.Combine(root, name)).ReplaceLineEndings("\n");
            var finalStage = dockerfile[LastStageStart(dockerfile)..];
            var revisionArg = finalStage.IndexOf("ARG LUDARIUM_SOURCE_REVISION", StringComparison.Ordinal);
            Assert.True(revisionArg >= 0, $"{name} must declare the source revision in its final stage.");
            // Nothing that builds a layer may follow the per-commit identity, or every commit (even a
            // documentation change) would rebuild the patched apt layer and publish a new image.
            var trailer = finalStage[revisionArg..];
            foreach (var instruction in new[] { "\nRUN ", "\nCOPY ", "\nADD " })
                Assert.DoesNotContain(instruction, trailer, StringComparison.Ordinal);
            Assert.Contains("LABEL org.opencontainers.image.revision=\"${LUDARIUM_SOURCE_REVISION}\"", trailer, StringComparison.Ordinal);
            Assert.Contains("LABEL org.opencontainers.image.version=\"${LUDARIUM_RELEASE_VERSION}\"", trailer, StringComparison.Ordinal);
            Assert.Contains("--timeout=10s", finalStage, StringComparison.Ordinal);
            Assert.Contains("--start-interval=5s", finalStage, StringComparison.Ordinal);
        }
        var unraid = File.ReadAllText(Path.Combine(root, "Dockerfile.unraid"));
        Assert.Contains("apt-get upgrade -y", unraid, StringComparison.Ordinal);
        Assert.Contains("--start-period=300s", unraid, StringComparison.Ordinal);
    }

    private static string Function(string script, string name)
    {
        var start = script.IndexOf($"\n{name}() {{\n", StringComparison.Ordinal);
        Assert.True(start >= 0, $"The shell function {name} must be present.");
        var end = script.IndexOf("\n}\n", start, StringComparison.Ordinal);
        return script[start..end];
    }

    [Fact]
    public void ProductionImagesDoNotWatchConfigurationFiles()
    {
        // The shared Unraid host exhausts its per-user inotify instances (limit 128). A host that
        // watches appsettings files then fails in WebApplication.CreateBuilder before it can start,
        // and the controller's rollback image would fail the same way. Configuration never changes
        // at runtime, so file watching is disabled for every .NET process in the images.
        var root = FindRepositoryRoot();
        foreach (var name in new[] { "Dockerfile", "Dockerfile.unraid" })
            Assert.Contains("DOTNET_hostBuilder__reloadConfigOnChange=false", File.ReadAllText(Path.Combine(root, name)), StringComparison.Ordinal);
    }

    [Fact]
    public void ProductionImagesConfineLibrariesAndRefuseRootIdentities()
    {
        var root = FindRepositoryRoot();
        foreach (var name in new[] { "Dockerfile", "Dockerfile.unraid" })
            Assert.Contains("LUDARIUM_LIBRARY_ROOT=/library", File.ReadAllText(Path.Combine(root, name)), StringComparison.Ordinal);
        var entrypoint = File.ReadAllText(Path.Combine(root, "deploy", "ludarium-entrypoint.sh"));
        Assert.Contains("must be a numeric, non-root id", entrypoint, StringComparison.Ordinal);
        // The identity check precedes the configuration validation and PostgreSQL start.
        Assert.True(entrypoint.IndexOf("non-root id", StringComparison.Ordinal) < entrypoint.IndexOf("--validate-config", StringComparison.Ordinal));
    }

    [Fact]
    public void UnraidImageUsesPatchedUnifiedNobleRuntimeBaseline()
    {
        var root = FindRepositoryRoot();
        var dockerfile = File.ReadAllText(Path.Combine(root, "Dockerfile.unraid"));
        var entrypoint = File.ReadAllText(Path.Combine(root, "deploy", "ludarium-entrypoint.sh"));
        var collationRepair = File.ReadAllText(Path.Combine(root, "deploy", "repair-postgres-collation.sh"));

        Assert.Contains("FROM postgres:16.15-bookworm@sha256:60f4761b9035e0b8d5218f701a8c3382f641bf12b1604822574cf5be3baeb537 AS postgres-entrypoint", dockerfile, StringComparison.Ordinal);
        Assert.Contains("FROM mcr.microsoft.com/dotnet/aspnet:10.0.15-noble@sha256:bfd912c83295ce66d4b706ebb8541b9f14259b0e76fbb88b2751f58ce2399d2e AS final", dockerfile, StringComparison.Ordinal);
        Assert.Contains("ARG DEBIAN_FRONTEND=noninteractive", dockerfile, StringComparison.Ordinal);
        Assert.Contains("LANG=C.UTF-8", dockerfile, StringComparison.Ordinal);
        Assert.Contains("LC_ALL=C.UTF-8", dockerfile, StringComparison.Ordinal);
        Assert.Contains("POSTGRES_PACKAGE_VERSION=16.15-0ubuntu0.24.04.1", dockerfile, StringComparison.Ordinal);
        Assert.Contains("GOSU_PACKAGE_VERSION=1.17-1ubuntu0.24.04.3", dockerfile, StringComparison.Ordinal);
        Assert.Contains("LOCALES_PACKAGE_VERSION=2.39-0ubuntu8.12", dockerfile, StringComparison.Ordinal);
        Assert.Contains("locale-gen en_US.UTF-8", dockerfile, StringComparison.Ordinal);
        Assert.Contains("locale -a | grep -Fx 'en_US.utf8'", dockerfile, StringComparison.Ordinal);
        Assert.Contains("COPY --from=postgres-entrypoint /usr/local/bin/docker-entrypoint.sh", dockerfile, StringComparison.Ordinal);
        Assert.Contains("COPY --chmod=755 deploy/repair-postgres-collation.sh", dockerfile, StringComparison.Ordinal);
        Assert.Contains("mkdir -p \"$PGDATA\" /docker-entrypoint-initdb.d", dockerfile, StringComparison.Ordinal);
        Assert.DoesNotContain("postgres:16.14-alpine", dockerfile, StringComparison.Ordinal);
        Assert.DoesNotContain("FROM postgres:16.15-bookworm AS final", dockerfile, StringComparison.Ordinal);
        Assert.DoesNotContain("apk add", dockerfile[LastStageStart(dockerfile)..], StringComparison.Ordinal);
        Assert.Contains("gosu \"${PUID:-1654}:${PGID:-1654}\"", entrypoint, StringComparison.Ordinal);
        Assert.Contains("/usr/local/bin/repair-postgres-collation.sh", entrypoint, StringComparison.Ordinal);
        Assert.DoesNotContain("su-exec", entrypoint, StringComparison.Ordinal);
        Assert.Contains("REINDEX DATABASE", collationRepair, StringComparison.Ordinal);
        Assert.Contains("REFRESH COLLATION VERSION", collationRepair, StringComparison.Ordinal);
        Assert.Contains("pg_database_collation_actual_version(oid)", collationRepair, StringComparison.Ordinal);
        Assert.Contains("datcollversion is null", collationRepair, StringComparison.Ordinal);
        Assert.Contains("semantic_variants", collationRepair, StringComparison.Ordinal);
        Assert.Contains("contains_custom", collationRepair, StringComparison.Ordinal);
        Assert.Contains("refusing automatic data changes", collationRepair, StringComparison.Ordinal);
        Assert.Contains("^[A-Za-z_][A-Za-z0-9_]*$", collationRepair, StringComparison.Ordinal);
    }

    [Fact]
    public void ProductionImagesSharePinnedPlayJsProvenance()
    {
        var root = FindRepositoryRoot();
        var dockerfile = PlayJsStage(File.ReadAllText(Path.Combine(root, "Dockerfile")));
        var unraidDockerfile = PlayJsStage(File.ReadAllText(Path.Combine(root, "Dockerfile.unraid")));
        var managedGate = File.ReadAllText(Path.Combine(root, "deploy", "run-managed-validation.sh"));
        var qualificationGate = File.ReadAllText(Path.Combine(root, "deploy", "run-playjs-qualification.sh"));

        // Runtime bytes and licence come from the one pinned source checkout; the toolchain is covered by
        // PlayJsSupplyChainTests. Provenance records the built hashes instead of a mutable CDN pin.
        Assert.Equal(dockerfile, unraidDockerfile);
        Assert.Contains("runtime_source=https://github.com/jpd002/Play-", dockerfile, StringComparison.Ordinal);
        Assert.Contains("cp License.txt /playjs/LICENSE.txt", dockerfile, StringComparison.Ordinal);
        Assert.Contains("Play.js.sha256=$(sha256sum /playjs/Play.js", dockerfile, StringComparison.Ordinal);
        Assert.Contains("Play.wasm.sha256=$(sha256sum /playjs/Play.wasm", dockerfile, StringComparison.Ordinal);
        Assert.Contains("/playjs/PROVENANCE.txt", dockerfile, StringComparison.Ordinal);
        Assert.DoesNotContain("playjs.purei.org", dockerfile, StringComparison.Ordinal);
        Assert.DoesNotContain("raw.githubusercontent.com/jpd002", dockerfile, StringComparison.Ordinal);

        Assert.Contains("sh deploy/run-playjs-qualification.sh", managedGate, StringComparison.Ordinal);
        Assert.Contains("6aea567889af50ead03e76249b5b669cac564735b3381f357416f28c38f69669", qualificationGate, StringComparison.Ordinal);
        Assert.Contains("live-browserplay-ps2.mjs", qualificationGate, StringComparison.Ordinal);
        Assert.Contains(":/library/ps2-fixture:ro", qualificationGate, StringComparison.Ordinal);
        Assert.Contains("BROWSERPLAY_BYTES=$expected_ps2_bytes", qualificationGate, StringComparison.Ordinal);
    }

    [Fact]
    public void ProductionImagesShareOfflineEmulatorJsPatch()
    {
        var root = FindRepositoryRoot();
        var standardImage = File.ReadAllText(Path.Combine(root, "Dockerfile"));
        var unraidImage = File.ReadAllText(Path.Combine(root, "Dockerfile.unraid"));
        var dockerfile = EmulatorJsStage(standardImage);
        var unraidDockerfile = EmulatorJsStage(unraidImage);
        var managedGate = File.ReadAllText(Path.Combine(root, "deploy", "run-managed-validation.sh"));
        var mainCompose = File.ReadAllText(Path.Combine(root, "deploy", "compose.yml"));
        var managedWorkflowPath = Path.Combine(root, ".gitea", "workflows", "managed-validation.yml");
        var deployWorkflowPath = Path.Combine(root, ".gitea", "workflows", "unraid-deploy.yml");
        var publicWorkflowPath = Path.Combine(root, ".gitea", "workflows", "public-validation.yml");
        var managedWorkflow = File.Exists(managedWorkflowPath) ? File.ReadAllText(managedWorkflowPath) : "";
        var deployWorkflow = File.Exists(deployWorkflowPath) ? File.ReadAllText(deployWorkflowPath) : "";
        var publicWorkflow = File.Exists(publicWorkflowPath) ? File.ReadAllText(publicWorkflowPath) : "";

        Assert.Equal(dockerfile, unraidDockerfile);
        Assert.Contains("EMULATORJS_VERSION=4.2.3", dockerfile, StringComparison.Ordinal);
        Assert.Contains("COPY .build-inputs/emulatorjs/ /tmp/emulatorjs-input/", dockerfile, StringComparison.Ordinal);
        Assert.Contains("s#https://cdn.emulatorjs.org/stable/data/version.json#/emulatorjs/data/version.json#g", dockerfile, StringComparison.Ordinal);
        Assert.Contains("/emulatorjs/LUDARIUM_PATCHES.txt", dockerfile, StringComparison.Ordinal);
        Assert.Contains("--dns 1.1.1.1 --dns 8.8.8.8", managedGate, StringComparison.Ordinal);
        Assert.Contains("07d451bc06fa3ad04ab30d9b94eb63ac34ad0babee52d60357b002bde8f3850b", managedGate, StringComparison.Ordinal);
        Assert.Contains("cleanup_build_inputs", managedGate, StringComparison.Ordinal);
        foreach (var workflow in new[] { managedWorkflow, deployWorkflow, publicWorkflow }.Where(x => x.Length > 0))
        {
            Assert.Contains("actions/setup-dotnet@67a3573c9a986a3f9c594539f4ab511d57bb3ce9", workflow, StringComparison.Ordinal);
            Assert.Contains("actions/setup-node@49933ea5288caeca8642d1e84afbd3f7d6820020", workflow, StringComparison.Ordinal);
        }
        if (managedWorkflow.Length > 0)
        {
            Assert.Contains("run-managed-validation.sh source", managedWorkflow, StringComparison.Ordinal);
            var manualJobStart = managedWorkflow.IndexOf("\n  manual:\n", StringComparison.Ordinal);
            Assert.True(manualJobStart >= 0);
            Assert.DoesNotContain("DOCKER_HOST:", managedWorkflow[..manualJobStart], StringComparison.Ordinal);
        }
        if (deployWorkflow.Length > 0)
        {
            Assert.Contains("DOCKER_HOST: tcp://172.17.0.1:2375", deployWorkflow, StringComparison.Ordinal);
            Assert.Contains("LUDARIUM_DOCKER_BUILD_NETWORK: host", deployWorkflow, StringComparison.Ordinal);
        }
        if (publicWorkflow.Length > 0)
        {
            Assert.Contains("run-managed-validation.sh source", publicWorkflow, StringComparison.Ordinal);
            Assert.DoesNotContain("DOCKER_HOST:", publicWorkflow, StringComparison.Ordinal);
        }
        foreach (var image in new[] { standardImage, unraidImage })
        {
            Assert.Contains("org.opencontainers.image.revision", image, StringComparison.Ordinal);
            Assert.Contains("org.opencontainers.image.version", image, StringComparison.Ordinal);
        }
        Assert.Contains("LUDARIUM_SOURCE_REVISION: ${GITEA_COMMIT_SHA:-local}", mainCompose, StringComparison.Ordinal);
        if (deployWorkflow.Length > 0)
        {
            var deployJobStart = deployWorkflow.IndexOf("\n  deploy:\n", StringComparison.Ordinal);
            Assert.True(deployJobStart >= 0);
            var deployJob = deployWorkflow[deployJobStart..];
            Assert.DoesNotContain("uses:", deployJob, StringComparison.Ordinal);
            Assert.DoesNotContain("< VERSION", deployJob, StringComparison.Ordinal);
            var runnerContract = deployJob.IndexOf("Validate deploy runner contract and exact revision", StringComparison.Ordinal);
            var deployBackup = deployJob.IndexOf("Create pre-promotion database backup", StringComparison.Ordinal);
            var deployPromote = deployJob.IndexOf("Deploy exact Gitea revision", StringComparison.Ordinal);
            Assert.True(runnerContract >= 0 && runnerContract < deployBackup && deployBackup < deployPromote);
            Assert.Contains("^[0-9a-f]{40}$", deployJob, StringComparison.Ordinal);
            Assert.Contains("promotion refused: GITHUB_SHA is not a 40-character", deployJob, StringComparison.Ordinal);
            Assert.Contains("promotion refused: unexpected repository", deployJob, StringComparison.Ordinal);
            Assert.Contains("command -v \"$tool\"", deployJob, StringComparison.Ordinal);
            Assert.Contains("promotion refused: the gitea-deploy-control controller is not running", deployJob, StringComparison.Ordinal);
            Assert.Contains("Create pre-promotion database backup", deployWorkflow, StringComparison.Ordinal);
            Assert.Contains("docker exec Ludarium pg_dump -U ludarium -Fc ludarium", deployWorkflow, StringComparison.Ordinal);
            Assert.Contains("docker exec -i Ludarium pg_restore --list", deployWorkflow, StringComparison.Ordinal);
            Assert.Contains("/mnt/user/appdata/ludarium/backups/pre-${GITHUB_SHA}", deployWorkflow, StringComparison.Ordinal);
            Assert.DoesNotContain("source/deploy/data/backups", deployJob, StringComparison.Ordinal);
            Assert.Contains("partial_path=\"${backup_path}.partial\"", deployWorkflow, StringComparison.Ordinal);
            Assert.Contains("promotion refused: the production database is not running", deployWorkflow, StringComparison.Ordinal);
            Assert.Contains("Verify exact live image identity and source policy", deployWorkflow, StringComparison.Ordinal);
            var revisionGate = deployJob.IndexOf("prepared_revision\" != \"$GITHUB_SHA", StringComparison.Ordinal);
            var versionRead = deployJob.IndexOf("/mnt/user/appdata/ludarium/source/VERSION", StringComparison.Ordinal);
            Assert.True(revisionGate >= 0 && versionRead > revisionGate);
            Assert.Contains("promotion refused: the synced VERSION is not a release identifier", deployJob, StringComparison.Ordinal);
            Assert.Contains("promotion refused: the pre-promotion backup did not survive", deployJob, StringComparison.Ordinal);
            Assert.Contains("test \"$actual_image\" = \"$expected_image\"", deployWorkflow, StringComparison.Ordinal);
            Assert.Contains("test \"$actual_revision\" = \"$GITHUB_SHA\"", deployWorkflow, StringComparison.Ordinal);
            Assert.Contains("test \"$actual_version\" = \"$release\"", deployWorkflow, StringComparison.Ordinal);
            Assert.Contains("restart-baseline", deployWorkflow, StringComparison.Ordinal);
            Assert.Contains("if [ \"$actual_id\" = \"$baseline_id\" ]", deployWorkflow, StringComparison.Ordinal);
            Assert.Contains("if [ \"$restart_count\" != \"$expected_restarts\" ]", deployWorkflow, StringComparison.Ordinal);
            Assert.Contains("test \"$readonly_root\" = \"true\"", deployWorkflow, StringComparison.Ordinal);
            Assert.Contains("test \"$no_new_privileges\" = '[\"no-new-privileges:true\"]'", deployWorkflow, StringComparison.Ordinal);
            Assert.Contains("test \"$cap_drop\" = '[\"ALL\"]'", deployWorkflow, StringComparison.Ordinal);
            Assert.Contains("test \"$cap_add\" = '[\"CAP_CHOWN\",\"CAP_DAC_OVERRIDE\",\"CAP_FOWNER\",\"CAP_KILL\",\"CAP_SETGID\",\"CAP_SETUID\"]'", deployWorkflow, StringComparison.Ordinal);
            Assert.Contains("for dest in /library/games /library/ps4 /library/ps5", deployWorkflow, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void SwitchControllerDiscoversTheActivePixelFluxDisplay()
    {
        var root = FindRepositoryRoot();
        var shared = File.ReadAllText(Path.Combine(root, "deploy", "ludarium_sidecar.py"));
        var compose = File.ReadAllText(Path.Combine(root, "deploy", "compose.switch.yml"));

        // The active display is read from the running emulator process; the socket scan is only a
        // bounded fallback. This lived in the Eden controller alone, which is exactly how the
        // Dolphin sidecar shipped without it.
        Assert.Contains("def desktop_display(process_name):", shared, StringComparison.Ordinal);
        Assert.Contains("/proc/{pid}/environ", shared, StringComparison.Ordinal);
        Assert.Contains("Path(\"/tmp/.X11-unix\").glob(\"X*\")", shared, StringComparison.Ordinal);
        Assert.Contains("\"DISPLAY\": desktop_display(process_name)", shared, StringComparison.Ordinal);
        Assert.DoesNotContain("\"DISPLAY\": \":0\"", shared, StringComparison.Ordinal);

        // Every sidecar must obtain its runtime environment from the shared module, never its own copy.
        foreach (var controller in new[] { "eden-controller.py", "dolphin-controller.py" })
        {
            var text = File.ReadAllText(Path.Combine(root, "deploy", controller));
            Assert.Contains("import ludarium_sidecar as sidecar", text, StringComparison.Ordinal);
            Assert.Contains("sidecar.EmulatorRuntime(", text, StringComparison.Ordinal);
            Assert.DoesNotContain("def desktop_display", text, StringComparison.Ordinal);
            Assert.DoesNotContain("subprocess.Popen", text, StringComparison.Ordinal);
        }
        foreach (var dockerfile in new[] { "Dockerfile.eden-controller", "Dockerfile.dolphin-controller" })
            Assert.Contains("deploy/ludarium_sidecar.py /opt/ludarium/ludarium_sidecar.py",
                File.ReadAllText(Path.Combine(root, dockerfile)), StringComparison.Ordinal);

        Assert.Contains("lscr.io/linuxserver/eden@sha256:f18ec24d55266daab9a440aba5fe3e9587494cf7a9aad63f93806efe4081be83",
            File.ReadAllText(Path.Combine(root, "Dockerfile.eden-controller")), StringComparison.Ordinal);
        // The deploy controller builds only the Ludarium image; a sidecar image is built separately
        // and production keeps running the one that exists. Compose names that image, not the newest
        // the Dockerfile can build, or every deploy fails on a missing image (as on 2026-11-15).
        Assert.Contains("ludarium/eden-controller:0.4.10-rc.1", compose, StringComparison.Ordinal);
        Assert.Contains("ludarium/eden-controller:0.4.10-rc.1", File.ReadAllText(Path.Combine(root, "deploy", "run-eden-security-gate.sh")), StringComparison.Ordinal);
    }

    [Fact]
    public void SwitchSidecarRunsEdenOnlyWhileATitleIsPlayed()
    {
        var root = FindRepositoryRoot();
        var dockerfile = File.ReadAllText(Path.Combine(root, "Dockerfile.eden-controller"));
        var init = File.ReadAllText(Path.Combine(root, "deploy", "eden-idle-desktop"));
        var audit = File.ReadAllText(Path.Combine(root, "deploy", "audit-eden-runtime.sh"));

        // The base image starts Eden's own front end with the desktop and restarts it when it exits.
        // That idle front end cost about 4 % of a core around the clock; the controller starts Eden
        // with the exact title instead, and stops it when the session ends.
        Assert.Contains("ENV RESTART_APP=false", dockerfile, StringComparison.Ordinal);
        Assert.Contains("COPY --chmod=755 deploy/eden-idle-desktop /custom-cont-init.d/", dockerfile, StringComparison.Ordinal);
        Assert.Contains(".config/labwc/autostart", init, StringComparison.Ordinal);
        Assert.Contains("qt-config.ini", init, StringComparison.Ordinal);
        Assert.DoesNotMatch(@"(?m)^\s*eden\b", init.Split("<<'AUTOSTART'")[1].Split("AUTOSTART\n")[0]);
        Assert.Contains("Eden runs between sessions", audit, StringComparison.Ordinal);
        Assert.DoesNotContain("for process in eden Xwayland", audit, StringComparison.Ordinal);
    }

    [Fact]
    public void SwitchSidecarRemovesUnusedPrivilegedToolingAndDeclaresHealth()
    {
        var root = FindRepositoryRoot();
        var dockerfile = File.ReadAllText(Path.Combine(root, "Dockerfile.eden-controller"));
        var compose = File.ReadAllText(Path.Combine(root, "deploy", "compose.switch.yml"));

        foreach (var package in new[]
                 {
                     "containerd.io", "docker-ce", "docker-ce-cli", "docker-compose-plugin",
                     "gcc", "g++", "make", "cmake", "git", "openssh-client", "cron", "curl", "perl"
                 })
            Assert.Contains(package, dockerfile, StringComparison.Ordinal);

        Assert.Contains("apt-get purge -y --auto-remove", dockerfile, StringComparison.Ordinal);
        Assert.Contains("contents.d/svc-cron", dockerfile, StringComparison.Ordinal);
        Assert.Contains("contents.d/svc-docker", dockerfile, StringComparison.Ordinal);
        // The sidecar keeps its own health check, but Ludarium only waits for it to start: Switch play
        // is optional and fails closed at runtime, so a slow sidecar must not keep the library offline.
        Assert.Contains("condition: service_started", compose, StringComparison.Ordinal);
        Assert.DoesNotContain("condition: service_healthy", compose, StringComparison.Ordinal);
        Assert.Contains("http://127.0.0.1:8765/health", compose, StringComparison.Ordinal);
        Assert.Contains("no-new-privileges:true", compose, StringComparison.Ordinal);
        Assert.DoesNotContain("/var/run/docker.sock", compose, StringComparison.Ordinal);

        var audit = File.ReadAllText(Path.Combine(root, "deploy", "audit-eden-runtime.sh"));
        Assert.Contains("/games is not mounted read-only", audit, StringComparison.Ordinal);
        Assert.Contains("nginx map directives are forbidden", audit, StringComparison.Ordinal);
        Assert.Contains("Xwayland TCP listening is enabled", audit, StringComparison.Ordinal);
        Assert.Contains("a runtime .netrc file is present", audit, StringComparison.Ordinal);
        Assert.Contains("a RIST media URL is present", audit, StringComparison.Ordinal);
        Assert.Contains("deploy/audit-eden-runtime.sh", dockerfile, StringComparison.Ordinal);
        Assert.Contains("eden-controller-0.4.10.openvex.json", dockerfile, StringComparison.Ordinal);

        var securityGate = File.ReadAllText(Path.Combine(root, "deploy", "run-eden-security-gate.sh"));
        Assert.Contains("grype-0.116.1", securityGate, StringComparison.Ordinal);
        Assert.Contains("--fail-on critical", securityGate, StringComparison.Ordinal);
        Assert.Contains("VEX does not account for every raw Critical match", securityGate, StringComparison.Ordinal);
        Assert.Contains("cmp -s \"$work/raw-ids\" \"$work/vex-ids\"", securityGate, StringComparison.Ordinal);
        Assert.Contains("/games false", securityGate, StringComparison.Ordinal);
        Assert.Contains("audit-eden-runtime.sh", securityGate, StringComparison.Ordinal);

        var attributes = File.ReadAllText(Path.Combine(root, ".gitattributes"));
        Assert.Contains("*.sh text eol=lf", attributes, StringComparison.Ordinal);
        Assert.Contains("Dockerfile.* text eol=lf", attributes, StringComparison.Ordinal);
    }

    [Fact]
    public void Switch2SidecarMirrorsEdenWithPinnedEglantineAndNvidiaUserSpace()
    {
        var root = FindRepositoryRoot();
        var dockerfile = File.ReadAllText(Path.Combine(root, "Dockerfile.eglantine-controller"));
        var controller = File.ReadAllText(Path.Combine(root, "deploy", "eglantine-controller.py"));
        var init = File.ReadAllText(Path.Combine(root, "deploy", "eglantine-idle-desktop")).Replace("\r\n", "\n");
        var audit = File.ReadAllText(Path.Combine(root, "deploy", "audit-eglantine-runtime.sh"));
        var gate = File.ReadAllText(Path.Combine(root, "deploy", "run-eglantine-security-gate.sh"));
        var compose = (File.ReadAllText(Path.Combine(root, "deploy", "compose.switch.yml")) +
            File.ReadAllText(Path.Combine(root, "deploy", "compose.sidecars.yml"))).Replace("\r\n", "\n");

        // The controller is the shared sidecar surface plus a driver guard, never its own copy (ADR 0099).
        Assert.Contains("import ludarium_sidecar as sidecar", controller, StringComparison.Ordinal);
        Assert.Contains("class EglantineRuntime(sidecar.EmulatorRuntime)", controller, StringComparison.Ordinal);
        Assert.DoesNotContain("def desktop_display", controller, StringComparison.Ordinal);
        Assert.DoesNotContain("subprocess.Popen", controller, StringComparison.Ordinal);
        Assert.Contains("[\"/usr/bin/eglantine\", \"-f\", \"-g\", str(target)]", controller, StringComparison.Ordinal);
        Assert.Contains("/proc/driver/nvidia/version", controller, StringComparison.Ordinal);
        Assert.Contains("/usr/share/ludarium/nvidia-driver-version", controller, StringComparison.Ordinal);
        Assert.Contains("rebuild the Switch 2 image", controller, StringComparison.Ordinal);

        // Same pinned desktop base and hardening as Eden. The base digest is matched by shape so an Eden
        // base update (which moves only Eden's files) does not break this test. Eglantine and the NVIDIA
        // user space are fetched in a separate stage and verified by SHA-256 before they reach the image.
        Assert.Matches(@"(?m)^FROM lscr\.io/linuxserver/eden@sha256:[0-9a-f]{64}$", dockerfile);
        Assert.Contains("FROM alpine:3.23@sha256:fd791d74b68913cbb027c6546007b3f0d3bc45125f797758156952bc2d6daf40 AS fetch", dockerfile, StringComparison.Ordinal);
        Assert.Contains("ARG EGLANTINE_VERSION=v0.1.0-rc4", dockerfile, StringComparison.Ordinal);
        Assert.Contains("ARG EGLANTINE_SHA256=8ca3db4ab34c0c6e1932928a77d06fbffa10c0e97a765ae1aaebc3273535095f", dockerfile, StringComparison.Ordinal);
        Assert.Contains("ARG NVIDIA_DRIVER_VERSION=575.64.05", dockerfile, StringComparison.Ordinal);
        Assert.Contains("ARG NVIDIA_DRIVER_SHA256=85f2b50f912261c1917a0b2cf7e1f9743affd008fdc0f209f4d5563f774d502d", dockerfile, StringComparison.Ordinal);
        Assert.Equal(2, dockerfile.Split("| sha256sum -c -").Length - 1);
        Assert.Contains("--no-kernel-modules", dockerfile, StringComparison.Ordinal);
        Assert.Contains("> /usr/share/ludarium/nvidia-driver-version", dockerfile, StringComparison.Ordinal);
        Assert.Contains("rm -f \"/usr/local/bin/$tool\"", dockerfile, StringComparison.Ordinal);
        foreach (var package in new[] { "containerd.io", "docker-ce", "gcc", "git", "openssh-client", "cron", "curl", "perl" })
            Assert.Contains(package, dockerfile, StringComparison.Ordinal);
        Assert.Contains("apt-get purge -y --auto-remove", dockerfile, StringComparison.Ordinal);
        Assert.Contains("deploy/ludarium_sidecar.py /opt/ludarium/ludarium_sidecar.py", dockerfile, StringComparison.Ordinal);
        Assert.Contains("ENV RESTART_APP=false", dockerfile, StringComparison.Ordinal);
        Assert.Contains("COPY --chmod=755 deploy/eglantine-idle-desktop /custom-cont-init.d/", dockerfile, StringComparison.Ordinal);
        Assert.Contains("deploy/audit-eglantine-runtime.sh", dockerfile, StringComparison.Ordinal);
        Assert.Contains("eglantine-controller-0.1.0.openvex.json", dockerfile, StringComparison.Ordinal);

        // Nothing idles between sessions, and an unconfigured desktop refuses to start without a password.
        Assert.Contains(".config/labwc/autostart", init, StringComparison.Ordinal);
        Assert.DoesNotMatch(@"(?m)^\s*(eden|eglantine)\b", init.Split("<<'AUTOSTART'")[1].Split("AUTOSTART\n")[0]);
        Assert.Contains("[ -z \"${PASSWORD:-}\" ]", init, StringComparison.Ordinal);
        Assert.Contains("Eglantine runs between sessions", audit, StringComparison.Ordinal);
        Assert.Contains("/games is not mounted read-only", audit, StringComparison.Ordinal);
        Assert.Contains("rebuild the Switch 2 image", audit, StringComparison.Ordinal);
        Assert.Contains("ludarium/eglantine-controller:0.1.0-rc.1", gate, StringComparison.Ordinal);
        Assert.Contains("--fail-on critical", gate, StringComparison.Ordinal);
        Assert.Contains("audit-eglantine-runtime.sh", gate, StringComparison.Ordinal);

        // Compose: optional (profile, no required variables), read-only library, NVIDIA runtime, the image
        // that is built by hand, and Ludarium does not wait for it.
        var service = compose.Split("\n  eden2:\n")[1].Split("\n  emulator-updater:")[0];
        Assert.Contains("profiles: [\"switch2\"]", service, StringComparison.Ordinal);
        Assert.Contains("container_name: ${SWITCH2_CONTAINER_NAME:-Ludarium-Switch2}", service, StringComparison.Ordinal);
        Assert.Contains("ludarium/eglantine-controller:0.1.0-rc.1", service, StringComparison.Ordinal);
        Assert.Contains("runtime: nvidia", service, StringComparison.Ordinal);
        Assert.Contains("NVIDIA_DRIVER_CAPABILITIES: all", service, StringComparison.Ordinal);
        Assert.Contains("target: /games\n        read_only: true", service, StringComparison.Ordinal);
        Assert.Contains("SUBFOLDER: /switch2-player/", service, StringComparison.Ordinal);
        Assert.Contains("SELKIES_COMMAND_ENABLED: \"false|locked\"", service, StringComparison.Ordinal);
        Assert.Contains("no-new-privileges:true", service, StringComparison.Ordinal);
        Assert.Contains("http://127.0.0.1:8765/health", service, StringComparison.Ordinal);
        Assert.DoesNotContain("/var/run/docker.sock", service, StringComparison.Ordinal);
        Assert.DoesNotMatch(@"\$\{SWITCH2_[A-Z0-9_]+:?\?", compose);
        Assert.DoesNotContain("eden2:\n        condition", compose, StringComparison.Ordinal);
        Assert.Contains("LUDARIUM_SWITCH2_PROXY_URL: https://eden2:3001/", compose, StringComparison.Ordinal);
        Assert.Contains("LUDARIUM_SWITCH2_CONTROL_URL: http://eden2:8765/", compose, StringComparison.Ordinal);
        Assert.Contains(":/app/switch2-keys:rw", compose, StringComparison.Ordinal);
    }

    [Fact]
    public void DolphinSidecarIsPinnedExactTitleControlledAndReadOnly()
    {
        var root = FindRepositoryRoot();
        var dockerfile = File.ReadAllText(Path.Combine(root, "Dockerfile.dolphin-controller"));
        var compose = File.ReadAllText(Path.Combine(root, "deploy", "compose.sidecars.yml"));
        var controller = File.ReadAllText(Path.Combine(root, "deploy", "dolphin-controller.py"));
        Assert.DoesNotContain("\n  dolphin:", File.ReadAllText(Path.Combine(root, "deploy", "compose.switch.yml")), StringComparison.Ordinal);
        // Dolphin rides in the production overlay under its own opt-in profile, on its own image tag,
        // and Ludarium never waits for its health (a slow sidecar must not keep the library offline).
        Assert.False(File.Exists(Path.Combine(root, "deploy", "compose.dolphin.yml")));
        Assert.Contains("profiles: [\"dolphin\"]", compose, StringComparison.Ordinal);
        Assert.Matches(@"ludarium/dolphin-controller:0\.1\.\d+-rc\.\d+", compose);
        Assert.DoesNotContain("condition: service_healthy", compose, StringComparison.Ordinal);

        Assert.Contains("dolphin:2609b-ls92@sha256:d6841abc52797ef6844ecbbd697a9c2c542ac9c7fe9fc9f62d6537adc0b87924", dockerfile, StringComparison.Ordinal);
        Assert.Contains("target: /games/gamecube\n        read_only: true", compose, StringComparison.Ordinal);
        Assert.Contains("target: /games/wii\n        read_only: true", compose, StringComparison.Ordinal);
        Assert.Contains("no-new-privileges:true", compose, StringComparison.Ordinal);
        Assert.DoesNotContain("/var/run/docker.sock", compose, StringComparison.Ordinal);
        var dolphinService = compose[compose.IndexOf("\n  dolphin:", StringComparison.Ordinal)..];
        Assert.DoesNotContain("/dev/dri:/dev/dri", dolphinService, StringComparison.Ordinal);
        Assert.Contains("mem_limit:", compose, StringComparison.Ordinal);
        Assert.Contains("SELKIES_COMMAND_ENABLED: \"false|locked\"", compose, StringComparison.Ordinal);
        Assert.Contains("LUDARIUM_DOLPHIN_FIXTURE_SHA256", File.ReadAllText(Path.Combine(root, "deploy", "compose.switch.yml")), StringComparison.Ordinal);
        Assert.Contains("extensions={\".iso\", \".gcm\", \".rvz\", \".gcz\", \".wbfs\", \".wia\"}", controller, StringComparison.Ordinal);
        Assert.Contains("platforms={\"gamecube\", \"wii\"}", controller, StringComparison.Ordinal);
        Assert.Contains("/usr/local/bin/dolphin-emu", controller, StringComparison.Ordinal);
        Assert.Contains("libcurl4t64", dockerfile, StringComparison.Ordinal);
        Assert.Contains("ldd /usr/local/bin/dolphin-emu", dockerfile, StringComparison.Ordinal);
        Assert.Contains("save-state", controller, StringComparison.Ordinal);
        Assert.Contains("load-state", controller, StringComparison.Ordinal);
    }

    [Fact]
    public void TheEmulatorUpdaterIsTheOnlyPartWithATokenAndReadsTheDeployedPins()
    {
        var root = FindRepositoryRoot();
        var compose = File.ReadAllText(Path.Combine(root, "deploy", "compose.sidecars.yml"));
        var switchCompose = File.ReadAllText(Path.Combine(root, "deploy", "compose.switch.yml"));
        var dockerfile = File.ReadAllText(Path.Combine(root, "Dockerfile.emulator-updater"));
        var updater = File.ReadAllText(Path.Combine(root, "deploy", "emulator_updater.py"));

        // ADR 0098: a pinned base, a non-root user, read-only source, and the token only in its own environment.
        Assert.Matches(@"(?m)^FROM alpine:[0-9.]+@sha256:[0-9a-f]{64}\r?$", dockerfile);
        Assert.Contains("USER 1654:1654", dockerfile, StringComparison.Ordinal);
        Assert.Contains("container_name: ${UPDATER_CONTAINER_NAME:-Ludarium-Updater}", compose, StringComparison.Ordinal);
        Assert.Matches(@"ludarium/emulator-updater:[0-9]+\.[0-9]+\.[0-9]+", compose);
        Assert.Contains("- ..:/source:ro", compose, StringComparison.Ordinal);
        Assert.Contains("read_only: true", compose, StringComparison.Ordinal); Assert.Contains("profiles: [\"updater\"]", compose, StringComparison.Ordinal);
        Assert.Contains("LUDARIUM_EMULATOR_UPDATES_ROOT: /app/data/emulator-updates", switchCompose, StringComparison.Ordinal);
        var ludarium = switchCompose[..switchCompose.IndexOf("  eden:", StringComparison.Ordinal)];
        Assert.DoesNotContain("GITEA_TOKEN", ludarium, StringComparison.Ordinal);
        // It merges nothing and never prints the token it holds.
        Assert.DoesNotContain("/merge", updater, StringComparison.Ordinal);
        Assert.Contains("redact(", updater, StringComparison.Ordinal);
    }

    [Fact]
    public void SidecarsRunAsTheirOwnProjectOnTheSharedNetwork()
    {
        var root = FindRepositoryRoot();
        var sidecars = File.ReadAllText(Path.Combine(root, "deploy", "compose.sidecars.yml")).Replace("\r\n", "\n");
        var switchCompose = File.ReadAllText(Path.Combine(root, "deploy", "compose.switch.yml")).Replace("\r\n", "\n");
        var script = File.ReadAllText(Path.Combine(root, "deploy", "sidecars-up.sh"));

        // ADR 0100: the controller cannot add containers to the Ludarium project, so the sidecars are a
        // separate project that the controller never sees, reached on one external network.
        foreach (var service in new[] { "eden2", "dolphin", "emulator-updater" })
        {
            Assert.Contains($"\n  {service}:\n", sidecars, StringComparison.Ordinal);
            Assert.DoesNotContain($"\n  {service}:\n", switchCompose, StringComparison.Ordinal);
        }
        Assert.Equal(3, sidecars.Split("    networks:\n      - sidecars\n").Length - 1);
        foreach (var document in new[] { sidecars, switchCompose })
        {
            Assert.Contains("name: ${LUDARIUM_SIDECAR_NETWORK:-ludarium-sidecars}", document, StringComparison.Ordinal);
            Assert.Contains("external: true", document, StringComparison.Ordinal);
        }
        Assert.DoesNotContain("depends_on", sidecars, StringComparison.Ordinal);
        Assert.Contains("-p ludarium-sidecars", script, StringComparison.Ordinal);
        Assert.Contains("SIDECAR_PROFILES", script, StringComparison.Ordinal);
        Assert.Contains("docker network create ludarium-sidecars", script, StringComparison.Ordinal);
    }

    [Fact]
    public void UnraidContainersExposeStableDockerManMetadata()
    {
        var root = FindRepositoryRoot();
        var mainCompose = File.ReadAllText(Path.Combine(root, "deploy", "compose.yml"));
        var switchCompose = File.ReadAllText(Path.Combine(root, "deploy", "compose.switch.yml"));
        var dolphinCompose = File.ReadAllText(Path.Combine(root, "deploy", "compose.sidecars.yml"));
        var template = File.ReadAllText(Path.Combine(root, "deploy", "unraid", "my-Ludarium.xml"));
        var legacyTemplate = File.ReadAllText(Path.Combine(root, "deploy", "ludarium-unraid.xml"));

        Assert.Contains("net.unraid.docker.webui: \"${LUDARIUM_PUBLIC_URL:-http://[IP]:[PORT:1230]/}\"", mainCompose, StringComparison.Ordinal);
        Assert.Contains("net.unraid.docker.webui: \"${SWITCH_PUBLIC_URL:-http://[IP]:[PORT:1262]/}\"", switchCompose, StringComparison.Ordinal);
        Assert.Contains("net.unraid.docker.webui: \"${DOLPHIN_PUBLIC_URL:-http://[IP]:[PORT:1265]/}\"", dolphinCompose, StringComparison.Ordinal);
        Assert.Contains("net.unraid.docker.webui: \"${SWITCH2_PUBLIC_URL:-http://[IP]:[PORT:1267]/}\"", dolphinCompose, StringComparison.Ordinal);
        Assert.Contains("net.unraid.docker.managed: \"dockerman\"", mainCompose, StringComparison.Ordinal);
        Assert.Contains("net.unraid.docker.managed: \"dockerman\"", switchCompose, StringComparison.Ordinal);
        Assert.Contains("net.unraid.docker.managed: \"dockerman\"", dolphinCompose, StringComparison.Ordinal);

        // DockerMan shows the shipped PNG; the former SVG path was never installed on the host.
        Assert.True(File.Exists(Path.Combine(root, "deploy", "unraid", "Ludarium-icon.png")));
        foreach (var document in new[] { mainCompose, switchCompose, dolphinCompose, template, legacyTemplate })
        {
            Assert.Contains("/boot/config/plugins/dockerMan/images/Ludarium-icon.png", document, StringComparison.Ordinal);
            Assert.DoesNotContain("Ludarium-icon.svg", document, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ReleaseEvidenceReadsTheSingleDeclaredSchemaVersion()
    {
        var root = FindRepositoryRoot();
        var gate = File.ReadAllText(Path.Combine(root, "deploy", "run-candidate-gate.sh"));
        var support = File.ReadAllText(Path.Combine(root, "src", "Ludarium.Infrastructure", "SupportBundleService.cs"));

        Assert.Contains("CurrentSchemaVersion", gate, StringComparison.Ordinal);
        Assert.Contains("candidate-schema${expected_schema}.dump", gate, StringComparison.Ordinal);
        Assert.Contains("restored_schema\" = \"$expected_schema", gate, StringComparison.Ordinal);
        Assert.DoesNotContain("candidate-schema23", gate, StringComparison.Ordinal);
        Assert.Contains("PostgresStore.CurrentSchemaVersion", support, StringComparison.Ordinal);
        Assert.DoesNotContain("schemaVersion = 23", support, StringComparison.Ordinal);
    }

    private static string PlayJsStage(string dockerfile)
    {
        const string startMarker = " AS playjs";
        const string endMarker = " AS n64wasm";
        var start = dockerfile.IndexOf(startMarker, StringComparison.Ordinal);
        var end = dockerfile.IndexOf(endMarker, start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, "The Play!.js image stage must be present.");
        return dockerfile[start..end].ReplaceLineEndings("\n");
    }

    private static string EmulatorJsStage(string dockerfile)
    {
        const string startMarker = " AS emulator";
        const string endMarker = " AS playjs";
        var start = dockerfile.IndexOf(startMarker, StringComparison.Ordinal);
        var end = dockerfile.IndexOf(endMarker, start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, "The EmulatorJS image stage must be present.");
        return dockerfile[start..end].ReplaceLineEndings("\n");
    }

    private static int LastStageStart(string dockerfile)
    {
        var start = dockerfile.LastIndexOf(" AS final", StringComparison.Ordinal);
        Assert.True(start >= 0, "The patched unified final stage must be present.");
        return start;
    }

    [Fact]
    public void EveryMappedBrowserCoreStaysInTheImage()
    {
        var dockerfile = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "Dockerfile"));
        var retention = dockerfile.Split('\n')
            .Single(line => line.Contains("/emulatorjs/data/cores", StringComparison.Ordinal) &&
                            line.Contains("-delete", StringComparison.Ordinal));

        // The image build deletes every core it does not name. A platform mapped to a core that was
        // not kept would fail at launch with no build-time signal.
        foreach (var core in BrowserPlayPolicy.RequiredCores)
            Assert.Contains($"! -name '{core}-*'", retention, StringComparison.Ordinal);

        // N64 runs on Ludarium's own N64Wasm player, so no EmulatorJS N64 core can ever be selected.
        Assert.DoesNotContain("mupen64plus_next", retention, StringComparison.Ordinal);
    }

    [Fact]
    public void EveryNativePlayerPlatformIsOutsideTheBrowserMatrix()
    {
        // A platform served by an isolated sidecar must never also claim a browser core: the game
        // detail page picks one player, and two owners would make that choice arbitrary.
        foreach (var platform in NativeRemotePlayerRegistry.Platforms)
            Assert.Null(BrowserPlayPolicy.GetPlatform(platform));
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Ludarium.slnx")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new DirectoryNotFoundException("The Ludarium repository root was not found.");
    }
}
