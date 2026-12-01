namespace GastroApp.Models;

/// <summary>Fine-grained operational permissions checked across UI and services.</summary>
public enum Permission
{
    ViewOperationalDashboard = 1,
    SellPos = 2,
    TakeTableOrders = 3,
    OperateKitchen = 4,
    ManageCash = 5,
    ViewCashHistory = 6,
    ViewSalesHistory = 7,
    CancelOrRefundSale = 8,
    AuthorizeSupervisorAction = 9,
    ManageCatalog = 10,
    ManageStock = 11,
    ManageRecipes = 12,
    ManagePurchasing = 13,
    ViewReports = 14,
    ManageTeam = 15,
    ManageFiscalSettings = 16,
    ResetBusinessData = 17,
    ManageBilling = 18
}
