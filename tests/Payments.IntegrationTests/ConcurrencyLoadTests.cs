using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

namespace Payments.IntegrationTests;

/// <summary>
/// Hammers the API with retries of the same request against a real SQL Server.
/// The point is not speed: it is that no amount of concurrent retrying creates a second payment.
/// </summary>
[Collection(PaymentsStackCollection.Name)]
public class ConcurrencyLoadTests
{
    private const int TotalRequests = 1_000;
    private const int InFlight = 100; // = the default SQL Server connection pool size

    private readonly PaymentsStackFixture _stack;
    private readonly ITestOutputHelper _output;

    public ConcurrencyLoadTests(PaymentsStackFixture stack, ITestOutputHelper output)
    {
        _stack = stack;
        _output = output;
    }

    [Fact]
    public async Task A_thousand_concurrent_retries_of_one_request_create_exactly_one_payment()
    {
        var client = _stack.Api.CreateClient();
        var merchant = "load-" + Guid.NewGuid().ToString("N")[..8];
        var results = new ConcurrentBag<(HttpStatusCode Status, Guid Id)>();
        var stopwatch = Stopwatch.StartNew();

        await Parallel.ForEachAsync(Enumerable.Range(0, TotalRequests),
            new ParallelOptions { MaxDegreeOfParallelism = InFlight },
            async (_, ct) =>
            {
                using var response = await client.SendAsync(ApiClient.CreatePayment(merchant, "same-key"), ct);
                var dto = response.IsSuccessStatusCode
                    ? await response.Content.ReadFromJsonAsync<PaymentDto>(cancellationToken: ct)
                    : null;
                results.Add((response.StatusCode, dto?.Id ?? Guid.Empty));
            });

        stopwatch.Stop();
        Report(results, stopwatch.Elapsed);

        // Every request succeeded: one 201 Created, the rest 200 replays of the same payment.
        Assert.Equal(TotalRequests, results.Count);
        Assert.All(results, r => Assert.True(
            r.Status is HttpStatusCode.Created or HttpStatusCode.OK, $"Unexpected status {(int)r.Status}"));
        Assert.Equal(1, results.Count(r => r.Status == HttpStatusCode.Created));
        var paymentId = Assert.Single(results.Select(r => r.Id).Distinct());

        // And the database agrees: one payment row, one outbox event.
        await using var db = _stack.CreateDbContext();
        Assert.Equal(1, await db.Payments.CountAsync(p => p.MerchantId == merchant));
        Assert.Equal(1, await db.OutboxMessages.CountAsync(m => m.Payload.Contains(paymentId.ToString())));
    }

    [Fact]
    public async Task Two_hundred_payments_each_retried_five_times_concurrently_are_stored_once_each()
    {
        const int distinctPayments = 200;
        const int retriesEach = TotalRequests / distinctPayments;

        var client = _stack.Api.CreateClient();
        var merchant = "load-" + Guid.NewGuid().ToString("N")[..8];
        var keys = Enumerable.Range(0, distinctPayments)
            .SelectMany(i => Enumerable.Repeat($"key-{i}", retriesEach))
            .OrderBy(_ => Random.Shared.Next()) // retries of one key arrive interleaved with others
            .ToList();
        var results = new ConcurrentBag<(HttpStatusCode Status, Guid Id)>();
        var stopwatch = Stopwatch.StartNew();

        await Parallel.ForEachAsync(keys, new ParallelOptions { MaxDegreeOfParallelism = InFlight },
            async (key, ct) =>
            {
                using var response = await client.SendAsync(ApiClient.CreatePayment(merchant, key), ct);
                var dto = response.IsSuccessStatusCode
                    ? await response.Content.ReadFromJsonAsync<PaymentDto>(cancellationToken: ct)
                    : null;
                results.Add((response.StatusCode, dto?.Id ?? Guid.Empty));
            });

        stopwatch.Stop();
        Report(results, stopwatch.Elapsed);

        Assert.All(results, r => Assert.True(
            r.Status is HttpStatusCode.Created or HttpStatusCode.OK, $"Unexpected status {(int)r.Status}"));
        Assert.Equal(distinctPayments, results.Count(r => r.Status == HttpStatusCode.Created));
        Assert.Equal(distinctPayments, results.Select(r => r.Id).Distinct().Count());

        await using var db = _stack.CreateDbContext();
        Assert.Equal(distinctPayments, await db.Payments.CountAsync(p => p.MerchantId == merchant));
    }

    private void Report(IReadOnlyCollection<(HttpStatusCode Status, Guid Id)> results, TimeSpan elapsed)
    {
        _output.WriteLine($"{results.Count} requests, {InFlight} in flight, {elapsed.TotalSeconds:0.0} s " +
                          $"({results.Count / elapsed.TotalSeconds:0} req/s)");
        foreach (var group in results.GroupBy(r => r.Status).OrderBy(g => g.Key))
            _output.WriteLine($"  HTTP {(int)group.Key}: {group.Count()}");
    }
}
