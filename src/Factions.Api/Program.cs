using Library;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);
Infrastructure.Database(builder);
builder.Services.AddSingleton<FactionCache>();
var app = builder.Build();
Infrastructure.Configure(app, "Factions");
app.MapGet("/factions", (NpgsqlDataSource db, FactionCache cache, HttpContext ctx) => cache.Read(db, ctx, null));
app.MapGet("/factions/{id:int}", (int id, NpgsqlDataSource db, FactionCache cache, HttpContext ctx) => cache.Read(db, ctx, id));
app.MapPost("/factions", async (FactionRequest req, NpgsqlDataSource db, FactionCache cache, HttpContext ctx) =>
{
    if (string.IsNullOrWhiteSpace(req.Name)) return Results.BadRequest(new { error = "Name обязателен" });
    return await cache.Mutate(async () =>
    {
        var json = await Infrastructure.Query(db, "INSERT INTO factions(name,description) VALUES($1,$2) RETURNING row_to_json(factions)::text", req.Name, req.Description ?? "");
        var id = System.Text.Json.JsonDocument.Parse(json).RootElement.GetProperty("id").GetInt32();
        return Results.Created($"/factions/{id}", System.Text.Json.JsonSerializer.Deserialize<object>(json));
    }, null, ctx.RequestAborted);
});
app.MapPut("/factions/{id:int}", async (int id, FactionRequest req, NpgsqlDataSource db, FactionCache cache, HttpContext ctx) =>
{
    if (string.IsNullOrWhiteSpace(req.Name)) return Results.BadRequest(new { error = "Name обязателен" });
    return await cache.Mutate(async () => Infrastructure.Json(await Infrastructure.Query(db,
        "UPDATE factions SET name=$1,description=$2 WHERE id=$3 RETURNING row_to_json(factions)::text", req.Name, req.Description ?? "", id)), id, ctx.RequestAborted);
});
app.MapDelete("/factions/{id:int}", (int id, NpgsqlDataSource db, FactionCache cache, HttpContext ctx) => cache.Mutate(async () =>
{
    var json = await Infrastructure.Query(db, "DELETE FROM factions WHERE id=$1 RETURNING id::text", id);
    return json == "null" ? Results.NotFound() : Results.NoContent();
}, id, ctx.RequestAborted));
app.Run();
record FactionRequest(string Name, string? Description);
