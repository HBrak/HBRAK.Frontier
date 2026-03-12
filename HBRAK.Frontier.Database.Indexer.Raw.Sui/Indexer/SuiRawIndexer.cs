using HBRAK.Frontier.Communication.Chain.Service;
using HBRAK.Frontier.Database.Indexer.Raw.Context;
using HBRAK.Frontier.Database.Indexer.Raw.Objects;
using HBRAK.Frontier.Database.Indexer.Raw.Sui.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Text.Json;

namespace HBRAK.Frontier.Database.Indexer.Raw.Sui.Indexer;

public class SuiRawIndexer : IRawIndexer
{
    private readonly IChainService _chain;
    private readonly FrontierRawDb _db;
    private readonly SuiRawIndexerOptions _options;
    private readonly ILogger<SuiRawIndexer> _logger;

    public SuiRawIndexer(IChainService chain, FrontierRawDb db,
        IOptions<SuiRawIndexerOptions> options, ILogger<SuiRawIndexer> logger)
    {
        _chain = chain;
        _db = db;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<bool> RunOnceAsync(CancellationToken ct = default)
    {
        var head = await _chain.GetLatestCheckpointAsync(ct);
        if (head is null)
        {
            _logger.LogWarning("Could not get latest checkpoint from node");
            return false;
        }

        var safeHead = (long)head.Value - _options.Confirmations;
        if (safeHead < 0) return false;

        var cursor = await _db.Cursor.FindAsync([1], ct);
        var from = cursor?.LastProcessedCheckpoint ?? 0L;

        if (from >= safeHead)
            return false;

        var to = Math.Min(from + _options.DegreeOfParallelism * 10, safeHead);

        var eventType = string.IsNullOrWhiteSpace(_options.MoveEventType)
            ? "0x2::display::DisplayCreated<0x1::string::String>" // fallback; set in config
            : _options.MoveEventType;

        var events = await _chain.QueryEventsAsync(eventType, (ulong)from, _options.QueryLimitPerCheckpoint, ct);

        if (events.Count == 0)
        {
            // Advance cursor even when no events — avoids re-scanning empty ranges
            await AdvanceCursorAsync(cursor, to, ct);
            return true;
        }

        var rows = events
            .Where(e => e.Checkpoint is not null && long.TryParse(e.Checkpoint, out var cp) && cp <= safeHead)
            .Select(e => new RawEventRow
            {
                Checkpoint = long.TryParse(e.Checkpoint, out var cp) ? cp : 0,
                TxDigest = e.Id.TxDigest,
                EventIndex = int.TryParse(e.Id.EventSeq, out var seq) ? seq : 0,
                MoveEventType = e.EventType,
                BcsData = JsonSerializer.SerializeToUtf8Bytes(e.ParsedJson),
                TimestampMs = long.TryParse(e.TimestampMs, out var ts) ? ts : 0
            })
            .ToList();

        if (rows.Count > 0)
        {
            // Batch upsert — ignore duplicates
            foreach (var batch in rows.Chunk(_options.BatchInsertSize))
            {
                foreach (var row in batch)
                {
                    var exists = await _db.Events.AnyAsync(
                        r => r.Checkpoint == row.Checkpoint && r.TxDigest == row.TxDigest && r.EventIndex == row.EventIndex, ct);
                    if (!exists)
                        _db.Events.Add(row);
                }
                await _db.SaveChangesAsync(ct);
            }

            _logger.LogInformation("Indexed {Count} events up to checkpoint {To}", rows.Count, to);
        }

        var maxCheckpoint = rows.Count > 0 ? rows.Max(r => r.Checkpoint) : to;
        await AdvanceCursorAsync(cursor, Math.Max(maxCheckpoint, to), ct);
        return true;
    }

    private async Task AdvanceCursorAsync(RawCursor? cursor, long checkpoint, CancellationToken ct)
    {
        if (cursor is null)
        {
            _db.Cursor.Add(new RawCursor { Id = 1, LastProcessedCheckpoint = checkpoint });
        }
        else
        {
            cursor.LastProcessedCheckpoint = checkpoint;
            _db.Cursor.Update(cursor);
        }
        await _db.SaveChangesAsync(ct);
    }
}
