using AutoMapper;
using Ecommerce.Application.Contracts.Identity;
using Ecommerce.Application.Contracts.Infrastructure;
using Ecommerce.Application.Exceptions;
using Ecommerce.Application.Features.Orders.Vms;
using Ecommerce.Application.Models.Payment;
using Ecommerce.Application.Models.Messaging;
using Ecommerce.Application.Models.Shipping;
using Ecommerce.Application.Models.Shipping.Correos;
using Ecommerce.Application.Persistence;
using Ecommerce.Domain;
using MediatR;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Microsoft.Extensions.Logging;
using Stripe;
using System.Diagnostics;
using System.Linq.Expressions;
using System.Text.Json;
using Address = Ecommerce.Domain.Address;
using Product = Ecommerce.Domain.Product;

namespace Ecommerce.Application.Features.Orders.Commands.CreateOrder
{
    public class CreateOrderCommandHandler : IRequestHandler<CreateOrderCommand, OrderVm>
    {
        private readonly IUnitOfWork? _unitOfWork;
        private readonly ITaxService? _taxService;
        private readonly IMapper? _mapper;
        private readonly IAuthService? _authService;
        private readonly IShippingManagementService _shippingManagementService;
        private readonly ICorreosService? _correosService;
        private readonly UserManager<User>? _userManager;
        private readonly StripeSettings? _stripeSettings;
        private readonly ICheckoutStore _checkoutStore;
        private readonly ILogger<CreateOrderCommandHandler> _logger;

        public CreateOrderCommandHandler(IUnitOfWork? unitOfWork,
                                        IMapper? mapper,
                                        IAuthService? authService,
                                        ICorreosService? correosService,
                                        IShippingManagementService shippingManagementService,
                                        UserManager<User>? userManager,
                                        ITaxService? taxService,
                                         IOptions<StripeSettings>? stripeSettings,
                                         ICheckoutStore checkoutStore,
                                         ILogger<CreateOrderCommandHandler> logger)
        {
            _unitOfWork = unitOfWork;
            _mapper = mapper;
            _authService = authService;
            _userManager = userManager;
            _correosService = correosService;
            _stripeSettings = stripeSettings!.Value;
            _taxService = taxService;
            _shippingManagementService = shippingManagementService;
            _checkoutStore = checkoutStore ?? throw new ArgumentNullException(nameof(checkoutStore));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        }

        public async Task<OrderVm> Handle(CreateOrderCommand request, CancellationToken cancellationToken)
        {
            var buyerUserName = _authService!.GetSessionUser();
            var nowUtc = DateTimeOffset.UtcNow;

            // Idempotencia (ECOM-REQ-ERR): clave por intento de compra.
            // Ventana de compatibilidad: sin cabecera se deriva de comprador+carrito y se avisa.
            var idempotencyKey = request.IdempotencyKey;
            if (!CheckoutIdempotency.IsValidKey(idempotencyKey))
            {
                idempotencyKey = CheckoutIdempotency.DeriveCompatibilityKey(buyerUserName, request.ShoppingCartId);
                _logger.LogWarning(
                    "CreateOrder without Idempotency-Key header for buyer {BuyerUserName}; compatibility key derived. Clients must send Idempotency-Key.",
                    buyerUserName);
            }

            var payloadHash = CheckoutIdempotency.ComputePayloadHash(request.ShoppingCartId, request.AddressVm);
            var claim = await _checkoutStore.ClaimAsync(buyerUserName, idempotencyKey!, payloadHash, nowUtc, cancellationToken);

            switch (claim.Status)
            {
                case IdempotencyClaimStatus.PayloadConflict:
                    throw new CheckoutConflictException("Idempotency-Key was already used with a different payload.");
                case IdempotencyClaimStatus.InProgress:
                    throw new CheckoutConflictException("A checkout with this Idempotency-Key is still in progress; retry shortly.");
                case IdempotencyClaimStatus.Replay:
                    var existingOrder = await _checkoutStore.GetOrderAsync(claim.OrderId!.Value, cancellationToken)
                        ?? throw new CheckoutConflictException("Idempotency-Key points to a missing order.");
                    // Si el intento anterior cayó tras persistir y antes del intent, se reanuda aquí.
                    await EnsurePaymentIntentAsync(existingOrder, buyerUserName, idempotencyKey!, updateAmount: false, cancellationToken);
                    return _mapper!.Map<OrderVm>(existingOrder);
            }

            try
            {
                return await HandleClaimedAsync(request, buyerUserName, idempotencyKey!, nowUtc, cancellationToken);
            }
            catch (Exception)
            {
                await _checkoutStore.MarkFailedAsync(buyerUserName, idempotencyKey!, cancellationToken);
                throw;
            }
        }

        private async Task EnsurePaymentIntentAsync(
            Order order, string buyerUserName, string idempotencyKey, bool updateAmount, CancellationToken cancellationToken)
        {
            var service = new PaymentIntentService();
            if (String.IsNullOrEmpty(order.PaymentIntentId))
            {
                var countryNamePayment = order.OrderAddress?.Country;
                Country countryPayment = await _unitOfWork!.Repository<Country>()
                    .GetEntityAsync(x => x.Name!.Equals(countryNamePayment), null, false);
                var options = new PaymentIntentCreateOptions()
                {
                    Amount = checked((long)Math.Round((order.Total ?? 0m) * 100m, MidpointRounding.ToEven)),
                    Currency = countryPayment?.Currency == null ? "usd" : countryPayment.Currency,
                    PaymentMethodTypes = new List<string>() { "card" },
                    Metadata = new Dictionary<string, string> { ["order_id"] = order.Id!.Value.ToString() },
                };
                // Idempotencia también en Stripe: un reintento no crea un segundo intent.
                var requestOptions = new RequestOptions { IdempotencyKey = $"{buyerUserName}:{idempotencyKey}" };
                var intent = await service.CreateAsync(options, requestOptions, cancellationToken);
                await _checkoutStore.SavePaymentIntentAsync(
                    order.Id!.Value, intent.Id, intent.ClientSecret, _stripeSettings!.Publishablekey, cancellationToken);
                order.SetPaymentDetails(intent.Id, intent.ClientSecret, _stripeSettings.Publishablekey);
            }
            else if (updateAmount)
            {
                var options = new PaymentIntentUpdateOptions()
                {
                    Amount = checked((long)Math.Round((order.Total ?? 0m) * 100m, MidpointRounding.ToEven)),
                };
                await service.UpdateAsync(order.PaymentIntentId, options, null, cancellationToken);
            }
        }

        private async Task<OrderVm> HandleClaimedAsync(
            CreateOrderCommand request, string buyerUserName, string idempotencyKey,
            DateTimeOffset nowUtc, CancellationToken cancellationToken)
        {

            // Pedido Pending previo: se reutiliza, no se borra ni se sustituye
            // (decisión del propietario, 2026-12-23). Su reserva se renueva a
            // 20 minutos al persistir el checkout reclamado.
            var pendingIncludes = new List<Expression<Func<Order, object>>>
            {
                x => x.OrderItems!,
                x => x.OrderAddress!,
                x => x.ParTaxItems!
            };
            var orderPending = await _unitOfWork!.Repository<Order>().GetEntityAsync(
                x => x.BuyerUserName == buyerUserName && x.orderStatus == OrderStatus.Pending,
                pendingIncludes,
                false);
            var isNewOrder = orderPending is null;

            var includes = new List<Expression<Func<ShoppingCart, object>>>();
            includes.Add(x => x.ShoppingCartItems!.OrderBy(x => x.ProductName));
            ShoppingCart shoppingCart;
            try
            {
                shoppingCart = await _unitOfWork!.Repository<ShoppingCart>().GetEntityAsync(x => x.ShoppingCartMasterId == request.ShoppingCartId,
                                                                                            includes,
                                                                                            false);
                if (shoppingCart is null)
                {
                    throw new Exception("Not Found Shopping Cart");
                }
            }
            catch (Exception)
            {
                throw;
            }

            //if(shoppingCart is not null)
            //{
            //    throw new InvalidOperationException("Exist an shopping Cart with similar id");
            //}

            var user = await _userManager!.FindByNameAsync(_authService!.GetSessionUser());
            if (user is null)
            {
                throw new InvalidOperationException("User without authentication");
            }

            var address = await _unitOfWork.Repository<Address>().GetEntityAsync(u => u.UserName == user.UserName, null, false);
            OrderAddress orderAddress = new OrderAddress()
            {
                UserName = user.UserName,
                City = request.AddressVm?.City ?? address?.City,
                Country = request.AddressVm?.Country ?? address?.Country,
                CreatedBy = _authService.GetSessionUser(),
                CreatedDate = DateTime.UtcNow,
                PostalCode = request.AddressVm?.PostalCode ?? address?.PostalCode,
                Region = request.AddressVm?.Region ?? address?.Region,
                UserAddress = request.AddressVm?.Address ?? address?.UserAddress
            };


            List<decimal> montoItems = new List<decimal>();
            List<decimal> montoTaxes = new List<decimal>();
            List<int> pesosItems = new List<int>();
            List<ParTaxItem> parTaxItems = new List<ParTaxItem>();
            List<ParTaxItem> taxSubTotals = new List<ParTaxItem>();
            Product product;
            foreach (ShoppingCartItem item in shoppingCart!.ShoppingCartItems!)
            {
                int productId = item.ProductId;

                try
                {
                    product = await _unitOfWork.Repository<Product>().GetByIdAsync(productId);
                }
                catch (Exception ex)
                {
                    throw new InvalidOperationException("Failed to load the product while creating the order.", ex);
                }

                //string countryName = product!.CountrySell!;
                string countryName = orderAddress.Country!;
                var includesDimensions = new List<Expression<Func<Product, object>>>();
                includesDimensions.Add(x => x.ProductDimension!);
                var productDimension = await _unitOfWork!.Repository<Product>().GetEntityAsync(x => x.Id == productId,
                                                                                                includesDimensions,
                                                                                                false);
                int pesoItem = productDimension.ProductDimension!.Weight;

                pesosItems.Add(pesoItem);
                Country country = await _unitOfWork.Repository<Country>().GetEntityAsync(x => x.Name!.Equals(countryName), null, false);
                int? countryId = country.Id;
                string currency = country.Currency!;
                List<Tax>? tasasTaxRequest = new List<Tax>();
                try
                {
                    tasasTaxRequest = await _taxService!.GetTaxesByCountryByProduct(countryId, productId);
                }
                catch (Exception ex)
                {

                }

                Tax selectTaxRequest = new Tax();
                try
                {
                    selectTaxRequest = await _taxService!.SelectTax(tasasTaxRequest, productId, (int)countryId!);
                }
                catch (Exception ex)
                {

                }

                //if (!tasasTaxRequest.Any())
                //{
                //    decimal percentageTaxDefault = 21;
                //    Tax taxDefault = new Tax()
                //    {
                //        Percentage = percentageTaxDefault
                //    };
                //    tasasTaxRequest.Add(taxDefault);
                //    tasasTax= tasasTaxRequest;
                //}
                //else
                //{
                //    //tasasTax = tasasTaxRequest;
                //    tasasTax.Add(selectTaxRequest);
                //}

                List<Tax> tasasTax = new List<Tax>();
                tasasTax.Add(selectTaxRequest);
                var montoItem = Math.Round(item.Price * item.Quantity, 2);
                montoItems.Add(montoItem);
                var montoWithTax = tasasTax.Select(x => ((x.Percentage / 100) * montoItem)).ToList().Sum();
                var montotax = Math.Round((decimal)((montoWithTax!)), 2);
                montoTaxes.Add(montotax);
                ParTaxItem parTaxItem = new ParTaxItem() { TaxName = tasasTax.ElementAt(0).Name, TaxPercentage = tasasTax.ElementAt(0).Percentage, MontoItem = montoItem, TotalMontoItem = Math.Round((decimal)((tasasTax.ElementAt(0).Percentage! / 100) * montoItem!), 2) };
                parTaxItems.Add(parTaxItem);
            }
            var taxesGrouped = parTaxItems.GroupBy(x => x.TaxName).Select(g => new { TaxName = g.Key, SubTotal = g.Sum(z => z.TotalMontoItem) }).ToList();
            foreach (var tax in taxesGrouped)
            {
                taxSubTotals.Add(new ParTaxItem() { TaxName = tax.TaxName, MontoItem = null, TaxPercentage = null, TotalMontoItem = tax.SubTotal });
            }
            //var subTotal =Math.Round(shoppingCart!.ShoppingCartItems!.Sum(x => x.Price * x.Quantity), 2);
            //var taxes = Math.Round(subTotal * Convert.ToDecimal(0.18));
            var pesoGraims = pesosItems.Count == 0 ? 1000 : pesosItems.Sum();
            var subTotal = montoItems.Sum();
            var taxes = montoTaxes.Sum();


            // Selecting tarifa

            PropertyInformation tarifaShipping;

            try
            {
                tarifaShipping = await _shippingManagementService.SelectShippingTarifa(address, pesoGraims, shoppingCart);
            }
            catch (Exception ex)
            {
                throw;
            }


            // Correos Shipping Service

            //var calculaTarifaRequest = new CalculaTarifa()
            //{
            //    CodEtiquetador = "",
            //    CPDestinatario = address.PostalCode,
            //    CPRemitente = "46017",
            //    FechaOperacion = DateTime.UtcNow,
            //    IdiomaErrores = "SP",
            //    TipoPeso = "R",
            //    Valor = pesoGraims,
            //    CodProducto = shoppingCart.Id.ToString()
            //};
            //RespuestaCalculaTarifa tarifaCorreosResponse;
            //decimal shipping;
            //try
            //{
            //    tarifaCorreosResponse = await _correosService!.CalculaTarifaAsync(calculaTarifaRequest);

            //}
            //catch(Exception ex)
            //{
            //    tarifaCorreosResponse = new RespuestaCalculaTarifa() { Tarifa="0" };
            //}

            //// get Operator

            //var shippingOperators = await _unitOfWork.Repository<ShippingOperator>().GetAsync(x=>x.Country!.Name==address.Country);


            // Cost Calculations By Correos Shipping Service
            var tarifaCorreos = tarifaShipping.TarifaShipping;
            var shippingCorreos = tarifaCorreos;
            var shipping = shippingCorreos == 0 ? 10 : shippingCorreos;
            var total = subTotal + taxes + shipping;



            // Creating or setting address to shipping

            var buyerName = $"{user.Name} {user.LastName}";

            var addressUserList = await _unitOfWork.Repository<Address>().GetAsync(u => u.UserName == user.UserName);
            Address newAddress = new Address();
            List<Address> newAddresses = new List<Address>();
            foreach (var x in addressUserList)
            {

                if (orderAddress.UserName == x.UserName &&
                    orderAddress.City == x.City &&
                    orderAddress.Country == x.Country &&
                    orderAddress.PostalCode == x.PostalCode &&
                    orderAddress.Region == x.Region &&
                    orderAddress.UserAddress == x.UserAddress)
                {
                    orderAddress.UserName = x.UserName;
                    orderAddress.City = x.City;
                    orderAddress.Country = x.Country;
                    orderAddress.PostalCode = x.PostalCode;
                    orderAddress.Region = x.Region;
                    orderAddress.UserAddress = x.UserAddress;
                }
                else
                {
                    newAddress.UserName = orderAddress.UserName;
                    newAddress.City = orderAddress.City;
                    newAddress.Country = orderAddress.Country;
                    newAddress.PostalCode = orderAddress.PostalCode;
                    newAddress.Region = orderAddress.Region;
                    newAddress.UserAddress = orderAddress.UserAddress;
                    await _unitOfWork.Repository<Address>().AddAsync(newAddress);
                    break;
                }
            }

            // Pedido nuevo o Pending reutilizado con precios/items actualizados.
            Order order;
            if (isNewOrder)
            {
                order = new Order()
                {
                    BuyerName = buyerName,
                    BuyerUserName = user.UserName,
                    OrderAddress = orderAddress,
                    ParTaxItems = taxSubTotals,
                    WeightOrder = pesoGraims,
                };
            }
            else
            {
                order = orderPending!;
                order.BuyerName = buyerName;
                if (order.OrderAddress is null)
                {
                    order.OrderAddress = orderAddress;
                }
                else
                {
                    order.OrderAddress.UserName = orderAddress.UserName;
                    order.OrderAddress.City = orderAddress.City;
                    order.OrderAddress.Country = orderAddress.Country;
                    order.OrderAddress.PostalCode = orderAddress.PostalCode;
                    order.OrderAddress.Region = orderAddress.Region;
                    order.OrderAddress.UserAddress = orderAddress.UserAddress;
                }
                order.ParTaxItems = taxSubTotals;
                order.WeightOrder = pesoGraims;
            }
            order.ApplyPricing(subTotal, taxes, shipping);
            order.SetShippingDetails(tarifaShipping.OperatorName, shipping, pesoGraims);

            var items = new List<OrderItem>();
            foreach (var shoppingElement in shoppingCart.ShoppingCartItems!)
            {
                items.Add(new OrderItem()
                {
                    productName = shoppingElement.ProductName,
                    ProductId = shoppingElement.ProductId,
                    ImageUrl = shoppingElement.ProductPicture,
                    Price = shoppingElement.Price,
                    Quantity = shoppingElement.Quantity,
                    OrderId = order.Id ?? 0,
                });
            }

            ShippingOperator? newShoppingOperator = null;
            if (isNewOrder)
            {
                newShoppingOperator = _mapper!.Map<ShippingOperator>(tarifaShipping);
                newShoppingOperator.OperatorStatus = true;
                newShoppingOperator.CountryName = order.OrderAddress!.Country;
            }

            // Una sola transacción: reserva atómica de stock (20 min) + pedido +
            // items + outbox OrderCreated + cierre de idempotencia. Si una línea
            // no tiene stock, rollback completo sin descuento parcial.
            await _checkoutStore.PersistCheckoutAsync(new CheckoutPersistRequest(
                BuyerUserName: buyerUserName,
                IdempotencyKey: idempotencyKey,
                Order: order,
                Items: items,
                ShippingOperator: newShoppingOperator,
                IsNewOrder: isNewOrder,
                NowUtc: nowUtc,
                OutboxEventType: "orders.created",
                OutboxRoutingKey: "orders.created",
                OutboxContractVersion: 1,
                OutboxPayloadFactory: orderId => JsonSerializer.Serialize(
                    new OrderCreatedIntegrationEvent(
                        orderId,
                        order.BuyerUserName!,
                        order.Total ?? 0m,
                        order.orderStatus.ToString(),
                        order.PaymentIntentId,
                        items.Select(item => new OrderCreatedItem(item.ProductId, item.productName, item.Price ?? 0m, item.Quantity)).ToArray()),
                    new JsonSerializerOptions(JsonSerializerDefaults.Web))),
                cancellationToken);

            // Intent de pago tras persistir; si Stripe falla, el replay con la
            // misma clave reanuda este paso sin duplicar pedido ni reserva.
            await EnsurePaymentIntentAsync(order, buyerUserName, idempotencyKey, updateAmount: !isNewOrder, cancellationToken);

            var response = _mapper!.Map<OrderVm>(order);
            return response;
        }
    }
}
