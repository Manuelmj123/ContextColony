using System.Text.Json;
using Acme.Orders.Contracts;
using Acme.Orders.Data;
using Acme.Orders.Messaging;
using Acme.Orders.Payments;
using Microsoft.AspNetCore.Mvc;

namespace Acme.Orders.Controllers;

[ApiController]
[Route("api/[controller]")]
public class OrdersController(OrderDbContext db, OrderQueries queries, StripePaymentsClient stripe) : ControllerBase
{
    /// <summary>Business rule: orders above this total (in EUR minor units) require manual approval.</summary>
    public const long ManualApprovalThresholdMinor = 10_000_00;

    [HttpGet]
    public async Task<ActionResult<IEnumerable<OrderDto>>> List([FromQuery] string customerId, CancellationToken ct)
    {
        var orders = await queries.ListForCustomerAsync(customerId, ct);
        return Ok(orders.Select(ToDto));
    }

    [HttpGet("{id}")]
    public async Task<ActionResult<OrderDto>> Get(Guid id, CancellationToken ct)
    {
        var order = await db.Orders.FindAsync([id], ct);
        return order is null ? NotFound() : Ok(ToDto(order));
    }

    [HttpPost]
    public async Task<ActionResult<OrderDto>> Create(CreateOrderRequest request, CancellationToken ct)
    {
        if (request.Lines.Count == 0) return ValidationProblem("An order needs at least one line.");

        var order = new Order
        {
            CustomerId = request.CustomerId,
            Currency = request.Currency.ToUpperInvariant(),
            TotalMinor = request.Lines.Sum(l => l.UnitPriceMinor * l.Quantity),
            LinesJson = JsonSerializer.Serialize(request.Lines),
        };

        var needsApproval = order.Currency == "EUR" && order.TotalMinor > ManualApprovalThresholdMinor;
        if (needsApproval)
        {
            order.Status = OrderStatus.AwaitingApproval;
        }
        else
        {
            order.PaymentIntentId = await stripe.CreatePaymentIntentAsync(order.Id, order.TotalMinor, order.Currency, ct);
        }

        db.Orders.Add(order);
        // Outbox pattern (ADR 0001): the event is stored in the same transaction and dispatched later.
        db.Outbox.Add(new OutboxMessage
        {
            Topic = Topics.OrderCreated,
            Payload = JsonSerializer.Serialize(new OrderCreated(order.Id, order.CustomerId, order.Currency, order.TotalMinor, order.CreatedAt)),
        });
        await db.SaveChangesAsync(ct);

        var dto = ToDto(order);
        return needsApproval ? Accepted(dto) : CreatedAtAction(nameof(Get), new { id = order.Id }, dto);
    }

    private static OrderDto ToDto(Order o) => new(
        o.Id, o.CustomerId, o.Status.ToString(), o.Currency, o.TotalMinor,
        JsonSerializer.Deserialize<List<OrderLineDto>>(o.LinesJson) ?? [], o.CreatedAt);
}
