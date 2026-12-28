using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using PaymentOrchestrator.Api;

var builder = WebApplication.CreateBuilder(args);

var connectionString = Required("ConnectionStrings:Payments");
var apiKey = Required("ApiKey");
var processorsUrl = Required("ProcessorsUrl");
string[] processorNames = ["alpha", "beta"];

builder.Services.AddDbContext<PaymentsDbContext>(options => options.UseSqlServer(connectionString));
foreach (var name in processorNames)
{
    builder.Services.AddHttpClient(name, client =>
    {
        client.BaseAddress = new Uri($"{processorsUrl.TrimEnd('/')}/{name}/");
        client.Timeout = TimeSpan.FromSeconds(3);
    });
}

builder.Services.AddScoped<IReadOnlyList<ProcessorClient>>(services =>
{
    var factory = services.GetRequiredService<IHttpClientFactory>();
    return [.. processorNames.Select(name => new ProcessorClient(name, factory.CreateClient(name)))];
});
builder.Services.AddScoped<PaymentService>();
builder.Services.AddProblemDetails();
builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));

var app = builder.Build();
app.UseExceptionHandler();
app.UseStatusCodePages();
app.MapPayments(apiKey);

await using (var scope = app.Services.CreateAsyncScope())
{
    await scope.ServiceProvider.GetRequiredService<PaymentsDbContext>().Database.MigrateAsync();
}

app.Run();

string Required(string key) =>
    builder.Configuration[key] is { Length: > 0 } value
        ? value
        : throw new InvalidOperationException($"Missing configuration value '{key}'.");
