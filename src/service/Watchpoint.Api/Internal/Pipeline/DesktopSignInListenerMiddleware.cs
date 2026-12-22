using Microsoft.AspNetCore.Http;
using Watchpoint.Api.Contracts;
using Watchpoint.Api.Internal.Accounts;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Api.Internal.Pipeline;

/// <summary>
/// The desktop mTLS listener (HST §4.1 <c>Http:DesktopSignIn:Port</c>) serves the certificate sign-in only: any other path there is
/// 404, before the UI, authentication or any other endpoint is reached (spec API §7, DSK §11.1).
/// </summary>
internal sealed class DesktopSignInListenerMiddleware(RequestDelegate next, SystemInfo info)
{
    public Task InvokeAsync(HttpContext context)
    {
        if (WorkstationEndpoints.OnDesktopSignInListener(context, info)
            && !context.Request.Path.Equals(WorkstationEndpoints.DesktopSignInPath, StringComparison.OrdinalIgnoreCase))
        {
            return ProblemDetailsWriter.WriteAsync(context, Error.NotFound(CommonErrorCodes.NotFound.Value));
        }

        return next(context);
    }
}
