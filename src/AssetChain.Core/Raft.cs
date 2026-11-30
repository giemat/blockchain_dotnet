namespace AssetChain.Core;

public sealed class LogEntry
{
    public long Term { get; set; }
    public Operation Op { get; set; } = new();
}

public sealed class NodeState
{
    public long Term { get; set; }
    public string? VotedFor { get; set; }
    public long Commit { get; set; }
    public List<LogEntry> Log { get; set; } = new();
}

public sealed record VoteRequest(string From, long Term, long LastLogIndex, long LastLogTerm, bool PreVote);
public sealed record VoteResponse(long Term, bool Granted);
public sealed record AppendRequest(string From, long Term, long PrevIndex, long PrevTerm, List<LogEntry> Entries, long LeaderCommit);
public sealed record AppendResponse(long Term, bool Success, long LastIndex);
public sealed record SubmitResult(string Result, string? Reason, string OpId, string Node, long? LogIndex);
public sealed record PartitionRequest(List<string> Blocked);
