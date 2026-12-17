using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Npgsql;

namespace FluxoCaixa;

internal static class HttpSupport
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        NumberHandling = JsonNumberHandling.Strict
    };

    internal static async Task<T> Body<T>(HttpContext context)
    {
        if (!context.Request.HasJsonContentType())
            throw new RequestError(415, "INVALID_REQUEST", "Envie JSON no corpo da requisição.");
        return await context.Request.ReadFromJsonAsync<T>(Json, context.RequestAborted) ?? throw RequestError.Invalid();
    }

    internal static void Map(WebApplication app, string service, NpgsqlDataSource db, string table)
    {
        app.UseRouting();
        var metrics = new HttpMetrics();
        app.Use(async (ctx, next) =>
        {
            var watch = Stopwatch.StartNew();
            var route = (ctx.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText ?? "unmatched";
            ctx.Response.Headers.CacheControl = "no-store";
            try
            {
                await next(ctx);
                if (ctx.Response.StatusCode == 404 && !ctx.Response.HasStarted)
                    await Error(ctx, 404, "NOT_FOUND", "Recurso inexistente.");
            }
            catch (RequestError e) { await Error(ctx, e.Status, e.Code, e.Message); }
            catch (JsonException) { await Error(ctx, 400, "INVALID_REQUEST", "Confira o contrato da requisição."); }
            catch (BadHttpRequestException e) { await Error(ctx, e.StatusCode, "INVALID_REQUEST", "Confira o contrato da requisição."); }
            catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested) { }
            catch (NpgsqlException e) when (e.IsTransient || Temporary(e.SqlState))
            {
                app.Logger.LogWarning("request_failed id={RequestId} code={Code}", ctx.TraceIdentifier, e.SqlState);
                await Error(ctx, 503, "STORAGE_UNAVAILABLE", "Armazenamento temporariamente indisponível.");
            }
            catch (Exception e)
            {
                app.Logger.LogError("request_failed id={RequestId} type={Type}", ctx.TraceIdentifier, e.GetType().Name);
                await Error(ctx, 500, "INTERNAL_ERROR", "Falha interna.");
            }
            finally
            {
                if (route is not ("/livez" or "/readyz" or "/metrics"))
                {
                    var seconds = watch.Elapsed.TotalSeconds;
                    var status = ctx.RequestAborted.IsCancellationRequested ? 499 : ctx.Response.StatusCode;
                    var method = ctx.Request.Method is "GET" or "POST" or "HEAD" ? ctx.Request.Method : "other";
                    metrics.Observe(method, route, status, seconds);
                    app.Logger.LogInformation("request_complete id={RequestId} route={Route} status={Status} seconds={Elapsed}",
                        ctx.TraceIdentifier, route, status, seconds);
                }
            }
        });

        app.MapGet("/livez", () => new { status = "up", service });
        app.MapGet("/readyz", async (CancellationToken ct) =>
        {
            await using var command = db.CreateCommand($"SELECT 1 FROM {table} LIMIT 0");
            await command.ExecuteNonQueryAsync(ct);
            return new { status = "ready", service };
        });
        app.MapGet("/metrics", () => Results.Text(metrics.Text(), "text/plain; version=0.0.4"));
    }

    private static bool Temporary(string? code) => code is "55P03" or "40P01" or "40001" or "57014"
        || code is not null && (code.StartsWith("08") || code.StartsWith("53") || code.StartsWith("57P0"));

    private static Task Error(HttpContext ctx, int status, string code, string message)
    {
        if (ctx.Response.HasStarted || ctx.RequestAborted.IsCancellationRequested) return Task.CompletedTask;
        ctx.Response.StatusCode = status;
        if (status == 401) ctx.Response.Headers.WWWAuthenticate = "Bearer";
        return ctx.Response.WriteAsJsonAsync(new { code, message, requestId = ctx.TraceIdentifier }, ctx.RequestAborted);
    }
}

internal sealed class HttpMetrics
{
    private static readonly double[] Bounds = [0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5];
    private readonly ConcurrentDictionary<string, Sample> samples = new();
    private sealed class Sample
    {
        public readonly long[] Bins = new long[Bounds.Length];
        public long Count;
        public double Sum;
    }

    internal void Observe(string method, string route, int status, double seconds)
    {
        var labels = $"method=\"{method}\",route=\"{route}\",status=\"{status}\"";
        var sample = samples.GetOrAdd(labels, _ => new Sample());
        lock (sample)
        {
            sample.Count++;
            sample.Sum += seconds;
            for (var i = 0; i < Bounds.Length; i++)
                if (seconds <= Bounds[i]) sample.Bins[i]++;
        }
    }

    internal string Text()
    {
        var output = new StringBuilder("# TYPE http_request_duration_seconds histogram\n");
        foreach (var (labels, sample) in samples)
        {
            lock (sample)
            {
                for (var i = 0; i < Bounds.Length; i++)
                    output.AppendLine(FormattableString.Invariant($"http_request_duration_seconds_bucket{{{labels},le=\"{Bounds[i]}\"}} {sample.Bins[i]}"));
                output.AppendLine($"http_request_duration_seconds_bucket{{{labels},le=\"+Inf\"}} {sample.Count}");
                output.AppendLine($"http_request_duration_seconds_count{{{labels}}} {sample.Count}");
                output.AppendLine($"http_request_duration_seconds_sum{{{labels}}} {sample.Sum.ToString(CultureInfo.InvariantCulture)}");
            }
        }
        return output.ToString();
    }
}
