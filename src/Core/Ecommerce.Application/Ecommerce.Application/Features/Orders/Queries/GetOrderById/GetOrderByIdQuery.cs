using Ecommerce.Application.Features.Orders.Vms;
using MediatR;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Ecommerce.Application.Features.Orders.Queries.GetOrderById
{
    public class GetOrderByIdQuery : IRequest<OrderVm>
    {
        public int OrderId { get; set; }
        public string? UserName { get; set; }
        public bool IsAdmin { get; set; }

        public GetOrderByIdQuery(int orderId)
        {
            OrderId = orderId == 0 ? throw new ArgumentNullException(nameof(orderId)) : orderId;
        }
    }
}
