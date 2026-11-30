namespace GastroApp.Models;

/// <summary>Application user roles. Numeric values 0 and 1 preserve legacy JSON compatibility.</summary>
public enum UserRole
{
    Admin = 0,
    Employee = 1,
    Owner = 2,
    Manager = 3,
    Cashier = 4,
    Waiter = 5,
    Kitchen = 6
}
