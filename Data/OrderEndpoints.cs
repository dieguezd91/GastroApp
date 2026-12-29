using GastroApp.Models;
using GastroApp.Services;

namespace GastroApp.Data;

/// <summary>
/// HTTP API of the waiter page (`/waiter`) and the kitchen screen (`/kitchen`). They do not use a Blazor circuit, so
/// they recover on their own after an outage; the waiter page also keeps the orders it could not send.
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
            CommandAsync(http, auth, async () => Results.Ok(
                ToResponse(await orders.SubmitAsync(request, auth.CurrentUser, auth.CurrentBranchId ?? 0, token)))));
        endpoints.MapPost("/api/orders/{id:int}/deliver", (int id, HttpContext http, AuthService auth, OrderService orders, CancellationToken token) =>
            CommandAsync(http, auth, async () => Results.Ok(
                ToResponse(await orders.DeliverAsync(id, auth.CurrentUser, auth.CurrentBranchId ?? 0, token)))));
        endpoints.MapPost("/api/orders/{id:int}/cancel", (int id, HttpContext http, AuthService auth, OrderService orders, CancellationToken token) =>
            CommandAsync(http, auth, async () => Results.Ok(
                ToResponse(await orders.CancelAsync(id, auth.CurrentUser, auth.CurrentBranchId ?? 0, token)))));
        endpoints.MapPost("/api/orders/{id:int}/remove", (int id, RemovalRequest request, HttpContext http, AuthService auth, OrderService orders, CancellationToken token) =>
            CommandAsync(http, auth, async () => Results.Ok(ToResponse(await orders.RemoveUnitsAsync(id, request.LineId, request.Quantity, request.Reason,
                auth.CurrentUser, supervisor: null, auth.CurrentBranchId ?? 0, token)))));
        endpoints.MapPost("/api/accounts/{id:int}/move", (int id, MoveRequest request, HttpContext http, AuthService auth, AccountService accounts, CancellationToken token) =>
            CommandAsync(http, auth, async () =>
            {
                await accounts.MoveAsync(id, request.Name, auth.CurrentUser, auth.CurrentBranchId ?? 0, token);
                return Results.Ok(new { });
            }));
        endpoints.MapGet("/api/salon", (AuthService auth, AccountService accounts, CancellationToken token) =>
            RunAsync(auth, async () => Results.Ok(ToSalon(await accounts.GetSalonAsync(auth.CurrentUser, auth.CurrentBranchId ?? 0, token)))));
        endpoints.MapPost("/api/accounts/{id:int}/close", (int id, HttpContext http, AuthService auth, AccountService accounts, CancellationToken token) =>
            CommandAsync(http, auth, async () =>
            {
                await accounts.CloseAsync(id, auth.CurrentUser, auth.CurrentBranchId ?? 0, token);
                return Results.Ok(new { });
            }));
        endpoints.MapGet("/api/kitchen", (AuthService auth, OrderService orders, CancellationToken token) =>
            RunAsync(auth, async () => Results.Ok(ToKitchen(
                await orders.GetKitchenAsync(auth.CurrentUser, auth.CurrentBranchId ?? 0, token), orders.PaperWidthMillimeters))));
        endpoints.MapPost("/api/kitchen", (HttpContext http, PreparationRequest request, AuthService auth, OrderService orders, CancellationToken token) =>
            CommandAsync(http, auth, async () =>
            {
                await orders.SetPreparationAsync(request.OrderId, request.Area, request.Status, auth.CurrentUser, auth.CurrentBranchId ?? 0, request.Removed, token);
                return Results.Ok(new { });
            }));
        return endpoints;
    }

    public sealed record PreparationRequest(int OrderId, string? Area, PreparationStatus Status, int Removed = 0);
    public sealed record RemovalRequest(int LineId, int Quantity, string? Reason);
    public sealed record MoveRequest(string? Name);

    private static Task<IResult> CommandAsync(HttpContext http, AuthService auth, Func<Task<IResult>> action) =>
        AuthEndpoints.HasValidCsrfHeader(http)
            ? RunAsync(auth, action)
            : Task.FromResult(Error("Solicitud inválida.", StatusCodes.Status400BadRequest));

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
        number = order.Number,
        status = order.Status.ToString(),
        kitchenAlreadyTold = order.KitchenAlreadyTold,
        clientOrderId = order.ClientOrderId,
        reference = order.Reference,
        notes = order.Notes,
        takenBy = order.TakenByUsername,
        takenAt = order.TakenAtUtc,
        total = order.Total,
        reviewReason = order.ReviewReason,
        withoutAccount = order.AccountId == null && order.SaleId == null && order.CancelledAtUtc == null,
        // Whole when it was cancelled: the waiter still sees what it had.
        lines = order.Lines.Where(l => l.ActiveQuantity > 0 || order.CancelledAtUtc != null).Select(l => new
        {
            id = l.Id, name = l.ProductName, quantity = l.ActiveQuantity > 0 ? l.ActiveQuantity : l.Quantity, options = l.OptionsSummary, notes = l.Notes
        })
    };

    private static object ToSalon(SalonView salon) => new
    {
        sectors = salon.Sectors.Select(s => new { name = s.Name, tables = s.Tables }),
        accounts = salon.Accounts.Where(a => a.Account.ClosedAtUtc == null).Select(a => new
        {
            id = a.Account.Id,
            name = a.Account.Name,
            guests = a.Account.Guests,
            waiter = a.Account.WaiterUsername,
            openedAt = a.Account.OpenedAtUtc,
            total = a.Total,
            due = Math.Max(0m, a.Due),
            settled = a.IsSettled,
            lines = a.Lines.Where(l => l.ActiveQuantity > 0).Select(l => new { name = l.ProductName, quantity = l.ActiveQuantity, options = l.OptionsSummary, notes = l.Notes })
        })
    };

    // One ticket per area. The kitchen does not see prices.
    private static object ToKitchen((IReadOnlyList<string> Areas, IReadOnlyList<Order> Orders) kitchen, int paperWidth) => new
    {
        areas = kitchen.Areas,
        paperWidth = paperWidth,
        tickets = kitchen.Orders.SelectMany(o => o.Lines.Where(l => l.PreparationArea != null)
            .GroupBy(l => l.PreparationArea)
            .Where(g => o.CancelledAtUtc == null
                ? g.Any(l => l.ActiveQuantity > 0 || l.RemovedQuantity > l.RemovedSeenQuantity)
                : g.Any(l => l.Status != PreparationStatus.CancellationSeen))
            .Select(g => new
            {
                orderId = o.Id,
                area = g.Key,
                number = o.Number,
                reference = o.Reference,
                channel = BusinessSettingsService.ChannelLabel(o.Channel),
                notes = o.Notes,
                promised = o.PromisedAtUtc is { } promised ? BusinessClock.FromUtc(promised).ToString("HH:mm") : null,
                takenBy = o.TakenByUsername,
                // Measured here: the clock of the screen may be wrong.
                waitingSeconds = (int)Math.Max(0, ((g.Max(l => l.ReadyAtUtc) ?? DateTime.UtcNow) - o.TakenAtUtc).TotalSeconds),
                cancelled = o.CancelledAtUtc != null,
                status = g.First().Status.ToString(),
                lines = g.Where(l => l.ActiveQuantity > 0 || o.CancelledAtUtc != null).Select(l => new
                {
                    name = l.ProductName, quantity = l.ActiveQuantity > 0 ? l.ActiveQuantity : l.Quantity, options = l.OptionsSummary, notes = l.Notes
                }),
                removedUnits = g.Sum(l => l.RemovedQuantity),
                // What the kitchen still has to take out of the ticket.
                removed = g.Where(l => o.CancelledAtUtc == null && l.RemovedQuantity > l.RemovedSeenQuantity)
                    .Select(l => new { name = l.ProductName, quantity = l.RemovedQuantity - l.RemovedSeenQuantity, options = l.OptionsSummary })
            }))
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
            return Error("Tu usuario no tiene permiso para usar esta pantalla.", StatusCodes.Status403Forbidden);
        }
    }

    private static IResult Error(string message, int statusCode) => Results.Json(new { error = message }, statusCode: statusCode);
}
