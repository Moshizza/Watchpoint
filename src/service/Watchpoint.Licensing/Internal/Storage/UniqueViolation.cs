using System.Data.Common;
using Microsoft.EntityFrameworkCore;

namespace Watchpoint.Licensing.Internal.Storage;

/// <summary>Tells an insert that lost against another node's from every other failure to store.</summary>
internal static class UniqueViolation
{
    public static bool Is(DbUpdateException ex) => ex.InnerException is DbException { SqlState: "23505" };
}
