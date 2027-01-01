using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;

namespace Convy.Middleware;

/// <summary>Creates and writes RFC 7807 <see cref="ProblemDetails"/> (<c>application/problem+json</c>) responses.</summary>
public static class ProblemDetailsWriter
{
    public const string MediaType = "application/problem+json";

    public static ProblemDetails Create(
        int statusCode,
        string? detail = null,
        string? title = null,
        IDictionary<string, object?>? extensions = null)
    {
        var problem = new ProblemDetails
        {
            Type = GetTypeUri(statusCode),
            Title = title ?? GetTitle(statusCode),
            Status = statusCode,
            Detail = detail,
        };

        if (extensions is not null)
        {
            foreach (var (key, value) in extensions)
            {
                if (value is not null)
                {
                    problem.Extensions[key] = value;
                }
            }
        }

        return problem;
    }

    public static ObjectResult ToObjectResult(ProblemDetails problem)
    {
        var result = new ObjectResult(problem)
        {
            StatusCode = problem.Status,
        };
        result.ContentTypes.Add(MediaType);
        return result;
    }

    public static async Task WriteAsync(
        HttpContext context,
        int statusCode,
        string? detail = null,
        string? title = null,
        IDictionary<string, object?>? extensions = null)
    {
        var problem = Create(statusCode, detail, title, extensions);
        context.Response.StatusCode = statusCode;

        var service = context.RequestServices?.GetService<IProblemDetailsService>();
        if (service is not null && await service.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = context,
            ProblemDetails = problem,
        }).ConfigureAwait(false))
        {
            return;
        }

        await context.Response.WriteAsJsonAsync(
            problem,
            options: null,
            contentType: MediaType,
            cancellationToken: context.RequestAborted).ConfigureAwait(false);
    }

    private static string GetTitle(int statusCode)
    {
        var phrase = ReasonPhrases.GetReasonPhrase(statusCode);
        return string.IsNullOrEmpty(phrase) ? "An error occurred." : phrase;
    }

    private static string GetTypeUri(int statusCode) => statusCode switch
    {
        StatusCodes.Status400BadRequest => "https://tools.ietf.org/html/rfc9110#section-15.5.1",
        StatusCodes.Status401Unauthorized => "https://tools.ietf.org/html/rfc9110#section-15.5.2",
        StatusCodes.Status403Forbidden => "https://tools.ietf.org/html/rfc9110#section-15.5.4",
        StatusCodes.Status404NotFound => "https://tools.ietf.org/html/rfc9110#section-15.5.5",
        StatusCodes.Status409Conflict => "https://tools.ietf.org/html/rfc9110#section-15.5.10",
        StatusCodes.Status500InternalServerError => "https://tools.ietf.org/html/rfc9110#section-15.6.1",
        StatusCodes.Status502BadGateway => "https://tools.ietf.org/html/rfc9110#section-15.6.3",
        StatusCodes.Status503ServiceUnavailable => "https://tools.ietf.org/html/rfc9110#section-15.6.4",
        StatusCodes.Status504GatewayTimeout => "https://tools.ietf.org/html/rfc9110#section-15.6.5",
        _ => "about:blank",
    };
}
