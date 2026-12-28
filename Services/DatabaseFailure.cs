using System.Data.Common;
using Microsoft.EntityFrameworkCore;

namespace GastroApp.Services;

/// <summary>Tells a database failure apart from a rejected operation: EF may wrap it in an InvalidOperationException.</summary>
public static class DatabaseFailure
{
    public static bool IsCauseOf(Exception? exception)
    {
        for (; exception != null; exception = exception.InnerException)
        {
            if (exception is DbException or DbUpdateException)
            {
                return true;
            }
        }

        return false;
    }
}
