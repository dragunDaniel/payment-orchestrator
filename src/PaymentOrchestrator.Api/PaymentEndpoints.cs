using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;

namespace PaymentOrchestrator.Api;

/// <param name="AmountMinor">Amount in cents, to avoid rounding.</param>
/// <param name="CardToken">A token, never a card number.</param>
public record PaymentRequest(long AmountMinor, string Currency, string CardToken);

public record AttemptResponse(string Processor, AttemptStatus Status, string? ChargeId, string? Detail);

public record PaymentResponse(
    Guid Id, PaymentStatus Status, long AmountMinor, string Currency, DateTimeOffset CreatedAt, string? RefundId,
    AttemptResponse[] Attempts)
{
    public static PaymentResponse From(Payment payment) => new(
        payment.Id, payment.Status, payment.AmountMinor, payment.Currency, payment.CreatedAt, payment.RefundId,
        [.. payment.Attempts.OrderBy(a => a.StartedAt)
            .Select(a => new AttemptResponse(a.Processor, a.Status, a.ChargeId, a.Detail))]);
}

public static partial class PaymentEndpoints
{
    private static readonly string[] Currencies = ["ARS", "USD"];

    public static void MapPayments(this WebApplication app, string apiKey)
    {
        var payments = app.MapGroup("/payments").AddEndpointFilter(async (context, next) =>
            HasApiKey(context.HttpContext.Request, apiKey) ? await next(context) : Results.Unauthorized());

        payments.MapPost("/", async (
            [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey, PaymentRequest request, PaymentService service) =>
        {
            var errors = Validate(idempotencyKey, request);
            if (errors.Count > 0)
            {
                return Results.ValidationProblem(errors);
            }

            var (outcome, payment) = await service.SubmitAsync(idempotencyKey!, request);
            var body = PaymentResponse.From(payment);
            return outcome switch
            {
                SubmitOutcome.KeyReusedWithDifferentData => Results.Problem(
                    "This Idempotency-Key was already used with different data.",
                    statusCode: StatusCodes.Status422UnprocessableEntity),
                _ when payment.Status == PaymentStatus.Pending => Results.Accepted($"/payments/{payment.Id}", body),
                SubmitOutcome.Replayed => Results.Ok(body),
                _ => Results.Created($"/payments/{payment.Id}", body),
            };
        });

        payments.MapGet("/{id:guid}", async (Guid id, PaymentService service) =>
            await service.FindAsync(id) is { } payment
                ? Results.Ok(PaymentResponse.From(payment))
                : Results.NotFound());

        payments.MapPost("/{id:guid}/reconcile", async (Guid id, PaymentService service) =>
            await service.ReconcileAsync(id) is { } payment
                ? Results.Ok(PaymentResponse.From(payment))
                : Results.NotFound());
    }

    private static bool HasApiKey(HttpRequest request, string apiKey) =>
        CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(request.Headers["X-Api-Key"].ToString())),
            SHA256.HashData(Encoding.UTF8.GetBytes(apiKey)));

    private static Dictionary<string, string[]> Validate(string? idempotencyKey, PaymentRequest request)
    {
        var errors = new Dictionary<string, string[]>();
        if (idempotencyKey is null || !IdempotencyKeyFormat().IsMatch(idempotencyKey))
        {
            errors["Idempotency-Key"] = ["Required header: 1 to 64 letters, digits, '-' or '_'."];
        }

        if (request.AmountMinor <= 0)
        {
            errors["amountMinor"] = ["Must be greater than zero."];
        }

        if (!Currencies.Contains(request.Currency))
        {
            errors["currency"] = [$"Must be one of: {string.Join(", ", Currencies)}."];
        }

        if (request.CardToken is null || !CardTokenFormat().IsMatch(request.CardToken))
        {
            errors["cardToken"] = ["Must be a token such as tok_approved. Card numbers are not accepted."];
        }

        return errors;
    }

    [GeneratedRegex(@"^[A-Za-z0-9_-]{1,64}\z")]
    private static partial Regex IdempotencyKeyFormat();

    [GeneratedRegex(@"^tok_[a-z_]{1,60}\z")]
    private static partial Regex CardTokenFormat();
}
