namespace GastroApp.Models;

/// <summary>Marks an entity that belongs to a specific business tenant.</summary>
public interface ITenantScoped
{
    int BusinessId { get; set; }
}

/// <summary>Marks an entity that belongs to a specific branch within a business tenant.</summary>
public interface IBranchScoped : ITenantScoped
{
    int BranchId { get; set; }
}
