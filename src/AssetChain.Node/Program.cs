using AssetChain.Core;
using AssetChain.Node;

var builder = WebApplication.CreateBuilder(args);
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.PropertyNameCaseInsensitive = true);

var cfg = builder.Configuration;
var id = cfg["id"] ?? throw new ArgumentException("--id is required");
var peers = (cfg["peers"] ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)
    .Select(p => p.Split('=', 2)).ToDictionary(p => p[0], p => p[1].TrimEnd('/'));
var node = new RaftNode(id, peers, cfg["data"] ?? Path.Combine("data", id));

var app = builder.Build();

app.MapPost("/raft/vote", (VoteRequest r) => node.HandleVote(r) is { } res ? Results.Ok(res) : Results.StatusCode(503));
app.MapPost("/raft/append", (AppendRequest r) => node.HandleAppend(r) is { } res ? Results.Ok(res) : Results.StatusCode(503));

app.MapPost("/api/ops", async (Operation op, bool? forwarded) => Results.Ok(await node.Submit(op, forwarded == true)));
app.MapGet("/api/status", () => Results.Ok(node.Status()));
app.MapGet("/api/users", () => Results.Ok(node.Read(n => n.Ledger.Users.ToDictionary(u => u.Key, u => u.Value))));
app.MapGet("/api/assets", () => Results.Ok(node.Read(n => n.Ledger.Assets.Values.ToList())));
app.MapGet("/api/assets/{assetId}", (string assetId) =>
    node.Read(n => n.Ledger.Assets.TryGetValue(assetId, out var a) ? Results.Ok(new { a.Id, a.Owner, a.Status, a.LastOpId, a.Table, a.Slot, a.Price, node = n.Id }) : Results.NotFound()));
app.MapGet("/api/assets/{assetId}/history", (string assetId) =>
    node.Read(n => n.Ledger.History.TryGetValue(assetId, out var h) ? Results.Ok(h.ToList()) : Results.NotFound()));
app.MapPost("/admin/partition", (PartitionRequest r) => { node.SetBlocked(r.Blocked); return Results.Ok(node.Status()); });

node.Start();
app.Run();
