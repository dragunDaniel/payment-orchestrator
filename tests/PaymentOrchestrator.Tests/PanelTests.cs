using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using PaymentOrchestrator.Api;

namespace PaymentOrchestrator.Tests;

public class PanelTests(ApiFixture api)
{
    private readonly HttpClient _admin = api.PanelClient("Admin");
    private readonly HttpClient _operator = api.PanelClient("Operator");

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static Task<PaymentResponse> ReadAsync(HttpResponseMessage response) =>
        ApiFixture.ReadAsync<PaymentResponse>(response);

    private async Task<Guid> PayAsync(string cardToken) => (await ReadAsync(await api.PayAsync(cardToken))).Id;

    private static Task<HttpResponseMessage> RefundAsync(HttpClient client, Guid id) =>
        client.PostAsync($"/panel/payments/{id}/refund", null, Token);

    private async Task SaveAsync(params Payment[] payments)
    {
        await using var scope = api.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        db.AddRange(payments);
        await db.SaveChangesAsync(Token);
    }

    private static Payment StoredPayment(DateTimeOffset createdAt, PaymentStatus status) => new()
    {
        Id = Guid.NewGuid(),
        IdempotencyKey = Guid.NewGuid().ToString(),
        AmountMinor = 100,
        Currency = "ARS",
        CardToken = "tok_approved",
        CreatedAt = createdAt,
        Status = status,
    };

    [Theory]
    [InlineData("tok_approved", "alpha")]
    [InlineData("tok_alpha_down", "beta")]
    public async Task Refund_goes_to_the_processor_that_charged(string cardToken, string processor)
    {
        var id = await PayAsync(cardToken);

        var response = await RefundAsync(_admin, id);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var payment = await ReadAsync(response);
        var charge = Assert.Single(await api.ChargesForAsync(id));
        Assert.Equal(PaymentStatus.Refunded, payment.Status);
        Assert.NotNull(payment.RefundId);
        Assert.Equal((processor, payment.RefundId), (charge.Processor, charge.RefundId));
    }

    [Fact]
    public async Task Repeated_refund_returns_the_first_one()
    {
        var id = await PayAsync("tok_approved");
        var first = await ReadAsync(await RefundAsync(_admin, id));

        var repeated = await RefundAsync(_admin, id);

        Assert.Equal(HttpStatusCode.OK, repeated.StatusCode);
        Assert.Equal(first.RefundId, (await ReadAsync(repeated)).RefundId);
        Assert.Equal(first.RefundId, Assert.Single(await api.ChargesForAsync(id)).RefundId);
    }

    [Fact]
    public async Task Simultaneous_refunds_return_the_money_once()
    {
        var id = await PayAsync("tok_approved");

        var responses = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => RefundAsync(_admin, id)));

        // Some requests may see the refund still in progress, but none can see a different one.
        Assert.All(responses, r => Assert.True(r.IsSuccessStatusCode, r.StatusCode.ToString()));
        var payments = await Task.WhenAll(responses.Select(ReadAsync));
        var refundId = Assert.Single(payments.Select(p => p.RefundId).OfType<string>().Distinct());
        Assert.Equal(refundId, Assert.Single(await api.ChargesForAsync(id)).RefundId);
        Assert.Equal(PaymentStatus.Refunded, (await ReadAsync(await RefundAsync(_admin, id))).Status);
    }

    [Fact]
    public async Task Refund_without_an_answer_stays_pending_and_repeating_it_settles_it()
    {
        var id = await PayAsync("tok_refund_timeout");

        var response = await RefundAsync(_admin, id);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal(PaymentStatus.RefundPending, (await ReadAsync(response)).Status);
        var alreadyMade = Assert.Single(await api.ChargesForAsync(id)).RefundId;
        Assert.NotNull(alreadyMade);

        var settled = await ReadAsync(await RefundAsync(_admin, id));

        Assert.Equal((PaymentStatus.Refunded, alreadyMade), (settled.Status, settled.RefundId));
        Assert.Equal(alreadyMade, Assert.Single(await api.ChargesForAsync(id)).RefundId);
    }

    [Fact]
    public async Task Refund_rejected_by_the_processor_leaves_the_payment_approved()
    {
        // The processor knows nothing about this charge.
        var payment = StoredPayment(DateTimeOffset.UtcNow, PaymentStatus.Approved);
        payment.Attempts.Add(new PaymentAttempt
        {
            PaymentId = payment.Id,
            Processor = "alpha",
            Status = AttemptStatus.Approved,
        });
        await SaveAsync(payment);

        var response = await RefundAsync(_admin, payment.Id);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("rejected", await response.Content.ReadAsStringAsync(Token));
        var stored = await ReadAsync(await _admin.GetAsync($"/panel/payments/{payment.Id}", Token));
        Assert.Equal((PaymentStatus.Approved, null), (stored.Status, stored.RefundId));
    }

    [Theory]
    [InlineData(PaymentStatus.Pending)]
    [InlineData(PaymentStatus.Declined)]
    [InlineData(PaymentStatus.Failed)]
    public async Task Payment_that_was_not_approved_cannot_be_refunded(PaymentStatus status)
    {
        var payment = StoredPayment(DateTimeOffset.UtcNow, status);
        await SaveAsync(payment);

        var response = await RefundAsync(_admin, payment.Id);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("Only an approved payment", await response.Content.ReadAsStringAsync(Token));
    }

    [Fact]
    public async Task Operator_can_read_but_not_refund()
    {
        var id = await PayAsync("tok_approved");

        var refund = await RefundAsync(_operator, id);
        var payment = await ReadAsync(await _operator.GetAsync($"/panel/payments/{id}", Token));

        Assert.Equal(HttpStatusCode.Forbidden, refund.StatusCode);
        Assert.Equal(PaymentStatus.Approved, payment.Status);
        Assert.Null(Assert.Single(await api.ChargesForAsync(id)).RefundId);
    }

    [Fact]
    public async Task Panel_endpoints_reject_anything_but_a_valid_token()
    {
        var id = await PayAsync("tok_approved");
        (string Name, HttpClient Client, HttpStatusCode Expected)[] cases =
        [
            ("no token", api.AnonymousClient, HttpStatusCode.Unauthorized),
            ("the merchant's API key", api.Client, HttpStatusCode.Unauthorized),
            ("signed with another key", api.PanelClient("Admin", key: new string('x', 64)), HttpStatusCode.Unauthorized),
            ("for another service", api.PanelClient("Admin", audience: "other"), HttpStatusCode.Unauthorized),
            ("expired", api.PanelClient("Admin", minutesToExpire: -10), HttpStatusCode.Unauthorized),
            ("unknown role", api.PanelClient("Visitor"), HttpStatusCode.Forbidden),
        ];

        foreach (var (name, client, expected) in cases)
        {
            HttpResponseMessage[] responses =
            [
                await client.GetAsync("/panel/payments", Token),
                await client.GetAsync($"/panel/payments/{id}", Token),
                await RefundAsync(client, id),
            ];
            Assert.All(responses, r => Assert.True(r.StatusCode == expected, $"{name}: {r.StatusCode}"));
        }

        Assert.Null(Assert.Single(await api.ChargesForAsync(id)).RefundId);
    }

    [Fact]
    public async Task Missing_payment_is_not_found()
    {
        Assert.Equal(HttpStatusCode.NotFound, (await RefundAsync(_admin, Guid.NewGuid())).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await _admin.GetAsync($"/panel/payments/{Guid.NewGuid()}", Token)).StatusCode);
    }

    [Fact]
    public async Task List_is_paged_newest_first_and_filters_by_status_and_date()
    {
        // A year of its own, because the other tests add payments at the same time.
        var start = new DateTimeOffset(2001, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var stored = Enumerable.Range(0, 25)
            .Select(i => StoredPayment(start.AddDays(i), i < 5 ? PaymentStatus.Declined : PaymentStatus.Approved))
            .ToArray();
        await SaveAsync(stored);

        Task<PaymentPageResponse> ListAsync(string query) => GetAsync($"/panel/payments?from=2001-01-01T00:00:00Z&{query}");
        async Task<PaymentPageResponse> GetAsync(string url) =>
            await ApiFixture.ReadAsync<PaymentPageResponse>(await _operator.GetAsync(url, Token));

        var first = await ListAsync("to=2002-01-01T00:00:00Z");
        var second = await ListAsync("to=2002-01-01T00:00:00Z&page=2");
        var declined = await ListAsync("to=2002-01-01T00:00:00Z&status=Declined");
        var firstTwoDays = await ListAsync("to=2001-01-03T00:00:00Z");
        var none = await ListAsync("to=2001-01-01T00:00:00Z");

        Assert.Equal((25, 2, 1), (first.Total, first.Pages, first.Page));
        Assert.Equal(stored.Reverse().Select(p => p.Id), first.Items.Concat(second.Items).Select(p => p.Id));
        Assert.Equal(20, first.Items.Length);
        Assert.Equal(5, declined.Total);
        Assert.All(declined.Items, p => Assert.Equal(PaymentStatus.Declined, p.Status));
        Assert.Equal([stored[1].Id, stored[0].Id], firstTwoDays.Items.Select(p => p.Id));
        Assert.Equal((0, 1), (none.Total, none.Pages));
    }

    [Theory]
    [InlineData("page=0")]
    [InlineData("page=2000000000")]
    [InlineData("status=Lost")]
    [InlineData("from=yesterday")]
    public async Task Invalid_filter_is_rejected(string query)
    {
        var response = await _operator.GetAsync($"/panel/payments?{query}", Token);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
