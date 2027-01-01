using System.Collections.Frozen;

namespace GastroApp.Models;

/// <summary>Centralized role-to-permission matrix and Spanish display labels.</summary>
public static class RolePermissions
{
    private static readonly FrozenSet<Permission> AllPermissions =
        Enum.GetValues<Permission>().ToFrozenSet();

    private static readonly FrozenSet<Permission> ManagerPermissions = new[]
    {
        Permission.ViewOperationalDashboard,
        Permission.SellPos,
        Permission.TakeTableOrders,
        Permission.OperateKitchen,
        Permission.ManageCash,
        Permission.ViewCashHistory,
        Permission.ViewSalesHistory,
        Permission.CancelOrRefundSale,
        Permission.AuthorizeSupervisorAction,
        Permission.ManageCatalog,
        Permission.ManageStock,
        Permission.ManageRecipes,
        Permission.ManagePurchasing,
        Permission.ViewReports,
        Permission.ManageTeam
    }.ToFrozenSet();

    private static readonly FrozenSet<Permission> CashierPermissions = new[]
    {
        Permission.ViewOperationalDashboard,
        Permission.SellPos,
        Permission.TakeTableOrders,
        Permission.ManageCash
    }.ToFrozenSet();

    private static readonly FrozenSet<Permission> EmployeePermissions = new[]
    {
        Permission.ViewOperationalDashboard,
        Permission.SellPos
    }.ToFrozenSet();

    private static readonly FrozenSet<Permission> WaiterPermissions = new[]
    {
        Permission.ViewOperationalDashboard,
        Permission.TakeTableOrders
    }.ToFrozenSet();

    private static readonly FrozenSet<Permission> KitchenPermissions = new[]
    {
        Permission.ViewOperationalDashboard,
        Permission.OperateKitchen
    }.ToFrozenSet();

    public static bool HasPermission(UserRole role, Permission permission) => role switch
    {
        UserRole.Owner => AllPermissions.Contains(permission),
        UserRole.Admin => AllPermissions.Contains(permission),
        UserRole.Manager => ManagerPermissions.Contains(permission),
        UserRole.Cashier => CashierPermissions.Contains(permission),
        UserRole.Employee => EmployeePermissions.Contains(permission),
        UserRole.Waiter => WaiterPermissions.Contains(permission),
        UserRole.Kitchen => KitchenPermissions.Contains(permission),
        _ => false
    };

    public static bool IsOwnerLevel(UserRole role)
        => role is UserRole.Owner or UserRole.Admin;

    public static string Label(UserRole role) => role switch
    {
        UserRole.Owner => "Dueño",
        UserRole.Admin => "Administrador",
        UserRole.Manager => "Encargado",
        UserRole.Cashier => "Cajero",
        UserRole.Employee => "Empleado",
        UserRole.Waiter => "Mozo",
        UserRole.Kitchen => "Cocina",
        _ => role.ToString()
    };
}
