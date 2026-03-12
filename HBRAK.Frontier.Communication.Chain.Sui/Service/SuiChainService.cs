using HBRAK.Frontier.Communication.Chain.Data;
using HBRAK.Frontier.Communication.Chain.Service;
using HBRAK.Frontier.Communication.Chain.Sui.Options;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Sui.Rpc;
using Sui.Rpc.Models;
using System.Text.Json;

namespace HBRAK.Frontier.Communication.Chain.Sui.Service;

public class SuiChainService : IChainService
{
    private readonly SuiClient _client;
    private readonly SuiChainServiceOptions _options;
    private readonly ILogger<SuiChainService> _logger;

    public SuiChainService(IOptions<SuiChainServiceOptions> options, ILogger<SuiChainService> logger)
    {
        _options = options.Value;
        _logger = logger;
        _client = new SuiClient(new Connection { FullNodeUrl = _options.RpcUrl });
    }

    public async Task<string?> GetNodeInfoAsync(CancellationToken ct = default)
    {
        try
        {
            var info = await _client.GetRpcApiVersionAsync();
            return info?.Result;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to get node info");
            return null;
        }
    }

    public async Task<ulong?> GetLatestCheckpointAsync(CancellationToken ct = default)
    {
        try
        {
            var result = await _client.GetLatestCheckpointSequenceNumberAsync();
            if (result?.Result is string seq && ulong.TryParse(seq, out var n))
                return n;
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to get latest checkpoint");
            return null;
        }
    }

    public async Task<SuiObject?> GetObjectAsync(string objectId, CancellationToken ct = default)
    {
        try
        {
            var result = await _client.GetObjectAsync(objectId, new ObjectDataOptions { ShowContent = true, ShowType = true });
            if (result?.Result?.Data is not { } data)
                return null;

            return new SuiObject
            {
                ObjectId = data.ObjectId ?? objectId,
                Type = data.Type ?? string.Empty,
                Version = data.Version?.ToString() ?? string.Empty,
                Content = data.Content is { } c
                    ? JsonSerializer.SerializeToElement(c)
                    : default
            };
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to get object {ObjectId}", objectId);
            return null;
        }
    }

    public async Task<IReadOnlyList<SuiObject>> GetOwnedObjectsAsync(string address, string? structType = null, CancellationToken ct = default)
    {
        try
        {
            var filter = structType is not null
                ? new ObjectResponseQuery { Filter = new MatchStructType(structType), Options = new ObjectDataOptions { ShowContent = true, ShowType = true } }
                : new ObjectResponseQuery { Options = new ObjectDataOptions { ShowContent = true, ShowType = true } };

            var result = await _client.GetOwnedObjectsAsync(address, filter);
            if (result?.Result?.Data is not { } items)
                return [];

            return items
                .Where(i => i.Data is not null)
                .Select(i => new SuiObject
                {
                    ObjectId = i.Data!.ObjectId ?? string.Empty,
                    Type = i.Data.Type ?? string.Empty,
                    Version = i.Data.Version?.ToString() ?? string.Empty,
                    Content = i.Data.Content is { } c
                        ? JsonSerializer.SerializeToElement(c)
                        : default
                })
                .ToList();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to get owned objects for {Address}", address);
            return [];
        }
    }

    public async Task<T?> CallMoveViewAsync<T>(string packageId, string module, string function,
        string[]? typeArgs = null, object[]? args = null, CancellationToken ct = default)
    {
        try
        {
            var result = await _client.DevInspectTransactionBlockAsync(
                new MoveCallTransaction
                {
                    PackageObjectId = packageId,
                    Module = module,
                    Function = function,
                    TypeArguments = typeArgs ?? [],
                    Arguments = args?.Select(a => (SuiJsonValue)a).ToList() ?? []
                });

            if (result?.Result?.Results is not { Count: > 0 } results)
                return default;

            var returnVal = results[0].ReturnValues?.FirstOrDefault();
            if (returnVal is null)
                return default;

            var json = JsonSerializer.Serialize(returnVal[0]);
            return JsonSerializer.Deserialize<T>(json);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to call Move view {Package}::{Module}::{Function}", packageId, module, function);
            return default;
        }
    }

    public async Task<IReadOnlyList<SuiEvent>> QueryEventsAsync(string moveEventType,
        ulong? fromCheckpoint = null, int limit = 50, CancellationToken ct = default)
    {
        try
        {
            var query = new EventFilter { MoveEventType = moveEventType };
            var cursor = fromCheckpoint.HasValue ? new EventId { TxDigest = fromCheckpoint.Value.ToString(), EventSeq = "0" } : null;

            var result = await _client.QueryEventsAsync(query, cursor, limit, false);
            if (result?.Result?.Data is not { } events)
                return [];

            return events.Select(e => new SuiEvent
            {
                PackageId = e.PackageId ?? string.Empty,
                Module = e.TransactionModule ?? string.Empty,
                EventType = e.Type ?? string.Empty,
                Id = new SuiEventId { TxDigest = e.Id?.TxDigest ?? string.Empty, EventSeq = e.Id?.EventSeq ?? string.Empty },
                ParsedJson = e.ParsedJson is { } pj ? JsonSerializer.SerializeToElement(pj) : default,
                TimestampMs = e.TimestampMs?.ToString(),
                Checkpoint = e.Checkpoint?.ToString()
            }).ToList();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to query events for type {EventType}", moveEventType);
            return [];
        }
    }

    public async Task<ulong?> GetSuiBalanceAsync(string address, CancellationToken ct = default)
    {
        try
        {
            var result = await _client.GetBalanceAsync(address);
            if (result?.Result?.TotalBalance is string bal && ulong.TryParse(bal, out var n))
                return n;
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to get SUI balance for {Address}", address);
            return null;
        }
    }

    public async Task<SuiTransactionResult?> GetTransactionAsync(string digest, CancellationToken ct = default)
    {
        try
        {
            var result = await _client.GetTransactionBlockAsync(digest,
                new TransactionBlockResponseOptions { ShowEffects = true });

            if (result?.Result is not { } tx)
                return null;

            return new SuiTransactionResult
            {
                Digest = tx.Digest ?? digest,
                Checkpoint = tx.Checkpoint?.ToString(),
                TimestampMs = tx.TimestampMs?.ToString(),
                Effects = tx.Effects is { } eff
                    ? new SuiTransactionEffects
                    {
                        Status = eff.Status is { } s
                            ? new SuiExecutionStatus { Status = s.Status ?? string.Empty, Error = s.Error }
                            : null
                    }
                    : null
            };
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to get transaction {Digest}", digest);
            return null;
        }
    }

    public async Task<string?> ExecuteTransactionAsync(string txBytesBase64, string[] signatures, CancellationToken ct = default)
    {
        try
        {
            var result = await _client.ExecuteTransactionBlockAsync(txBytesBase64, signatures,
                new TransactionBlockResponseOptions { ShowEffects = true });
            return result?.Result?.Digest;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to execute transaction");
            return null;
        }
    }

    public async Task<SuiDryRunResult?> DryRunTransactionAsync(string txBytesBase64, CancellationToken ct = default)
    {
        try
        {
            var result = await _client.DryRunTransactionBlockAsync(txBytesBase64);
            if (result?.Result is not { } dry)
                return null;

            return new SuiDryRunResult
            {
                Effects = dry.Effects is { } eff
                    ? new SuiTransactionEffects
                    {
                        Status = eff.Status is { } s
                            ? new SuiExecutionStatus { Status = s.Status ?? string.Empty, Error = s.Error }
                            : null
                    }
                    : null,
                Events = dry.Events?.Select(e => new SuiEvent
                {
                    PackageId = e.PackageId ?? string.Empty,
                    Module = e.TransactionModule ?? string.Empty,
                    EventType = e.Type ?? string.Empty,
                    Id = new SuiEventId { TxDigest = e.Id?.TxDigest ?? string.Empty, EventSeq = e.Id?.EventSeq ?? string.Empty },
                    ParsedJson = e.ParsedJson is { } pj ? JsonSerializer.SerializeToElement(pj) : default,
                    TimestampMs = e.TimestampMs?.ToString()
                }).ToList()
            };
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to dry-run transaction");
            return null;
        }
    }
}
