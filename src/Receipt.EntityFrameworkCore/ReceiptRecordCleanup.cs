using Microsoft.EntityFrameworkCore;

namespace Receipt.EntityFrameworkCore;

/// <summary>
/// Shared, provider-portable deletion of expired completed receipts. Kept internal so the EF
/// store and the cleanup worker use the same SQL and the same DateTimeOffset binding.
/// </summary>
internal static class ReceiptRecordCleanup
{
    internal static async Task<int> DeleteExpiredAsync(
        DbContext dbContext,
        DateTimeOffset now,
        int batchSize,
        CancellationToken ct
    )
    {
        // Use a portable subquery instead of provider-specific rowid/ctid, and bind the
        // DateTimeOffset directly so the provider formats it with the same representation it
        // uses for the expires_at column. EF Core's SQLite provider cannot translate a
        // DateTimeOffset comparison, so a LINQ Where/ExecuteDelete is not an option here.
        return await dbContext.Database.ExecuteSqlRawAsync(
            "DELETE FROM receipt_records WHERE \"Id\" IN ("
                + "SELECT \"Id\" FROM receipt_records WHERE status = {0} AND expires_at < {1} "
                + "ORDER BY expires_at LIMIT {2})",
            new object[] { (int)ReceiptStatus.Completed, now, batchSize },
            ct
        );
    }
}
