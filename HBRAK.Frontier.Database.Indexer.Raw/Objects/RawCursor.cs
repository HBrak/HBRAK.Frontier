namespace HBRAK.Frontier.Database.Indexer.Raw.Objects;

public sealed class RawCursor
{
    public int Id { get; set; } = 1; // always 1
    public long LastProcessedCheckpoint { get; set; } // watermark
}
