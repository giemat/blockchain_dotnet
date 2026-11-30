using System.Net.Http.Json;
using System.Text.Json;
using AssetChain.Core;

namespace AssetChain.Node;

public enum Role { Follower, Candidate, Leader }

public sealed class RaftNode
{
    static readonly TimeSpan Heartbeat = TimeSpan.FromMilliseconds(150);
    static readonly TimeSpan Lease = TimeSpan.FromMilliseconds(1000);
    static readonly TimeSpan CommitTimeout = TimeSpan.FromSeconds(5);
    const string NotLeader = "target node is not the leader";
    static readonly TimeSpan LeaderWait = TimeSpan.FromSeconds(8);

    readonly object _gate = new();
    readonly HttpClient _http = new() { Timeout = TimeSpan.FromMilliseconds(800) };
    readonly string _statePath;
    readonly Dictionary<string, long> _nextIndex = new(), _matchIndex = new(), _commitAcked = new();
    readonly Dictionary<string, DateTime> _lastAck = new();
    readonly HashSet<string> _inflight = new();
    readonly Dictionary<long, (string OpId, string? Error)> _results = new();
    NodeState _s;
    DateTime _electionDeadline, _nextHeartbeat, _leaderContact;
    long _lastApplied;

    public string Id { get; }
    public Dictionary<string, string> Peers { get; }
    public Role Role { get; private set; } = Role.Follower;
    public string? LeaderId { get; private set; }
    public Ledger Ledger { get; } = new();
    public HashSet<string> Blocked { get; } = new();
    int Majority => (Peers.Count + 1) / 2 + 1;
    long LastIndex => _s.Log.Count;
    long TermAt(long index) => index == 0 ? 0 : _s.Log[(int)index - 1].Term;

    public RaftNode(string id, Dictionary<string, string> peers, string dataDir)
    {
        Id = id;
        Peers = peers;
        Directory.CreateDirectory(dataDir);
        _statePath = Path.Combine(dataDir, "state.json");
        _s = File.Exists(_statePath) ? JsonSerializer.Deserialize<NodeState>(File.ReadAllText(_statePath), Json.Options)! : new NodeState();
        ApplyCommitted();
        ResetElectionDeadline();
        Log($"started, term={_s.Term}, log={LastIndex}, commit={_s.Commit}");
    }

    public void Start() => _ = Task.Run(async () =>
    {
        while (true)
        {
            await Task.Delay(50);
            try { Tick(); } catch (Exception e) { Log($"tick error: {e.Message}"); }
        }
    });

    void Tick()
    {
        lock (_gate)
        {
            var now = DateTime.UtcNow;
            if (Role == Role.Leader)
            {
                if (!HasQuorum())
                {
                    Log("lost contact with the majority, stepping down");
                    BecomeFollower(_s.Term);
                    return;
                }
                if (now >= _nextHeartbeat)
                {
                    _nextHeartbeat = now + Heartbeat;
                    foreach (var p in Peers.Keys) _ = ReplicateTo(p);
                }
            }
            else if (now >= _electionDeadline) StartPreVote();
        }
    }

    bool HasQuorum() => 1 + Peers.Keys.Count(p => _lastAck.TryGetValue(p, out var t) && DateTime.UtcNow - t < Lease) >= Majority;

    void ResetElectionDeadline() => _electionDeadline = DateTime.UtcNow + TimeSpan.FromMilliseconds(Random.Shared.Next(1500, 3000));

    void Persist()
    {
        var tmp = _statePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(_s, Json.Options));
        File.Move(tmp, _statePath, true);
    }

    void BecomeFollower(long term)
    {
        if (term > _s.Term) { _s.Term = term; _s.VotedFor = null; }
        if (Role != Role.Follower) Log($"follower in term {_s.Term}");
        Role = Role.Follower;
        if (LeaderId == Id) LeaderId = null;
        Persist();
        ResetElectionDeadline();
    }

    // Pre-vote: an isolated node does not increase its term, so it cannot disrupt the cluster after the partition heals.
    void StartPreVote()
    {
        ResetElectionDeadline();
        var req = new VoteRequest(Id, _s.Term + 1, LastIndex, TermAt(LastIndex), true);
        var votes = 1;
        foreach (var peer in Peers.Keys)
        {
            _ = Task.Run(async () =>
            {
                var res = await Call<VoteResponse>(peer, "/raft/vote", req);
                if (res is null) return;
                lock (_gate)
                {
                    if (res.Term > _s.Term) { BecomeFollower(res.Term); return; }
                    if (Role == Role.Leader || _s.Term + 1 != req.Term || !res.Granted) return;
                    if (++votes == Majority) StartElection();
                }
            });
        }
    }

    void StartElection()
    {
        _s.Term++;
        _s.VotedFor = Id;
        Role = Role.Candidate;
        LeaderId = null;
        Persist();
        ResetElectionDeadline();
        var req = new VoteRequest(Id, _s.Term, LastIndex, TermAt(LastIndex), false);
        var votes = 1;
        foreach (var peer in Peers.Keys)
        {
            _ = Task.Run(async () =>
            {
                var res = await Call<VoteResponse>(peer, "/raft/vote", req);
                if (res is null) return;
                lock (_gate)
                {
                    if (res.Term > _s.Term) { BecomeFollower(res.Term); return; }
                    if (Role != Role.Candidate || _s.Term != req.Term || !res.Granted) return;
                    if (++votes >= Majority) BecomeLeader();
                }
            });
        }
    }

    void BecomeLeader()
    {
        Role = Role.Leader;
        LeaderId = Id;
        foreach (var p in Peers.Keys)
        {
            _nextIndex[p] = LastIndex + 1;
            _matchIndex[p] = 0;
            _lastAck[p] = DateTime.UtcNow;
        }
        // A no-op entry in the new term lets the leader commit entries from older terms.
        _s.Log.Add(new LogEntry { Term = _s.Term, Op = new Operation { Type = OpType.Noop, OpId = Guid.NewGuid().ToString() } });
        Persist();
        _nextHeartbeat = DateTime.UtcNow;
        Log($"LEADER in term {_s.Term}");
    }

    async Task ReplicateTo(string peer)
    {
        AppendRequest req;
        lock (_gate)
        {
            if (Role != Role.Leader || !_inflight.Add(peer)) return;
            var prev = _nextIndex[peer] - 1;
            var entries = _s.Log.Skip((int)prev).Take(200).ToList();
            req = new AppendRequest(Id, _s.Term, prev, TermAt(prev), entries, _s.Commit);
        }
        var res = await Call<AppendResponse>(peer, "/raft/append", req);
        lock (_gate)
        {
            _inflight.Remove(peer);
            if (res is null) return;
            if (res.Term > _s.Term) { BecomeFollower(res.Term); return; }
            if (Role != Role.Leader || _s.Term != req.Term) return;
            _lastAck[peer] = DateTime.UtcNow;
            if (res.Success)
            {
                _matchIndex[peer] = Math.Max(_matchIndex[peer], req.PrevIndex + req.Entries.Count);
                _nextIndex[peer] = _matchIndex[peer] + 1;
                _commitAcked[peer] = Math.Max(_commitAcked.GetValueOrDefault(peer), Math.Min(req.LeaderCommit, req.PrevIndex + req.Entries.Count));
                AdvanceCommit();
            }
            else _nextIndex[peer] = Math.Max(1, Math.Min(_nextIndex[peer] - 1, res.LastIndex + 1));
        }
    }

    void AdvanceCommit()
    {
        for (var n = LastIndex; n > _s.Commit; n--)
        {
            if (TermAt(n) != _s.Term) break;
            if (1 + _matchIndex.Values.Count(m => m >= n) < Majority) continue;
            _s.Commit = n;
            Persist();
            ApplyCommitted();
            foreach (var p in Peers.Keys) _ = ReplicateTo(p);
            break;
        }
    }

    void ApplyCommitted()
    {
        while (_lastApplied < _s.Commit)
        {
            _lastApplied++;
            var op = _s.Log[(int)_lastApplied - 1].Op;
            var error = Ledger.Apply(op, _lastApplied);
            _results[_lastApplied] = (op.OpId, error);
            if (op.Type != OpType.Noop) Log($"applied #{_lastApplied} {op.Type} {op.AssetId ?? op.From} -> {(error is null ? "SUCCESS" : "REJECTED: " + error)}");
        }
    }

    public VoteResponse? HandleVote(VoteRequest req)
    {
        lock (_gate)
        {
            if (Blocked.Contains(req.From)) return null;
            var upToDate = req.LastLogTerm > TermAt(LastIndex) || (req.LastLogTerm == TermAt(LastIndex) && req.LastLogIndex >= LastIndex);
            if (req.PreVote)
                return new VoteResponse(_s.Term, req.Term > _s.Term && upToDate && Role != Role.Leader && DateTime.UtcNow - _leaderContact > Lease);
            if (req.Term > _s.Term) BecomeFollower(req.Term);
            var grant = req.Term == _s.Term && (_s.VotedFor is null || _s.VotedFor == req.From) && upToDate;
            if (grant)
            {
                _s.VotedFor = req.From;
                Persist();
                ResetElectionDeadline();
            }
            return new VoteResponse(_s.Term, grant);
        }
    }

    public AppendResponse? HandleAppend(AppendRequest req)
    {
        lock (_gate)
        {
            if (Blocked.Contains(req.From)) return null;
            if (req.Term < _s.Term) return new AppendResponse(_s.Term, false, LastIndex);
            if (req.Term > _s.Term || Role != Role.Follower) BecomeFollower(req.Term);
            if (LeaderId != req.From) Log($"leader is {req.From} (term {req.Term})");
            LeaderId = req.From;
            _leaderContact = DateTime.UtcNow;
            ResetElectionDeadline();

            if (req.PrevIndex > LastIndex || TermAt(req.PrevIndex) != req.PrevTerm)
                return new AppendResponse(_s.Term, false, Math.Min(LastIndex, req.PrevIndex - 1));

            var changed = false;
            for (var i = 0; i < req.Entries.Count; i++)
            {
                var index = req.PrevIndex + 1 + i;
                if (index <= LastIndex && TermAt(index) != req.Entries[i].Term)
                {
                    _s.Log.RemoveRange((int)index - 1, (int)(LastIndex - index + 1));
                    changed = true;
                }
                if (index > LastIndex) { _s.Log.Add(req.Entries[i]); changed = true; }
            }
            var newCommit = Math.Min(req.LeaderCommit, req.PrevIndex + req.Entries.Count);
            if (newCommit > _s.Commit) { _s.Commit = newCommit; changed = true; }
            if (changed) Persist();
            ApplyCommitted();
            return new AppendResponse(_s.Term, true, LastIndex);
        }
    }

    public async Task<SubmitResult> Submit(Operation op, bool forwarded)
    {
        var deadline = DateTime.UtcNow + LeaderWait;
        long index = 0, term = 0;
        while (index == 0)
        {
            string? leader;
            lock (_gate)
            {
                if (Role == Role.Leader && HasQuorum())
                {
                    var error = Ledger.Validate(op);
                    if (error is not null) return Rejected(op, error) with { LogIndex = _lastApplied };
                    _s.Log.Add(new LogEntry { Term = _s.Term, Op = op });
                    Persist();
                    index = LastIndex;
                    term = _s.Term;
                    foreach (var p in Peers.Keys) _ = ReplicateTo(p);
                    break;
                }
                leader = LeaderId;
            }
            if (forwarded) return Rejected(op, NotLeader);
            if (leader is not null && leader != Id && !Blocked.Contains(leader))
            {
                var res = await Forward(leader, op);
                if (res is not null)
                {
                    // Reply only after this node has applied the entry too, so that a read from this node shows the new state.
                    for (var i = 0; i < 100 && res.LogIndex > Read(_ => _lastApplied); i++) await Task.Delay(20);
                    return res with { Node = $"{Id} (via leader {res.Node})" };
                }
            }
            if (DateTime.UtcNow >= deadline) return Rejected(op, "no leader with a majority is reachable from this node");
            await Task.Delay(200);
        }

        var until = DateTime.UtcNow + CommitTimeout;
        SubmitResult? result = null;
        while (result is null)
        {
            if (DateTime.UtcNow >= until) return Rejected(op, "operation was not committed by a majority in time");
            await Task.Delay(20);
            lock (_gate)
            {
                if (index > LastIndex || TermAt(index) != term) return Rejected(op, "operation was dropped after a leader change");
                if (_results.TryGetValue(index, out var r) && r.OpId == op.OpId)
                    result = new SubmitResult(r.Error is null ? "SUCCESS" : "REJECTED", r.Error, op.OpId, Id, index);
            }
        }
        // Wait a short time until all reachable followers have applied the entry, so that every live node shows the new state.
        for (var i = 0; i < 50 && !Read(_ => Peers.Keys.All(p => _commitAcked.GetValueOrDefault(p) >= index
                 || !_lastAck.TryGetValue(p, out var t) || DateTime.UtcNow - t > Heartbeat * 3)); i++)
            await Task.Delay(20);
        return result;
    }

    SubmitResult Rejected(Operation op, string reason) => new("REJECTED", reason, op.OpId, Id, null);

    async Task<SubmitResult?> Forward(string leader, Operation op)
    {
        try
        {
            using var http = new HttpClient { Timeout = CommitTimeout + TimeSpan.FromSeconds(2) };
            var res = await http.PostAsJsonAsync($"{Peers[leader]}/api/ops?forwarded=true", op, Json.Options);
            if (!res.IsSuccessStatusCode) return null;
            var result = await res.Content.ReadFromJsonAsync<SubmitResult>(Json.Options);
            return result?.Reason == NotLeader ? null : result;
        }
        catch (Exception) { return null; }
    }

    async Task<T?> Call<T>(string peer, string path, object body) where T : class
    {
        lock (_gate) if (Blocked.Contains(peer)) return null;
        try
        {
            var res = await _http.PostAsJsonAsync(Peers[peer] + path, body, Json.Options);
            return res.IsSuccessStatusCode ? await res.Content.ReadFromJsonAsync<T>(Json.Options) : null;
        }
        catch (Exception) { return null; }
    }

    public void SetBlocked(IEnumerable<string> peers)
    {
        lock (_gate)
        {
            Blocked.Clear();
            Blocked.UnionWith(peers);
            Log(Blocked.Count == 0 ? "network healed" : $"network partition: blocked {string.Join(",", Blocked)}");
        }
    }

    public T Read<T>(Func<RaftNode, T> f) { lock (_gate) return f(this); }

    public object Status() => Read(n => new
    {
        node = Id,
        role = Role.ToString(),
        term = _s.Term,
        leader = LeaderId,
        logLength = LastIndex,
        commitIndex = _s.Commit,
        headHash = Ledger.HeadHash,
        blocked = Blocked.ToArray(),
    });

    void Log(string msg) => Console.WriteLine($"[{DateTime.Now:HH:mm:ss.fff}] node {Id}: {msg}");
}
