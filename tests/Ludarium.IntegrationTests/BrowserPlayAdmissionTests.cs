using Ludarium.Application;
using Ludarium.Domain;
using Ludarium.Infrastructure;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Ludarium.IntegrationTests;

public sealed class BrowserPlayAdmissionTests
{
    [Fact]
    public async Task ConcurrentServiceStartsNeverExceedConfiguredCapacity()
    {
        var gameId = Guid.NewGuid();
        var store = new ConcurrentMemoryPlayStore(new BrowserPlayCandidate(gameId, Guid.NewGuid(), "Synthetic",
            "nes", "roms/nes/synthetic.nes", 16, null, true));
        var service = new NativeBrowserPlayService(store, null!, null!, true, maximumConcurrentSessions: 2);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var attempts = Enumerable.Range(0, 8).Select(async _ =>
        {
            await start.Task;
            try
            {
                return await service.StartAsync(gameId, "concurrency-test", CancellationToken.None);
            }
            catch (ResourceConflictException exception) when (exception.Message.Contains("capacity",
                       StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
        }).ToArray();

        start.SetResult();
        var results = await Task.WhenAll(attempts);

        Assert.Equal(2, results.Count(result => result is not null));
        Assert.Equal(2, await store.CountActiveBrowserPlaySessionsAsync(DateTimeOffset.UtcNow,
            CancellationToken.None));
    }

    [Fact]
    [Trait("Category", "Container")]
    public async Task PostgreSqlAdmissionIsAtomicAcrossConcurrentCallers()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("LUDARIUM_RUN_CONTAINER_TESTS"), "1",
                StringComparison.Ordinal))
            return;

        await using var postgres = new PostgreSqlBuilder("postgres:16.15-bookworm")
            .WithDatabase("ludarium_browser_play_test")
            .WithUsername("ludarium")
            .WithPassword("synthetic-test-password")
            .Build();
        await postgres.StartAsync();
        await using var dataSource = NpgsqlDataSource.Create(postgres.GetConnectionString());
        var store = new PostgresStore(dataSource);
        await store.InitializeAsync(CancellationToken.None);

        var library = LibraryRoot.Create("Synthetic", Path.Combine(Path.GetTempPath(),
            $"ludarium-browser-admission-{Guid.NewGuid():N}"), LibraryKind.Rom) with
        { IsAvailable = true, IsReadOnly = true };
        await store.UpsertLibraryAsync(library, CancellationToken.None);
        var artifact = new Artifact(Guid.NewGuid(), library.Id, "roms/nes/synthetic.nes", 16,
            DateTimeOffset.UtcNow, ArtifactState.Present, MediaType.Rom, Confidence.Deterministic, null,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "iNES", "nes");
        await store.UpsertArtifactAsync(artifact, null, [], CancellationToken.None);
        var game = await store.CreateGameAsync($"Admission Fixture {Guid.NewGuid():N}", "integration-test",
            CancellationToken.None);
        var now = DateTimeOffset.UtcNow;

        var admissions = await Task.WhenAll(Enumerable.Range(0, 12).Select(index =>
            store.TrySaveBrowserPlaySessionAsync(new BrowserPlaySession(Guid.NewGuid(), game.Id, artifact.Id,
                    PlaySessionState.Ready, "nes", "Ludarium EmulatorJS", "fceumm", "/player.html",
                    new string((char)('a' + index), 64), now, now.AddMinutes(30)),
                2, "integration-test", CancellationToken.None)));

        Assert.Equal(2, admissions.Count(admitted => admitted));
        Assert.Equal(2, await store.CountActiveBrowserPlaySessionsAsync(now, CancellationToken.None));
    }

    private sealed class ConcurrentMemoryPlayStore(BrowserPlayCandidate candidate) : IBrowserPlayStore
    {
        private readonly Dictionary<Guid, BrowserPlaySession> sessions = [];
        private readonly object gate = new();

        public Task<BrowserPlayCandidate?> GetBrowserPlayCandidateAsync(Guid gameId,
            CancellationToken cancellationToken) =>
            Task.FromResult<BrowserPlayCandidate?>(candidate.GameId == gameId ? candidate : null);

        public Task<int> CountActiveBrowserPlaySessionsAsync(DateTimeOffset now,
            CancellationToken cancellationToken)
        {
            lock (gate)
                return Task.FromResult(sessions.Values.Count(session => session.ExpiresAt > now && session.State is
                    PlaySessionState.Starting or PlaySessionState.Ready or PlaySessionState.Active));
        }

        public Task SaveBrowserPlaySessionAsync(BrowserPlaySession session, string actor,
            CancellationToken cancellationToken)
        {
            lock (gate) sessions[session.Id] = session;
            return Task.CompletedTask;
        }

        public Task<BrowserPlaySession?> GetBrowserPlaySessionAsync(Guid sessionId,
            CancellationToken cancellationToken)
        {
            lock (gate) return Task.FromResult(sessions.GetValueOrDefault(sessionId));
        }

        public Task EndBrowserPlaySessionAsync(Guid sessionId, PlaySessionState state, string actor,
            string? errorCode, string? errorMessage, CancellationToken cancellationToken)
        {
            lock (gate)
                if (sessions.TryGetValue(sessionId, out var session))
                    sessions[sessionId] = session with
                    { State = state, ErrorCode = errorCode, ErrorMessage = errorMessage, EndedAt = DateTimeOffset.UtcNow };
            return Task.CompletedTask;
        }
    }
}
