namespace Acme.Orders.Contracts;

/// <summary>Body of POST /api/orders. Amounts are integer minor units.</summary>
public sealed record CreateOrderRequest(string CustomerId, string Currency, IReadOnlyList<OrderLineDto> Lines);

public sealed record OrderLineDto(string ProductId, int Quantity, long UnitPriceMinor);

public sealed record OrderDto(
    Guid Id,
    string CustomerId,
    string Status,
    string Currency,
    long TotalMinor,
    IReadOnlyList<OrderLineDto> Lines,
    DateTimeOffset CreatedAt);

/// <summary>Event published on the "order-created" topic. Consumed by billing-worker.</summary>
public sealed record OrderCreated(Guid OrderId, string CustomerId, string Currency, long TotalMinor, DateTimeOffset CreatedAt);
