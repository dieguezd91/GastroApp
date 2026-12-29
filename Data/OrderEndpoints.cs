using GastroApp.Models;
using GastroApp.Services;

namespace GastroApp.Data;

/// <summary>
/// HTTP API of the waiter page (`/waiter`). It does not use a Blazor circuit, so the page keeps working while the
/// connection is down and sends the pending orders when it returns.
/// </summary>
public static class OrderEndpoints
{
    public static IEndpointRouteBuilder MapOrderEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/orders/menu", (AuthService auth, IServiceProvider services, CancellationToken token) =>
            RunAsync(auth, () => GetMenuAsync(auth, services, token)));
        endpoints.MapGet("/api/orders", (AuthService auth, OrderService orders, CancellationToken token) =>
            RunAsync(auth, async () => Results.Ok(
                (await orders.GetRecentAsync(auth.CurrentUser, auth.CurrentBranchId ?? 0, token)).Select(ToResponse))));
        endpoints.MapPost("/api/orders", (HttpContext http, OrderRequest request, AuthService auth, OrderService orders, CancellationToken token) =>
            AuthEndpoints.HasValidCsrfHeader(http)
                ? RunAsync(auth, async () => Results.Ok(
                    ToResponse(await orders.SubmitAsync(request, auth.CurrentUser, auth.CurrentBranchId ?? 0, token))))
                : Task.FromResult(Error("Solicitud inválida.", StatusCodes.Status400BadRequest)));
        return endpoints;
    }

    private static async Task<IResult> GetMenuAsync(AuthService auth, IServiceProvider services, CancellationToken token)
    {
        var menu = services.GetRequiredService<OrderService>().GetMenu(auth.CurrentUser);
        var operators = await services.GetRequiredService<SupervisorAuthorizationService>().GetPinOperatorsAsync(token);
        var user = auth.CurrentUser!;
        return Results.Ok(new
        {
            businessId = user.BusinessId,
            branchId = auth.CurrentBranchId ?? 0,
            businessName = auth.CurrentBusiness?.Name,
            canUseApp = RolePermissions.HasPermission(user.Role, Permission.SellPos),
            user = new { id = user.Id, name = user.Username },
            operators = operators.Where(o => RolePermissions.HasPermission(o.Role, Permission.TakeTableOrders))
                .Select(o => new { id = o.UserId, name = o.Username }),
            products = menu.Select(m => new
            {
                id = m.Product.Id,
                name = m.Product.Name,
                price = m.Product.Price,
                category = m.Category,
                groups = m.Product.OptionGroups.OrderBy(g => g.SortOrder).ThenBy(g => g.Name).Select(g => new
                {
                    name = g.Name,
                    required = g.IsRequired,
                    multiple = g.AllowMultiple,
                    max = g.MaxSelections,
                    options = g.Options.Where(o => o.IsActive).OrderBy(o => o.SortOrder).ThenBy(o => o.Name)
                        .Select(o => new { name = o.Name, delta = o.PriceDelta })
                }).Where(g => g.options.Any())
            })
        });
    }

    private static object ToResponse(Order order) => new
    {
        id = order.Id,
        clientOrderId = order.ClientOrderId,
        reference = order.Reference,
        notes = order.Notes,
        takenBy = order.TakenByUsername,
        takenAt = order.TakenAtUtc,
        total = order.Total,
        reviewReason = order.ReviewReason,
        lines = order.Lines.Select(l => new { name = l.ProductName, quantity = l.Quantity, options = l.OptionsSummary, notes = l.Notes })
    };

    // The device keeps an order after any other failure (5xx, timeout) and sends it again.
    private static async Task<IResult> RunAsync(AuthService auth, Func<Task<IResult>> action)
    {
        if (!auth.IsAuthenticated)
            return Error("Tu sesión venció. Ingresá de nuevo.", StatusCodes.Status401Unauthorized);
        try
        {
            return await action();
        }
        catch (OrderRejectedException ex)
        {
            return Error(ex.Message, StatusCodes.Status422UnprocessableEntity);
        }
        catch (PlanAccessDeniedException ex)
        {
            return Error(ex.Message, StatusCodes.Status403Forbidden);
        }
        catch (UnauthorizedAccessException)
        {
            return Error("Tu usuario no puede tomar pedidos.", StatusCodes.Status403Forbidden);
        }
    }

    private static IResult Error(string message, int statusCode) => Results.Json(new { error = message }, statusCode: statusCode);
}
