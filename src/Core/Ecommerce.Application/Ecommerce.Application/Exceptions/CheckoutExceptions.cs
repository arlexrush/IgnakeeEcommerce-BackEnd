namespace Ecommerce.Application.Exceptions;

/// <summary>Misma clave de idempotencia con payload distinto, o intento aún en curso. HTTP 409.</summary>
public class CheckoutConflictException : ApplicationException
{
    public CheckoutConflictException(string message) : base(message) { }
}

/// <summary>Stock insuficiente en una línea del checkout. HTTP 409, sin descuento parcial.</summary>
public class InsufficientStockException : ApplicationException
{
    public int ProductId { get; }

    public InsufficientStockException(int productId)
        : base($"Insufficient stock for product {productId}.")
    {
        ProductId = productId;
    }
}
