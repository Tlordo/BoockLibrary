using Library;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);
Infrastructure.Database(builder);
var books = builder.Configuration["Services:Books"] ?? throw new InvalidOperationException("Services__Books required");
var app = builder.Build();
Infrastructure.Configure(app, "Loans");
app.MapGet("/loans", async (NpgsqlDataSource db) => Infrastructure.Json(await Infrastructure.Query(db, "SELECT COALESCE(json_agg(l ORDER BY id),'[]')::text FROM loans l")));
app.MapGet("/loans/{id:int}", async (int id, NpgsqlDataSource db) => Infrastructure.Json(await Infrastructure.Query(db, "SELECT row_to_json(l)::text FROM loans l WHERE id=$1", id)));
app.MapPost("/loans", async (LoanRequest req, NpgsqlDataSource db, IHttpClientFactory clients) =>
{
    if (req.BookId <= 0 || string.IsNullOrWhiteSpace(req.Reader)) return Results.BadRequest(new { error = "Positive bookId and reader required" });
    if (!await Infrastructure.Exists(clients.CreateClient("upstream"), $"{books}/books/{req.BookId}")) return Results.BadRequest(new { error = "Unknown bookId" });
    var json = await Infrastructure.Query(db, "INSERT INTO loans(\"bookId\",reader) VALUES($1,$2) RETURNING row_to_json(loans)::text", req.BookId, req.Reader);
    var value = System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(json);
    return Results.Created($"/loans/{value.GetProperty("id")}", value);
});
app.MapPut("/loans/{id:int}", async (int id, ReturnRequest req, NpgsqlDataSource db) =>
{
    if (!req.Returned.HasValue) return Results.BadRequest(new { error = "returned is required" });
    return Infrastructure.Json(await Infrastructure.Query(db, "UPDATE loans SET returned=$1 WHERE id=$2 RETURNING row_to_json(loans)::text", req.Returned.Value, id));
});
app.MapDelete("/loans/{id:int}", async (int id, NpgsqlDataSource db) =>
    await Infrastructure.Query(db, "DELETE FROM loans WHERE id=$1 RETURNING id::text", id) == "null" ? Results.NotFound() : Results.NoContent());
app.Run();
record LoanRequest(int BookId, string Reader);
record ReturnRequest(bool? Returned);
