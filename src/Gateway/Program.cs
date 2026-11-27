using Yarp.ReverseProxy.Configuration;
var builder = WebApplication.CreateBuilder(args);
var services = new[] { "factions", "books", "loans" };
var routes = services.Select(s => new RouteConfig { RouteId = s, ClusterId = s, Match = new RouteMatch { Path = $"/{s}/{{**rest}}" } }).ToArray();
var clusters = services.Select(s => new ClusterConfig
{
    ClusterId = s,
    Destinations = new Dictionary<string, DestinationConfig> { [s] = new() { Address = builder.Configuration[$"Services:{s}"] ?? throw new InvalidOperationException($"Services__{s} required") } }
}).ToArray();
builder.Services.AddReverseProxy().LoadFromMemory(routes, clusters);
var app = builder.Build();
app.MapGet("/health", () => Results.Ok(new { status = "ok", service = "Gateway" }));
app.MapReverseProxy();
app.Run();
