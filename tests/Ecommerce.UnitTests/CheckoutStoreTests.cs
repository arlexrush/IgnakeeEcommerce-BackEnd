using Ecommerce.Application.Exceptions;
using Ecommerce.Application.Features.Orders.Commands.CreateOrder;
using Ecommerce.Application.Persistence;
using Ecommerce.Domain;
using Ecommerce.Infrastructure.Checkout;
using Ecommerce.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Ecommerce.Application.Contracts.Infrastructure;
using Ecommerce.Application.Models.Messaging;

namespace Ecommerce.UnitTests;

/// <summary>
/// Pruebas de aceptación del diseño checkout (docs/checkout-idempotencia-reserva-outbox.md)
/// a nivel de puerto de persistencia y dispatcher, sobre SQLite para ejercitar
/// ExecuteUpdate condicional y transacciones reales. La concurrencia real entre
/// dos transacciones Postgres y el handler completo quedan NOT_RUN sin SDK/CI.
/// </summary>
public sealed class CheckoutStoreTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly EcommerceDbContext _context;
    private readonly CheckoutStore _store;
    private static readonly DateTimeOffset Now = new(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);

    public CheckoutStoreTests()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        _connection.Open();
        var options = new DbContextOptionsBuilder<EcommerceDbContext>()
            .UseSqlite(_connection)
            .Options;
        _context = new EcommerceDbContext(options);
        _context.Database.EnsureCreated();
        _store = new CheckoutStore(_context);
    }

    public void Dispose()
    {
        _context.Dispose();
        _connection.Dispose();
    }

    private async Task<Product> SeedProductAsync(int stock)
    {
        var product = new Product { ProductName = "Cemento", Stock = stock, Price = 10m };
        _context.Products!.Add(product);
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
        return product;
    }

    private static Order NewOrder(string buyer) => new()
    {
        BuyerUserName = buyer,
        BuyerName = buyer,
        OrderAddress = new OrderAddress { UserName = buyer, Country = "España", City = "Valencia" },
        ParTaxItems = new List<ParTaxItem>(),
        SubTotal = 10m,
        Total = 10m
    };

    private CheckoutPersistRequest PersistRequest(
        string buyer, string key, Order order, int productId, int quantity, bool isNew = true) =>
        new(buyer, key, order,
            new List<OrderItem> { new() { ProductId = productId, productName = "Cemento", Price = 10m, Quantity = quantity } },
            ShippingOperator: null, IsNewOrder: isNew, NowUtc: Now,
            OutboxEventType: "orders.created", OutboxRoutingKey: "orders.created",
            OutboxPayloadFactory: orderId => $"{{\"orderId\":{orderId}}}");

    [Fact]
    public async Task Acceptance1_SameKeyTwice_SecondClaimReplaysSameOrder()
    {
        var product = await SeedProductAsync(stock: 5);
        var claim = await _store.ClaimAsync("buyer", "key-1", "hash", Now);
        Assert.Equal(IdempotencyClaimStatus.Claimed, claim.Status);

        var order = NewOrder("buyer");
        await _store.PersistCheckoutAsync(PersistRequest("buyer", "key-1", order, product.Id!.Value, 1));

        var replay = await _store.ClaimAsync("buyer", "key-1", "hash", Now.AddMinutes(1));
        Assert.Equal(IdempotencyClaimStatus.Replay, replay.Status);
        Assert.Equal(order.Id, replay.OrderId);
        Assert.Equal(1, await _context.Orders!.CountAsync());
        Assert.Equal(1, await _context.OutboxMessages.CountAsync());
    }

    [Fact]
    public async Task Acceptance2_SameKeyDifferentPayload_Conflict()
    {
        await _store.ClaimAsync("buyer", "key-1", "hash-a", Now);
        var conflict = await _store.ClaimAsync("buyer", "key-1", "hash-b", Now);
        Assert.Equal(IdempotencyClaimStatus.PayloadConflict, conflict.Status);
    }

    [Fact]
    public async Task Acceptance3_InsufficientStockOnOneLine_NoPartialDiscount()
    {
        var plenty = await SeedProductAsync(stock: 10);
        var scarce = await SeedProductAsync(stock: 1);
        await _store.ClaimAsync("buyer", "key-1", "hash", Now);
        var order = NewOrder("buyer");
        var request = new CheckoutPersistRequest("buyer", "key-1", order,
            new List<OrderItem>
            {
                new() { ProductId = plenty.Id!.Value, Price = 10m, Quantity = 2 },
                new() { ProductId = scarce.Id!.Value, Price = 10m, Quantity = 5 }
            },
            null, IsNewOrder: true, NowUtc: Now,
            OutboxPayloadFactory: orderId => "{}");

        await Assert.ThrowsAsync<InsufficientStockException>(() => _store.PersistCheckoutAsync(request));

        _context.ChangeTracker.Clear();
        Assert.Equal(10, (await _context.Products!.FindAsync(plenty.Id))!.Stock);
        Assert.Equal(1, (await _context.Products!.FindAsync(scarce.Id))!.Stock);
        Assert.Equal(0, await _context.Orders!.CountAsync());
        Assert.Equal(0, await _context.OutboxMessages.CountAsync());
    }

    [Fact]
    public async Task Acceptance4_LastUnit_FirstReservesSecondGetsAvailabilityError()
    {
        var product = await SeedProductAsync(stock: 1);
        await _store.ClaimAsync("buyer-a", "key-a", "hash", Now);
        await _store.PersistCheckoutAsync(PersistRequest("buyer-a", "key-a", NewOrder("buyer-a"), product.Id!.Value, 1));

        await _store.ClaimAsync("buyer-b", "key-b", "hash", Now);
        await Assert.ThrowsAsync<InsufficientStockException>(() =>
            _store.PersistCheckoutAsync(PersistRequest("buyer-b", "key-b", NewOrder("buyer-b"), product.Id.Value, 1)));

        _context.ChangeTracker.Clear();
        Assert.Equal(0, (await _context.Products!.FindAsync(product.Id))!.Stock);
    }

    [Fact]
    public async Task Acceptance5_ReservationExpiry_ReleasesStock()
    {
        var product = await SeedProductAsync(stock: 3);
        await _store.ClaimAsync("buyer", "key-1", "hash", Now);
        await _store.PersistCheckoutAsync(PersistRequest("buyer", "key-1", NewOrder("buyer"), product.Id!.Value, 2));
        _context.ChangeTracker.Clear();
        Assert.Equal(1, (await _context.Products!.FindAsync(product.Id))!.Stock);

        await CheckoutMaintenanceService.ExpireReservationsAsync(_context, Now.AddMinutes(21), default);

        _context.ChangeTracker.Clear();
        Assert.Equal(3, (await _context.Products!.FindAsync(product.Id))!.Stock);
        Assert.Equal(StockReservationStatus.Expired,
            (await _context.StockReservations.SingleAsync()).Status);
    }

    [Fact]
    public async Task Acceptance6_BrokerDown_EventStaysInOutboxAndPublishesLaterWithSameId()
    {
        var product = await SeedProductAsync(stock: 2);
        await _store.ClaimAsync("buyer", "key-1", "hash", Now);
        await _store.PersistCheckoutAsync(PersistRequest("buyer", "key-1", NewOrder("buyer"), product.Id!.Value, 1));
        var messageId = (await _context.OutboxMessages.SingleAsync()).Id;

        var failing = new FakePublisher(fail: true);
        var dispatcher = new OutboxDispatcher(_context, failing, NullLogger<OutboxDispatcher>.Instance);
        Assert.Equal(0, await dispatcher.DispatchPendingAsync());
        var stored = await _context.OutboxMessages.SingleAsync();
        Assert.Null(stored.PublishedAtUtc);
        Assert.Equal(1, stored.Attempts);

        var working = new FakePublisher(fail: false);
        dispatcher = new OutboxDispatcher(_context, working, NullLogger<OutboxDispatcher>.Instance);
        Assert.Equal(1, await dispatcher.DispatchPendingAsync());
        Assert.Equal(messageId, working.LastMessageId);
        Assert.NotNull((await _context.OutboxMessages.SingleAsync()).PublishedAtUtc);
    }

    [Fact]
    public async Task ReusePending_RenewsReservationWithoutDoubleDiscountOrSecondEvent()
    {
        var product = await SeedProductAsync(stock: 5);
        await _store.ClaimAsync("buyer", "key-1", "hash", Now);
        var order = NewOrder("buyer");
        await _store.PersistCheckoutAsync(PersistRequest("buyer", "key-1", order, product.Id!.Value, 2));
        _context.ChangeTracker.Clear();
        Assert.Equal(3, (await _context.Products!.FindAsync(product.Id))!.Stock);

        var pending = await _store.GetOrderAsync(order.Id!.Value);
        await _store.ClaimAsync("buyer", "key-2", "hash-2", Now.AddMinutes(10));
        await _store.PersistCheckoutAsync(
            PersistRequest("buyer", "key-2", pending!, product.Id.Value, 2, isNew: false));

        _context.ChangeTracker.Clear();
        Assert.Equal(3, (await _context.Products!.FindAsync(product.Id))!.Stock);
        Assert.Equal(1, await _context.Orders!.CountAsync());
        Assert.Equal(1, await _context.OutboxMessages.CountAsync());
        var active = await _context.StockReservations
            .Where(x => x.Status == StockReservationStatus.Active).SingleAsync();
        Assert.Equal(Now.AddMinutes(10) + CheckoutPolicy.ReservationTtl, active.ExpiresAtUtc);
    }

    [Fact]
    public async Task FailedAttempt_SameKeyCanRetry_AndExpiredKeyIsReusable()
    {
        await _store.ClaimAsync("buyer", "key-1", "hash", Now);
        await _store.MarkFailedAsync("buyer", "key-1");
        var retry = await _store.ClaimAsync("buyer", "key-1", "hash", Now.AddMinutes(1));
        Assert.Equal(IdempotencyClaimStatus.Claimed, retry.Status);

        await _store.MarkFailedAsync("buyer", "key-1");
        var afterRetention = await _store.ClaimAsync("buyer", "key-1", "other-hash", Now.AddHours(25));
        Assert.Equal(IdempotencyClaimStatus.Claimed, afterRetention.Status);
    }

    [Fact]
    public void PayloadHash_StableAndCompatibilityKeyDerivedFromBuyerAndCart()
    {
        var cartId = Guid.NewGuid();
        Assert.Equal(
            CheckoutIdempotency.ComputePayloadHash(cartId, null),
            CheckoutIdempotency.ComputePayloadHash(cartId, null));
        Assert.NotEqual(
            CheckoutIdempotency.DeriveCompatibilityKey("buyer-a", cartId),
            CheckoutIdempotency.DeriveCompatibilityKey("buyer-b", cartId));
        Assert.Equal(TimeSpan.FromMinutes(20), CheckoutPolicy.ReservationTtl);
        Assert.Equal(TimeSpan.FromHours(24), CheckoutPolicy.IdempotencyRetention);
    }

    private sealed class FakePublisher : IIntegrationEventPublisher
    {
        private readonly bool _fail;
        public Guid? LastMessageId { get; private set; }
        public FakePublisher(bool fail) => _fail = fail;

        public Task PublishAsync<TEvent>(TEvent integrationEvent, string routingKey, CancellationToken cancellationToken = default)
            where TEvent : class, IIntegrationEvent => throw new NotSupportedException();

        public Task PublishEnvelopeAsync(Guid messageId, string eventType, int contractVersion,
            string routingKey, string payloadJson, DateTimeOffset occurredOnUtc,
            CancellationToken cancellationToken = default)
        {
            if (_fail) throw new InvalidOperationException("broker down");
            LastMessageId = messageId;
            return Task.CompletedTask;
        }
    }
}
