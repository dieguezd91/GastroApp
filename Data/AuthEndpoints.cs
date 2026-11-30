using GastroApp.Services;

namespace GastroApp.Data;

public sealed record AuthLoginRequest(string? BusinessSlug, string Username, string Password);

/// <summary>HTTP endpoints that issue and revoke HttpOnly session cookies for Blazor Server circuits.</summary>
public static class AuthEndpoints
{
    public const string SessionCookieName = "gastroapp.sid";
    public const string CsrfHeaderName = "X-GastroApp-Request";

    public static IEndpointRouteBuilder MapAuthEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/api/auth/session", HandleLoginAsync);
        endpoints.MapPost("/api/auth/logout", HandleLogoutAsync);
        return endpoints;
    }

    public static async Task<IResult> HandleLoginAsync(
        HttpContext httpContext,
        AuthLoginRequest request,
        IAuthSessionStore sessionStore,
        CancellationToken cancellationToken)
    {
        if (!HasValidCsrfHeader(httpContext))
        {
            return Results.BadRequest(new { error = "Solicitud inválida." });
        }

        if (string.IsNullOrWhiteSpace(request.Username) || string.IsNullOrWhiteSpace(request.Password))
        {
            return Results.BadRequest(new { error = "Por favor complete todos los campos" });
        }

        var userAgent = httpContext.Request.Headers.UserAgent.ToString();
        var issued = await sessionStore.AuthenticateAsync(
            request.BusinessSlug,
            request.Username,
            request.Password,
            string.IsNullOrWhiteSpace(userAgent) ? "Navegador" : userAgent,
            cancellationToken);

        if (issued == null)
        {
            return Results.Json(
                new { error = "Usuario o contraseña incorrectos" },
                statusCode: StatusCodes.Status401Unauthorized);
        }

        httpContext.Response.Cookies.Append(
            SessionCookieName,
            issued.RawToken,
            BuildCookieOptions(httpContext, issued.ExpiresAtUtc));

        return Results.Ok(new
        {
            sessionId = issued.SessionId,
            username = issued.User.Username,
            role = issued.User.Role.ToString(),
            businessId = issued.User.BusinessId
        });
    }

    public static async Task<IResult> HandleLogoutAsync(
        HttpContext httpContext,
        IAuthSessionStore sessionStore,
        CancellationToken cancellationToken)
    {
        if (!HasValidCsrfHeader(httpContext))
        {
            return Results.BadRequest(new { error = "Solicitud inválida." });
        }

        if (httpContext.Request.Cookies.TryGetValue(SessionCookieName, out var rawToken) &&
            !string.IsNullOrWhiteSpace(rawToken))
        {
            await sessionStore.RevokeByRawTokenAsync(rawToken, "Cierre de sesión", cancellationToken);
        }

        httpContext.Response.Cookies.Delete(SessionCookieName, BuildCookieOptions(httpContext, expires: null));
        return Results.Ok(new { ok = true });
    }

    private static bool HasValidCsrfHeader(HttpContext httpContext)
        => httpContext.Request.Headers.TryGetValue(CsrfHeaderName, out var headerValue) &&
           string.Equals(headerValue.ToString(), "1", StringComparison.Ordinal);

    private static CookieOptions BuildCookieOptions(HttpContext httpContext, DateTime? expires) => new()
    {
        HttpOnly = true,
        SameSite = SameSiteMode.Lax,
        Secure = httpContext.Request.IsHttps,
        IsEssential = true,
        Path = "/",
        Expires = expires
    };
}
