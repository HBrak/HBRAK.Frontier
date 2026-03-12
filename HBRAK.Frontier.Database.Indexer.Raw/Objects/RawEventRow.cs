using System.ComponentModel.DataAnnotations.Schema;

namespace HBRAK.Frontier.Database.Indexer.Raw.Objects;

[Table("Events")]
public sealed class RawEventRow
{
    public long Checkpoint { get; set; }
    public string TxDigest { get; set; } = string.Empty;
    public int EventIndex { get; set; }
    public string MoveEventType { get; set; } = string.Empty; // package::module::EventName
    public byte[]? BcsData { get; set; }
    public long TimestampMs { get; set; }
}
