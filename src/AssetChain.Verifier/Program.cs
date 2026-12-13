using System.Text.Json;
using AssetChain.Core;

// Independent verification: reads the replicated log files of the nodes directly (no node process, no API),
// checks every signature and recomputes the state and the hash chain from scratch.
if (args.Length < 1)
{
    Console.WriteLine("usage: verify <node data dir or state.json>... [--asset <id or label>]");
    return 1;
}

var sources = new List<string>();
string? asset = null;
for (var i = 0; i < args.Length; i++)
{
    if (args[i] == "--asset") asset = args[++i];
    else sources.Add(Directory.Exists(args[i]) ? Path.Combine(args[i], "state.json") : args[i]);
}

var aliasPath = Path.Combine(Environment.GetEnvironmentVariable("ASSETCHAIN_WALLET") ?? "wallet", "aliases.json");
if (asset is not null && File.Exists(aliasPath)
    && JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(aliasPath))!.TryGetValue(asset, out var resolved))
    asset = resolved;

var results = new List<(string Head, string State)>();
foreach (var source in sources)
{
    Console.WriteLine($"== {source}");
    if (!File.Exists(source)) { Console.WriteLine("   file not found"); return 1; }
    var state = JsonSerializer.Deserialize<NodeState>(File.ReadAllText(source), Json.Options)!;
    var ledger = new Ledger();
    var rejected = 0;
    for (var i = 0; i < state.Commit; i++)
        if (ledger.Apply(state.Log[i].Op, i + 1) is not null) rejected++;

    Console.WriteLine($"   committed entries: {state.Commit}, valid signed operations: {ledger.Seq}, rejected operations: {rejected}");
    Console.WriteLine($"   head hash: {ledger.HeadHash}");
    var summary = "";
    if (asset is not null)
    {
        if (!ledger.Assets.TryGetValue(asset, out var a)) { Console.WriteLine($"   asset {asset} not found"); summary = "missing"; }
        else
        {
            foreach (var h in ledger.History[asset])
                Console.WriteLine($"   {h.Type,-9} from={h.From ?? "-",-8} to={h.To ?? "-",-8} op={h.OpId} sig=OK hash={h.Hash[..16]}");
            Console.WriteLine($"   VERIFIED STATE: asset={asset} owner={a.Owner} status={a.Status} table={a.Table} slot=\"{a.Slot}\"");
            summary = $"{a.Owner}/{a.Status}";
        }
    }
    results.Add((ledger.HeadHash, summary));
}

var agree = asset is null ? results.Select(r => r.Head).Distinct().Count() == 1 : results.Select(r => r.State).Distinct().Count() == 1;
Console.WriteLine(!agree ? "SOURCES DIFFER (a node may still be catching up)"
    : asset is null ? "ALL SOURCES AGREE" : $"ALL SOURCES AGREE ON ASSET STATE: {results[0].State}");
return agree ? 0 : 3;
