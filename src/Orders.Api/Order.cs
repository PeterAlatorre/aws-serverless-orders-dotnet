namespace Orders.Api;

public sealed record CreateOrderRequest(string? CustomerName, string? Product, int Quantity);

public sealed record Order(string Id, string CustomerName, string Product, int Quantity, DateTimeOffset CreatedAt);

public interface IOrderStore
{
    Task<bool> TryCreateAsync(Order order);
    Task<Order?> GetAsync(string id);
}
