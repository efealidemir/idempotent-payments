using System.Net.Http.Json;

namespace Payments.IntegrationTests;

public record PaymentDto(Guid Id, decimal Amount, string Currency, string Status);

/// <summary>Small helpers so the tests read like the HTTP calls a real client makes.</summary>
public static class ApiClient
{
    public static HttpRequestMessage CreatePayment(string merchantId, string idempotencyKey,
        decimal amount = 49.90m, string currency = "EUR", string cardToken = "tok_visa_4242",
        string? correlationId = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/payments")
        {
            Content = JsonContent.Create(new { amount, currency, cardToken })
        };
        request.Headers.Add("X-Merchant-Id", merchantId);
        request.Headers.Add("Idempotency-Key", idempotencyKey);
        if (correlationId is not null)
            request.Headers.Add("X-Correlation-Id", correlationId);
        return request;
    }

    public static async Task<PaymentDto?> GetPaymentAsync(HttpClient client, string merchantId, Guid id)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/payments/{id}");
        request.Headers.Add("X-Merchant-Id", merchantId);
        using var response = await client.SendAsync(request);
        return response.IsSuccessStatusCode ? await response.Content.ReadFromJsonAsync<PaymentDto>() : null;
    }

    /// <summary>Polls until the worker has moved the payment to the expected status, or fails after the timeout.</summary>
    public static async Task<PaymentDto> WaitForStatusAsync(HttpClient client, string merchantId, Guid id,
        string expectedStatus, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        PaymentDto? last = null;

        while (DateTime.UtcNow < deadline)
        {
            last = await GetPaymentAsync(client, merchantId, id);
            if (last?.Status == expectedStatus)
                return last;
            await Task.Delay(TimeSpan.FromMilliseconds(250));
        }

        throw new TimeoutException(
            $"Payment {id} did not reach '{expectedStatus}' within {timeout.TotalSeconds:0} s (last status: {last?.Status ?? "not found"}).");
    }
}
