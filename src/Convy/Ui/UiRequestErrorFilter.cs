using Convy.Middleware;
using Convy.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Convy.Ui;

/// <summary>Turns a refused request (<see cref="ConvyRequestException"/>) into a 400 RFC 7807 <c>ProblemDetails</c> response.</summary>
public sealed class UiRequestErrorFilter : IExceptionFilter
{
    public void OnException(ExceptionContext context)
    {
        if (context.Exception is ConvyRequestException refused)
        {
            var problem = ProblemDetailsWriter.Create(StatusCodes.Status400BadRequest, detail: refused.Message);
            context.Result = ProblemDetailsWriter.ToObjectResult(problem);
            context.ExceptionHandled = true;
        }
    }
}
