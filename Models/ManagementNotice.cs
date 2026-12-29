namespace GastroApp.Models;

/// <summary>Something the owner should look at.</summary>
public sealed record ManagementNotice(bool Urgent, string Title, string Detail, string Action, string Href);
