using Ludarium.Application;
using Ludarium.Domain;
using Npgsql;

namespace Ludarium.Infrastructure;

/// <summary>The administrator's password hash and signed-in sessions (ADR 0093). Neither a password nor a session key is stored.</summary>
public sealed partial class PostgresStore : IAdminAuthStore
{
    public async Task<string?> GetAdminPasswordHashAsync(CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand("SELECT password_hash FROM admin_credentials WHERE id=1");
        return await command.ExecuteScalarAsync(ct) as string;
    }

    public async Task SetAdminPasswordAsync(string passwordHash, string actor, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await using (var save = new NpgsqlCommand(
            "INSERT INTO admin_credentials(id,password_hash,updated_at) VALUES(1,$1,$2) " +
            "ON CONFLICT(id) DO UPDATE SET password_hash=excluded.password_hash, updated_at=excluded.updated_at", connection, transaction))
        {
            Add(save, passwordHash, DateTimeOffset.UtcNow);
            await save.ExecuteNonQueryAsync(ct);
        }
        await using (var end = new NpgsqlCommand("DELETE FROM admin_sessions", connection, transaction))
            await end.ExecuteNonQueryAsync(ct);
        await InsertAdminAuthEventAsync(connection, transaction, "AdminPasswordSet", actor, ct);
        await transaction.CommitAsync(ct);
    }

    public async Task<bool> CreateAdminSessionAsync(AdminSession session, string passwordHash, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        // Expired rows have no other reader, so each sign-in sweeps them.
        await using (var sweep = new NpgsqlCommand("DELETE FROM admin_sessions WHERE expires_at <= $1", connection, transaction))
        {
            Add(sweep, session.CreatedAt);
            await sweep.ExecuteNonQueryAsync(ct);
        }
        // The row lock orders this against a password change, which updates the same row before it deletes the
        // sessions: either the change sees this session and ends it, or this insert sees the new hash and stores nothing.
        int stored;
        await using (var insert = new NpgsqlCommand(
            "INSERT INTO admin_sessions(id,token_hash,created_at,expires_at,remembered) " +
            "SELECT $1,$2,$3,$4,$5 FROM admin_credentials WHERE id=1 AND password_hash=$6 FOR SHARE", connection, transaction))
        {
            Add(insert, session.Id, session.TokenHash, session.CreatedAt, session.ExpiresAt, session.Remembered, passwordHash);
            stored = await insert.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
        return stored == 1;
    }

    public async Task<AdminSession?> FindAdminSessionAsync(string tokenHash, DateTimeOffset now, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand(
            "SELECT id,token_hash,created_at,expires_at,remembered FROM admin_sessions WHERE token_hash=$1 AND expires_at > $2");
        command.Parameters.AddWithValue(tokenHash);
        command.Parameters.AddWithValue(now);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadAdminSession(reader) : null;
    }

    public async Task<IReadOnlyList<AdminSession>> ListAdminSessionsAsync(DateTimeOffset now, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand(
            "SELECT id,token_hash,created_at,expires_at,remembered FROM admin_sessions WHERE expires_at > $1 ORDER BY created_at DESC");
        command.Parameters.AddWithValue(now);
        var sessions = new List<AdminSession>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) sessions.Add(ReadAdminSession(reader));
        return sessions;
    }

    public async Task<bool> DeleteAdminSessionAsync(string tokenHash, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand("DELETE FROM admin_sessions WHERE token_hash=$1");
        command.Parameters.AddWithValue(tokenHash);
        return await command.ExecuteNonQueryAsync(ct) > 0;
    }

    public async Task<int> DeleteAllAdminSessionsAsync(string actor, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        int ended;
        await using (var end = new NpgsqlCommand("DELETE FROM admin_sessions", connection, transaction))
            ended = await end.ExecuteNonQueryAsync(ct);
        await InsertAdminAuthEventAsync(connection, transaction, "AdminSessionsRevoked", actor, ct);
        await transaction.CommitAsync(ct);
        return ended;
    }

    public async Task RecordAdminAuthEventAsync(string action, string actor, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await InsertAdminAuthEventAsync(connection, null, action, actor, ct);
    }

    private static AdminSession ReadAdminSession(NpgsqlDataReader reader) => new(reader.GetGuid(0), reader.GetString(1),
        reader.GetFieldValue<DateTimeOffset>(2), reader.GetFieldValue<DateTimeOffset>(3), reader.GetBoolean(4));

    /// <summary>An audit event that names the action only: never a hash, a session key or a password.</summary>
    private static async Task InsertAdminAuthEventAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, string action,
        string actor, CancellationToken ct)
    {
        var audit = new AuditEvent(Guid.NewGuid(), actor, action, "Administrator", Guid.Empty, null, null, Guid.NewGuid(), DateTimeOffset.UtcNow);
        await using var command = new NpgsqlCommand("INSERT INTO audit_events(id,data,created_at) VALUES($1,$2,$3)", connection, transaction);
        Add(command, audit.Id, Json(audit), audit.CreatedAt);
        await command.ExecuteNonQueryAsync(ct);
    }
}
