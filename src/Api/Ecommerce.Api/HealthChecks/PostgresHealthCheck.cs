using Ecommerce.Infrastructure.Persistence;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Ecommerce.Api.HealthChecks;

public sealed class PostgresHealthCheck(EcommerceDbContext dbContext) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        var canConnect = await dbContext.Database.CanConnectAsync(cancellationToken);
        return canConnect
            ? HealthCheckResult.Healthy("PostgreSQL is available.")
            : HealthCheckResult.Unhealthy("PostgreSQL is unavailable.");
    }
}
