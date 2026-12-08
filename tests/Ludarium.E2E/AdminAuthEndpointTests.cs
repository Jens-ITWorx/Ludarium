using Ludarium.Api;
using Ludarium.Application;
using Microsoft.AspNetCore.Http;

namespace Ludarium.E2E;

/// <summary>The HTTP surface of the administrator password sign-in (ADR 0093).</summary>
public sealed class AdminAuthEndpointTests
{
    [Theory]
    [InlineData("POST", "/api/v1/auth/login")]
    [InlineData("GET", "/api/v1/auth/methods")]
    public void SigningInAndAskingHowToSignInNeedNoCredential(string method, string path) =>
        Assert.True(AdminAuthRoutes.IsPublic(method, path));

    [Theory]
    [InlineData("GET", "/api/v1/auth/login")]
    [InlineData("POST", "/api/v1/auth/methods")]
    [InlineData("PUT", "/api/v1/auth/password")]
    [InlineData("GET", "/api/v1/auth/sessions")]
    [InlineData("DELETE", "/api/v1/auth/sessions")]
    [InlineData("POST", "/api/v1/auth/logout")]
    [InlineData("POST", "/api/v1/auth/login/extra")]
    [InlineData("GET", "/api/v1/system/status")]
    public void EveryOtherRouteStillNeedsACredential(string method, string path) =>
        Assert.False(AdminAuthRoutes.IsPublic(method, path));

    [Fact]
    public void AChangeOfPasswordSharesTheSmallBudgetOfPasswordGuesses()
    {
        // A session proves the current password to change it, which makes this route a place to guess it.
        var profile = ApiRateLimits.For("PUT", new("/api/v1/auth/password"));
        Assert.Equal("login", profile.Partition);
        Assert.Equal(5, profile.PermitLimit);
    }

    [Fact]
    public void PasswordGuessesHaveTheirOwnSmallBudget()
    {
        var profile = ApiRateLimits.For("POST", new("/api/v1/auth/login"));
        Assert.Equal("login", profile.Partition);
        Assert.Equal(5, profile.PermitLimit);
        Assert.Equal(TimeSpan.FromMinutes(1), profile.Window);
    }

    [Theory]
    [InlineData("Bearer lds_abc", "lds_abc")]
    [InlineData("bearer lds_abc", "lds_abc")]
    [InlineData("Basic lds_abc", null)]
    [InlineData("Bearer ", null)]
    [InlineData("Bearer two words", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void OnlyAWellFormedBearerHeaderYieldsAValue(string? header, string? expected) =>
        Assert.Equal(expected, AdminTokenPolicy.BearerValue(header));

    [Fact]
    public void ASuccessfulSignInAnswersWithTheSessionKey()
    {
        var expires = DateTimeOffset.UtcNow.AddHours(12);
        var result = AdminAuthEndpoints.ToResult(new(AdminLoginOutcome.Success, "lds_key", expires), new DefaultHttpContext());
        var ok = Assert.IsAssignableFrom<IValueHttpResult>(result);
        Assert.Equal(new AdminLoginResponse("lds_key", expires), ok.Value);
    }

    [Theory]
    [InlineData(AdminLoginOutcome.WrongPassword)]
    [InlineData(AdminLoginOutcome.NotConfigured)]
    public void AWrongPasswordAndAMissingPasswordAreTheSameRefusal(AdminLoginOutcome outcome) =>
        Assert.Equal(StatusCodes.Status401Unauthorized, StatusOf(AdminAuthEndpoints.ToResult(new(outcome), new DefaultHttpContext())));

    [Fact]
    public void ALockedSignInSaysWhenToRetry()
    {
        var context = new DefaultHttpContext();
        var result = AdminAuthEndpoints.ToResult(new(AdminLoginOutcome.Locked, RetryAfter: TimeSpan.FromSeconds(61.2)), context);
        Assert.Equal(StatusCodes.Status429TooManyRequests, StatusOf(result));
        Assert.Equal("62", context.Response.Headers.RetryAfter.ToString());
    }

    private static int? StatusOf(IResult result) => Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode;
}
