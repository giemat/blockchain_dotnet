namespace AssetChain.Core;

public static class AssetStatus
{
    public const string Active = "ACTIVE";
    public const string Redeemed = "REDEEMED";
}

public sealed class Asset
{
    public string Id { get; set; } = "";
    public string Owner { get; set; } = "";
    public string Status { get; set; } = AssetStatus.Active;
    public string LastOpId { get; set; } = "";
    public string Table { get; set; } = "";
    public string Slot { get; set; } = "";
    public string Price { get; set; } = "";
}

public sealed record HistoryEntry(long Seq, long LogIndex, string OpId, string Type, string AssetId, string? From, string? To, string Hash);

// Deterministic state machine. Every node and the verifier apply the same committed log with this code.
public sealed class Ledger
{
    // Only the billiard club can issue a reservation.
    public const string Club = "club";

    public Dictionary<string, string> Users { get; } = new();
    public Dictionary<string, Asset> Assets { get; } = new();
    public Dictionary<string, List<HistoryEntry>> History { get; } = new();
    public HashSet<string> UsedOpIds { get; } = new();
    public string HeadHash { get; private set; } = "GENESIS";
    public long Seq { get; private set; }

    public string? Validate(Operation op)
    {
        if (op.Type == OpType.Noop) return null;
        if (string.IsNullOrWhiteSpace(op.OpId)) return "missing opId";
        if (UsedOpIds.Contains(op.OpId)) return "replay: operation with this opId was already executed";
        if (string.IsNullOrEmpty(op.Signature)) return "missing signature";
        var data = op.SigningBytes();

        switch (op.Type)
        {
            case OpType.Register:
                if (string.IsNullOrWhiteSpace(op.From) || string.IsNullOrWhiteSpace(op.PublicKey)) return "name and publicKey are required";
                if (Users.ContainsKey(op.From)) return $"user '{op.From}' already exists";
                if (!Crypto.Verify(op.PublicKey, data, op.Signature)) return "invalid signature";
                return null;

            case OpType.Issue:
                if (string.IsNullOrWhiteSpace(op.AssetId)) return "assetId is required";
                if (Assets.ContainsKey(op.AssetId)) return "asset with this id already exists";
                if (op.To is null || !Users.ContainsKey(op.To)) return $"unknown user '{op.To}'";
                if (string.IsNullOrWhiteSpace(op.Table) || string.IsNullOrWhiteSpace(op.Slot)) return "table and slot are required";
                if (Assets.Values.Any(a => a.Table == op.Table && a.Slot == op.Slot && a.Status == AssetStatus.Active))
                    return $"table {op.Table} is already booked for {op.Slot}";
                if (op.From != Club || !Users.TryGetValue(Club, out var clubKey)) return $"ISSUE must come from '{Club}'";
                if (!Crypto.Verify(clubKey, data, op.Signature)) return $"invalid signature: ISSUE must be signed by '{Club}'";
                return null;

            case OpType.Transfer:
            case OpType.Redeem:
                if (op.AssetId is null || !Assets.TryGetValue(op.AssetId, out var asset)) return "unknown asset";
                if (asset.Status != AssetStatus.Active) return $"asset is {asset.Status}";
                if (op.From != asset.Owner) return $"sender '{op.From}' is not the current owner";
                if (!Crypto.Verify(Users[asset.Owner], data, op.Signature)) return "invalid signature: not signed by the current owner";
                if (op.Prev != asset.LastOpId) return "stale operation: asset state changed after the operation was signed";
                if (op.Type == OpType.Transfer && (op.To is null || !Users.ContainsKey(op.To))) return $"unknown user '{op.To}'";
                return null;

            default:
                return $"unknown operation type '{op.Type}'";
        }
    }

    // Returns null on success or the rejection reason.
    public string? Apply(Operation op, long logIndex)
    {
        var error = Validate(op);
        if (error is not null || op.Type == OpType.Noop) return error;

        UsedOpIds.Add(op.OpId);
        HeadHash = Crypto.Sha256Hex($"{HeadHash}\n{Convert.ToBase64String(op.SigningBytes())}\n{op.Signature}");
        Seq++;

        switch (op.Type)
        {
            case OpType.Register:
                Users[op.From!] = op.PublicKey!;
                return null;
            case OpType.Issue:
                Assets[op.AssetId!] = new Asset { Id = op.AssetId!, Owner = op.To!, LastOpId = op.OpId, Table = op.Table!, Slot = op.Slot!, Price = op.Price ?? "" };
                History[op.AssetId!] = new();
                break;
            case OpType.Transfer:
                Assets[op.AssetId!].Owner = op.To!;
                Assets[op.AssetId!].LastOpId = op.OpId;
                break;
            case OpType.Redeem:
                Assets[op.AssetId!].Status = AssetStatus.Redeemed;
                Assets[op.AssetId!].LastOpId = op.OpId;
                break;
        }
        History[op.AssetId!].Add(new HistoryEntry(Seq, logIndex, op.OpId, op.Type, op.AssetId!, op.From, op.To, HeadHash));
        return null;
    }
}
