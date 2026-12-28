using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using PaymentOrchestrator.Api;

namespace PaymentOrchestrator.Tests;

public class PaymentTests(ApiFixture api) : IClassFixture<ApiFixture>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    private static async Task<PaymentResponse> ReadAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<PaymentResponse>(Json, TestContext.Current.CancellationToken))!;

    private static string Trace(PaymentResponse payment) =>
        string.Join(", ", payment.Attempts.Select(a => $"{a.Processor}:{a.Status}"));

    [Theory]
    [InlineData("tok_approved", PaymentStatus.Approved, "alpha:Approved", "alpha")]
    [InlineData("tok_declined", PaymentStatus.Declined, "alpha:Declined", null)]
    [InlineData("tok_alpha_down", PaymentStatus.Approved, "alpha:NotCharged, beta:Approved", "beta")]
    [InlineData("tok_alpha_timeout_charged", PaymentStatus.Approved, "alpha:Approved", "alpha")]
    [InlineData("tok_all_down", PaymentStatus.Failed, "alpha:NotCharged, beta:NotCharged", null)]
    public async Task Payment_ends_as_expected_and_charges_at_most_once(
        string token, PaymentStatus status, string trace, string? chargedBy)
    {
        var response = await api.PayAsync(token);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var payment = await ReadAsync(response);
        Assert.Equal(status, payment.Status);
        Assert.Equal(trace, Trace(payment));
        var charges = api.ChargesFor(payment.Id);
        Assert.Equal(chargedBy is null ? [] : [chargedBy], charges.Select(c => c.Processor));
        Assert.All(charges, c => Assert.Equal((150_000, "ARS"), (c.AmountMinor, c.Currency)));
    }

    [Fact]
    public async Task Charge_that_reaches_alpha_after_failover_is_not_made()
    {
        var payment = await ReadAsync(await api.PayAsync("tok_alpha_late"));
        Assert.Equal("alpha:NotCharged, beta:Approved", Trace(payment));

        // The simulator tries the late charge 4 seconds after the request.
        await Task.Delay(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);

        Assert.Equal("beta", Assert.Single(api.ChargesFor(payment.Id)).Processor);
    }

    [Fact]
    public async Task Unknown_result_stays_pending_until_reconciled()
    {
        var response = await api.PayAsync("tok_alpha_lost");
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var pending = await ReadAsync(response);
        Assert.Equal((PaymentStatus.Pending, "alpha:Unknown"), (pending.Status, Trace(pending)));

        var settled = await ReadAsync(await api.Client.PostAsync(
            $"/payments/{pending.Id}/reconcile", null, TestContext.Current.CancellationToken));

        Assert.Equal((PaymentStatus.Approved, "alpha:Approved"), (settled.Status, Trace(settled)));
        Assert.Single(api.ChargesFor(pending.Id));
    }

    [Fact]
    public async Task Payment_interrupted_by_a_crash_is_settled_by_reconciling()
    {
        // What the database holds if the API dies right after announcing the call to alpha.
        var payment = new Payment
        {
            Id = Guid.NewGuid(),
            IdempotencyKey = Guid.NewGuid().ToString(),
            AmountMinor = 500,
            Currency = "ARS",
            CardToken = "tok_approved",
        };
        payment.Attempts.Add(new PaymentAttempt { PaymentId = payment.Id, Processor = "alpha" });
        await using (var scope = api.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
            db.Add(payment);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var settled = await ReadAsync(await api.Client.PostAsync(
            $"/payments/{payment.Id}/reconcile", null, TestContext.Current.CancellationToken));

        Assert.Equal("alpha:NotCharged, beta:Approved", Trace(settled));
        Assert.Single(api.ChargesFor(payment.Id));
    }

    [Fact]
    public async Task Reconciling_while_the_payment_is_in_progress_charges_once()
    {
        var key = Guid.NewGuid().ToString();
        var original = api.PayAsync("tok_alpha_timeout_charged", key);
        await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
        var inProgress = await ReadAsync(await api.PayAsync("tok_alpha_timeout_charged", key));
        Assert.Equal(PaymentStatus.Pending, inProgress.Status);

        await api.Client.PostAsync(
            $"/payments/{inProgress.Id}/reconcile", null, TestContext.Current.CancellationToken);
        var payment = await ReadAsync(await original);

        Assert.Equal((PaymentStatus.Approved, "alpha:Approved"), (payment.Status, Trace(payment)));
        Assert.Single(api.ChargesFor(payment.Id));
    }

    [Fact]
    public async Task Repeated_request_returns_the_same_payment()
    {
        var key = Guid.NewGuid().ToString();
        var first = await ReadAsync(await api.PayAsync("tok_approved", key));
        var repeated = await api.PayAsync("tok_approved", key);

        Assert.Equal(HttpStatusCode.OK, repeated.StatusCode);
        Assert.Equal(first.Id, (await ReadAsync(repeated)).Id);
        Assert.Single(api.ChargesFor(first.Id));
    }

    [Fact]
    public async Task Simultaneous_requests_with_the_same_key_charge_once()
    {
        var key = Guid.NewGuid().ToString();
        var responses = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => api.PayAsync("tok_approved", key)));

        Assert.All(responses, r => Assert.True(r.IsSuccessStatusCode, r.StatusCode.ToString()));
        var payments = await Task.WhenAll(responses.Select(ReadAsync));
        var id = Assert.Single(payments.Select(p => p.Id).Distinct());
        Assert.Single(api.ChargesFor(id));
    }

    [Fact]
    public async Task Key_reused_with_different_data_is_rejected()
    {
        var key = Guid.NewGuid().ToString();
        await api.PayAsync("tok_approved", key, amountMinor: 100);
        var response = await api.PayAsync("tok_approved", key, amountMinor: 200);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }

    [Theory]
    [InlineData(0, "ARS", "tok_approved", "amountMinor")]
    [InlineData(100, "EUR", "tok_approved", "currency")]
    [InlineData(100, null, "tok_approved", "currency")]
    [InlineData(100, "ARS", "4111111111111111", "cardToken")]
    [InlineData(100, "ARS", null, "cardToken")]
    public async Task Invalid_data_is_rejected(long amountMinor, string? currency, string? cardToken, string field)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/payments")
        {
            Content = JsonContent.Create(new { amountMinor, currency, cardToken }),
        };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var response = await api.Client.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(field, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Request_without_idempotency_key_is_rejected()
    {
        var response = await api.Client.PostAsJsonAsync(
            "/payments", new PaymentRequest(100, "ARS", "tok_approved"), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Every_endpoint_requires_the_api_key()
    {
        var token = TestContext.Current.CancellationToken;
        var id = Guid.NewGuid();
        HttpResponseMessage[] responses =
        [
            await api.AnonymousClient.PostAsJsonAsync("/payments", new PaymentRequest(100, "ARS", "tok_approved"), token),
            await api.AnonymousClient.GetAsync($"/payments/{id}", token),
            await api.AnonymousClient.PostAsync($"/payments/{id}/reconcile", null, token),
        ];

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode));
    }

    [Fact]
    public async Task Stored_payment_can_be_read_and_an_unknown_one_is_not_found()
    {
        var token = TestContext.Current.CancellationToken;
        var created = await ReadAsync(await api.PayAsync("tok_alpha_down"));

        var stored = await ReadAsync(await api.Client.GetAsync($"/payments/{created.Id}", token));
        var missing = await api.Client.GetAsync($"/payments/{Guid.NewGuid()}", token);

        Assert.Equal((created.Status, Trace(created)), (stored.Status, Trace(stored)));
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }
}
