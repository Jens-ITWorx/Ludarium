using Microsoft.AspNetCore.Mvc;

namespace Ludarium.Api;

/// <summary>
/// The one error body the API answers with: RFC 7807 problem details. <c>title</c> names the kind of
/// failure and stays stable; <c>detail</c> says what exactly was refused and why; anything else a client
/// needs to recover (such as a folder-exclusion preview) is an extension member next to them.
/// </summary>
public static class ApiProblem
{
    public const string ContentType = "application/problem+json";
    public const string BadRequestTitle = "The request was not accepted";
    public const string ConflictTitle = "The request conflicts with current state";
    public const string NotFoundTitle = "The requested resource was not found";

    public static IResult BadRequest(string detail, string? title = null) =>
        Create(StatusCodes.Status400BadRequest, title ?? BadRequestTitle, detail);

    public static IResult Conflict(string detail, string? title = null, IDictionary<string, object?>? extensions = null) =>
        Create(StatusCodes.Status409Conflict, title ?? ConflictTitle, detail, extensions);

    public static IResult NotFound(string detail) => Create(StatusCodes.Status404NotFound, NotFoundTitle, detail);

    public static IResult Create(int status, string title, string detail, IDictionary<string, object?>? extensions = null) =>
        TypedResults.Problem(detail: detail, statusCode: status, title: title, extensions: extensions);

    /// <summary>Write a problem body from middleware, where no endpoint result is available.</summary>
    public static Task WriteAsync(HttpContext context, int status, string title, string detail, CancellationToken cancellationToken = default)
    {
        context.Response.StatusCode = status;
        return context.Response.WriteAsJsonAsync(new ProblemDetails { Status = status, Title = title, Detail = detail, Instance = context.Request.Path },
            options: null, contentType: ContentType, cancellationToken: cancellationToken);
    }
}
