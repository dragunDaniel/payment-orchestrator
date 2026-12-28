using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using DotNet.Testcontainers.Configurations;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using PaymentOrchestrator.Api;
using PaymentOrchestrator.Tests;
using ProcessorSimulator;
using Testcontainers.MsSql;

[assembly: AssemblyFixture(typeof(ApiFixture))]

namespace PaymentOrchestrator.Tests;

/// <summary>The real API and the real simulator, over a real SQL Server in Docker.</summary>
public sealed class ApiFixture : IAsyncLifetime
{
    public const string ApiKey = "test-key";
    private const string PanelJwtKey = "a-key-only-for-tests-with-64-chars-0123456789-0123456789-0123456";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly MsSqlContainer _sqlServer;
    private WebApplicationFactory<ChargeLedger> _simulator = null!;
    private WebApplicationFactory<PaymentService> _api = null!;
    private HttpClient _simulatorClient = null!;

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
        await _sqlServer.StartAsync();
        _simulator = new WebApplicationFactory<ChargeLedger>().WithWebHostBuilder(host =>
            host.UseSetting("ConnectionStrings:Processors", ConnectionString("Processors")));
        // Over real HTTP: the in-memory server does not return when the client times out.
        _simulator.UseKestrel(0);
        _simulator.StartServer();
        _simulatorClient = _simulator.CreateClient();
        _api = new WebApplicationFactory<PaymentService>().WithWebHostBuilder(host =>
        {
            host.UseSetting("ConnectionStrings:Payments", ConnectionString("Payments"));
            host.UseSetting("ApiKey", ApiKey);
            host.UseSetting("PanelJwtKey", PanelJwtKey);
            host.UseSetting("Logging:LogLevel:Default", "Warning");
            host.UseSetting("ProcessorsUrl", _simulator.ClientOptions.BaseAddress.ToString());
        });
        AnonymousClient = _api.CreateClient();
        Client = _api.CreateClient();
        Client.DefaultRequestHeaders.Add("X-Api-Key", ApiKey);
    }

    /// <summary>The charges that the processors really made for a payment.</summary>
    public async Task<LedgerEntry[]> ChargesForAsync(Guid paymentId) =>
        (await _simulatorClient.GetFromJsonAsync<LedgerEntry[]>($"/charges?referencePrefix={paymentId:N}"))!;

    /// <summary>A client with a token like the ones that the panel signs.</summary>
    public HttpClient PanelClient(
        string role, string key = PanelJwtKey, string audience = "payment-orchestrator", int minutesToExpire = 1)
    {
        var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = "merchant-panel",
            Audience = audience,
            Claims = new Dictionary<string, object> { ["name"] = "test user", ["role"] = role },
            NotBefore = DateTime.UtcNow.AddHours(-1),
            Expires = DateTime.UtcNow.AddMinutes(minutesToExpire),
            SigningCredentials = new SigningCredentials(
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key)), SecurityAlgorithms.HmacSha256),
        });
        var client = _api.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    public static async Task<T> ReadAsync<T>(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<T>(Json))!;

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

        if (_simulator is not null)
        {
            await _simulator.DisposeAsync();
        }

        await _sqlServer.DisposeAsync();
    }

    private string ConnectionString(string database) =>
        _sqlServer.GetConnectionString().Replace("Database=master", $"Database={database}");
}
