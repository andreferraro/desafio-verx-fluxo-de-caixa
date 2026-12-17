using FluxoCaixa;
using Npgsql;
using System.Runtime.InteropServices;

if (args is ["health", var address])
{
    using var probe = new HttpClient { Timeout = TimeSpan.FromSeconds(1) };
    try { return (await probe.GetAsync(address)).IsSuccessStatusCode ? 0 : 1; }
    catch (Exception e) when (e is HttpRequestException or OperationCanceledException) { return 1; }
}
if (args is not [("ledger" or "consolidator" or "relay")])
{
    Console.Error.WriteLine("Escolha ledger, consolidator ou relay.");
    return 1;
}

var mode = args[0];
var builder = WebApplication.CreateBuilder([]);
builder.Logging.ClearProviders().AddJsonConsole();
builder.Logging.SetMinimumLevel(
    Enum.TryParse<LogLevel>(Environment.GetEnvironmentVariable("LOG_LEVEL"), true, out var level)
        ? level : LogLevel.Information);
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 16_384);

var connection = new NpgsqlConnectionStringBuilder(Env.Require("DATABASE_URL"))
{
    MaxPoolSize = 12, Timeout = 2, CommandTimeout = 2,
    Options = "-c statement_timeout=1700 -c lock_timeout=1300 -c idle_in_transaction_session_timeout=5000"
};
var db = NpgsqlDataSource.Create(connection.ConnectionString);
builder.Services.AddSingleton<NpgsqlDataSource>(_ => db);
await using var app = builder.Build();
_ = app.Services.GetRequiredService<NpgsqlDataSource>();

if (mode == "relay")
{
    using var stop = new CancellationTokenSource();
    using var sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, signal =>
    {
        signal.Cancel = true;
        stop.Cancel();
    });
    using var sigint = PosixSignalRegistration.Create(PosixSignal.SIGINT, signal =>
    {
        signal.Cancel = true;
        stop.Cancel();
    });
    await Relay.Run(db, app.Logger, stop.Token);
    return 0;
}

var auth = DemoAuth.FromEnvironment(mode == "consolidator");
var port = Env.Int("PORT", mode == "ledger" ? 8081 : 8082, 1024, 65535);
var host = Environment.GetEnvironmentVariable("HOST") ?? "127.0.0.1";
app.Urls.Add($"http://{host}:{port}");
HttpSupport.Map(app, mode, db, mode == "ledger" ? "ledger_outbox" : "projection_inbox");

if (mode == "ledger") Ledger.Map(app, db, auth);
else Consolidation.Map(app, db, auth);

await app.RunAsync();
return 0;
