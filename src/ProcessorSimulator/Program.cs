using ProcessorSimulator;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSingleton<ChargeLedger>();
var app = builder.Build();

// The card token picks the behaviour, like the test cards of a real processor.
app.MapPost("/{processor:regex(^(alpha|beta)$)}/charges", async (
    string processor, ChargeRequest request, ChargeLedger ledger, HttpContext http) =>
{
    var isAlpha = processor == "alpha";
    switch (request.CardToken)
    {
        case "tok_approved":
            return Results.Ok(ledger.Charge(processor, request));

        case "tok_declined":
            return Results.Ok(ledger.Decline(processor, request.Reference, "insufficient_funds"));

        case "tok_all_down":
        case "tok_alpha_down" when isAlpha:
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);

        // The charge goes through, but the answer never arrives.
        case "tok_alpha_timeout_charged" when isAlpha:
            ledger.Charge(processor, request);
            await Task.Delay(TimeSpan.FromSeconds(30), http.RequestAborted);
            return Results.StatusCode(StatusCodes.Status504GatewayTimeout);

        // The charge is attempted after the caller has given up waiting.
        case "tok_alpha_late" when isAlpha:
            await Task.Delay(TimeSpan.FromSeconds(4), CancellationToken.None);
            return Results.Ok(ledger.Charge(processor, request));

        // Same as timeout_charged, and the first question about the result fails too.
        case "tok_alpha_lost" when isAlpha:
            ledger.Charge(processor, request);
            ledger.FailNextClose(processor, request.Reference);
            await Task.Delay(TimeSpan.FromSeconds(30), http.RequestAborted);
            return Results.StatusCode(StatusCodes.Status504GatewayTimeout);

        case "tok_alpha_down" or "tok_alpha_timeout_charged" or "tok_alpha_late" or "tok_alpha_lost":
            return Results.Ok(ledger.Charge(processor, request));

        default:
            return Results.Ok(ledger.Decline(processor, request.Reference, "unknown_token"));
    }
});

app.MapPost("/{processor:regex(^(alpha|beta)$)}/charges/{reference}/close",
    (string processor, string reference, ChargeLedger ledger) =>
        ledger.Close(processor, reference) is { } result
            ? Results.Ok(result)
            : Results.StatusCode(StatusCodes.Status500InternalServerError));

// The money that really moved, to check that no payment was charged twice.
app.MapGet("/charges", (string referencePrefix, ChargeLedger ledger) => ledger.ChargesFor(referencePrefix));

app.Run();
