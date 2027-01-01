using GastroApp.Models;

namespace GastroApp.Tests;

public class RolePermissionsTests
{
    [Fact]
    public void OwnerAndAdmin_HaveAllPermissions()
    {
        foreach (var permission in Enum.GetValues<Permission>())
        {
            Assert.True(RolePermissions.HasPermission(UserRole.Owner, permission));
            Assert.True(RolePermissions.HasPermission(UserRole.Admin, permission));
        }

        Assert.True(RolePermissions.IsOwnerLevel(UserRole.Owner));
        Assert.True(RolePermissions.IsOwnerLevel(UserRole.Admin));
    }

    [Fact]
    public void Manager_HasOperationalAndTeamPermissions_ButNotFiscalOrDataReset()
    {
        Assert.False(RolePermissions.IsOwnerLevel(UserRole.Manager));
        Assert.True(RolePermissions.HasPermission(UserRole.Manager, Permission.ViewOperationalDashboard));
        Assert.True(RolePermissions.HasPermission(UserRole.Manager, Permission.SellPos));
        Assert.True(RolePermissions.HasPermission(UserRole.Manager, Permission.TakeTableOrders));
        Assert.True(RolePermissions.HasPermission(UserRole.Manager, Permission.OperateKitchen));
        Assert.True(RolePermissions.HasPermission(UserRole.Manager, Permission.ManageCash));
        Assert.True(RolePermissions.HasPermission(UserRole.Manager, Permission.ViewCashHistory));
        Assert.True(RolePermissions.HasPermission(UserRole.Manager, Permission.ViewSalesHistory));
        Assert.True(RolePermissions.HasPermission(UserRole.Manager, Permission.CancelOrRefundSale));
        Assert.True(RolePermissions.HasPermission(UserRole.Manager, Permission.AuthorizeSupervisorAction));
        Assert.True(RolePermissions.HasPermission(UserRole.Manager, Permission.ManageCatalog));
        Assert.True(RolePermissions.HasPermission(UserRole.Manager, Permission.ManageStock));
        Assert.True(RolePermissions.HasPermission(UserRole.Manager, Permission.ManageRecipes));
        Assert.True(RolePermissions.HasPermission(UserRole.Manager, Permission.ManagePurchasing));
        Assert.True(RolePermissions.HasPermission(UserRole.Manager, Permission.ViewReports));
        Assert.True(RolePermissions.HasPermission(UserRole.Manager, Permission.ManageTeam));

        Assert.False(RolePermissions.HasPermission(UserRole.Manager, Permission.ManageFiscalSettings));
        Assert.False(RolePermissions.HasPermission(UserRole.Manager, Permission.ResetBusinessData));
        Assert.False(RolePermissions.HasPermission(UserRole.Manager, Permission.ManageBilling));
    }

    [Theory]
    [InlineData(UserRole.Cashier, new[] { Permission.ViewOperationalDashboard, Permission.SellPos, Permission.TakeTableOrders, Permission.ManageCash })]
    [InlineData(UserRole.Employee, new[] { Permission.ViewOperationalDashboard, Permission.SellPos })]
    [InlineData(UserRole.Waiter, new[] { Permission.ViewOperationalDashboard, Permission.TakeTableOrders })]
    [InlineData(UserRole.Kitchen, new[] { Permission.ViewOperationalDashboard, Permission.OperateKitchen })]
    public void OperationalRoles_HaveOnlyScopedPermissions(UserRole role, Permission[] expected)
    {
        var expectedSet = expected.ToHashSet();
        foreach (var permission in Enum.GetValues<Permission>())
        {
            Assert.Equal(expectedSet.Contains(permission), RolePermissions.HasPermission(role, permission));
        }
    }

    [Fact]
    public void UndefinedRole_HasNoPermissions_AndSpanishLabelsMatch()
    {
        foreach (var permission in Enum.GetValues<Permission>())
        {
            Assert.False(RolePermissions.HasPermission((UserRole)99, permission));
        }

        Assert.Equal("Dueño", RolePermissions.Label(UserRole.Owner));
        Assert.Equal("Administrador", RolePermissions.Label(UserRole.Admin));
        Assert.Equal("Encargado", RolePermissions.Label(UserRole.Manager));
        Assert.Equal("Cajero", RolePermissions.Label(UserRole.Cashier));
        Assert.Equal("Empleado", RolePermissions.Label(UserRole.Employee));
        Assert.Equal("Mozo", RolePermissions.Label(UserRole.Waiter));
        Assert.Equal("Cocina", RolePermissions.Label(UserRole.Kitchen));
    }
}
