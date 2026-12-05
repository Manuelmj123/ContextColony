namespace Acme.Orders.Payments;

/// <summary>Creates Stripe PaymentIntents. The API key is read from configuration (Stripe:SecretKey), never hardcoded.</summary>
public sealed class StripePaymentsClient(HttpClient http, IConfiguration configuration)
{
    public async Task<string> CreatePaymentIntentAsync(Guid orderId, long amountMinor, string currency, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.stripe.com/v1/payment_intents")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["amount"] = amountMinor.ToString(),
                ["currency"] = currency.ToLowerInvariant(),
                ["metadata[order_id]"] = orderId.ToString(),
            }),
        };
        request.Headers.Authorization = new("Bearer", configuration["Stripe:SecretKey"]);
        // Stripe deduplicates on this key, so retrying a timed-out call is safe.
        request.Headers.Add("Idempotency-Key", $"order-{orderId}");

        using var response = await http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadFromJsonAsync<Dictionary<string, object>>(ct);
        return json!["id"].ToString()!;
    }
}
