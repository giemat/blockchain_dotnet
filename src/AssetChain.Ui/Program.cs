using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

// Web panel. It runs the CLI (./ac) for each operation and reads the state from the nodes.
var root = Directory.GetCurrentDirectory();
var wallet = Environment.GetEnvironmentVariable("ASSETCHAIN_WALLET") ?? "wallet";
var nodes = (Environment.GetEnvironmentVariable("ASSETCHAIN_NODES") ?? "A=http://127.0.0.1:5001,B=http://127.0.0.1:5002,C=http://127.0.0.1:5003")
    .Split(',').Select(p => p.Split('=', 2)).ToDictionary(p => p[0], p => p[1].TrimEnd('/'));
var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
var commands = new HashSet<string> { "register", "issue", "transfer", "redeem", "submit", "partition", "heal" };
var safeArg = new Regex(@"^[\w .:|,\-]*$");

var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = args, ContentRootPath = Path.Combine(root, "src", "AssetChain.Ui") });
builder.Logging.SetMinimumLevel(LogLevel.Warning);
var app = builder.Build();
app.UseDefaultFiles();
app.UseStaticFiles();

// The browser cannot call the nodes directly (other origin), so the panel forwards the reads.
app.MapGet("/api/node/{id}/{**path}", async (string id, string path) =>
{
    if (!nodes.TryGetValue(id, out var url)) return Results.NotFound();
    try
    {
        var res = await http.GetAsync($"{url}/api/{path}");
        return Results.Content(await res.Content.ReadAsStringAsync(), "application/json", statusCode: (int)res.StatusCode);
    }
    catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { return Results.StatusCode(503); }
});

app.MapGet("/api/local", () => new
{
    nodes = nodes.Keys,
    users = Directory.Exists(wallet) ? Directory.GetFiles(wallet, "*.pem").Select(Path.GetFileNameWithoutExtension).Order().ToArray() : [],
    labels = File.Exists(Path.Combine(wallet, "aliases.json"))
        ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(wallet, "aliases.json"))) : new(),
    saved = Directory.GetFiles(root, "*.op.json").Select(Path.GetFileName).Order(),
});

// Runs all the given ./ac commands at the same time (a conflict test sends two operations together).
app.MapPost("/api/ac", (List<string[]> runs) => Task.WhenAll(runs.Select(a =>
    a.Length > 0 && commands.Contains(a[0]) && a.All(safeArg.IsMatch) ? Run("./ac", a) : Denied(a))));

app.MapPost("/api/cluster", (string[] a) =>
    a is ["start-node" or "stop-node", var n] && nodes.ContainsKey(n) ? Run("scripts/cluster.sh", a) : Denied(a));

Console.WriteLine("panel: http://127.0.0.1:8080");
app.Run();

Task<object> Denied(string[] a) => Task.FromResult<object>(new { args = a, exit = 1, output = "command not allowed" });

async Task<object> Run(string file, string[] a)
{
    var psi = new ProcessStartInfo(Path.Combine(root, file)) { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = root };
    foreach (var x in a) psi.ArgumentList.Add(x);
    using var p = Process.Start(psi)!;
    var stdout = p.StandardOutput.ReadToEndAsync();
    var stderr = p.StandardError.ReadToEndAsync();
    await p.WaitForExitAsync();
    return new { args = a, exit = p.ExitCode, output = await stdout + await stderr };
}
