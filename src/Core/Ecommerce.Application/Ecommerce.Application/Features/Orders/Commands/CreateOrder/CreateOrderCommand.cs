using Ecommerce.Application.Features.Addresses.Vms;
using Ecommerce.Application.Features.Orders.Vms;
using MediatR;
using System.Text.Json.Serialization;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Ecommerce.Application.Features.Orders.Commands.CreateOrder
{
    public class CreateOrderCommand : IRequest<OrderVm>
    {
        public Guid? ShoppingCartId { get; set; }
        public ShippingAddressVm? AddressVm { get; set; }

        /// <summary>
        /// Clave de idempotencia del intento de compra. Llega por la cabecera
        /// HTTP Idempotency-Key, nunca por el cuerpo; el controlador la asigna.
        /// </summary>
        [JsonIgnore]
        public string? IdempotencyKey { get; set; }

    }
}
