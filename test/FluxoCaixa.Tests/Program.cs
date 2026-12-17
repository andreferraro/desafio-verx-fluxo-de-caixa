using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using FluxoCaixa;
using Npgsql;

const string merchant = "loja-demo";
const string businessDay = "2026-12-01";
const string token = "teste-loja-token-2026";
const string other = "teste-outra-token-2026";
const string relayToken = "teste-relay-token-2026";
var day = new DateOnly(2026, 12, 1);
var ct = CancellationToken.None;
var cases = new List<(string Name, Func<Task> Run)>();
await using var ledger = args is ["integration"] ? TestDataSource("LEDGER_TEST_DB") : null;
await using var consolidator = args is ["integration"] ? TestDataSource("CONSOLIDATOR_TEST_DB") : null;

if (args is ["unit"])
{
    cases.Add(("Datas civis e intervalo", () =>
    {
        Equal(new DateOnly(2024, 2, 29), Contract.Date("2024-02-29"));
        foreach (var date in new[] { "2025-02-29", "2026-11-31", "1999-12-31", "2100-01-01", "2026-1-01" })
            RejectSync<RequestError>(() => Contract.Date(date));
        return Task.CompletedTask;
    }));
    cases.Add(("Centavos, direção e identificadores", () =>
    {
        Equal((day, 999_999_999_999_999L), Contract.Entry(businessDay, "CREDIT", "999999999999999"));
        foreach (var amount in new[] { "0", "01", "1.25", "-1", "1000000000000000", "1\n" })
            RejectSync<RequestError>(() => Contract.Entry(businessDay, "DEBIT", amount));
        RejectSync<RequestError>(() => Contract.Entry(businessDay, "OTHER", "1"));
        RejectSync<RequestError>(() => Contract.Merchant("loja/com-barra"));
        Equal(merchant, Contract.Merchant(merchant));
        RejectSync<RequestError>(() => Contract.Id("1"));
        return Task.CompletedTask;
    }));
    cases.Add(("Reentrega com variação e teto", () =>
    {
        Equal(400, Relay.RetryDelay(1, 0));
        Equal(600, Relay.RetryDelay(1, 1));
        Equal(1000, Relay.RetryDelay(2, .5));
        Equal(30_000, Relay.RetryDelay(100, 1));
        return Task.CompletedTask;
    }));
}
else if (ledger is not null && consolidator is not null)
{
    await Exec(ledger, await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "db", "ledger.sql")));
    await Exec(consolidator, await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "db", "consolidator.sql")));
    Task Reset() => Task.WhenAll(Exec(ledger, "TRUNCATE ledger_outbox, ledger_entries"),
        Exec(consolidator, "TRUNCATE projection_inbox, daily_totals"));
    Task<(EntryView Entry, bool Replay)> Add(string direction, long amount, Guid? key = null)
        => Ledger.Record(ledger, merchant, key ?? Guid.NewGuid(), day, direction, amount, ct);

    async Task<string> Deliver(CashEvent ev, CancellationToken cancel)
    {
        var (date, amount) = Contract.Entry(ev.BusinessDate, ev.Direction, ev.AmountMinor);
        await Consolidation.Project(consolidator, ev.EventId, ev.MerchantId, date, ev.Direction, amount, cancel);
        return "DELIVERED";
    }

    cases.Add(("Rollback do registro e idempotência concorrente", async () =>
    {
        await Reset();
        await Exec(ledger, "ALTER TABLE ledger_outbox ADD CONSTRAINT reject_test CHECK (false) NOT VALID");
        try
        {
            await Reject<PostgresException>(() => Add("CREDIT", 1000), e => e.SqlState == "23514");
            Equal(0L, await Scalar<long>(ledger, "SELECT count(*) FROM ledger_entries"));
        }
        finally { await Exec(ledger, "ALTER TABLE ledger_outbox DROP CONSTRAINT reject_test"); }

        var key = Guid.NewGuid();
        var writes = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Add("CREDIT", 1000, key)));
        Equal(1, writes.Count(x => !x.Replay));
        Equal(1, writes.Select(x => x.Entry.Id).Distinct().Count());
        Equal(1L, await Scalar<long>(ledger, "SELECT count(*) FROM ledger_outbox"));
        await Reject<RequestError>(() => Add("DEBIT", 1000, key), e => e.Status == 409);
    }));

    cases.Add(("Inbox atômica e agregação exata sob concorrência", async () =>
    {
        await Reset();
        var eventId = Guid.NewGuid();
        var amount = 999_999_999_999_999L;
        Task Apply(Guid id) => Consolidation.Project(consolidator, id, merchant, day, "CREDIT", amount, ct);
        await Exec(consolidator, "ALTER TABLE daily_totals ADD CONSTRAINT reject_test CHECK (false) NOT VALID");
        try
        {
            await Reject<PostgresException>(() => Apply(eventId), e => e.SqlState == "23514");
            Equal(0L, await Scalar<long>(consolidator, "SELECT count(*) FROM projection_inbox"));
        }
        finally { await Exec(consolidator, "ALTER TABLE daily_totals DROP CONSTRAINT reject_test"); }

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Apply(eventId)));
        await Task.WhenAll(Enumerable.Range(0, 9).Select(_ => Apply(Guid.NewGuid())));
        Equal(10L, await Scalar<long>(consolidator, "SELECT entry_count FROM daily_totals"));
        Equal("9999999999999990", await Scalar<string>(consolidator, "SELECT credit_minor::text FROM daily_totals"));
    }));

    cases.Add(("Resposta perdida após commit mantém o efeito único", async () =>
    {
        await Reset();
        await Add("CREDIT", 699);
        var failed = await Relay.RunBatch(ledger, async (ev, cancel) =>
        {
            await Deliver(ev, cancel);
            throw new HttpRequestException("Resposta perdida.");
        }, 8, ct);
        Equal("UNREACHABLE", failed.Single());
        Equal(1L, await Scalar<long>(ledger, "SELECT count(*) FROM ledger_outbox WHERE delivered_at IS NULL"));
        await Exec(ledger, "UPDATE ledger_outbox SET next_attempt_at = now()");
        Equal("DELIVERED", (await Relay.RunBatch(ledger, Deliver, 8, ct)).Single());
        Equal(1L, await Scalar<long>(consolidator, "SELECT entry_count FROM daily_totals"));
        Equal("699", await Scalar<string>(consolidator, "SELECT credit_minor::text FROM daily_totals"));
    }));

    cases.Add(("Reservas concorrentes e retomada do evento", async () =>
    {
        await Reset();
        for (var i = 0; i < 8; i++) await Add("CREDIT", 1);
        var calls = new System.Collections.Concurrent.ConcurrentDictionary<Guid, byte>();
        async Task<string> Collect(CashEvent ev, CancellationToken cancel)
        {
            Equal(true, calls.TryAdd(ev.EventId, 0));
            return await Deliver(ev, cancel);
        }
        var batches = await Task.WhenAll(Relay.RunBatch(ledger, Collect, 4, ct), Relay.RunBatch(ledger, Collect, 4, ct));
        Equal(8, batches.SelectMany(x => x).Count(x => x == "DELIVERED"));
        await Add("CREDIT", 1);
        await Exec(ledger, """
            UPDATE ledger_outbox SET lease_token = gen_random_uuid(), next_attempt_at = now() + interval '15 seconds'
            WHERE delivered_at IS NULL
            """);
        Equal(0, (await Relay.RunBatch(ledger, Collect, 8, ct)).Length);
        await Exec(ledger, "UPDATE ledger_outbox SET next_attempt_at = now() WHERE delivered_at IS NULL");
        Equal("DELIVERED", (await Relay.RunBatch(ledger, Collect, 8, ct)).Single());
    }));

    cases.Add(("Projeção restaurada converge após reenvio", async () =>
    {
        await Reset();
        var first = await Add("CREDIT", 1000);
        await Relay.RunBatch(ledger, Deliver, 8, ct);
        var second = await Add("DEBIT", 175);
        await Relay.RunBatch(ledger, Deliver, 8, ct);
        // Repõe o estado da projeção logo após o primeiro lançamento.
        await Exec(consolidator, "DELETE FROM projection_inbox WHERE event_id = $1", second.Entry.Id);
        await Exec(consolidator, "UPDATE daily_totals SET debit_minor = 0, entry_count = 1");
        Equal(first.Entry.Id, await Scalar<Guid>(consolidator, "SELECT event_id FROM projection_inbox"));
        Equal(0L, await Scalar<long>(ledger, "SELECT count(*) FROM ledger_outbox WHERE delivered_at IS NULL"));

        await Exec(ledger, """
            UPDATE ledger_outbox
            SET delivered_at = NULL, lease_token = NULL, next_attempt_at = now()
            WHERE delivered_at IS NOT NULL
            """);
        Equal(2, (await Relay.RunBatch(ledger, Deliver, 8, ct)).Count(x => x == "DELIVERED"));
        Equal(2L, await Scalar<long>(consolidator, "SELECT count(*) FROM projection_inbox WHERE event_id IN ($1, $2)",
            first.Entry.Id, second.Entry.Id));
        Equal(2L, await Scalar<long>(consolidator, "SELECT entry_count FROM daily_totals"));
        Equal("825", await Scalar<string>(consolidator, "SELECT (credit_minor - debit_minor)::text FROM daily_totals"));
    }));

    cases.Add(("Saldo vazio, débito e lançamento retroativo no relatório HTTP", async () =>
    {
        await Reset();
        var port = Port();
        var origin = $"http://127.0.0.1:{port}";
        using var process = Start("consolidator", Env.Require("CONSOLIDATOR_TEST_DB"), port, origin);
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            await Wait(() => Ready(http, origin));
            async Task<JsonElement> Balance(string date)
            {
                using var res = await http.GetAsync(origin + $"/v1/merchants/{merchant}/daily-balances/{date}");
                res.EnsureSuccessStatusCode();
                using var json = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
                return json.RootElement.Clone();
            }

            var empty = await Balance("2026-11-30");
            Equal("0", empty.GetProperty("closingBalanceMinor").GetString());
            Equal(JsonValueKind.Null, empty.GetProperty("lastProjectedAt").ValueKind);
            await Consolidation.Project(consolidator, Guid.NewGuid(), merchant, day.AddDays(1), "DEBIT", 300, ct);
            Equal("-300", (await Balance("2026-12-02")).GetProperty("closingBalanceMinor").GetString());
            await Consolidation.Project(consolidator, Guid.NewGuid(), merchant, day, "CREDIT", 1000, ct);
            var adjusted = await Balance("2026-12-02");
            Equal("1000", adjusted.GetProperty("openingBalanceMinor").GetString());
            Equal("700", adjusted.GetProperty("closingBalanceMinor").GetString());
            var carried = await Balance("2026-12-03");
            Equal("0", carried.GetProperty("entryCount").GetString());
            Equal("700", carried.GetProperty("closingBalanceMinor").GetString());

            using var request = new HttpRequestMessage(HttpMethod.Post, origin + "/internal/v1/entries");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", relayToken);
            request.Content = new StringContent($$"""
                {"eventId":"{{Guid.NewGuid()}}","merchantId":"loja-demo","businessDate":"2026-12-01","direction":"CREDIT","amountMinor":"1","version":"1"}
                """, System.Text.Encoding.UTF8, "application/json");
            using var badVersion = await http.SendAsync(request);
            Equal(HttpStatusCode.BadRequest, badVersion.StatusCode);
        }
        finally { await Stop(process); }
    }));

    cases.Add(("Queda do processo de Consolidado com escrita e recuperação por HTTP", async () =>
    {
        await Reset();
        var ledgerPort = Port();
        var consolidationPort = Port();
        while (consolidationPort == ledgerPort) consolidationPort = Port();
        var ledgerUrl = $"http://127.0.0.1:{ledgerPort}";
        var consolidatedUrl = $"http://127.0.0.1:{consolidationPort}";
        using var writer = Start("ledger", Env.Require("LEDGER_TEST_DB"), ledgerPort, consolidatedUrl);
        using var relay = Start("relay", Env.Require("LEDGER_TEST_DB"), null, consolidatedUrl);
        using var reader = Start("consolidator", Env.Require("CONSOLIDATOR_TEST_DB"), consolidationPort, consolidatedUrl);
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            await Wait(async () => await Ready(http, ledgerUrl) && await Ready(http, consolidatedUrl));
            await Stop(reader);
            await Reject<HttpRequestException>(() => http.GetAsync(consolidatedUrl + "/readyz"), _ => true);
            Equal(true, await Ready(http, ledgerUrl));
            using (var invalid = new HttpRequestMessage(HttpMethod.Post, ledgerUrl + $"/v1/merchants/{merchant}/entries"))
            {
                invalid.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
                invalid.Content = new StringContent("{}", System.Text.Encoding.UTF8, "text/plain");
                using var unsupported = await http.SendAsync(invalid);
                Equal(HttpStatusCode.UnsupportedMediaType, unsupported.StatusCode);
            }
            using (var oversized = new HttpRequestMessage(HttpMethod.Post, ledgerUrl + $"/v1/merchants/{merchant}/entries"))
            {
                oversized.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
                oversized.Content = new StringContent(new string(' ', 16_385), System.Text.Encoding.UTF8, "application/json");
                using var tooLarge = await http.SendAsync(oversized);
                Equal(HttpStatusCode.RequestEntityTooLarge, tooLarge.StatusCode);
            }
            var key = Guid.NewGuid();
            using var one = await Post(http, ledgerUrl, key, "CREDIT", "1000");
            Equal(HttpStatusCode.Created, one.StatusCode);
            using var repeat = await Post(http, ledgerUrl, key, "CREDIT", "1000");
            Equal(HttpStatusCode.OK, repeat.StatusCode);
            using var two = await Post(http, ledgerUrl, Guid.NewGuid(), "DEBIT", "175");
            Equal(HttpStatusCode.Created, two.StatusCode);
            await Wait(async () => await Scalar<int>(ledger, "SELECT COALESCE(min(attempts), 0) FROM ledger_outbox") > 0);

            using var restored = Start("consolidator", Env.Require("CONSOLIDATOR_TEST_DB"), consolidationPort, consolidatedUrl);
            try
            {
                await Wait(async () =>
                {
                    using var response = await http.GetAsync(consolidatedUrl + $"/v1/merchants/{merchant}/daily-balances/{businessDay}");
                    if (!response.IsSuccessStatusCode) return false;
                    using var report = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                    var body = report.RootElement;
                    return body.GetProperty("closingBalanceMinor").GetString() == "825" &&
                           body.GetProperty("entryCount").GetString() == "2";
                });
                await Wait(async () => await Scalar<long>(ledger, "SELECT count(*) FROM ledger_outbox WHERE delivered_at IS NULL") == 0);
                Equal(2L, await Scalar<long>(consolidator, "SELECT count(*) FROM projection_inbox"));
            }
            finally { await Stop(restored); }
        }
        finally { await Task.WhenAll(Stop(writer), Stop(relay), Stop(reader)); }
    }));
}
else
{
    Console.Error.WriteLine("Escolha unit ou integration.");
    return 2;
}

var failedCount = 0;
foreach (var (name, run) in cases)
{
    try { await run(); Console.WriteLine($"OK {name}"); }
    catch (Exception error) { failedCount++; Console.Error.WriteLine($"FALHA {name}: {error}"); }
}
Console.WriteLine($"{cases.Count - failedCount}/{cases.Count} testes passaram.");
return failedCount == 0 ? 0 : 1;

static void Equal<T>(T expected, T actual)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
        throw new InvalidOperationException($"Esperado: {expected}; recebido: {actual}.");
}

static void RejectSync<T>(Action action) where T : Exception
{
    try { action(); }
    catch (T) { return; }
    throw new InvalidOperationException($"Esperava {typeof(T).Name}.");
}

static async Task Reject<T>(Func<Task> action, Func<T, bool> match) where T : Exception
{
    try { await action(); }
    catch (T error) when (match(error)) { return; }
    throw new InvalidOperationException($"Esperava {typeof(T).Name}.");
}

static NpgsqlDataSource TestDataSource(string name)
{
    var cs = new NpgsqlConnectionStringBuilder(Env.Require(name));
    if (cs.Database?.EndsWith("_test", StringComparison.Ordinal) is not true)
        throw new InvalidOperationException($"Use um banco descartável com nome terminado em _test para {name}.");
    return NpgsqlDataSource.Create(cs.ConnectionString);
}

static async Task Exec(NpgsqlDataSource db, string sql, params object[] args)
{
    await using var command = db.CreateCommand(sql);
    foreach (var value in args) command.Parameters.AddWithValue(value);
    await command.ExecuteNonQueryAsync();
}

static async Task<T> Scalar<T>(NpgsqlDataSource db, string sql, params object[] args)
{
    await using var command = db.CreateCommand(sql);
    foreach (var value in args) command.Parameters.AddWithValue(value);
    return (T)(await command.ExecuteScalarAsync() ?? throw new InvalidOperationException("Consulta sem resultado."));
}

static int Port()
{
    var listener = TcpListener.Create(0);
    listener.Start();
    var port = ((IPEndPoint)listener.LocalEndpoint).Port;
    listener.Stop();
    return port;
}

static Process Start(string mode, string connection, int? port, string consolidationUrl)
{
    var sdk = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
    var appDll = typeof(EntryInput).Assembly.Location;
    var own = Path.Combine(AppContext.BaseDirectory, "FluxoCaixa.Tests");
    var info = new ProcessStartInfo(sdk) { UseShellExecute = false };
    foreach (var arg in new[] { "exec", "--runtimeconfig", own + ".runtimeconfig.json", "--depsfile",
        own + ".deps.json", appDll, mode }) info.ArgumentList.Add(arg);
    info.Environment["DATABASE_URL"] = connection;
    info.Environment["DEMO_AUTH"] = "1";
    info.Environment["LOG_LEVEL"] = "Warning";
    info.Environment["TOKEN_LOJA_DEMO"] = token;
    info.Environment["TOKEN_OUTRA_LOJA"] = other;
    info.Environment["RELAY_TOKEN"] = relayToken;
    info.Environment["CONSOLIDATOR_URL"] = consolidationUrl;
    info.Environment["HOST"] = "127.0.0.1";
    if (port.HasValue) info.Environment["PORT"] = port.Value.ToString(CultureInfo.InvariantCulture);
    return Process.Start(info) ?? throw new InvalidOperationException($"Falha ao iniciar {mode}.");
}

static async Task Stop(Process p)
{
    if (!p.HasExited) p.Kill(true);
    await p.WaitForExitAsync();
}

static async Task<bool> Ready(HttpClient http, string url)
{
    using var response = await http.GetAsync(url + "/readyz");
    return response.StatusCode == HttpStatusCode.OK;
}

static async Task<HttpResponseMessage> Post(HttpClient http, string origin, Guid key, string direction, string amount)
{
    using var request = new HttpRequestMessage(HttpMethod.Post, origin + $"/v1/merchants/{merchant}/entries");
    request.Headers.Add("Idempotency-Key", key.ToString());
    request.Content = JsonContent.Create(new EntryInput(businessDay, direction, amount));
    return await http.SendAsync(request);
}

static async Task Wait(Func<Task<bool>> check)
{
    var deadline = Stopwatch.StartNew();
    while (deadline.Elapsed < TimeSpan.FromSeconds(10))
    {
        try { if (await check()) return; }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { }
        await Task.Delay(50);
    }
    throw new TimeoutException("Condição pendente após 10 s.");
}
