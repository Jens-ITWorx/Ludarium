namespace Ludarium.Infrastructure;

/// <summary>
/// The applied database schema version and, when the newest code that migrated the database recorded
/// one, the oldest schema version whose code may still run against it.
/// </summary>
public sealed record SchemaCompatibilityState(int AppliedVersion, int? RecordedMinimumCompatibleVersion)
{
    /// <summary>
    /// Readiness for code built for <paramref name="currentVersion"/>. A database between the code's
    /// minimum compatible version and its current version is served as-is. A newer database is served
    /// only when the code that migrated it declared that this code's schema is still compatible, so a
    /// rollback after an additive migration becomes ready while one after a breaking migration does not.
    /// </summary>
    public bool IsReadyFor(int currentVersion, int minimumCompatibleVersion) =>
        AppliedVersion >= minimumCompatibleVersion && AppliedVersion <= currentVersion ||
        AppliedVersion > currentVersion && RecordedMinimumCompatibleVersion is { } minimum && minimum <= currentVersion;

    public bool IsReady => IsReadyFor(PostgresStore.CurrentSchemaVersion, PostgresStore.MinimumCompatibleSchemaVersion);
}
