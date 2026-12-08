using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Ludarium.Api;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.PostgreSql;

namespace Ludarium.IntegrationTests;

/// <summary>
/// The real API host (production environment, real PostgreSQL) as one shared fixture. Runs with
/// <c>LUDARIUM_RUN_CONTAINER_TESTS=1</c>; without it every test returns immediately.
/// </summary>
public sealed class ApiHostFixture : IAsyncLifetime
{
    public const string Token = "contract-test-admin-token-0123456789abcdef";
    private PostgreSqlContainer? postgres;

    public WebApplicationFactory<Program>? Factory { get; private set; }

    public static bool Enabled => string.Equals(Environment.GetEnvironmentVariable("LUDARIUM_RUN_CONTAINER_TESTS"), "1", StringComparison.Ordinal);

    public async Task InitializeAsync()
    {
        if (!Enabled) return;
        postgres = new PostgreSqlBuilder("postgres:16.15-bookworm")
            .WithDatabase("ludarium_contract").WithUsername("ludarium").WithPassword("synthetic-test-password").Build();
        await postgres.StartAsync();
        // Program reads these while it builds its host, before any factory override applies.
        Environment.SetEnvironmentVariable("ConnectionStrings__Ludarium", postgres.GetConnectionString());
        Environment.SetEnvironmentVariable("LUDARIUM_ADMIN_TOKEN", Token);
        // As in the production images: libraries only under /library.
        Environment.SetEnvironmentVariable("LUDARIUM_LIBRARY_ROOT", "/library");
        Factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder
            .UseEnvironment("Production")
            .ConfigureServices(services => services.AddSingleton<IStartupFilter, TestClientAddress>()));
        Client = Factory.CreateClient();
    }

    public async Task DisposeAsync()
    {
        if (Factory is not null) await Factory.DisposeAsync();
        Environment.SetEnvironmentVariable("ConnectionStrings__Ludarium", null);
        Environment.SetEnvironmentVariable("LUDARIUM_ADMIN_TOKEN", null);
        Environment.SetEnvironmentVariable("LUDARIUM_LIBRARY_ROOT", null);
        if (postgres is not null) await postgres.DisposeAsync();
    }

    /// <summary>Send one request from its own client address, so rate-limit partitions never mix.</summary>
    public async Task<ApiResponse> SendAsync(string method, string path, int client, string? token = null, string? jsonBody = null)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        request.Headers.Add(TestClientAddress.Header, $"10.{(byte)(client >> 16)}.{(byte)(client >> 8)}.{(byte)client}");
        if (token is not null) request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        if (jsonBody is not null) request.Content = new StringContent(jsonBody, System.Text.Encoding.UTF8, "application/json");
        using var response = await Client!.SendAsync(request);
        return new((int)response.StatusCode, response.Content.Headers.ContentType?.ToString(), await response.Content.ReadAsStringAsync());
    }

    private HttpClient? Client { get; set; }
}

/// <summary>One answer of the API under test.</summary>
public sealed record ApiResponse(int Status, string? ContentType, string Body);

/// <summary>
/// Test-only: gives each request the client address named in a header, ahead of the rate limiter.
/// The real host keys rate limits on the connection peer, which an in-memory test server leaves empty.
/// </summary>
public sealed class TestClientAddress : IStartupFilter
{
    public const string Header = "X-Test-Client-Address";

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use((context, nextMiddleware) =>
        {
            if (IPAddress.TryParse(context.Request.Headers[Header].ToString(), out var address)) context.Connection.RemoteIpAddress = address;
            return nextMiddleware(context);
        });
        next(app);
    };
}

[CollectionDefinition(Name)]
public sealed class ApiHostGroup : ICollectionFixture<ApiHostFixture>
{
    public const string Name = "API host";
}

/// <summary>
/// The API's public contract: every route behind the administrator token, one error body shape,
/// and the OpenAPI document as the regression oracle for route changes.
/// </summary>
[Collection(ApiHostGroup.Name)]
public sealed class ApiContractTests(ApiHostFixture host)
{
    private static readonly string SnapshotPath = Path.Combine(RepositoryRoot(), "tests", "Ludarium.IntegrationTests", "Snapshots", "openapi.v1.json");

    [Fact]
    [Trait("Category", "Container")]
    public async Task EveryApiRouteRequiresACredentialExceptTheTwoSignInRoutes()
    {
        if (!ApiHostFixture.Enabled) return;
        var routes = ApiRoutes().ToArray();
        Assert.True(routes.Length > 150, $"Only {routes.Length} API routes were discovered.");
        var open = new List<string>();
        var client = 1;
        foreach (var (method, path) in routes)
        {
            var response = await host.SendAsync(method, path, client++);
            if (response.Status != StatusCodes.Status401Unauthorized) open.Add($"{method} {path}");
        }
        // A browser that holds no credential yet must be able to ask how to sign in and to sign in
        // (ADR 0093). These two routes are the whole exception, named here so a third cannot slip in.
        Assert.Equal(["GET /api/v1/auth/methods", "POST /api/v1/auth/login"], open.Order(StringComparer.Ordinal));

        // What the two reveal without a credential: whether a password exists, and nothing else.
        var methods = await host.SendAsync("GET", "/api/v1/auth/methods", client++);
        Assert.Equal(StatusCodes.Status200OK, methods.Status);
        Assert.Equal(["password"], JsonNode.Parse(methods.Body)!.AsObject().Select(member => member.Key));
        var guess = await host.SendAsync("POST", "/api/v1/auth/login", client++, jsonBody: """{"password":"not-a-password-anyone-set"}""");
        Assert.Equal(StatusCodes.Status401Unauthorized, guess.Status);
        Assert.DoesNotContain("token", JsonNode.Parse(guess.Body)!.AsObject().Select(member => member.Key));

        // A wrong token is refused like none.
        Assert.Equal(StatusCodes.Status401Unauthorized, (await host.SendAsync("GET", "/api/v1/system/status", client++, "wrong-token")).Status);
        Assert.Equal(StatusCodes.Status200OK, (await host.SendAsync("GET", "/api/v1/system/status", client, ApiHostFixture.Token)).Status);
    }

    [Fact]
    [Trait("Category", "Container")]
    public async Task TheOpenApiDocumentMatchesItsSnapshot()
    {
        if (!ApiHostFixture.Enabled) return;
        var response = await host.SendAsync("GET", "/api/v1/openapi/v1.json", 900_000, ApiHostFixture.Token);
        Assert.Equal(StatusCodes.Status200OK, response.Status);
        var document = Normalize(JsonNode.Parse(response.Body));
        if (string.Equals(Environment.GetEnvironmentVariable("LUDARIUM_UPDATE_SNAPSHOTS"), "1", StringComparison.Ordinal) || !File.Exists(SnapshotPath))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SnapshotPath)!);
            await File.WriteAllTextAsync(SnapshotPath, document.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
        }
        var snapshot = JsonNode.Parse(await File.ReadAllTextAsync(SnapshotPath));
        Assert.True(JsonNode.DeepEquals(snapshot, document),
            "The OpenAPI document changed. Review the route change and run with LUDARIUM_UPDATE_SNAPSHOTS=1 to accept it.");
    }

    [Fact]
    [Trait("Category", "Container")]
    public async Task EveryRefusalIsAProblemDetailsBody()
    {
        if (!ApiHostFixture.Enabled) return;
        var token = ApiHostFixture.Token;
        // A stale version, sent back exactly as the settings page does.
        var settings = JsonNode.Parse((await host.SendAsync("GET", "/api/v1/system/settings", 799_999, token)).Body)!.AsObject();
        settings["expectedVersion"] = settings["version"]!.GetValue<long>() + 999;
        var probe = await host.SendAsync("POST", "/api/v1/review-groups/preview", 799_998, token, """{"ids":["00000000-0000-0000-0000-000000000001"]}""");
        Assert.True(probe.Status == StatusCodes.Status200OK, $"A valid JSON body did not reach the endpoint: {probe.Status} {probe.Body}");
        var cases = new (string Method, string Path, string? Token, string? Body, int Status)[]
        {
            ("GET", "/api/v1/system/status", null, null, StatusCodes.Status401Unauthorized),
            ("POST", "/api/v1/scans/00000000-0000-0000-0000-000000000001/pause", token, null, StatusCodes.Status404NotFound),
            ("POST", "/api/v1/review-groups/preview", token, """{"ids":[]}""", StatusCodes.Status400BadRequest),
            ("POST", "/api/v1/review-groups/preview", token, """{"ids":"not-a-list"}""", StatusCodes.Status400BadRequest),
            ("PUT", "/api/v1/system/settings", token, settings.ToJsonString(), StatusCodes.Status409Conflict),
            ("POST", "/api/v1/libraries", token, """{"name":"Escape","path":"/library/../app/data","kind":"Mixed"}""", StatusCodes.Status400BadRequest),
        };
        var client = 800_000;
        foreach (var (method, path, caseToken, body, status) in cases)
        {
            var response = await host.SendAsync(method, path, client++, caseToken, body);
            Assert.True(response.Status == status, $"{method} {path} answered {response.Status}, expected {status}: {response.Body}");
            Assert.StartsWith(ApiProblem.ContentType, response.ContentType ?? string.Empty, StringComparison.Ordinal);
            var problem = JsonNode.Parse(response.Body);
            Assert.Equal(status, problem?["status"]?.GetValue<int>());
            Assert.False(string.IsNullOrWhiteSpace(problem?["title"]?.GetValue<string>()), $"{method} {path} has no title.");
            Assert.False(string.IsNullOrWhiteSpace(problem?["detail"]?.GetValue<string>()), $"{method} {path} has no detail.");
        }
    }

    private IEnumerable<(string Method, string Path)> ApiRoutes()
    {
        var endpoints = host.Factory!.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>();
        foreach (var endpoint in endpoints)
        {
            var raw = "/" + (endpoint.RoutePattern.RawText ?? string.Empty).TrimStart('/');
            if (!raw.StartsWith("/api/", StringComparison.Ordinal)) continue;
            var path = Sample(endpoint.RoutePattern);
            // Play-session reads are authorised by their own short-lived token, not the admin token.
            if (AdminTokenPolicy.IsScopedPlayerRead(path)) continue;
            var methods = endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? ["GET"];
            foreach (var method in methods) yield return (method, path);
        }
    }

    private static string Sample(RoutePattern pattern)
    {
        var segments = pattern.PathSegments.Select(segment => string.Concat(segment.Parts.Select(part => part switch
        {
            RoutePatternLiteralPart literal => literal.Content,
            RoutePatternSeparatorPart separator => separator.Content,
            RoutePatternParameterPart parameter => SampleValue(parameter),
            _ => "x"
        })));
        return "/" + string.Join('/', segments);
    }

    private static string SampleValue(RoutePatternParameterPart parameter)
    {
        var constraints = parameter.ParameterPolicies.Select(policy => policy.Content ?? string.Empty).ToArray();
        if (constraints.Contains("guid")) return "00000000-0000-0000-0000-000000000001";
        if (constraints.Any(constraint => constraint.StartsWith("int", StringComparison.Ordinal) || constraint.StartsWith("long", StringComparison.Ordinal))) return "1";
        return "sample";
    }

    /// <summary>The release version is the only part of the document that changes without a route change.</summary>
    private static JsonNode Normalize(JsonNode? document)
    {
        var node = document ?? throw new InvalidDataException("The OpenAPI document is empty.");
        if (node["info"] is JsonObject info) info.Remove("version");
        node.AsObject().Remove("servers");
        return node;
    }

    private static string RepositoryRoot()
    {
        var directory = AppContext.BaseDirectory;
        while (directory is not null && !File.Exists(Path.Combine(directory, "Ludarium.slnx"))) directory = Path.GetDirectoryName(directory);
        return directory ?? throw new DirectoryNotFoundException("Ludarium.slnx was not found above the test output.");
    }
}
