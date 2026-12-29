using System.Data.Common;
using Microsoft.EntityFrameworkCore;

namespace GastroApp.Services;

/// <summary>Tells a database failure apart from a rejected operation: EF may wrap it in an InvalidOperationException.</summary>
public static class DatabaseFailure
{
    public static bool IsCauseOf(Exception? exception) => Any(exception, ex => ex is DbException or DbUpdateException);

    /// <summary>The database could not be reached, so the same operation can work later. A constraint violation is not one.</summary>
    public static bool IsOutage(Exception? exception) => Any(exception, ex => ex is DbException { IsTransient: true } or TimeoutException);

    private static bool Any(Exception? exception, Func<Exception, bool> matches)
    {
        for (; exception != null; exception = exception.InnerException)
        {
            if (matches(exception)) return true;
        }

        return false;
    }
}

/// <summary>
/// The database is out of reach. It is an InvalidOperationException so that every screen that shows rejected operations
/// shows its message instead of ending the session.
/// </summary>
public sealed class DatabaseUnavailableException(Exception cause, string message = DatabaseUnavailableException.TryAgain)
    : InvalidOperationException(message, cause)
{
    public const string TryAgain = "Falló la conexión con la base de datos. Probá de nuevo en unos segundos.";
    public const string WillBeStored = "Falló la conexión con la base de datos. El cambio se va a guardar solo cuando vuelva: no lo cargues otra vez.";
}
