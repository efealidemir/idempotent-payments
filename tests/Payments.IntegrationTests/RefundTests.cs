using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Payments.Worker;
using Xunit;
using Xunit.Abstractions;

namespace Payments.IntegrationTests;

[Collection(PaymentsStackCollection.Name)]
public class RefundTests
{
    private static readonly TimeSpan WorkerTimeout = TimeSpan.FromSeconds(90);

    private readonly PaymentsStackFixture _stack;
    private readonly ITestOutputHelper _output;

    public RefundTests(PaymentsStackFixture stack, ITestOutputHelper output)
    {
        _stack = stack;
        _output = output;
    }

    /// <summary>Creates a payment and waits until the worker has authorized (or declined) it.</summary>
    private async Task<(HttpClient Client, string Merchant, Guid PaymentId)> PaymentAsync(
        decimal amount, string expectedStatus = "Authorized", string cardToken = "tok_visa_4242")
    {
        var client = _stack.Api.CreateClient();
        var merchant = "m-" + Guid.NewGuid().ToString("N")[..8];
        using var response = await client.SendAsync(
            ApiClient.CreatePayment(merchant, "pay-1", amount: amount, cardToken: cardToken));
        var payment = (await response.Content.ReadFromJsonAsync<PaymentDto>())!;
        await ApiClient.WaitForStatusAsync(client, merchant, payment.Id, expectedStatus, WorkerTimeout);
        return (client, merchant, payment.Id);
    }

    [Fact]
    public async Task Partial_then_full_refund_flows_through_the_worker()
    {
        var (client, merchant, paymentId) = await PaymentAsync(49.90m);

        using var first = await client.SendAsync(ApiClient.CreateRefund(merchant, paymentId, "refund-1", 20m, "damaged item"));
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        var refund1 = (await first.Content.ReadFromJsonAsync<RefundDto>())!;
        Assert.Equal("Pending", refund1.Status);

        await ApiClient.WaitForRefundStatusAsync(client, merchant, paymentId, refund1.Id, "Succeeded", WorkerTimeout);
        var partially = await ApiClient.WaitForStatusAsync(client, merchant, paymentId, "PartiallyRefunded", WorkerTimeout);
        Assert.Equal(20m, partially.RefundedAmount);
        Assert.Equal(29.90m, partially.RefundableAmount);

        using var second = await client.SendAsync(ApiClient.CreateRefund(merchant, paymentId, "refund-2", 29.90m));
        var refund2 = (await second.Content.ReadFromJsonAsync<RefundDto>())!;
        await ApiClient.WaitForRefundStatusAsync(client, merchant, paymentId, refund2.Id, "Succeeded", WorkerTimeout);

        var refunded = await ApiClient.WaitForStatusAsync(client, merchant, paymentId, "Refunded", WorkerTimeout);
        Assert.Equal(49.90m, refunded.RefundedAmount);
        Assert.Equal(0m, refunded.RefundableAmount);
    }

    [Fact]
    public async Task Retrying_a_refund_returns_the_same_refund()
    {
        var (client, merchant, paymentId) = await PaymentAsync(30m);

        using var first = await client.SendAsync(ApiClient.CreateRefund(merchant, paymentId, "refund-1", 10m));
        using var retry = await client.SendAsync(ApiClient.CreateRefund(merchant, paymentId, "refund-1", 10m));

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.Equal("true", retry.Headers.GetValues("Idempotent-Replayed").Single());
        Assert.Equal(
            (await first.Content.ReadFromJsonAsync<RefundDto>())!.Id,
            (await retry.Content.ReadFromJsonAsync<RefundDto>())!.Id);
    }

    [Fact]
    public async Task Refunding_more_than_the_payment_is_rejected()
    {
        var (client, merchant, paymentId) = await PaymentAsync(30m);

        using var response = await client.SendAsync(ApiClient.CreateRefund(merchant, paymentId, "refund-1", 30.01m));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }

    [Fact]
    public async Task A_declined_payment_cannot_be_refunded()
    {
        var (client, merchant, paymentId) = await PaymentAsync(20_000m, expectedStatus: "Declined");

        using var response = await client.SendAsync(ApiClient.CreateRefund(merchant, paymentId, "refund-1", 10m));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    [Fact]
    public async Task A_refund_refused_by_the_bank_fails_and_the_money_can_be_refunded_again()
    {
        var (client, merchant, paymentId) = await PaymentAsync(30m, cardToken: FakeBankRefunder.DecliningCardToken);

        using var response = await client.SendAsync(ApiClient.CreateRefund(merchant, paymentId, "refund-1", 30m));
        var refund = (await response.Content.ReadFromJsonAsync<RefundDto>())!;

        await ApiClient.WaitForRefundStatusAsync(client, merchant, paymentId, refund.Id, "Failed", WorkerTimeout);
        var payment = (await ApiClient.GetPaymentAsync(client, merchant, paymentId))!;
        Assert.Equal("Authorized", payment.Status);
        Assert.Equal(30m, payment.RefundableAmount);
    }

    [Fact]
    public async Task Fifty_concurrent_refunds_never_refund_more_than_the_payment()
    {
        const int requests = 50;
        const decimal paymentAmount = 100m, refundAmount = 10m;
        var (client, merchant, paymentId) = await PaymentAsync(paymentAmount);
        var results = new ConcurrentBag<HttpStatusCode>();
        var stopwatch = Stopwatch.StartNew();

        // 50 different refunds (different keys) of 10 EUR on a 100 EUR payment, 25 in flight at once.
        await Parallel.ForEachAsync(Enumerable.Range(0, requests), new ParallelOptions { MaxDegreeOfParallelism = 25 },
            async (i, ct) =>
            {
                using var response = await client.SendAsync(
                    ApiClient.CreateRefund(merchant, paymentId, $"refund-{i}", refundAmount), ct);
                results.Add(response.StatusCode);
            });

        stopwatch.Stop();
        _output.WriteLine($"{requests} concurrent refunds of {refundAmount} on {paymentAmount}: {stopwatch.Elapsed.TotalSeconds:0.0} s");
        foreach (var group in results.GroupBy(s => s).OrderBy(g => g.Key))
            _output.WriteLine($"  HTTP {(int)group.Key}: {group.Count()}");

        // Exactly the 10 that fit are accepted; the other 40 are told the payment is used up.
        Assert.Equal(10, results.Count(s => s == HttpStatusCode.Created));
        Assert.Equal(40, results.Count(s => s == HttpStatusCode.UnprocessableEntity));

        await using var db = _stack.CreateDbContext();
        var refunded = await db.Refunds.Where(r => r.PaymentId == paymentId).SumAsync(r => r.Amount);
        Assert.Equal(paymentAmount, refunded);
        Assert.Equal(paymentAmount, (await db.Payments.SingleAsync(p => p.Id == paymentId)).RefundReservedAmount);
    }
}
