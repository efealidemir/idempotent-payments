namespace Payments.Core.Observability;

/// <summary>
/// Carries the correlation id of the current operation across async calls.
/// Set once at the edge (HTTP request, RabbitMQ message); read wherever an event is emitted,
/// so one id follows a payment from the API call, through the outbox, to the worker.
/// </summary>
public static class CorrelationContext
{
    public const string HeaderName = "X-Correlation-Id";
    public const string LogProperty = "CorrelationId";
    public const int MaxLength = 64;

    private static readonly AsyncLocal<string?> CurrentId = new();

    public static string? Current
    {
        get => CurrentId.Value;
        set => CurrentId.Value = value;
    }

    /// <summary>
    /// Keeps a caller-supplied id if it is safe to log (short, printable, no spaces);
    /// otherwise creates a new one. Never trust a header blindly: it ends up in every log line.
    /// </summary>
    public static string Normalize(string? incoming)
    {
        if (!string.IsNullOrWhiteSpace(incoming))
        {
            var candidate = incoming.Trim();
            if (candidate.Length <= MaxLength && candidate.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
                return candidate;
        }

        return Guid.NewGuid().ToString("N");
    }
}
