using System.Text.Json;

namespace PaymentOrchestrator.Api;

public record ProcessorResult(AttemptStatus Status, string? ChargeId = null, string? Detail = null);

public enum RefundStatus
{
    Refunded,

    /// <summary>The processor will not refund this charge.</summary>
    Rejected,
    Unknown,
}

public record RefundResult(RefundStatus Status, string? RefundId = null, string? Detail = null);

/// <summary>
/// Talks to one processor and turns every answer, or the lack of one, into what it says about the money.
/// </summary>
public class ProcessorClient(string name, HttpClient http)
{
    private record ProcessorResponse(string? Status, string? ChargeId, string? RefundId, string? Reason);

    public string Name => name;

    public async Task<ProcessorResult> ChargeAsync(string reference, Payment payment)
    {
        var body = new { reference, payment.AmountMinor, payment.Currency, payment.CardToken };
        try
        {
            using var response = await http.PostAsJsonAsync("charges", body);

            // By contract, a processor answers 503 before touching the card.
            return response.StatusCode == System.Net.HttpStatusCode.ServiceUnavailable
                ? new(AttemptStatus.NotCharged, Detail: "processor unavailable")
                : await ReadAsync(response);
        }
        catch (HttpRequestException e) when (
            e.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError)
        {
            return new(AttemptStatus.NotCharged, Detail: "could not connect");
        }
        catch (Exception e) when (IsAmbiguous(e))
        {
            return Unknown(e);
        }
    }

    /// <summary>
    /// Asks for the final result of a charge. If the processor had not charged it, it never will.
    /// </summary>
    public async Task<ProcessorResult> CloseAsync(string reference)
    {
        try
        {
            using var response = await http.PostAsync($"charges/{reference}/close", content: null);
            return await ReadAsync(response);
        }
        catch (Exception e) when (IsAmbiguous(e))
        {
            return Unknown(e);
        }
    }

    /// <summary>
    /// Refunds a charge in full. After an unknown result it can be repeated: a reference is refunded once.
    /// </summary>
    public async Task<RefundResult> RefundAsync(string reference)
    {
        try
        {
            using var response = await http.PostAsync($"charges/{reference}/refund", content: null);
            if (!response.IsSuccessStatusCode)
            {
                return new(RefundStatus.Unknown, Detail: $"HTTP {(int)response.StatusCode}");
            }

            return await response.Content.ReadFromJsonAsync<ProcessorResponse>() switch
            {
                { Status: "refunded", RefundId: { } refundId } => new(RefundStatus.Refunded, refundId),
                { Status: "rejected" } body => new(RefundStatus.Rejected, Detail: body.Reason),
                _ => new(RefundStatus.Unknown, Detail: "unexpected answer"),
            };
        }
        catch (Exception e) when (IsAmbiguous(e))
        {
            return new(RefundStatus.Unknown, Detail: Unknown(e).Detail);
        }
    }

    private static async Task<ProcessorResult> ReadAsync(HttpResponseMessage response)
    {
        if (!response.IsSuccessStatusCode)
        {
            return new(AttemptStatus.Unknown, Detail: $"HTTP {(int)response.StatusCode}");
        }

        var body = await response.Content.ReadFromJsonAsync<ProcessorResponse>();
        return body?.Status switch
        {
            "approved" => new(AttemptStatus.Approved, body.ChargeId),
            "declined" => new(AttemptStatus.Declined, Detail: Truncate(body.Reason)),
            "not_charged" => new(AttemptStatus.NotCharged, Detail: Truncate(body.Reason)),
            _ => new(AttemptStatus.Unknown, Detail: "unexpected answer"),
        };
    }

    private static bool IsAmbiguous(Exception e) =>
        e is HttpRequestException or TaskCanceledException or IOException or JsonException;

    private static ProcessorResult Unknown(Exception e) =>
        new(AttemptStatus.Unknown, Detail: e is TaskCanceledException ? "timeout" : e.GetType().Name);

    private static string? Truncate(string? text) => text?[..Math.Min(text.Length, 200)];
}
