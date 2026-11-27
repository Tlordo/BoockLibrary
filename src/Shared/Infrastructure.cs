using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Npgsql;
using StackExchange.Redis;

namespace Library;

public static class Infrastructure
{
    public static NpgsqlDataSource Database(WebApplicationBuilder builder)
    {
        var db = NpgsqlDataSource.Create(builder.Configuration.GetConnectionString("Db")
            ?? throw new InvalidOperationException("ConnectionStrings__Db required"));
        builder.Services.AddSingleton(db);
        builder.Services.AddHttpClient("upstream", c => c.Timeout = TimeSpan.FromSeconds(5));
        return db;
    }

    public static void Configure(WebApplication app, string service)
    {
        app.Use(async (ctx, next) =>
        {
            try { await next(ctx); }
            catch (PostgresException ex) when (ex.SqlState is "23503" or "23505")
            { ctx.Response.StatusCode = 409; await ctx.Response.WriteAsJsonAsync(new { error = "Referenced or conflicting record" }); }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            { app.Logger.LogWarning(ex, "Upstream unavailable"); ctx.Response.StatusCode = 503; await ctx.Response.WriteAsJsonAsync(new { error = "Upstream unavailable" }); }
            catch (NpgsqlException ex)
            { app.Logger.LogError(ex, "Database unavailable"); ctx.Response.StatusCode = 503; await ctx.Response.WriteAsJsonAsync(new { error = "Database unavailable" }); }
            finally { app.Logger.LogInformation("{Service} {Method} {Path} -> {Status}", service, ctx.Request.Method, ctx.Request.Path, ctx.Response.StatusCode); }
        });
        app.MapGet("/health", async (NpgsqlDataSource db) =>
        {
            await using var cmd = db.CreateCommand("SELECT 1");
            await cmd.ExecuteScalarAsync();
            return Results.Ok(new { status = "ok", service });
        });
    }

    // SQL always runs through Npgsql; Redis only stores disposable JSON responses.
    public static async Task<string> Query(NpgsqlDataSource db, string sql, params object[] values)
    {
        await using var cmd = db.CreateCommand(sql);
        foreach (var value in values) cmd.Parameters.AddWithValue(value);
        return (string?)await cmd.ExecuteScalarAsync() ?? "null";
    }
    public static IResult Json(string json) => json == "null" ? Results.NotFound() : Results.Content(json, "application/json");
    public static async Task<bool> Exists(HttpClient client, string url)
    {
        using var response = await client.GetAsync(url);
        if (response.StatusCode == HttpStatusCode.NotFound) return false;
        response.EnsureSuccessStatusCode();
        return true;
    }
}

public sealed class FactionCache : IDisposable
{
    readonly ConnectionMultiplexer redis;
    readonly ILogger<FactionCache> log;
    readonly TimeSpan ttl;
    // Serializes cache population and invalidation in this single Factions instance.
    readonly SemaphoreSlim gate = new(1, 1);
    long bypassUntil;
    readonly HashSet<RedisKey> pendingInvalidations = new();
    bool Bypass => Environment.TickCount64 < bypassUntil;
    void RedisFailed(Exception ex)
    {
        bypassUntil = Environment.TickCount64 + 20_000;
        log.LogWarning(ex, "Redis unavailable; bypassing cache for 20 seconds");
    }
    // Called only under gate. Never serve cached values before deferred invalidations succeed.
    async Task FlushInvalidations()
    {
        if (pendingInvalidations.Count == 0) return;
        await redis.GetDatabase().KeyDeleteAsync(pendingInvalidations.ToArray());
        pendingInvalidations.Clear();
    }
    public FactionCache(IConfiguration config, ILogger<FactionCache> logger)
    {
        log = logger;
        ttl = TimeSpan.FromSeconds(config.GetValue("CacheTtlSeconds", 60));
        redis = ConnectionMultiplexer.Connect(config["Redis"] ?? "localhost:6379,abortConnect=false");
    }
    public async Task<IResult> Read(NpgsqlDataSource db, HttpContext ctx, int? id)
    {
        await gate.WaitAsync(ctx.RequestAborted);
        try
        {
            var key = id.HasValue ? $"factions:{id}" : "factions:all";
            try
            {
                if (!Bypass)
                {
                    await FlushInvalidations();
                    var hit = await redis.GetDatabase().StringGetAsync(key);
                    if (hit.HasValue) { ctx.Response.Headers["X-Cache"] = "HIT"; return Infrastructure.Json(hit.ToString()); }
                }
            }
            catch (Exception ex) when (ex is RedisException or RedisTimeoutException) { RedisFailed(ex); }
            ctx.Response.Headers["X-Cache"] = "MISS";
            var json = id.HasValue
                ? await Infrastructure.Query(db, "SELECT row_to_json(f)::text FROM factions f WHERE id=$1", id.Value)
                : await Infrastructure.Query(db, "SELECT COALESCE(json_agg(f ORDER BY id),'[]')::text FROM factions f");
            try { if (!Bypass && json != "null") await redis.GetDatabase().StringSetAsync(key, json, ttl); }
            catch (Exception ex) when (ex is RedisException or RedisTimeoutException) { RedisFailed(ex); }
            return Infrastructure.Json(json);
        }
        finally { gate.Release(); }
    }
    public async Task<IResult> Mutate(Func<Task<IResult>> write, int? id, CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            // Once SQL starts, client cancellation must not skip invalidation.
            var result = await write();
            pendingInvalidations.Add("factions:all");
            if (id.HasValue) pendingInvalidations.Add($"factions:{id}");
            try { if (!Bypass) await FlushInvalidations(); }
            catch (Exception ex) when (ex is RedisException or RedisTimeoutException) { RedisFailed(ex); }
            return result;
        }
        finally { gate.Release(); }
    }
    public void Dispose() { redis.Dispose(); gate.Dispose(); }
}
