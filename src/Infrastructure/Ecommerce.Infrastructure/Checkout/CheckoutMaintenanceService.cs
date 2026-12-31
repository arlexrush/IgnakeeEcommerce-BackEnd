using Ecommerce.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Ecommerce.Infrastructure.Checkout;

/// <summary>
/// Ciclo de mantenimiento del checkout: despacha el outbox, libera reservas
/// expiradas (20 min sin pago confirmado, devolviendo stock) y limpia
/// registros de idempotencia vencidos (24 h).
/// </summary>
public sealed class CheckoutMaintenanceService : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<CheckoutMaintenanceService> _logger;

    public CheckoutMaintenanceService(IServiceScopeFactory scopeFactory, ILogger<CheckoutMaintenanceService> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunOnceAsync(DateTimeOffset.UtcNow, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Checkout maintenance cycle failed.");
            }

            try
            {
                await Task.Delay(Interval, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    internal async Task RunOnceAsync(DateTimeOffset nowUtc, CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<EcommerceDbContext>();
        var dispatcher = scope.ServiceProvider.GetRequiredService<OutboxDispatcher>();

        await dispatcher.DispatchPendingAsync(cancellationToken: cancellationToken);
        await ExpireReservationsAsync(context, nowUtc, cancellationToken);

        var expiredKeys = await context.IdempotencyRecords
            .Where(x => x.ExpiresAtUtc <= nowUtc)
            .ToListAsync(cancellationToken);
        if (expiredKeys.Count > 0)
        {
            context.IdempotencyRecords.RemoveRange(expiredKeys);
            await context.SaveChangesAsync(cancellationToken);
        }
    }

    public static async Task ExpireReservationsAsync(
        EcommerceDbContext context, DateTimeOffset nowUtc, CancellationToken cancellationToken)
    {
        var expired = await context.StockReservations
            .Where(x => x.Status == StockReservationStatus.Active && x.ExpiresAtUtc <= nowUtc)
            .ToListAsync(cancellationToken);
        if (expired.Count == 0)
        {
            return;
        }

        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        foreach (var reservation in expired)
        {
            await context.Products!
                .Where(p => p.Id == reservation.ProductId)
                .ExecuteUpdateAsync(
                    setters => setters.SetProperty(p => p.Stock, p => (p.Stock ?? 0) + reservation.Quantity),
                    cancellationToken);
            reservation.Status = StockReservationStatus.Expired;
        }
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }
}
