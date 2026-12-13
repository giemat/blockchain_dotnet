using System.Net.Http.Json;
using System.Text.Json;
using AssetChain.Core;

var wallet = Environment.GetEnvironmentVariable("ASSETCHAIN_WALLET") ?? "wallet";
var nodes = (Environment.GetEnvironmentVariable("ASSETCHAIN_NODES") ?? "A=http://127.0.0.1:5001,B=http://127.0.0.1:5002,C=http://127.0.0.1:5003")
    .Split(',').Select(p => p.Split('=', 2)).ToDictionary(p => p[0], p => p[1].TrimEnd('/'));
var aliasPath = Path.Combine(wallet, "aliases.json");
var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };

var pos = new List<string>();
var opt = new Dictionary<string, string?>();
for (var i = 0; i < args.Length; i++)
{
    if (!args[i].StartsWith("--")) { pos.Add(args[i]); continue; }
    var key = args[i][2..];
    opt[key] = key is "unsigned" or "no-send" ? null : args[++i];
}
if (pos.Count == 0) return Usage();
var targets = opt.TryGetValue("node", out var only) ? new[] { only!.ToUpperInvariant() } : nodes.Keys.ToArray();

try
{
    switch (pos[0])
    {
        case "register" when pos.Count == 2:
        {
            var name = pos[1].ToLowerInvariant();
            var pem = LoadOrCreateKey(name);
            return await SignAndSend(new Operation { Type = OpType.Register, From = name, PublicKey = Crypto.PublicKeyFromPem(pem) }, name);
        }
        case "issue" when pos.Count == 2:
        {
            var op = new Operation
            {
                Type = OpType.Issue, AssetId = Guid.NewGuid().ToString(), From = Ledger.Club, To = pos[1].ToLowerInvariant(),
                Table = opt.GetValueOrDefault("table"), Slot = opt.GetValueOrDefault("slot"), Price = opt.GetValueOrDefault("price"),
            };
            if (opt.TryGetValue("label", out var label)) SaveAlias(label!, op.AssetId);
            return await SignAndSend(op, opt.TryGetValue("sign-as", out var signer) ? signer!.ToLowerInvariant() : Ledger.Club);
        }
        case "transfer" when pos.Count == 4:
        case "redeem" when pos.Count == 3:
        {
            var assetId = ResolveAsset(pos[1]);
            var from = pos[2].ToLowerInvariant();
            var asset = await Get<JsonElement?>($"/api/assets/{assetId}");
            var op = new Operation
            {
                Type = pos[0] == "transfer" ? OpType.Transfer : OpType.Redeem,
                AssetId = assetId,
                From = from,
                To = pos.Count == 4 ? pos[3].ToLowerInvariant() : null,
                Prev = asset?.GetProperty("lastOpId").GetString(),
            };
            return await SignAndSend(op, opt.TryGetValue("sign-as", out var signer) ? signer!.ToLowerInvariant() : from);
        }
        case "submit" when pos.Count == 2:
        {
            var op = JsonSerializer.Deserialize<Operation>(File.ReadAllText(pos[1]), Json.Options)!;
            Console.WriteLine($"submitting saved operation {op.OpId} from {pos[1]}");
            return await Send(op);
        }
        case "show" when pos.Count == 2:
            return await Show(ResolveAsset(pos[1]));
        case "owner" when pos.Count == 2:
        {
            var asset = await Get<JsonElement?>($"/api/assets/{ResolveAsset(pos[1])}");
            if (asset is null) { Console.WriteLine("asset not found"); return 1; }
            Console.WriteLine($"owner: {asset.Value.GetProperty("owner").GetString()}");
            return 0;
        }
        case "history" when pos.Count == 2:
        {
            var id = ResolveAsset(pos[1]);
            var history = await Get<List<HistoryEntry>>($"/api/assets/{id}/history");
            if (history is null) { Console.WriteLine("asset not found"); return 1; }
            Console.WriteLine($"history of {Label(id)}");
            Console.WriteLine($"{"#",-3} {"TYPE",-9} {"FROM",-8} {"TO",-8} {"OPERATION ID",-36}  HASH");
            for (var i = 0; i < history.Count; i++)
            {
                var h = history[i];
                Console.WriteLine($"{i + 1,-3} {h.Type,-9} {h.From ?? "-",-8} {h.To ?? "-",-8} {h.OpId,-36}  {h.Hash[..16]}");
            }
            return await Show(id);
        }
        case "assets" when pos.Count == 1:
        {
            foreach (var a in await Get<List<Asset>>("/api/assets") ?? new())
                Console.WriteLine($"{Label(a.Id),-45} owner={a.Owner,-8} status={a.Status}");
            return 0;
        }
        case "users" when pos.Count == 1:
        {
            foreach (var u in await Get<Dictionary<string, string>>("/api/users") ?? new())
                Console.WriteLine($"{u.Key,-8} publicKey={u.Value[..40]}...");
            return 0;
        }
        case "keys" when pos.Count == 1:
        {
            Console.WriteLine($"wallet (client side): {Path.GetFullPath(wallet)}");
            foreach (var f in Directory.Exists(wallet) ? Directory.GetFiles(wallet, "*.pem") : [])
                Console.WriteLine($"  {Path.GetFileName(f),-12} publicKey={Crypto.PublicKeyFromPem(File.ReadAllText(f))[..40]}...");
            return 0;
        }
        case "status" when pos.Count == 1:
        {
            foreach (var (id, url) in nodes)
            {
                try { Console.WriteLine(JsonSerializer.Serialize(await http.GetFromJsonAsync<JsonElement>($"{url}/api/status"))); }
                catch (Exception) { Console.WriteLine($"{{\"node\":\"{id}\",\"role\":\"DOWN\"}}"); }
            }
            return 0;
        }
        case "partition" when pos.Count == 2:
        case "heal" when pos.Count == 1:
        {
            var groups = pos.Count == 2 ? pos[1].ToUpperInvariant().Split('|').Select(g => g.Split(',').Select(x => x.Trim()).ToList()).ToList() : [nodes.Keys.ToList()];
            foreach (var group in groups)
            foreach (var id in group)
            {
                var blocked = nodes.Keys.Where(n => !group.Contains(n)).ToList();
                try
                {
                    await http.PostAsJsonAsync($"{nodes[id]}/admin/partition", new PartitionRequest(blocked), Json.Options);
                    Console.WriteLine($"node {id}: blocked [{string.Join(",", blocked)}]");
                }
                catch (Exception) { Console.WriteLine($"node {id}: DOWN"); }
            }
            return 0;
        }
        default:
            return Usage();
    }
}
catch (Exception e) when (e is IOException or InvalidOperationException or HttpRequestException)
{
    Console.WriteLine($"ERROR: {e.Message}");
    return 1;
}

async Task<int> SignAndSend(Operation op, string signer)
{
    op.OpId = Guid.NewGuid().ToString();
    if (!opt.ContainsKey("unsigned")) op.Signature = Crypto.Sign(LoadKey(signer), op.SigningBytes());
    Console.WriteLine(op.Signature is null ? "operation is NOT signed" : $"operation signed with the private key of '{signer}' ({KeyPath(signer)})");
    if (opt.TryGetValue("save", out var file))
    {
        File.WriteAllText(file!, JsonSerializer.Serialize(op, Json.Options));
        Console.WriteLine($"operation saved to {file}");
    }
    return opt.ContainsKey("no-send") ? 0 : await Send(op);
}

async Task<int> Send(Operation op)
{
    foreach (var id in targets)
    {
        SubmitResult? result;
        try
        {
            var res = await http.PostAsJsonAsync($"{nodes[id]}/api/ops", op, Json.Options);
            result = await res.Content.ReadFromJsonAsync<SubmitResult>(Json.Options);
        }
        catch (HttpRequestException)
        {
            Console.WriteLine($"node {id} is not reachable");
            continue;
        }
        Console.WriteLine($"RESULT: {result!.Result}{(result.Reason is null ? "" : " - " + result.Reason)}   (node {id}, opId {op.OpId})");
        if (op.AssetId is not null) { Console.WriteLine(); await Show(op.AssetId, id); }
        return result.Result == "SUCCESS" ? 0 : 2;
    }
    Console.WriteLine("RESULT: FAILED - no node is reachable");
    return 1;
}

async Task<int> Show(string assetId, string? node = null)
{
    var asset = await Get<JsonElement?>($"/api/assets/{assetId}", node);
    if (asset is null) { Console.WriteLine($"asset {Label(assetId)} not found"); return 1; }
    var a = asset.Value;
    Console.WriteLine($"asset {Label(assetId)}: owner={a.GetProperty("owner").GetString()} status={a.GetProperty("status").GetString()} table={a.GetProperty("table").GetString()} slot=\"{a.GetProperty("slot").GetString()}\" price={a.GetProperty("price").GetString()}   (read from node {a.GetProperty("node").GetString()})");
    return 0;
}

async Task<T?> Get<T>(string path, string? node = null)
{
    foreach (var id in node is null ? targets : [node])
    {
        try
        {
            var res = await http.GetAsync(nodes[id] + path);
            return res.IsSuccessStatusCode ? await res.Content.ReadFromJsonAsync<T>(Json.Options) : default;
        }
        catch (HttpRequestException) { }
    }
    throw new InvalidOperationException("no node is reachable");
}

string KeyPath(string name) => Path.Combine(wallet, name + ".pem");

string LoadKey(string name) => File.Exists(KeyPath(name)) ? File.ReadAllText(KeyPath(name))
    : throw new InvalidOperationException($"no private key for '{name}' in {Path.GetFullPath(wallet)}");

string LoadOrCreateKey(string name)
{
    if (File.Exists(KeyPath(name))) return LoadKey(name);
    Directory.CreateDirectory(wallet);
    var (pem, _) = Crypto.NewKey();
    File.WriteAllText(KeyPath(name), pem);
    if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(KeyPath(name), UnixFileMode.UserRead | UnixFileMode.UserWrite);
    Console.WriteLine($"new private key for '{name}' saved in {Path.GetFullPath(KeyPath(name))}");
    return pem;
}

Dictionary<string, string> Aliases() => File.Exists(aliasPath)
    ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(aliasPath))! : new();

void SaveAlias(string label, string assetId)
{
    var aliases = Aliases();
    aliases[label] = assetId;
    Directory.CreateDirectory(wallet);
    File.WriteAllText(aliasPath, JsonSerializer.Serialize(aliases, Json.Options));
}

string ResolveAsset(string idOrLabel) => Aliases().TryGetValue(idOrLabel, out var id) ? id : idOrLabel;

string Label(string assetId) => Aliases().FirstOrDefault(a => a.Value == assetId).Key is { } l ? $"{l} ({assetId})" : assetId;

int Usage()
{
    Console.WriteLine("""
        usage: ac <command> [--node A|B|C]
          register <name>                        create a key in the wallet and register the user
          issue <owner> --table 3 --slot "2026-12-20 18:00-20:00" [--price 40] [--label A1]
                                                 the club books a table for <owner>, signed by 'club'
          transfer <asset> <from> <to>           transfer, signed by <from>
          redeem <asset> <owner>                 redeem, signed by <owner>
              options: --sign-as <user> | --unsigned   --save <file>   --no-send
          submit <file>                          send a saved operation again
          show <asset> | owner <asset> | history <asset> | assets | users | keys | status
          partition "A|B,C" | heal               simulate a network partition / remove it
        """);
    return 1;
}
