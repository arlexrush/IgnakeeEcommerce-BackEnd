using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Ecommerce.Messaging.Worker;

public sealed class WorkerReadiness
{
    private int _orderConsumerConnected;
    private int _behaviorConsumerConnected;

    public void SetOrderConsumerConnected(bool connected) =>
        Interlocked.Exchange(ref _orderConsumerConnected, connected ? 1 : 0);

    public void SetBehaviorConsumerConnected(bool connected) =>
        Interlocked.Exchange(ref _behaviorConsumerConnected, connected ? 1 : 0);

    public bool IsReady =>
        Volatile.Read(ref _orderConsumerConnected) == 1 &&
        Volatile.Read(ref _behaviorConsumerConnected) == 1;
}

public sealed class WorkerReadinessHealthCheck(WorkerReadiness readiness) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(readiness.IsReady
            ? HealthCheckResult.Healthy("RabbitMQ consumers are connected.")
            : HealthCheckResult.Unhealthy("RabbitMQ consumers are not both connected."));
}
