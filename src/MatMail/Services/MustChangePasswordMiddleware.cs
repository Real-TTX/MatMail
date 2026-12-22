using System.Security.Claims;

namespace MatMail.Services;

/// <summary>An administrator can force a password change: until it happened, everything leads to the password page.</summary>
public sealed class MustChangePasswordMiddleware
{
    public const string PasswordPath = "/Account/Password";

    private readonly RequestDelegate _next;

    public MustChangePasswordMiddleware(RequestDelegate next) => _next = next;

    public async Task InvokeAsync(HttpContext context)
    {
        if (context.User.Identity?.IsAuthenticated == true
            && context.User.FindFirstValue(AppClaims.MustChangePassword) == "1"
            && !IsAllowed(context.Request))
        {
            context.Response.Redirect(PasswordPath);
            return;
        }

        await _next(context);
    }

    private static bool IsAllowed(HttpRequest request)
        => request.Path.Equals(PasswordPath, StringComparison.OrdinalIgnoreCase)
            || GatePaths.IsOneOf(request.Path, "/Account/Logout", "/Account/Language", "/healthz")
            || GatePaths.IsSignInAgain(request)
            || GatePaths.IsStatic(request.Path.Value ?? string.Empty);
}
