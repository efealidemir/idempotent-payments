using Payments.Core.Domain;
using Payments.Core.Services;

namespace Payments.Api.Endpoints;

public static class PaymentEndpoints
{
    private const string IdempotencyHeader = "Idempotency-Key";
    private const string MerchantHeader = "X-Merchant-Id"; // stands in for real authentication

    public static void MapPaymentEndpoints(this WebApplication app)
    {
        app.MapPost("/payments", CreatePayment);
        app.MapGet("/payments/{id:guid}", GetPayment);
        app.MapPost("/payments/{id:guid}/refunds", CreateRefund);
        app.MapGet("/payments/{id:guid}/refunds", ListRefunds);
    }

    private static async Task<IResult> CreatePayment(
        HttpRequest http, HttpResponse response, CreatePaymentRequest body,
        PaymentService service, CancellationToken ct)
    {
        var merchantId = http.Headers[MerchantHeader].ToString();
        var key = http.Headers[IdempotencyHeader].ToString();

        if (string.IsNullOrWhiteSpace(merchantId))
            return Results.Problem($"Missing {MerchantHeader} header.", statusCode: StatusCodes.Status401Unauthorized);
        if (string.IsNullOrWhiteSpace(key) || key.Length > 128)
            return Results.Problem($"A {IdempotencyHeader} header (max 128 chars) is required.",
                statusCode: StatusCodes.Status400BadRequest);
        if (body.Amount <= 0 || decimal.Round(body.Amount, 2) != body.Amount
            || string.IsNullOrWhiteSpace(body.Currency) || body.Currency.Trim().Length != 3
            || string.IsNullOrWhiteSpace(body.CardToken) || body.CardToken.Trim().Length > 128)
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["request"] = ["Amount must be positive with at most 2 decimals, currency a 3-letter code, " +
                               "cardToken required (max 128 chars)."]
            });
        if (merchantId.Length > 64)
            return Results.Problem($"{MerchantHeader} header is too long (max 64 chars).",
                statusCode: StatusCodes.Status400BadRequest);

        var result = await service.CreateAsync(merchantId, key, body, ct);

        switch (result.Outcome)
        {
            case CreatePaymentOutcome.Created:
                return Results.Created($"/payments/{result.Payment!.Id}", ToDto(result.Payment));
            case CreatePaymentOutcome.Replayed:
                response.Headers["Idempotent-Replayed"] = "true";
                return Results.Ok(ToDto(result.Payment!));
            default:
                return Results.Problem(
                    $"{IdempotencyHeader} was already used with a different request body.",
                    statusCode: StatusCodes.Status422UnprocessableEntity);
        }
    }

    private static async Task<IResult> GetPayment(
        Guid id, HttpRequest http, PaymentService service, CancellationToken ct)
    {
        var merchantId = http.Headers[MerchantHeader].ToString();
        var payment = await service.GetAsync(merchantId, id, ct);
        return payment is null ? Results.NotFound() : Results.Ok(ToDto(payment));
    }

    private static async Task<IResult> CreateRefund(
        Guid id, HttpRequest http, HttpResponse response, CreateRefundRequest body,
        RefundService service, CancellationToken ct)
    {
        var merchantId = http.Headers[MerchantHeader].ToString();
        var key = http.Headers[IdempotencyHeader].ToString();

        if (string.IsNullOrWhiteSpace(merchantId))
            return Results.Problem($"Missing {MerchantHeader} header.", statusCode: StatusCodes.Status401Unauthorized);
        if (string.IsNullOrWhiteSpace(key) || key.Length > 128)
            return Results.Problem($"A {IdempotencyHeader} header (max 128 chars) is required.",
                statusCode: StatusCodes.Status400BadRequest);
        if (body.Amount <= 0 || decimal.Round(body.Amount, 2) != body.Amount
            || body.Reason?.Trim().Length > Refund.MaxReasonLength)
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["request"] = [$"Amount must be positive with at most 2 decimals; reason at most {Refund.MaxReasonLength} chars."]
            });

        var result = await service.CreateAsync(merchantId, id, key, body, ct);

        switch (result.Outcome)
        {
            case CreateRefundOutcome.Created:
                return Results.Created($"/payments/{id}/refunds/{result.Refund!.Id}", ToDto(result.Refund));
            case CreateRefundOutcome.Replayed:
                response.Headers["Idempotent-Replayed"] = "true";
                return Results.Ok(ToDto(result.Refund!));
            case CreateRefundOutcome.PaymentNotFound:
                return Results.NotFound();
            case CreateRefundOutcome.PaymentNotRefundable:
                return Results.Problem(
                    $"Payment is {result.Payment!.Status}; only authorized payments can be refunded.",
                    statusCode: StatusCodes.Status409Conflict);
            case CreateRefundOutcome.ExceedsRefundableAmount:
                return Results.Problem(
                    $"Refund exceeds the refundable amount ({result.Payment!.RefundableAmount:0.00} {result.Payment.Currency} left).",
                    statusCode: StatusCodes.Status422UnprocessableEntity);
            default:
                return Results.Problem(
                    $"{IdempotencyHeader} was already used with a different request body.",
                    statusCode: StatusCodes.Status422UnprocessableEntity);
        }
    }

    private static async Task<IResult> ListRefunds(
        Guid id, HttpRequest http, PaymentService payments, RefundService refunds, CancellationToken ct)
    {
        var merchantId = http.Headers[MerchantHeader].ToString();
        if (await payments.GetAsync(merchantId, id, ct) is null)
            return Results.NotFound();

        var list = await refunds.ListAsync(merchantId, id, ct);
        return Results.Ok(list.Select(r => ToDto(r)));
    }

    private static object ToDto(Payment p) => new
    {
        p.Id,
        p.Amount,
        p.Currency,
        Status = p.Status.ToString(),
        p.RefundedAmount,
        p.RefundableAmount,
        p.CreatedAt,
        p.UpdatedAt
    };

    private static object ToDto(Refund r) => new
    {
        r.Id,
        r.PaymentId,
        r.Amount,
        r.Currency,
        r.Reason,
        Status = r.Status.ToString(),
        r.CreatedAt,
        r.UpdatedAt
    };
}
