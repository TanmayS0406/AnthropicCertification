using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace AnthropicCertification.API.Claude;

/// <summary>
/// Blocks state-changing requests that a web page in the user's browser sends from another origin (CSRF).
/// Browsers always attach <c>Origin</c> to such requests; server-to-server calls (the UI's proxy) and same-origin
/// calls (Swagger UI) either send none or send this API's own origin.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class RejectCrossOriginWritesAttribute : ActionFilterAttribute
{
    public override void OnActionExecuting(ActionExecutingContext context)
    {
        var request = context.HttpContext.Request;
        if (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method) || HttpMethods.IsOptions(request.Method))
        {
            return;
        }

        if (request.Headers.Origin.Count == 0)
        {
            return;
        }

        var sameOrigin = Uri.TryCreate(request.Headers.Origin[0], UriKind.Absolute, out var origin)
                         && string.Equals(origin.Authority, request.Host.Value, StringComparison.OrdinalIgnoreCase);
        if (!sameOrigin)
        {
            context.Result = new ObjectResult(new ProblemDetails
            {
                Status = StatusCodes.Status403Forbidden,
                Title = "Cross-origin requests are not allowed.",
            })
            { StatusCode = StatusCodes.Status403Forbidden };
        }
    }
}
