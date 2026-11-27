using Library;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);
Infrastructure.Database(builder);
var factions = builder.Configuration["Services:Factions"] ?? throw new InvalidOperationException("Services__Factions required");
var app = builder.Build();
Infrastructure.Configure(app, "Books");
app.MapGet("/books", async (NpgsqlDataSource db) => Infrastructure.Json(await Infrastructure.Query(db, "SELECT COALESCE(json_agg(b ORDER BY id),'[]')::text FROM books b")));
app.MapGet("/books/{id:int}", async (int id, NpgsqlDataSource db, IHttpClientFactory clients) =>
{
    var json = await Infrastructure.Query(db, "SELECT row_to_json(b)::text FROM books b WHERE id=$1", id);
    if (json == "null") return Results.NotFound();
    var factionId = System.Text.Json.JsonDocument.Parse(json).RootElement.GetProperty("factionId").GetInt32();
    // This validation also runs for the Loans -> Books -> Factions creation chain.
    if (!await Infrastructure.Exists(clients.CreateClient("upstream"), $"{factions}/factions/{factionId}"))
        return Results.Conflict(new { error = "Faction no longer exists" });
    return Infrastructure.Json(json);
});
app.MapPost("/books", async (BookRequest req, NpgsqlDataSource db, IHttpClientFactory clients) =>
{
    if (string.IsNullOrWhiteSpace(req.Title) || req.FactionId <= 0) return Results.BadRequest(new { error = "Title and positive factionId required" });
    if (!await Infrastructure.Exists(clients.CreateClient("upstream"), $"{factions}/factions/{req.FactionId}")) return Results.BadRequest(new { error = "Unknown factionId" });
    var json = await Infrastructure.Query(db, "INSERT INTO books(title,\"factionId\") VALUES($1,$2) RETURNING row_to_json(books)::text", req.Title, req.FactionId);
    var value = System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(json);
    return Results.Created($"/books/{value.GetProperty("id")}", value);
});
app.MapPut("/books/{id:int}", async (int id, BookRequest req, NpgsqlDataSource db, IHttpClientFactory clients) =>
{
    if (string.IsNullOrWhiteSpace(req.Title) || req.FactionId <= 0) return Results.BadRequest();
    if (!await Infrastructure.Exists(clients.CreateClient("upstream"), $"{factions}/factions/{req.FactionId}")) return Results.BadRequest(new { error = "Unknown factionId" });
    return Infrastructure.Json(await Infrastructure.Query(db, "UPDATE books SET title=$1,\"factionId\"=$2 WHERE id=$3 RETURNING row_to_json(books)::text", req.Title, req.FactionId, id));
});
app.MapDelete("/books/{id:int}", async (int id, NpgsqlDataSource db) =>
    await Infrastructure.Query(db, "DELETE FROM books WHERE id=$1 RETURNING id::text", id) == "null" ? Results.NotFound() : Results.NoContent());
app.Run();
record BookRequest(string Title, int FactionId);
