namespace HBRAK.Frontier.Database.Indexer.Raw.Sui.Options;

public class SuiRawIndexerOptions
{
    public string SqlitePath { get; set; } = "%localappdata%/HBRAK.Frontier/Db/frontier_raw.db";
    public int BatchInsertSize { get; set; } = 500;
    public long Confirmations { get; set; } = 5;      // checkpoints to lag behind head
    public int DegreeOfParallelism { get; set; } = 3;
    public int QueryLimitPerCheckpoint { get; set; } = 100;
    public string MoveEventType { get; set; } = string.Empty; // filter; empty = all events for WorldPackageId
}
