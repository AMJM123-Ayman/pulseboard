using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Identity;

namespace PulseBoard.Web.Endpoints;

/// <summary>The cookie is valid but its user no longer exists (deleted account, reset database).</summary>
public sealed class UserGoneException() : Exception("The signed-in user no longer exists.");

/// <summary>Turns <see cref="UserGoneException"/> into a sign-out and a 401, so the UI goes back to sign-in.</summary>
public sealed class UserGoneHandler : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        if (exception is not UserGoneException) return false;
        await httpContext.SignOutAsync(IdentityConstants.ApplicationScheme);
        httpContext.Response.StatusCode = StatusCodes.Status401Unauthorized;
        return true;
    }
}
