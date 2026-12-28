using System.Security.Claims;

namespace PaymentOrchestrator.Api;

public record PaymentPageResponse(PaymentResponse[] Items, int Page, int Pages, int Total);

/// <summary>What the merchant's staff can do. The panel signs a token with the name and role of the user.</summary>
public static class PanelEndpoints
{
    private const int PageSize = 20;
    private const int MaxPage = 1_000_000;

    public static void MapPanel(this WebApplication app)
    {
        var payments = app.MapGroup("/panel/payments")
            .RequireAuthorization(policy => policy.RequireRole("Operator", "Admin"));

        payments.MapGet("/", async (
            PaymentService service, PaymentStatus? status, DateTimeOffset? from, DateTimeOffset? to, int page = 1) =>
        {
            if (page is < 1 or > MaxPage)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["page"] = [$"Must be between 1 and {MaxPage}."],
                });
            }

            var (items, total) = await service.ListAsync(status, from, to, page, PageSize);
            var pages = Math.Max(1, (total + PageSize - 1) / PageSize);
            return Results.Ok(new PaymentPageResponse([.. items.Select(PaymentResponse.From)], page, pages, total));
        });

        payments.MapGet("/{id:guid}", async (Guid id, PaymentService service) =>
            await service.FindAsync(id) is { } payment
                ? Results.Ok(PaymentResponse.From(payment))
                : Results.NotFound());

        payments.MapPost("/{id:guid}/refund", async (Guid id, PaymentService service, ClaimsPrincipal user) =>
        {
            var payment = await service.RefundAsync(id, user.Identity?.Name);
            return payment?.Status switch
            {
                null => Results.NotFound(),
                PaymentStatus.Refunded => Results.Ok(PaymentResponse.From(payment)),
                PaymentStatus.RefundPending => Results.Accepted(value: PaymentResponse.From(payment)),
                PaymentStatus.Approved => Results.Problem(
                    "The processor rejected the refund.", statusCode: StatusCodes.Status409Conflict),
                _ => Results.Problem(
                    "Only an approved payment can be refunded.", statusCode: StatusCodes.Status409Conflict),
            };
        }).RequireAuthorization(policy => policy.RequireRole("Admin"));
    }
}
