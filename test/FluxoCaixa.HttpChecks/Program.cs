using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Numerics;
using System.Text.Json;
using System.Text.RegularExpressions;

if (args.Length != 1 || args[0] is not ("acceptance" or "load"))
{
    Console.Error.WriteLine("Informe o modo: acceptance ou load.");
    return 2;
}

using var client = new HttpClient
{
    Timeout = TimeSpan.FromSeconds(args[0] == "load" ? 2 : 3)
};

var ledger = (Environment.GetEnvironmentVariable("LEDGER_URL") ?? "http://127.0.0.1:8081").TrimEnd('/');
var consolidator = (Environment.GetEnvironmentVariable("CONSOLIDATOR_URL") ?? "http://127.0.0.1:8082").TrimEnd('/');
var token = Environment.GetEnvironmentVariable("TOKEN_LOJA_DEMO") ?? "demo-loja-token-2026";
var otherToken = Environment.GetEnvironmentVariable("TOKEN_OUTRA_LOJA") ?? "demo-outra-token-2026";
const string merchantPath = "/v1/merchants/loja-demo";

try
{
    if (args[0] == "acceptance")
        await Acceptance();
    else
        await Load();
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}

async Task Acceptance()
{
    await ExpectStatus(HttpMethod.Get, ledger + "/readyz", HttpStatusCode.OK);
    await ExpectStatus(HttpMethod.Get, consolidator + "/readyz", HttpStatusCode.OK);

    const string date = "2098-11-15";
    await ExpectStatus(HttpMethod.Get, BalanceUrl(date), HttpStatusCode.Unauthorized);
    await ExpectStatus(HttpMethod.Get, BalanceUrl(date), HttpStatusCode.Forbidden, otherToken);
    var expected = BigInteger.Parse((await Report(date)).Credits
        ?? throw new InvalidOperationException("Saldo sem creditsMinor."), CultureInfo.InvariantCulture) + 325;
    await Write(date, "CREDIT", "325");
    await WaitFor(async () =>
    {
        Equal(expected.ToString(CultureInfo.InvariantCulture), (await Report(date)).Credits, "creditsMinor");
    }, TimeSpan.FromSeconds(8));

    using var metrics = await client.GetAsync(consolidator + "/metrics");
    Equal(HttpStatusCode.OK, metrics.StatusCode, "GET /metrics");
    Require(Regex.IsMatch(await metrics.Content.ReadAsStringAsync(),
        "^http_request_duration_seconds_count\\{.*status=\"200\"", RegexOptions.Multiline),
        "Métrica esperada: contagem HTTP para status 200.");
    await CheckListing();
    Console.WriteLine("Aceite HTTP: prontidão, autenticação, isolamento, lançamento, consulta paginada, saldo e métricas verificados.");
}

async Task CheckListing()
{
    const string otherPath = "/v1/merchants/outra-loja";
    var date = new DateOnly(2050, 1, 1);
    string fixture;
    do
    {
        fixture = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        using var own = await Entries(merchantPath, fixture, token);
        using var other = await Entries(otherPath, fixture, otherToken);
        if (own.RootElement.GetProperty("items").GetArrayLength() == 0 &&
            other.RootElement.GetProperty("items").GetArrayLength() == 0)
            break;
        date = date.AddDays(1);
    } while (true);

    var credit = await Write(fixture, "CREDIT", "700");
    var debit = await Write(fixture, "DEBIT", "250");
    var otherEntry = await Write(fixture, "CREDIT", "900", otherPath, otherToken);

    var url = ledger + merchantPath + "/entries?date=" + fixture;
    await ExpectStatus(HttpMethod.Get, url, HttpStatusCode.Unauthorized);
    await ExpectStatus(HttpMethod.Get, url, HttpStatusCode.Forbidden, otherToken);

    using var first = await Entries(merchantPath, fixture, token);
    var cursor = first.RootElement.GetProperty("nextAfter").GetString();
    Require(cursor is not null, "A primeira página deve fornecer o cursor.");
    var firstId = SingleEntry(first, "loja-demo", fixture);
    Equal(firstId, cursor, "cursor da primeira página");
    using var second = await Entries(merchantPath, fixture, token, cursor);
    var secondId = SingleEntry(second, "loja-demo", fixture);
    Require(new HashSet<string> { credit, debit }.SetEquals([firstId, secondId]),
        "As duas páginas devem conter os lançamentos do lojista.");
    Equal(JsonValueKind.Null, second.RootElement.GetProperty("nextAfter").ValueKind, "fim da paginação");

    using var otherPage = await Entries(otherPath, fixture, otherToken);
    Equal(otherEntry, SingleEntry(otherPage, "outra-loja", fixture), "lançamento da outra loja");
    Equal(JsonValueKind.Null, otherPage.RootElement.GetProperty("nextAfter").ValueKind, "fim da listagem da outra loja");
}

async Task<JsonDocument> Entries(string path, string date, string credential, string? after = null)
{
    var url = ledger + path + "/entries?date=" + date + "&limit=1";
    if (after is not null)
        url += "&after=" + Uri.EscapeDataString(after);
    using var request = Request(HttpMethod.Get, url, credential);
    using var response = await client.SendAsync(request);
    Equal(HttpStatusCode.OK, response.StatusCode, "GET lançamentos");
    return await response.Content.ReadFromJsonAsync<JsonDocument>()
        ?? throw new InvalidOperationException("Resposta esperada: objeto JSON da listagem.");
}

static string SingleEntry(JsonDocument page, string merchant, string date)
{
    var items = page.RootElement.GetProperty("items");
    Equal(1, items.GetArrayLength(), "lançamentos por página");
    Equal(merchant, items[0].GetProperty("merchantId").GetString(), "lojista do lançamento");
    Equal(date, items[0].GetProperty("businessDate").GetString(), "data do lançamento");
    return items[0].GetProperty("id").GetString() ?? throw new InvalidOperationException("Lançamento sem ID.");
}

async Task Load()
{
    var duration = Environment.GetEnvironmentVariable("LOAD_SECONDS") ?? "20";
    Require(int.TryParse(duration, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
        && seconds is >= 5 and <= 120, "LOAD_SECONDS deve ser um inteiro entre 5 e 120.");

    const int readRate = 50, writeRate = 5, seededDays = 180;
    var requestedWrites = seconds * writeRate;
    var liveDay = Day(seededDays);
    Require((await Report(liveDay)).LastProjectedAt is null, "Inicie a carga em uma base de demonstração nova.");

    for (var i = 0; i < seededDays; i += 10)
    {
        var batch = Enumerable.Range(i, Math.Min(10, seededDays - i))
            .SelectMany(day => new[] { Write(Day(day), "CREDIT", "1000"), Write(Day(day), "DEBIT", "250") });
        await Task.WhenAll(batch);
    }
    var opening = 750 * seededDays;
    await WaitFor(async () => (await Report(liveDay)).Check(0, 0, 0, opening), TimeSpan.FromSeconds(30));

    var reads = new List<Task<ReadResult>>(seconds * readRate);
    var writes = new List<Task<string?>>(requestedWrites);
    var clock = Stopwatch.StartNew();
    var history = 0;
    for (var i = 0; i < seconds * readRate; i++)
    {
        var scheduled = i * 1000.0 / readRate;
        for (var remaining = scheduled - clock.Elapsed.TotalMilliseconds; remaining > 1;
            remaining = scheduled - clock.Elapsed.TotalMilliseconds)
            await Task.Delay(TimeSpan.FromMilliseconds(remaining));

        var live = i % (readRate / writeRate) == 0;
        var sentAt = clock.Elapsed.TotalMilliseconds;
        if (live)
            writes.Add(WriteForLoad(liveDay));
        reads.Add(ReadForLoad(live ? seededDays : history++ % seededDays, live, sentAt, scheduled));
    }
    var results = await Task.WhenAll(reads);
    var writeErrors = await Task.WhenAll(writes);
    var failed = results.Count(r => r.Error is not null);
    var lossPct = 100.0 * failed / results.Length;
    var delay = Percentile95(results.Select(r => r.DispatchDelayMs));
    var latency = Percentile95(results.Select(r => r.LatencyMs));
    var accepted = writeErrors.Count(e => e is null);
    var observed = results.Max(r => r.Projected);

    Console.WriteLine(JsonSerializer.Serialize(new
    {
        targetRps = readRate, plannedSeconds = seconds, elapsedSeconds = Math.Round(clock.Elapsed.TotalSeconds, 2),
        sent = results.Length, successful = results.Length - failed, failed, lossPct,
        p95Ms = Math.Round(latency, 2), p95DispatchLatenessMs = Math.Round(delay, 2), seededDays,
        writeRate, writesAccepted = accepted, observedProjectedWrites = observed, timeoutMs = 2000
    }, new JsonSerializerOptions { WriteIndented = true }));
    if (results.FirstOrDefault(r => r.Error is not null)?.Error is { } readError)
        Console.Error.WriteLine("Primeira falha de leitura: " + readError);
    if (writeErrors.FirstOrDefault(e => e is not null) is { } writeError)
        Console.Error.WriteLine("Primeira falha de escrita: " + writeError);

    Require(delay <= 20, "Resultado inconclusivo: atraso de envio acima de 20 ms no p95.");
    Require(lossPct <= 5, "Limite de perda de 5% excedido.");
    Equal(requestedWrites, accepted, "créditos aceitos");
    Require(observed > 0, "A carga exige projeção durante as consultas.");
    await WaitFor(async () =>
        (await Report(liveDay)).Check(25 * requestedWrites, 0, requestedWrites, opening), TimeSpan.FromSeconds(30));
    Console.WriteLine($"Saldo final conciliado: {opening + 25 * requestedWrites} centavos.");

    async Task<ReadResult> ReadForLoad(int offset, bool live, double sentAt, double scheduled)
    {
        var projected = 0;
        string? error = null;
        try
        {
            var balance = await Report(Day(offset));
            if (live)
            {
                Require(int.TryParse(balance.Count, NumberStyles.None, CultureInfo.InvariantCulture, out var count)
                    && count >= 0 && count <= requestedWrites, "Contagem fora do intervalo previsto.");
                balance.Check(25 * count, 0, count, opening);
                projected = count;
            }
            else
            {
                balance.Check(1000, 250, 2, 750 * offset);
            }
        }
        catch (Exception failure) { error = failure.Message; }
        return new ReadResult(error, projected, clock.Elapsed.TotalMilliseconds - sentAt, Math.Max(0, sentAt - scheduled));
    }
}

async Task<string?> WriteForLoad(string date)
{
    try
    {
        await Write(date, "CREDIT", "25");
        return null;
    }
    catch (Exception error) { return error.Message; }
}

async Task<string> Write(string date, string direction, string amount,
    string path = merchantPath, string? credential = null)
{
    using var request = Request(HttpMethod.Post, ledger + path + "/entries", credential ?? token);
    request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
    request.Content = JsonContent.Create(new { businessDate = date, direction, amountMinor = amount });
    using var response = await client.SendAsync(request);
    Equal(HttpStatusCode.Created, response.StatusCode, "POST lançamento");
    using var body = await response.Content.ReadFromJsonAsync<JsonDocument>();
    return body?.RootElement.GetProperty("id").GetString() ?? throw new InvalidOperationException("Lançamento sem ID.");
}

async Task<Balance> Report(string date)
{
    using var request = Request(HttpMethod.Get, BalanceUrl(date), token);
    using var response = await client.SendAsync(request);
    Equal(HttpStatusCode.OK, response.StatusCode, $"GET saldo {date}");
    using var body = await response.Content.ReadFromJsonAsync<JsonDocument>();
    var fields = body?.RootElement ?? throw new InvalidOperationException("Resposta esperada: objeto JSON do saldo.");
    string? Field(string name) => fields.GetProperty(name).GetString();
    Equal("loja-demo", Field("merchantId"), "merchantId");
    Equal(date, Field("businessDate"), "businessDate");
    Equal("BRL", Field("currency"), "currency");
    Equal("EVENTUAL", Field("consistency"), "consistency");
    return new Balance(Field("creditsMinor"), Field("debitsMinor"), Field("netMinor"),
        Field("entryCount"), Field("openingBalanceMinor"), Field("closingBalanceMinor"), Field("lastProjectedAt"));
}

async Task ExpectStatus(HttpMethod method, string url, HttpStatusCode expected, string? credential = null)
{
    using var request = Request(method, url, credential);
    using var response = await client.SendAsync(request);
    Equal(expected, response.StatusCode, $"{method} {url}");
}

string BalanceUrl(string date) => consolidator + merchantPath + "/daily-balances/" + date;

static HttpRequestMessage Request(HttpMethod method, string url, string? credential)
{
    var request = new HttpRequestMessage(method, url);
    if (credential is not null)
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
    return request;
}

static string Day(int offset) => new DateOnly(2000, 1, 1).AddDays(offset).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

static double Percentile95(IEnumerable<double> values)
{
    var sorted = values.Order().ToArray();
    return sorted[(int)Math.Ceiling(.95 * sorted.Length) - 1];
}

static async Task WaitFor(Func<Task> check, TimeSpan timeout)
{
    var clock = Stopwatch.StartNew();
    do
    {
        try
        {
            await check();
            return;
        }
        catch (Exception) when (clock.Elapsed < timeout)
        {
            await Task.Delay(60);
        }
    } while (true);
}

static void Require(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}

static void Equal<T>(T expected, T actual, string field)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
        throw new InvalidOperationException($"{field}: esperado {expected}, recebido {actual}.");
}

sealed record ReadResult(string? Error, int Projected, double LatencyMs, double DispatchDelayMs);

sealed record Balance(string? Credits, string? Debits, string? Net, string? Count, string? Opening,
    string? Closing, string? LastProjectedAt)
{
    public void Check(int credits, int debits, int count, int opening)
    {
        Exact(Credits, credits, "creditsMinor");
        Exact(Debits, debits, "debitsMinor");
        Exact(Net, credits - debits, "netMinor");
        Exact(Count, count, "entryCount");
        Exact(Opening, opening, "openingBalanceMinor");
        Exact(Closing, opening + credits - debits, "closingBalanceMinor");
    }

    private static void Exact(string? actual, int expected, string field)
    {
        if (actual != expected.ToString(CultureInfo.InvariantCulture))
            throw new InvalidOperationException($"{field}: esperado {expected}, recebido {actual}.");
    }
}
