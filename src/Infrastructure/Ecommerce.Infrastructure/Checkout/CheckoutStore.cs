using Ecommerce.Application.Exceptions;
using Ecommerce.Application.Persistence;
using Ecommerce.Domain;
using Ecommerce.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ecommerce.Infrastructure.Checkout;

/// <summary>
/// Implementación EF Core del puerto de checkout. Toda la atomicidad vive aquí:
/// reclamo de idempotencia con índice único, reserva condicional de stock,
/// pedido + outbox + cierre de idempotencia en una transacción.
/// </summary>
public sealed class CheckoutStore : ICheckoutStore
{
    private readonly EcommerceDbContext _context;

    public CheckoutStore(EcommerceDbContext context)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
    }

    public async Task<IdempotencyClaim> ClaimAsync(
        string buyerUserName, string key, string payloadHash, DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        var existing = await _context.IdempotencyRecords
            .FirstOrDefaultAsync(x => x.BuyerUserName == buyerUserName && x.Key == key, cancellationToken);

        if (existing is not null && existing.ExpiresAtUtc <= nowUtc)
        {
            // Retención de 24 h cumplida: la clave vuelve a estar disponible.
            _context.IdempotencyRecords.Remove(existing);
            await _context.SaveChangesAsync(cancellationToken);
            existing = null;
        }

        if (existing is not null)
        {
            if (!string.Equals(existing.PayloadHash, payloadHash, StringComparison.Ordinal))
            {
                return new IdempotencyClaim(IdempotencyClaimStatus.PayloadConflict, existing.OrderId);
            }

            switch (existing.Status)
            {
                case IdempotencyRecordStatus.Completed when existing.OrderId is not null:
                    return new IdempotencyClaim(IdempotencyClaimStatus.Replay, existing.OrderId);
                case IdempotencyRecordStatus.InProgress:
                    return new IdempotencyClaim(IdempotencyClaimStatus.InProgress, existing.OrderId);
                case IdempotencyRecordStatus.Failed:
                    existing.Status = IdempotencyRecordStatus.InProgress;
                    existing.CreatedAtUtc = nowUtc;
                    existing.ExpiresAtUtc = nowUtc + CheckoutPolicy.IdempotencyRetention;
                    await _context.SaveChangesAsync(cancellationToken);
                    return new IdempotencyClaim(IdempotencyClaimStatus.Claimed, null);
                default:
                    return new IdempotencyClaim(IdempotencyClaimStatus.InProgress, existing.OrderId);
            }
        }

        _context.IdempotencyRecords.Add(new IdempotencyRecord
        {
            BuyerUserName = buyerUserName,
            Key = key,
            PayloadHash = payloadHash,
            Status = IdempotencyRecordStatus.InProgress,
            CreatedAtUtc = nowUtc,
            ExpiresAtUtc = nowUtc + CheckoutPolicy.IdempotencyRetention
        });

        try
        {
            await _context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // Carrera entre dos reclamos con la misma clave: gana el índice único.
            _context.ChangeTracker.Clear();
            var winner = await _context.IdempotencyRecords.AsNoTracking()
                .FirstOrDefaultAsync(x => x.BuyerUserName == buyerUserName && x.Key == key, cancellationToken);
            if (winner is not null && !string.Equals(winner.PayloadHash, payloadHash, StringComparison.Ordinal))
            {
                return new IdempotencyClaim(IdempotencyClaimStatus.PayloadConflict, winner.OrderId);
            }
            if (winner?.Status == IdempotencyRecordStatus.Completed && winner.OrderId is not null)
            {
                return new IdempotencyClaim(IdempotencyClaimStatus.Replay, winner.OrderId);
            }
            return new IdempotencyClaim(IdempotencyClaimStatus.InProgress, winner?.OrderId);
        }

        return new IdempotencyClaim(IdempotencyClaimStatus.Claimed, null);
    }

    public async Task<Order?> GetOrderAsync(int orderId, CancellationToken cancellationToken = default)
    {
        return await _context.Orders!
            .Include(x => x.OrderItems)
            .Include(x => x.OrderAddress)
            .Include(x => x.ParTaxItems)
            .FirstOrDefaultAsync(x => x.Id == orderId, cancellationToken);
    }

    public async Task PersistCheckoutAsync(CheckoutPersistRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var order = request.Order;
        var lines = request.Items
            .GroupBy(x => x.ProductId)
            .Select(g => new { ProductId = g.Key, Quantity = g.Sum(x => x.Quantity) })
            .ToList();

        await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);

        // Reutilizar Pending: liberar primero su reserva anterior para no
        // descontar dos veces el mismo stock al renovar a 20 minutos.
        if (!request.IsNewOrder && order.Id is not null)
        {
            await ReleaseActiveReservationsAsync(order.Id.Value, StockReservationStatus.Released, cancellationToken);
        }

        // Reserva atómica por línea: actualización condicional Stock >= cantidad.
        // Si una línea falla, la transacción entera se revierte: ningún descuento parcial.
        foreach (var line in lines)
        {
            var affected = await _context.Products!
                .Where(p => p.Id == line.ProductId && p.Stock >= line.Quantity)
                .ExecuteUpdateAsync(
                    setters => setters.SetProperty(p => p.Stock, p => p.Stock - line.Quantity),
                    cancellationToken);
            if (affected == 0)
            {
                throw new InsufficientStockException(line.ProductId);
            }
        }

        if (request.IsNewOrder)
        {
            _context.Orders!.Add(order);
        }
        else
        {
            // Items e impuestos anteriores del Pending reutilizado se sustituyen.
            var oldItems = await _context.OrderItems!
                .Where(x => x.OrderId == order.Id).ToListAsync(cancellationToken);
            _context.OrderItems!.RemoveRange(oldItems);
            var oldTaxItems = await _context.parTaxItems!
                .Where(x => EF.Property<int?>(x, "OrderId") == order.Id)
                .ToListAsync(cancellationToken);
            _context.parTaxItems!.RemoveRange(oldTaxItems);
            _context.Orders!.Update(order);
        }

        await _context.SaveChangesAsync(cancellationToken);

        foreach (var item in request.Items)
        {
            item.OrderId = order.Id ?? 0;
        }
        order.OrderItems = request.Items.ToList();
        _context.OrderItems!.AddRange(request.Items);

        if (request.ShippingOperator is not null)
        {
            request.ShippingOperator.OrderId = order.Id;
            _context.shippingOperators!.Add(request.ShippingOperator);
        }

        foreach (var line in lines)
        {
            _context.StockReservations.Add(new StockReservation
            {
                OrderId = order.Id!.Value,
                ProductId = line.ProductId,
                Quantity = line.Quantity,
                Status = StockReservationStatus.Active,
                CreatedAtUtc = request.NowUtc,
                ExpiresAtUtc = request.NowUtc + CheckoutPolicy.ReservationTtl
            });
        }

        // Outbox en la misma transacción que el pedido (solo al crearlo;
        // reutilizar el Pending no duplica el evento OrderCreated).
        if (request.IsNewOrder && request.OutboxPayloadFactory is not null)
        {
            _context.OutboxMessages.Add(new OutboxMessage
            {
                Id = Guid.NewGuid(),
                EventType = request.OutboxEventType ?? "orders.created",
                RoutingKey = request.OutboxRoutingKey ?? "orders.created",
                ContractVersion = request.OutboxContractVersion,
                Payload = request.OutboxPayloadFactory(order.Id!.Value),
                CreatedAtUtc = request.NowUtc
            });
        }

        var record = await _context.IdempotencyRecords
            .FirstAsync(x => x.BuyerUserName == request.BuyerUserName && x.Key == request.IdempotencyKey, cancellationToken);
        record.Status = IdempotencyRecordStatus.Completed;
        record.OrderId = order.Id;

        await _context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task MarkFailedAsync(string buyerUserName, string key, CancellationToken cancellationToken = default)
    {
        var record = await _context.IdempotencyRecords
            .FirstOrDefaultAsync(x => x.BuyerUserName == buyerUserName && x.Key == key, cancellationToken);
        if (record is not null && record.Status == IdempotencyRecordStatus.InProgress)
        {
            record.Status = IdempotencyRecordStatus.Failed;
            await _context.SaveChangesAsync(cancellationToken);
        }
    }

    public async Task SavePaymentIntentAsync(
        int orderId, string paymentIntentId, string? clientSecret, string? stripeApiKey,
        CancellationToken cancellationToken = default)
    {
        var order = await _context.Orders!.FirstAsync(x => x.Id == orderId, cancellationToken);
        order.SetPaymentDetails(paymentIntentId, clientSecret, stripeApiKey);
        await _context.SaveChangesAsync(cancellationToken);
    }

    public async Task ConvertReservationsAsync(int orderId, CancellationToken cancellationToken = default)
    {
        // El stock ya se descontó al reservar: convertir es solo cerrar la reserva.
        await _context.StockReservations
            .Where(x => x.OrderId == orderId && x.Status == StockReservationStatus.Active)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(x => x.Status, StockReservationStatus.Converted),
                cancellationToken);
    }

    public async Task ReleaseReservationsAsync(int orderId, CancellationToken cancellationToken = default)
    {
        await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);
        await ReleaseActiveReservationsAsync(orderId, StockReservationStatus.Released, cancellationToken);
        await _context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>Devuelve el stock de las reservas activas y las cierra con el estado dado. Requiere transacción del llamador y SaveChanges posterior.</summary>
    internal async Task ReleaseActiveReservationsAsync(
        int orderId, StockReservationStatus closingStatus, CancellationToken cancellationToken)
    {
        var active = await _context.StockReservations
            .Where(x => x.OrderId == orderId && x.Status == StockReservationStatus.Active)
            .ToListAsync(cancellationToken);
        foreach (var reservation in active)
        {
            await _context.Products!
                .Where(p => p.Id == reservation.ProductId)
                .ExecuteUpdateAsync(
                    setters => setters.SetProperty(p => p.Stock, p => (p.Stock ?? 0) + reservation.Quantity),
                    cancellationToken);
            reservation.Status = closingStatus;
        }
    }
}
