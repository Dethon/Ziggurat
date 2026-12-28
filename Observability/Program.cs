using Domain.Security;
using Observability;
using Observability.Hubs;
using Observability.Services;
using StackExchange.Redis;

var builder = WebApplication.CreateBuilder(args);

builder.Configuration.AddUserSecrets<Program>();

var redisConnection = builder.Configuration["Redis:ConnectionString"]
    ?? throw new InvalidOperationException("Redis:ConnectionString is required");

builder.Services.AddSingleton<IConnectionMultiplexer>(
    ConnectionMultiplexer.Connect(redisConnection));

builder.Services.AddSignalR();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<MetricsQueryService>();
builder.Services.AddHostedService<MetricsCollectorService>();
builder.Services.AddHttpClient();
builder.Services.AddHostedService<HttpHealthProbeService>();
// Where the accounts service publishes the keys its assertions verify with (ACCOUNTS__JWKSURL).
builder.Services.AddOperatorGate(
    builder.Configuration["Accounts:JwksUrl"] is { Length: > 0 } jwksUrl ? jwksUrl : AssertionVerifier.DefaultJwksUrl,
    builder.Configuration.GetTokenVerification());

if (!builder.Environment.IsProduction())
{
    builder.WebHost.UseStaticWebAssets();
}

var app = builder.Build();

app.UseOperatorGate();
app.UseRouting();
// As WebChat's host serves its client's: compressed, and a file whose name says nothing of its content
// checked at each use.
app.MapStaticAssets();

app.MapHub<MetricsHub>("/hubs/metrics");
app.MapMetricsApi();

app.MapFallbackToFile("index.html", new StaticFileOptions
{
    OnPrepareResponse = served => served.Context.Response.Headers.CacheControl = "no-cache"
});

app.Run();