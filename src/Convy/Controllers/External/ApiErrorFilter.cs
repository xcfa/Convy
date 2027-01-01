using System.Collections.Generic;
using Convy.Middleware;
using Convy.Services.External;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Convy.Controllers.External;

/// <summary>Turns an <see cref="ApiException"/> of the external API into an RFC 7807 <c>ProblemDetails</c> response.</summary>
public sealed class ApiErrorFilter : IExceptionFilter
{
    public void OnException(ExceptionContext context)
    {
        if (context.Exception is not ApiException error)
        {
            return;
        }

        Dictionary<string, object?>? extensions = null;
        if (error.ChallengeUrl is not null || error.ChallengeId is not null)
        {
            extensions = new Dictionary<string, object?>();
            if (error.ChallengeUrl is not null)
            {
                extensions["challengeUrl"] = error.ChallengeUrl.AbsoluteUri;
            }

            if (error.ChallengeId is not null)
            {
                extensions["challengeId"] = error.ChallengeId.Value;
            }
        }

        var problem = ProblemDetailsWriter.Create(error.Status, detail: error.Message, extensions: extensions);
        context.Result = ProblemDetailsWriter.ToObjectResult(problem);
        context.ExceptionHandled = true;
    }
}
