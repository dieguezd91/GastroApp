namespace GastroApp.Tests;

/// <summary>Runs only when <c>GASTROAPP_TEST_POSTGRES</c> points to a disposable PostgreSQL server; CI always sets it.</summary>
public sealed class PostgresFactAttribute : FactAttribute
{
    public const string ConnectionVariable = "GASTROAPP_TEST_POSTGRES";

    public static string? ServerConnectionString => Environment.GetEnvironmentVariable(ConnectionVariable);

    public PostgresFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(ServerConnectionString))
        {
            Skip = $"Define {ConnectionVariable} para ejecutar los tests con PostgreSQL.";
        }
    }
}
