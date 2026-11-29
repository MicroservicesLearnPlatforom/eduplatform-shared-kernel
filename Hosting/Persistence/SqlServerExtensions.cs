using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace EduPlatform.SharedKernel.Persistence;

public static class SqlServerExtensions
{
    /// <summary>
    /// S-02: SQL Server with automatic retries on transient errors (failover, short network loss, deadlock victim,
    /// "database is starting"). Before, one short blip turned every running request into a 500.
    /// <para>
    /// Note: with a retrying strategy, explicit transactions (<c>BeginTransaction</c>) must run inside
    /// <c>Database.CreateExecutionStrategy().ExecuteAsync(...)</c>. No handler uses them today (single
    /// SaveChanges per request); MassTransit's outbox already uses the execution strategy.
    /// </para>
    /// </summary>
    public static DbContextOptionsBuilder UseEduPlatformSqlServer(
        this DbContextOptionsBuilder options,
        string? connectionString,
        Action<SqlServerDbContextOptionsBuilder>? sqlServer = null)
        => options.UseSqlServer(connectionString, sql =>
        {
            sql.EnableRetryOnFailure(maxRetryCount: 5, maxRetryDelay: TimeSpan.FromSeconds(10), errorNumbersToAdd: null);
            sqlServer?.Invoke(sql);
        });
}
