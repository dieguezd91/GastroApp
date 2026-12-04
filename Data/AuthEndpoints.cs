using GastroApp.Models;
using GastroApp.Services;

namespace GastroApp.Data;

public sealed record AuthLoginRequest(string? BusinessSlug, string Username, string Password);

public sealed record PinSwitchRequest(int UserId, string Pin);

public sealed record AuthRegisterRequest(
    string BusinessName,
    string BusinessSlug,
    string Username,
    string Password,
    string? DisplayName = null,
    TaxCondition? TaxCondition = null,
    PlanTier? PlanTier = null);

/// <summary>HTTP endpoints that issue and revoke HttpOnly session cookies for Blazor Server circuits.</summary>
public static class AuthEndpoints
{
    public const string SessionCookieName = "gastroapp.sid";
    public const string CsrfHeaderName = "X-GastroApp-Request";

    public static IEndpointRouteBuilder MapAuthEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/api/auth/session", HandleLoginAsync);
        endpoints.MapPost("/api/auth/register", HandleRegisterAsync);
        endpoints.MapPost("/api/auth/pin-switch", HandlePinSwitchAsync);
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

    public static async Task<IResult> HandleRegisterAsync(
        HttpContext httpContext,
        AuthRegisterRequest request,
        TenantRegistrationService registrationService,
        IAuthSessionStore sessionStore,
        CancellationToken cancellationToken)
    {
        if (!HasValidCsrfHeader(httpContext))
        {
            return Results.BadRequest(new { error = "Solicitud inválida." });
        }

        if (sessionStore is not PostgresAuthSessionStore)
        {
            return Results.Json(
                new { error = "El alta de nuevos negocios requiere PostgreSQL configurado." },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        BusinessRegistrationResult created;
        try
        {
            created = await registrationService.RegisterBusinessAsync(
                request.BusinessName,
                request.BusinessSlug,
                request.Username,
                request.Password,
                request.DisplayName,
                request.TaxCondition,
                request.PlanTier,
                cancellationToken);
        }
        catch (InvalidOperationException ex)
        {
            return Results.BadRequest(new { error = ex.Message });
        }

        var userAgent = httpContext.Request.Headers.UserAgent.ToString();
        var issued = await sessionStore.AuthenticateAsync(
            created.Business.Slug,
            created.Owner.Username,
            request.Password,
            string.IsNullOrWhiteSpace(userAgent) ? "Navegador" : userAgent,
            cancellationToken);

        if (issued == null)
        {
            return Results.Json(
                new { error = "El negocio se creó, pero no pudimos iniciar sesión automáticamente. Ingresá desde Iniciar sesión." },
                statusCode: StatusCodes.Status500InternalServerError);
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
            businessId = created.Business.Id,
            businessSlug = created.Business.Slug,
            planTier = created.Business.PlanTier.ToString(),
            trialEndsAtUtc = created.Business.TrialEndsAtUtc
        });
    }

    public static async Task<IResult> HandlePinSwitchAsync(
        HttpContext httpContext,
        PinSwitchRequest? request,
        IAuthSessionStore sessionStore,
        CancellationToken cancellationToken)
    {
        if (!HasValidCsrfHeader(httpContext))
        {
            return Results.BadRequest(new { error = "Solicitud inválida." });
        }

        if (!httpContext.Request.Cookies.TryGetValue(SessionCookieName, out var rawToken) ||
            string.IsNullOrWhiteSpace(rawToken))
        {
            return Results.Json(
                new { error = "Tu sesión expiró. Iniciá sesión nuevamente." },
                statusCode: StatusCodes.Status401Unauthorized);
        }

        if (request == null || request.UserId <= 0 || string.IsNullOrWhiteSpace(request.Pin))
        {
            return Results.BadRequest(new { error = "Seleccioná un operador e ingresá su PIN." });
        }

        var userAgent = httpContext.Request.Headers.UserAgent.ToString();
        var ipAddress = httpContext.Connection.RemoteIpAddress?.ToString();
        var switched = await sessionStore.SwitchOperatorByPinAsync(
            rawToken,
            request.UserId,
            request.Pin,
            string.IsNullOrWhiteSpace(userAgent) ? "Navegador" : userAgent,
            ipAddress,
            cancellationToken);

        if (switched == null)
        {
            return Results.Json(
                new { error = "PIN o usuario inválido para este negocio." },
                statusCode: StatusCodes.Status401Unauthorized);
        }

        httpContext.Response.Cookies.Append(
            SessionCookieName,
            switched.RawToken,
            BuildCookieOptions(httpContext, switched.ExpiresAtUtc));

        return Results.Ok(new
        {
            sessionId = switched.SessionId,
            userId = switched.User.Id,
            username = switched.User.Username,
            role = switched.User.Role.ToString(),
            businessId = switched.User.BusinessId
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
