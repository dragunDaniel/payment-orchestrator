using Microsoft.EntityFrameworkCore;
using ProcessorSimulator;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Processors") is { Length: > 0 } value
    ? value
    : throw new InvalidOperationException("Missing configuration value 'ConnectionStrings:Processors'.");
builder.Services.AddDbContext<LedgerDbContext>(options => options.UseSqlServer(connectionString));
builder.Services.AddScoped<ChargeLedger>();

var app = builder.Build();

// The card token picks the behaviour, like the test cards of a real processor.
app.MapPost("/{processor:regex(^(alpha|beta)$)}/charges", async (
    string processor, ChargeRequest request, ChargeLedger ledger, HttpContext http) =>
{
    var isAlpha = processor == "alpha";
    switch (request.CardToken)
    {
        case "tok_approved" or "tok_refund_timeout":
            return Results.Ok(await ledger.ChargeAsync(processor, request));

        case "tok_declined":
            return Results.Ok(await ledger.DeclineAsync(processor, request.Reference, "insufficient_funds"));

        case "tok_all_down":
        case "tok_alpha_down" when isAlpha:
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);

        // The charge goes through, but the answer never arrives.
        case "tok_alpha_timeout_charged" when isAlpha:
            await ledger.ChargeAsync(processor, request);
            return await LoseAnswerAsync(http);

        // The charge is attempted after the caller has given up waiting.
        case "tok_alpha_late" when isAlpha:
            await Task.Delay(TimeSpan.FromSeconds(4), CancellationToken.None);
            return Results.Ok(await ledger.ChargeAsync(processor, request));

        // Same as timeout_charged, and the first question about the result fails too.
        case "tok_alpha_lost" when isAlpha:
            await ledger.ChargeAsync(processor, request, failNextClose: true);
            return await LoseAnswerAsync(http);

        case "tok_alpha_down" or "tok_alpha_timeout_charged" or "tok_alpha_late" or "tok_alpha_lost":
            return Results.Ok(await ledger.ChargeAsync(processor, request));

        default:
            return Results.Ok(await ledger.DeclineAsync(processor, request.Reference, "unknown_token"));
    }
});

app.MapPost("/{processor:regex(^(alpha|beta)$)}/charges/{reference}/close",
    async (string processor, string reference, ChargeLedger ledger) =>
        await ledger.CloseAsync(processor, reference) is { } result
            ? Results.Ok(result)
            : Results.StatusCode(StatusCodes.Status500InternalServerError));

app.MapPost("/{processor:regex(^(alpha|beta)$)}/charges/{reference}/refund", async (
    string processor, string reference, ChargeLedger ledger, HttpContext http) =>
{
    var (charge, isNew) = await ledger.RefundAsync(processor, reference);
    if (charge is null)
    {
        return Results.Ok(new RefundResult("rejected", Reason: "unknown_charge"));
    }

    // The money goes back, but the first answer never arrives.
    return isNew && charge.CardToken == "tok_refund_timeout"
        ? await LoseAnswerAsync(http)
        : Results.Ok(new RefundResult("refunded", charge.RefundId));
});

// The money that really moved, to check that no payment was charged or refunded twice.
app.MapGet("/charges", (string referencePrefix, ChargeLedger ledger) => ledger.ChargesForAsync(referencePrefix));

await using (var scope = app.Services.CreateAsyncScope())
{
    await scope.ServiceProvider.GetRequiredService<LedgerDbContext>().Database.EnsureCreatedAsync();
}

app.Run();

static async Task<IResult> LoseAnswerAsync(HttpContext http)
{
    await Task.Delay(TimeSpan.FromSeconds(30), http.RequestAborted);
    return Results.StatusCode(StatusCodes.Status504GatewayTimeout);
}
