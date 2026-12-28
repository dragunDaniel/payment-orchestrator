using System.Net.Http.Json;
using DotNet.Testcontainers.Configurations;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using PaymentOrchestrator.Api;
using ProcessorSimulator;
using Testcontainers.MsSql;

namespace PaymentOrchestrator.Tests;

/// <summary>The real API and the real simulator, over a real SQL Server in Docker.</summary>
public sealed class ApiFixture : IAsyncLifetime
{
    public const string ApiKey = "test-key";

    private readonly MsSqlContainer _sqlServer;
    private readonly WebApplicationFactory<ChargeLedger> _simulator = new();
    private WebApplicationFactory<PaymentService> _api = null!;

    public ApiFixture()
    {
        // The fixture removes its own container, so the extra cleanup image is not needed.
        TestcontainersSettings.ResourceReaperEnabled = false;
        _sqlServer = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2025-latest").Build();
    }

    public HttpClient Client { get; private set; } = null!;
    public HttpClient AnonymousClient { get; private set; } = null!;
    public IServiceProvider Services => _api.Services;

    public async ValueTask InitializeAsync()
    {
        // Over real HTTP: the in-memory server does not return when the client times out.
        _simulator.UseKestrel(0);
        _simulator.StartServer();
        await _sqlServer.StartAsync();
        _api = new WebApplicationFactory<PaymentService>().WithWebHostBuilder(host =>
        {
            host.UseSetting("ConnectionStrings:Payments", _sqlServer.GetConnectionString().Replace("Database=master", "Database=Payments"));
            host.UseSetting("ApiKey", ApiKey);
            host.UseSetting("Logging:LogLevel:Default", "Warning");
            host.UseSetting("ProcessorsUrl", _simulator.ClientOptions.BaseAddress.ToString());
        });
        AnonymousClient = _api.CreateClient();
        Client = _api.CreateClient();
        Client.DefaultRequestHeaders.Add("X-Api-Key", ApiKey);
    }

    /// <summary>The charges that the processors really made for a payment.</summary>
    public LedgerEntry[] ChargesFor(Guid paymentId) =>
        _simulator.Services.GetRequiredService<ChargeLedger>().ChargesFor(paymentId.ToString("N"));

    public Task<HttpResponseMessage> PayAsync(string token, string? key = null, long amountMinor = 150_000)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/payments")
        {
            Content = JsonContent.Create(new PaymentRequest(amountMinor, "ARS", token)),
        };
        request.Headers.Add("Idempotency-Key", key ?? Guid.NewGuid().ToString());
        return Client.SendAsync(request);
    }

    public async ValueTask DisposeAsync()
    {
        if (_api is not null)
        {
            await _api.DisposeAsync();
        }

        await _simulator.DisposeAsync();
        await _sqlServer.DisposeAsync();
    }
}
