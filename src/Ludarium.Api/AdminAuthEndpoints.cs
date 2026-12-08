using Ludarium.Application;

namespace Ludarium.Api;

public sealed record AdminLoginRequest(string? Password, bool Remember = false);
public sealed record AdminLoginResponse(string Token, DateTimeOffset ExpiresAt);
public sealed record AdminPasswordRequest(string? NewPassword, string? CurrentPassword = null);

/// <summary>The two routes a browser must reach before it holds any credential (ADR 0093).</summary>
public static class AdminAuthRoutes
{
    public static bool IsPublic(string method, string? path) =>
        (HttpMethods.IsPost(method) && string.Equals(path, "/api/v1/auth/login", StringComparison.Ordinal)) ||
        (HttpMethods.IsGet(method) && string.Equals(path, "/api/v1/auth/methods", StringComparison.Ordinal));
}

public static class AdminAuthEndpoints
{
    /// <summary>Set by the authentication middleware: the session key this request was authorized with, if it was a session.</summary>
    public const string SessionKeyItem = "ludarium.auth.session-key";
    private const string Actor = "local-admin";

    public static void MapAdminAuthEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/auth/methods", async (AdminAuthService auth, CancellationToken ct) =>
            Results.Ok(new { password = await auth.HasPasswordAsync(ct) }));

        api.MapPost("/auth/login", async (AdminLoginRequest request, AdminAuthService auth, HttpContext context,
            ILoggerFactory loggers, CancellationToken ct) =>
        {
            var result = await auth.LoginAsync(request.Password, request.Remember, ct);
            if (result.Outcome is AdminLoginOutcome.WrongPassword or AdminLoginOutcome.Locked)
                loggers.CreateLogger("Ludarium.Api.AdminAuth").LogWarning("Administrator password sign-in refused: {Outcome} from {RemoteAddress}",
                    result.Outcome, context.Connection.RemoteIpAddress);
            return ToResult(result, context);
        });

        api.MapPost("/auth/logout", async (HttpContext context, AdminAuthService auth, CancellationToken ct) =>
        {
            if (SessionKey(context) is { } key) await auth.LogoutAsync(key, ct);
            return Results.NoContent();
        });

        api.MapGet("/auth/sessions", async (HttpContext context, AdminAuthService auth, CancellationToken ct) =>
        {
            var current = SessionKey(context) is { } key ? AdminSessionToken.Hash(key) : null;
            var sessions = await auth.ListSessionsAsync(ct);
            return Results.Ok(new
            {
                passwordSet = await auth.HasPasswordAsync(ct),
                signedInWith = current is null ? "token" : "password",
                sessions = sessions.Select(session => new
                {
                    session.Id,
                    session.CreatedAt,
                    session.ExpiresAt,
                    session.Remembered,
                    current = string.Equals(session.TokenHash, current, StringComparison.Ordinal)
                })
            });
        });

        api.MapDelete("/auth/sessions", async (AdminAuthService auth, CancellationToken ct) =>
            Results.Ok(new { ended = await auth.RevokeAllAsync(Actor, ct) }));

        api.MapPut("/auth/password", async (AdminPasswordRequest request, HttpContext context, AdminAuthService auth, CancellationToken ct) =>
        {
            // The administrator token may set a password without the old one: that is how a forgotten password is recovered.
            var requireCurrent = SessionKey(context) is not null;
            return await auth.SetPasswordAsync(request.NewPassword, request.CurrentPassword, requireCurrent, Actor, ct) is { } problem
                ? ApiProblem.BadRequest(problem, "The password was not changed")
                : Results.NoContent();
        });
    }

    public static IResult ToResult(AdminLoginResult result, HttpContext context)
    {
        switch (result.Outcome)
        {
            case AdminLoginOutcome.Success:
                return TypedResults.Ok(new AdminLoginResponse(result.Token!, result.ExpiresAt!.Value));
            case AdminLoginOutcome.Locked:
                var seconds = (int)Math.Ceiling((result.RetryAfter ?? AdminAuthService.LockoutDuration).TotalSeconds);
                context.Response.Headers.RetryAfter = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
                return ApiProblem.Create(StatusCodes.Status429TooManyRequests, "Password sign-in is paused",
                    $"Too many wrong passwords. Try again in {Math.Max(1, seconds / 60)} minutes, or sign in with the administrator token.");
            default:
                // One answer for a wrong password and for no password at all: the difference is not a caller's business.
                return ApiProblem.Create(StatusCodes.Status401Unauthorized, "Sign-in failed",
                    "That password is not correct. The administrator token still works.");
        }
    }

    private static string? SessionKey(HttpContext context) => context.Items[SessionKeyItem] as string;
}
