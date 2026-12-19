using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace HBRAK.Frontier.Ghost.RunLog;

/// <summary>Append-only JSONL run log with one background writer. Write never throws and never blocks for more than 50 ms.</summary>
public sealed class FileRunLog : IRunLog, IAsyncDisposable
{
    private const long RotateBytes = 100L * 1024 * 1024;
    private const int QueueCapacity = 100_000;
    private static readonly TimeSpan MaxBlock = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan RetryEvery = TimeSpan.FromSeconds(1);
    private static readonly UTF8Encoding Utf8 = new(false);

    private sealed record Item(string Line, TaskCompletionSource? Flushed);

    private readonly TimeProvider _time;
    private readonly string _folder;
    private readonly Channel<Item> _queue = Channel.CreateBounded<Item>(new BoundedChannelOptions(QueueCapacity) { FullMode = BoundedChannelFullMode.Wait });
    private readonly object _seqLock = new();
    private readonly Task _writer;
    private long _seq;
    private long _lost;
    private long _reportedLost;
    private bool _disposed;

    // writer-thread state
    private StreamWriter? _stream;
    private int _part = 1;
    private long _bytes;
    private bool _broken;
    private long _lastAttempt;

    public FileRunLog(string rootFolder, TimeProvider time)
    {
        _time = time;
        var stamp = time.GetLocalNow().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        _folder = Path.Combine(rootFolder, stamp);
        try
        {
            var n = 1;
            while (Directory.Exists(_folder)) _folder = Path.Combine(rootFolder, stamp + "-" + (++n).ToString(CultureInfo.InvariantCulture));
            Directory.CreateDirectory(_folder);
        }
        catch (Exception ex)
        {
            ReportDiskError(ex);
            _broken = true;
        }
        FilePath = Path.Combine(_folder, "run.jsonl");
        _lastAttempt = time.GetTimestamp();
        _writer = Task.Factory.StartNew(WriterLoopAsync, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();

        Write("run_start", new JsonObject
        {
            ["version"] = System.Reflection.Assembly.GetEntryAssembly()?.GetName().Version?.ToString() ?? "0.0.0",
            ["timeZone"] = TimeZoneInfo.Local.Id,
            ["exePath"] = Environment.ProcessPath,
        });
    }

    public string FilePath { get; }

    public void Write(string kind, JsonNode data)
    {
        try
        {
            TaskCompletionSource? flushed = null;
            if (kind is "call" or "control" or "safety") flushed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var payload = data?.ToJsonString() ?? "null";
            lock (_seqLock)
            {
                if (_disposed) return;
                var seq = ++_seq;
                var t = _time.GetUtcNow().UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
                var line = "{\"seq\":" + seq.ToString(CultureInfo.InvariantCulture) + ",\"t\":\"" + t + "\",\"kind\":" + JsonSerializer.Serialize(kind) + ",\"data\":" + payload + "}";
                if (!_queue.Writer.TryWrite(new Item(line, flushed)))
                {
                    Interlocked.Increment(ref _lost);
                    flushed = null;
                }
            }
            flushed?.Task.Wait(MaxBlock);
        }
        catch (Exception)
        {
            Interlocked.Increment(ref _lost);
        }
    }

    private async Task WriterLoopAsync()
    {
        var reader = _queue.Reader;
        var batch = new List<Item>();
        while (await reader.WaitToReadAsync().ConfigureAwait(false))
        {
            batch.Clear();
            while (reader.TryRead(out var item)) batch.Add(item);
            foreach (var item in batch) WriteItem(item.Line);
            Flush();
            foreach (var item in batch) item.Flushed?.TrySetResult();
        }
        try { _stream?.Dispose(); } catch (Exception) { }
    }

    private void WriteItem(string line)
    {
        try
        {
            if (_stream is null && !TryOpen())
            {
                Interlocked.Increment(ref _lost);
                return;
            }
            var bytes = Utf8.GetByteCount(line) + 1;
            if (_bytes + bytes > RotateBytes) Rotate();
            ReportRecovery();
            _stream!.Write(line);
            _stream.Write('\n');
            _bytes += bytes;
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _lost);
            if (!_broken) ReportDiskError(ex);
            _broken = true;
            try { _stream?.Dispose(); } catch (Exception) { }
            _stream = null;
        }
    }

    private bool TryOpen()
    {
        // While broken, retry at most once a second.
        if (_broken && _time.GetElapsedTime(_lastAttempt) < RetryEvery) return false;
        _lastAttempt = _time.GetTimestamp();
        try
        {
            Directory.CreateDirectory(_folder);
            var path = PartPath(_part);
            var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
            _bytes = fs.Length;
            _stream = new StreamWriter(fs, Utf8) { AutoFlush = false };
            _broken = false;
            return true;
        }
        catch (Exception ex)
        {
            if (!_broken) ReportDiskError(ex);
            _broken = true;
            return false;
        }
    }

    private void Rotate()
    {
        _stream?.Dispose();
        _stream = null;
        _part++;
        if (!TryOpen()) throw new IOException("Could not open the next log part.");
    }

    // After a gap, say how many lines were lost (the note takes a later seq than the lines already queued).
    private void ReportRecovery()
    {
        var lost = Interlocked.Read(ref _lost);
        if (lost <= _reportedLost || _stream is null) return;
        var n = lost - _reportedLost;
        _reportedLost = lost;
        long seq;
        lock (_seqLock) seq = ++_seq;
        var t = _time.GetUtcNow().UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
        var line = "{\"seq\":" + seq.ToString(CultureInfo.InvariantCulture) + ",\"t\":\"" + t + "\",\"kind\":\"note\",\"data\":{\"text\":\"log lines lost: " + n.ToString(CultureInfo.InvariantCulture) + "\"}}";
        _stream.Write(line);
        _stream.Write('\n');
        _bytes += Utf8.GetByteCount(line) + 1;
    }

    private void Flush()
    {
        try { _stream?.Flush(); }
        catch (Exception ex)
        {
            if (!_broken) ReportDiskError(ex);
            _broken = true;
            try { _stream?.Dispose(); } catch (Exception) { }
            _stream = null;
        }
    }

    private string PartPath(int part) =>
        Path.Combine(_folder, part == 1 ? "run.jsonl" : "run." + part.ToString("000", CultureInfo.InvariantCulture) + ".jsonl");

    private static void ReportDiskError(Exception ex) => Console.Error.WriteLine("run log: cannot write (" + ex.Message + "); lines are dropped until the disk recovers");

    public async ValueTask DisposeAsync()
    {
        lock (_seqLock)
        {
            if (_disposed) return;
            _disposed = true;
        }
        _queue.Writer.TryComplete();
        await _writer.ConfigureAwait(false);
    }
}
