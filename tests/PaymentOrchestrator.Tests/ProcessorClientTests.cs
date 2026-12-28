using System.Net;
using PaymentOrchestrator.Api;

namespace PaymentOrchestrator.Tests;

/// <summary>What each answer says about the money. Reading "maybe" as "no" is how a card gets charged twice.</summary>
public class ProcessorClientTests
{
    private static readonly Payment Payment = new()
    {
        IdempotencyKey = "key",
        Currency = "ARS",
        CardToken = "tok_approved",
    };

    private sealed class StubHandler(Func<HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(respond());
    }

    private static ProcessorClient ClientThat(Func<HttpResponseMessage> respond) =>
        new("alpha", new HttpClient(new StubHandler(respond)) { BaseAddress = new Uri("http://alpha/") });

    [Fact]
    public async Task Refused_connection_means_not_charged_but_does_not_settle_an_earlier_charge()
    {
        var client = ClientThat(() => throw new HttpRequestException(HttpRequestError.ConnectionError));

        Assert.Equal(AttemptStatus.NotCharged, (await client.ChargeAsync("ref", Payment)).Status);
        Assert.Equal(AttemptStatus.Unknown, (await client.CloseAsync("ref")).Status);
    }

    [Fact]
    public async Task Unavailable_processor_did_not_charge_but_does_not_settle_an_earlier_charge()
    {
        var client = ClientThat(() => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));

        Assert.Equal(AttemptStatus.NotCharged, (await client.ChargeAsync("ref", Payment)).Status);
        Assert.Equal(AttemptStatus.Unknown, (await client.CloseAsync("ref")).Status);
    }

    [Fact]
    public async Task Connection_lost_halfway_is_unknown()
    {
        var client = ClientThat(() => throw new HttpRequestException(HttpRequestError.ResponseEnded));

        Assert.Equal(AttemptStatus.Unknown, (await client.ChargeAsync("ref", Payment)).Status);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, "")]
    [InlineData(HttpStatusCode.OK, "<html>")]
    [InlineData(HttpStatusCode.OK, "{}")]
    [InlineData(HttpStatusCode.OK, """{"status":"something_new"}""")]
    public async Task Unclear_answer_is_unknown(HttpStatusCode status, string body)
    {
        var client = ClientThat(() => new HttpResponseMessage(status)
        {
            Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
        });

        Assert.Equal(AttemptStatus.Unknown, (await client.ChargeAsync("ref", Payment)).Status);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, """{"status":"refunded","refundId":"re_1"}""", RefundStatus.Refunded)]
    [InlineData(HttpStatusCode.OK, """{"status":"rejected"}""", RefundStatus.Rejected)]
    [InlineData(HttpStatusCode.OK, """{"status":"refunded"}""", RefundStatus.Unknown)]
    [InlineData(HttpStatusCode.OK, "<html>", RefundStatus.Unknown)]
    [InlineData(HttpStatusCode.ServiceUnavailable, "", RefundStatus.Unknown)]
    public async Task Refund_counts_as_made_only_if_the_processor_confirms_it(
        HttpStatusCode status, string body, RefundStatus expected)
    {
        var client = ClientThat(() => new HttpResponseMessage(status)
        {
            Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
        });

        Assert.Equal(expected, (await client.RefundAsync("ref")).Status);
    }

    [Fact]
    public async Task Refund_without_connection_is_unknown()
    {
        var client = ClientThat(() => throw new HttpRequestException(HttpRequestError.ConnectionError));

        Assert.Equal(RefundStatus.Unknown, (await client.RefundAsync("ref")).Status);
    }
}
