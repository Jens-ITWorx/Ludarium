using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Npgsql;

namespace Ludarium.IntegrationTests;

/// <summary>
/// The password sign-in through the real pipeline: rate limiter, authentication middleware and endpoints
/// (ADR 0093). Runs with <c>LUDARIUM_RUN_CONTAINER_TESTS=1</c>.
/// </summary>
[Collection(ApiHostGroup.Name)]
public sealed class AdminAuthHttpTests(ApiHostFixture host)
{
    private const string First = "four quiet grey herons";
    private const string Second = "seven loud green parrots";
    // Each request comes from its own client address, far from the ones the contract tests use.
    private int client = 9_000_000;

    private Task<ApiResponse> Send(string method, string path, string? credential = null, string? json = null) =>
        host.SendAsync(method, path, client++, credential, json);

    private async Task<string> SignIn(string password)
    {
        var response = await Send("POST", "/api/v1/auth/login", json: $$"""{"password":"{{password}}","remember":true}""");
        Assert.Equal(StatusCodes.Status200OK, response.Status);
        var key = JsonNode.Parse(response.Body)!["token"]!.GetValue<string>();
        Assert.StartsWith("lds_", key, StringComparison.Ordinal);
        return key;
    }

    private async Task<int> Status(string? credential) => (await Send("GET", "/api/v1/system/status", credential)).Status;

    [Fact]
    [Trait("Category", "Container")]
    public async Task ASessionKeyOpensTheApiUntilItIsEndedAndCannotReplaceThePasswordOnItsOwn()
    {
        if (!ApiHostFixture.Enabled) return;

        // The administrator token sets a password without knowing a current one: the recovery path.
        Assert.Equal(StatusCodes.Status204NoContent,
            (await Send("PUT", "/api/v1/auth/password", ApiHostFixture.Token, $$"""{"newPassword":"{{First}}"}""")).Status);

        // A session key is accepted by the middleware exactly like the token, and says how it signed in.
        var session = await SignIn(First);
        Assert.Equal(StatusCodes.Status200OK, await Status(session));
        var sessions = await Send("GET", "/api/v1/auth/sessions", session);
        Assert.Equal("password", JsonNode.Parse(sessions.Body)!["signedInWith"]!.GetValue<string>());
        Assert.Equal("token", JsonNode.Parse((await Send("GET", "/api/v1/auth/sessions", ApiHostFixture.Token)).Body)!["signedInWith"]!.GetValue<string>());

        // Something that only looks like a session key opens nothing.
        Assert.Equal(StatusCodes.Status401Unauthorized, await Status("lds_" + new string('a', 43)));

        // From a session, a new password needs the current one. Without it or with a wrong one nothing changes.
        Assert.Equal(StatusCodes.Status400BadRequest,
            (await Send("PUT", "/api/v1/auth/password", session, $$"""{"newPassword":"{{Second}}"}""")).Status);
        Assert.Equal(StatusCodes.Status400BadRequest,
            (await Send("PUT", "/api/v1/auth/password", session, $$"""{"newPassword":"{{Second}}","currentPassword":"not the current one"}""")).Status);
        Assert.Equal(StatusCodes.Status200OK, await Status(session));

        // With the current password it changes, and that ends the session that asked.
        Assert.Equal(StatusCodes.Status204NoContent,
            (await Send("PUT", "/api/v1/auth/password", session, $$"""{"newPassword":"{{Second}}","currentPassword":"{{First}}"}""")).Status);
        Assert.Equal(StatusCodes.Status401Unauthorized, await Status(session));
        Assert.Equal(StatusCodes.Status401Unauthorized, (await Send("POST", "/api/v1/auth/login", json: $$"""{"password":"{{First}}"}""")).Status);

        // Signing out ends the session on the server, also for a key that was just used.
        var second = await SignIn(Second);
        Assert.Equal(StatusCodes.Status200OK, await Status(second));
        Assert.Equal(StatusCodes.Status204NoContent, (await Send("POST", "/api/v1/auth/logout", second)).Status);
        Assert.Equal(StatusCodes.Status401Unauthorized, await Status(second));

        // An expired session is refused. It was never used, so no cached answer stands in for the database.
        var expired = await SignIn(Second);
        await using (var dataSource = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("ConnectionStrings__Ludarium")!))
        await using (var expire = dataSource.CreateCommand("UPDATE admin_sessions SET expires_at = now() - interval '1 minute'"))
            await expire.ExecuteNonQueryAsync();
        Assert.Equal(StatusCodes.Status401Unauthorized, await Status(expired));

        // The token is untouched by all of it.
        Assert.Equal(StatusCodes.Status200OK, await Status(ApiHostFixture.Token));
    }
}
