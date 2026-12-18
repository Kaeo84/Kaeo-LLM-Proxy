using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Microsoft.Data.Sqlite;
using Serilog;
using Serilog.Core;
using Serilog.Debugging;
using Serilog.Events;

namespace Kaeo.LlmProxy.Infrastructure;

/// <summary>
/// Serilog sink that persists log events to the <c>system_logs</c> table in the application
/// SQLite database. Events are handed to a bounded in-memory queue and written by a single
/// background task, so <see cref="Emit"/> never blocks on database IO. When the database is
/// unavailable (locked, corrupted, missing), events are written to a fallback CLEF file instead.
/// The sink periodically retries the database to recover automatically, releases the fallback
/// file as soon as the database is healthy again, and replays fallback-file events back into
/// the database (deleting the file once fully imported) shortly after startup and periodically
/// thereafter.
/// </summary>
internal sealed class SystemLogDbSink : ILogEventSink, IDisposable
{
    private readonly string _connectionString;
    private readonly string _fallbackFilePath;
    private const string SourceContextKey = "$sourceContext";
    private readonly object _lock = new();

    // Bounded queue + single writer. Emit only enqueues; when the queue is full the newest
    // event is dropped and counted, shedding load instead of blocking the emitting thread.
    private readonly Channel<LogEvent> _channel;
    private readonly Task _writerTask;
    private long _droppedEvents;

    // DB health tracking: the fallback trips on the failure RATE (>= 5 failures within 60s),
    // so recurring transient contention degrades to the file instead of stalling forever.
    private readonly Queue<DateTime> _dbFailureTimesUtc = new();
    private const int FailureRateThreshold = 5;
    private static readonly TimeSpan FailureRateWindow = TimeSpan.FromSeconds(60);
    private DateTime _lastDbRetryUtc = DateTime.MinValue;
    private int _recoveryProbeSuccesses;
    private const int RecoveryProbeThreshold = 2;
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(30);

    // Fallback file state
    private StreamWriter? _fallbackWriter;
    private long _fallbackBytesWritten;
    private bool _dbHealthy = true;

    // Fallback replay: a startup-delayed, then periodic, sweep that imports fallback-file events
    // back into the database and deletes the file once fully imported, so events written while
    // the database was down are reported like any other log instead of stranded in a flat file.
    private readonly System.Threading.Timer _replayTimer;
    private int _replayInProgress;
    internal static readonly TimeSpan ReplayInitialDelay = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan ReplayInterval = TimeSpan.FromMinutes(15);
    private const int MaxReplayFilesPerTick = 5;
    private const string ReplayPendingSuffix = ".replay";
    private const string ReplayFailedSuffix = ".failed";
    private const string ReplayDoneSuffix = ".replay.done";

    /// <summary>
    /// Soft cap on the fallback log file. The file holds rendered log events as CLEF JSON lines —
    /// potentially including sensitive payload text — and would otherwise grow unbounded while the
    /// database is down. At most one rolled generation (.old) is kept, capping plaintext exposure
    /// at roughly twice this size.
    /// </summary>
    private const long MaxFallbackFileBytes = 5 * 1024 * 1024;
    private bool _tableEnsured;
    private volatile bool _disposed;
    private bool _closed;

    /// <summary>
    /// Creates a new DB-backed system log sink.
    /// </summary>
    /// <param name="dbPath">Absolute path to the application SQLite database file.</param>
    /// <param name="fallbackFilePath">Absolute path for the fallback CLEF file when the DB is unavailable.</param>
    public SystemLogDbSink(string dbPath, string fallbackFilePath)
    {
        ArgumentNullException.ThrowIfNull(dbPath);
        ArgumentNullException.ThrowIfNull(fallbackFilePath);

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            // Short busy timeout: a contended write fails fast into the fallback file instead
            // of parking the writer task for the 30s default.
            DefaultTimeout = 2,
        }.ToString();

        _fallbackFilePath = fallbackFilePath;

        _channel = Channel.CreateBounded<LogEvent>(new BoundedChannelOptions(1000)
        {
            // Wait mode + TryWrite gives drop-newest with a detectable false return; TryWrite
            // never blocks, so Emit cannot stall on a slow consumer.
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false,
        });
        _writerTask = Task.Run(ProcessQueueAsync);

        // Replay any events stranded in the fallback file shortly after startup, then re-check
        // periodically in case the database degrades later in the session.
        _replayTimer = new System.Threading.Timer(
            _ => ReplayPendingFallbackFiles(), null, ReplayInitialDelay, ReplayInterval);
    }

    /// <summary>True when events are being routed to the database; false when in file-fallback mode.</summary>
    public bool IsUsingDatabase
    {
        get { lock (_lock) { return _dbHealthy; } }
    }

    public void Emit(LogEvent logEvent)
    {
        if (_disposed) return;

        if (!_channel.Writer.TryWrite(logEvent))
        {
            long dropped = Interlocked.Increment(ref _droppedEvents);
            if (dropped % 100 == 1)
                SelfLog.WriteLine("SystemLogDbSink queue full; {0} log events dropped so far.", dropped);
        }
    }

    private async Task ProcessQueueAsync()
    {
        try
        {
            await foreach (LogEvent logEvent in _channel.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                lock (_lock)
                {
                    if (_closed) return;
                    if (_dbHealthy)
                        WriteToDb(logEvent);
                    else
                        WriteToFallback(logEvent);
                }
            }
        }
        catch (Exception ex)
        {
            SelfLog.WriteLine("SystemLogDbSink writer loop failed: {0}", ex);
        }
    }

    /// <summary>
    /// Reads the SourceContext property as its raw string value. The rendered-then-unquoted form
    /// is kept only as a fallback for the unexpected non-scalar case, so the common path does not
    /// depend on Serilog's <see cref="LogEventPropertyValue.ToString()"/> format.
    /// </summary>
    private static string? GetSourceContext(LogEvent logEvent) =>
        logEvent.Properties.TryGetValue(SourceContextKey, out LogEventPropertyValue? property)
            ? property is ScalarValue { Value: string context } ? context : property?.ToString().Trim('"')
            : null;

    private void WriteToDb(LogEvent logEvent)
    {
        try
        {
            using SqliteConnection connection = new(_connectionString);
            connection.Open();

            if (!_tableEnsured)
            {
                EnsureTableExists(connection);
                _tableEnsured = true;
            }

            InsertSystemLogRow(
                connection,
                transaction: null,
                logEvent.Timestamp.UtcDateTime.ToString("O"),
                logEvent.Level.ToString(),
                logEvent.RenderMessage(),
                logEvent.Exception?.ToString(),
                GetSourceContext(logEvent));

            // An earlier isolated failure may have left the fallback writer open; the database is
            // healthy now, so release the file instead of holding a lock nobody needs.
            if (_fallbackWriter is not null)
                CloseFallbackWriter();
        }
        catch (Exception ex)
        {
            _tableEnsured = false;
            SelfLog.WriteLine("SystemLogDbSink database write failed: {0}", ex.Message);

            DateTime nowUtc = DateTime.UtcNow;
            _dbFailureTimesUtc.Enqueue(nowUtc);
            while (_dbFailureTimesUtc.Count > 0 && nowUtc - _dbFailureTimesUtc.Peek() > FailureRateWindow)
                _dbFailureTimesUtc.Dequeue();

            if (_dbFailureTimesUtc.Count >= FailureRateThreshold)
                _dbHealthy = false;

            // Whether or not the rate tripped, this event still goes to the fallback file so a
            // failed DB write is not lost.
            EmitToFallbackInternal(logEvent);
        }
    }

    private void WriteToFallback(LogEvent logEvent)
    {
        // Periodically probe the DB while in fallback mode.
        DateTime nowUtc = DateTime.UtcNow;
        if ((nowUtc - _lastDbRetryUtc) >= RetryInterval)
        {
            _lastDbRetryUtc = nowUtc;
            if (TryTestDbConnection())
            {
                _recoveryProbeSuccesses++;
                // Recover only after sustained success so a flapping database does not bounce
                // every event between the two stores.
                if (_recoveryProbeSuccesses >= RecoveryProbeThreshold)
                {
                    _dbHealthy = true;
                    _dbFailureTimesUtc.Clear();
                    _recoveryProbeSuccesses = 0;
                    CloseFallbackWriter();
                    // The database is back — import anything stranded in the fallback file now
                    // rather than waiting for the next periodic sweep.
                    Task.Run(ReplayPendingFallbackFiles);
                    WriteToDb(logEvent);
                    return;
                }
            }
            else
            {
                _recoveryProbeSuccesses = 0;
            }
        }

        EmitToFallbackInternal(logEvent);
    }

    private bool TryTestDbConnection()
    {
        try
        {
            using SqliteConnection connection = new(_connectionString);
            connection.Open();
            EnsureTableExists(connection);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void EnsureTableExists(SqliteConnection connection)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = SystemLogSchema.CreateSql;
        command.ExecuteNonQuery();
    }

    private void EmitToFallbackInternal(LogEvent logEvent)
    {
        string line = ToClefLine(logEvent);

        try
        {
            OpenFallbackWriter();
            _fallbackWriter?.WriteLine(line);
            _fallbackWriter?.Flush();

            // Approximate byte count (char count is close enough for a soft cap); when the file
            // reaches the cap, close it so the next event reopens and rolls it over. The writer
            // is also released whenever the database is healthy — an isolated failure must not
            // leave a handle open on the fallback file once the database is taking writes again.
            _fallbackBytesWritten += line.Length + Environment.NewLine.Length;
            if (_dbHealthy || _fallbackBytesWritten >= MaxFallbackFileBytes)
                CloseFallbackWriter();
        }
        catch
        {
            try
            {
                File.AppendAllText(_fallbackFilePath, line + Environment.NewLine);
            }
            catch
            {
                // Truly nowhere to go — swallow to avoid crashing the emitting thread
            }
        }
    }

    private void OpenFallbackWriter()
    {
        if (_fallbackWriter is not null || _closed) return;

        try
        {
            string? dir = Path.GetDirectoryName(_fallbackFilePath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            RollOverFallbackFileIfOversized();

            FileStream stream = File.Open(_fallbackFilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            try
            {
                _fallbackWriter = new StreamWriter(stream);
            }
            catch
            {
                // Don't leak the raw FileStream if the writer construction ever fails.
                stream.Dispose();
                throw;
            }

            _fallbackBytesWritten = new FileInfo(_fallbackFilePath).Length;
        }
        catch (Exception ex)
        {
            // The fallback itself may be locked by another instance (AllowMultipleInstances);
            // degrade to dropping events rather than throwing from a logging path.
            SelfLog.WriteLine("SystemLogDbSink could not open fallback writer: {0}", ex);
            CloseFallbackWriter();
        }
    }

    /// <summary>
    /// Moves an oversized fallback file to <c>.old</c>, replacing any previous generation. A file
    /// that is locked or otherwise undeletable is simply kept — the sink must never throw from a
    /// logging path, and bounded growth matters more than a hard guarantee.
    /// </summary>
    private void RollOverFallbackFileIfOversized()
    {
        try
        {
            FileInfo info = new(_fallbackFilePath);
            if (!info.Exists || info.Length < MaxFallbackFileBytes)
                return;

            string rolledPath = _fallbackFilePath + ".old";
            File.Delete(rolledPath);
            File.Move(_fallbackFilePath, rolledPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Another instance may hold the file open (AllowMultipleInstances) or the disk may
            // refuse the rename; keep appending to the existing file rather than failing the sink.
        }
    }

    private void CloseFallbackWriter()
    {
        try
        {
            _fallbackWriter?.Dispose();
        }
        catch (Exception ex)
        {
            SelfLog.WriteLine("SystemLogDbSink could not close fallback writer: {0}", ex);
        }
        finally
        {
            _fallbackWriter = null;
        }
    }

    // ── Fallback replay ────────────────────────────────────────────────────────────────

    /// <summary>
    /// Imports events from any pending fallback file into the database and deletes the file once
    /// every line was imported. Runs on a startup-delayed timer and every
    /// <see cref="ReplayInterval"/> thereafter, fires when the sink recovers from fallback mode,
    /// and is invoked directly by tests. Each file is renamed to a <c>.replay</c> sidecar before
    /// processing so new fallback events cannot interleave with the replay and a crash mid-replay
    /// retries the same file without duplicating committed rows (the insert is one transaction).
    /// A file with unparseable lines is preserved as <c>.failed</c> instead of deleted, and a
    /// named mutex keeps concurrent instances (AllowMultipleInstances) from replaying the same
    /// shared fallback file twice.
    /// </summary>
    internal void ReplayPendingFallbackFiles()
    {
        if (_disposed || Interlocked.CompareExchange(ref _replayInProgress, 1, 0) != 0)
            return;

        try
        {
            using Mutex? mutex = TryOpenReplayMutex();
            if (mutex is null || !mutex.WaitOne(0))
                return;

            try
            {
                CleanupStaleDoneFiles();
                for (int i = 0; i < MaxReplayFilesPerTick; i++)
                {
                    if (_disposed || !TryReplayNextFile())
                        break;
                }
            }
            finally
            {
                mutex.ReleaseMutex();
            }
        }
        catch (Exception ex)
        {
            SelfLog.WriteLine("SystemLogDbSink replay sweep failed: {0}", ex);
        }
        finally
        {
            Interlocked.Exchange(ref _replayInProgress, 0);
        }
    }

    /// <returns>true when a file was processed and the sweep may continue with another one.</returns>
    private bool TryReplayNextFile()
    {
        string pendingPath = _fallbackFilePath + ReplayPendingSuffix;

        if (!File.Exists(pendingPath))
        {
            if (!File.Exists(_fallbackFilePath))
                return false;

            // Claim the file under the writer lock so the writer cannot open it mid-rename. The
            // rename doubles as the cross-instance gate: it fails while another instance's
            // fallback writer holds the file open, and this sweep then simply skips.
            lock (_lock)
            {
                CloseFallbackWriter();
                if (!TryMove(_fallbackFilePath, pendingPath))
                    return false;
            }
        }

        string[] lines;
        try
        {
            lines = File.ReadAllLines(pendingPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SelfLog.WriteLine("SystemLogDbSink could not read {0} for replay: {1}", pendingPath, ex.Message);
            return false;
        }

        List<ReplayedEvent> events = new(lines.Length);
        int skipped = ParseFallbackLines(lines, events);

        if (events.Count > 0 && !TryInsertReplayedEvents(events))
            return false; // Database unavailable or the insert failed — retry the same file next sweep.

        if (skipped > 0)
        {
            // Keep the raw file for inspection rather than deleting evidence; the parseable
            // events were already imported above.
            string failedPath = _fallbackFilePath + ReplayFailedSuffix;
            if (!TryMove(pendingPath, failedPath))
            {
                Log.Warning("SystemLogDbSink replayed {Imported} fallback log event(s) but could not set aside {Path}; it may be imported again on the next sweep", events.Count, pendingPath);
                return false;
            }

            Log.Warning("SystemLogDbSink replayed {Imported} of {Total} fallback log event(s); {Skipped} line(s) could not be parsed and the original was preserved as {FailedPath}", events.Count, lines.Length, skipped, failedPath);
            return true;
        }

        // Fully imported: move out of the pending name first so no later sweep can re-import the
        // file, then delete it (a lingering .done file is cleaned up by the next sweep).
        string donePath = _fallbackFilePath + ReplayDoneSuffix;
        if (!TryMove(pendingPath, donePath))
        {
            Log.Warning("SystemLogDbSink replayed {Count} fallback log event(s) but could not set aside {Path}; it may be imported again on the next sweep", events.Count, pendingPath);
            return false;
        }

        TryDelete(donePath);

        if (events.Count > 0)
            Log.Information("SystemLogDbSink replayed {Count} fallback log event(s) into the database", events.Count);

        return true;
    }

    private bool TryInsertReplayedEvents(List<ReplayedEvent> events)
    {
        try
        {
            using SqliteConnection connection = new(_connectionString);
            connection.Open();
            EnsureTableExists(connection);

            using SqliteTransaction transaction = connection.BeginTransaction();
            foreach (ReplayedEvent replayed in events)
            {
                InsertSystemLogRow(
                    connection,
                    transaction,
                    replayed.Timestamp.UtcDateTime.ToString("O"),
                    replayed.Level,
                    replayed.Message,
                    replayed.Exception,
                    replayed.SourceContext);
            }

            transaction.Commit();
            return true;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "SystemLogDbSink could not replay {Count} fallback log event(s); they stay in the fallback file and will be retried", events.Count);
            return false;
        }
    }

    private static int ParseFallbackLines(string[] lines, List<ReplayedEvent> events)
    {
        int skipped = 0;
        ReplayedEvent? legacyEvent = null;

        foreach (string line in lines)
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;

            if (TryParseClefLine(line, out ReplayedEvent? clef))
            {
                events.Add(clef);
                // CLEF events are single-line, so a following plain line is garbage rather than
                // a continuation of anything.
                legacyEvent = null;
            }
            else if (TryParseLegacyLine(line, out string? timestamp, out string? level, out string? rest))
            {
                if (!Enum.TryParse(level, ignoreCase: true, out LogEventLevel legacyLevel))
                {
                    skipped++;
                    continue;
                }

                // Legacy pre-CLEF format: one "[timestamp] [LEVEL] message" header per event with
                // the exception text concatenated after the message, plus raw continuation lines
                // for multi-line content. The concatenated exception stays part of the message.
                ReplayedEvent parsed = new()
                {
                    Timestamp = DateTimeOffset.Parse(timestamp, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                    Level = legacyLevel.ToString(),
                    Message = rest,
                };
                events.Add(parsed);
                legacyEvent = parsed;
            }
            else if (legacyEvent is not null)
            {
                legacyEvent.Message += Environment.NewLine + line;
            }
            else
            {
                skipped++;
            }
        }

        return skipped;
    }

    private static bool TryParseClefLine(string line, [NotNullWhen(true)] out ReplayedEvent? replayed)
    {
        replayed = null;
        if (!line.StartsWith('{'))
            return false;

        try
        {
            Dictionary<string, JsonElement>? payload = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(line);
            if (payload is null
                || !payload.TryGetValue("@t", out JsonElement timestamp) || timestamp.ValueKind != JsonValueKind.String
                || !payload.TryGetValue("@l", out JsonElement level) || level.ValueKind != JsonValueKind.String
                || !payload.TryGetValue("@m", out JsonElement message) || message.ValueKind != JsonValueKind.String
                || !DateTimeOffset.TryParse(timestamp.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset parsedTimestamp)
                || !Enum.TryParse(level.GetString(), ignoreCase: true, out LogEventLevel parsedLevel))
                return false;

            payload.TryGetValue("@x", out JsonElement exception);
            payload.TryGetValue(SourceContextKey, out JsonElement sourceContext);

            replayed = new ReplayedEvent
            {
                Timestamp = parsedTimestamp,
                Level = parsedLevel.ToString(),
                Message = message.GetString()!,
                Exception = exception.ValueKind == JsonValueKind.String ? exception.GetString() : null,
                SourceContext = sourceContext.ValueKind == JsonValueKind.String ? sourceContext.GetString() : null,
            };
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static readonly Regex LegacyFallbackLine = new(
        @"^\[(?<timestamp>[^\]]+)\] \[(?<level>[A-Za-z]+)\] (?<rest>.*)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static bool TryParseLegacyLine(
        string line,
        [NotNullWhen(true)] out string? timestamp,
        [NotNullWhen(true)] out string? level,
        [NotNullWhen(true)] out string? rest)
    {
        timestamp = level = rest = null;
        Match match = LegacyFallbackLine.Match(line);
        if (!match.Success || !DateTimeOffset.TryParse(match.Groups["timestamp"].Value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _))
            return false;

        timestamp = match.Groups["timestamp"].Value;
        level = match.Groups["level"].Value;
        rest = match.Groups["rest"].Value;
        return true;
    }

    /// <summary>
    /// Renders one event as a compact JSON (CLEF) line — the format the replay parser reads back.
    /// </summary>
    private static string ToClefLine(LogEvent logEvent)
    {
        Dictionary<string, string> payload = new()
        {
            ["@t"] = logEvent.Timestamp.UtcDateTime.ToString("O"),
            ["@l"] = logEvent.Level.ToString(),
            ["@m"] = logEvent.RenderMessage(),
        };

        if (logEvent.Exception is not null)
            payload["@x"] = logEvent.Exception.ToString();

        string? sourceContext = GetSourceContext(logEvent);
        if (sourceContext is not null)
            payload[SourceContextKey] = sourceContext;

        return JsonSerializer.Serialize(payload);
    }

    private static void InsertSystemLogRow(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string timestampUtc,
        string level,
        string message,
        string? exception,
        string? sourceContext)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            "INSERT INTO system_logs (timestamp_utc, level, message, exception, source_context) " +
            "VALUES ($ts, $level, $msg, $ex, $ctx)";
        command.Parameters.AddWithValue("$ts", timestampUtc);
        command.Parameters.AddWithValue("$level", level);
        command.Parameters.AddWithValue("$msg", message);
        command.Parameters.AddWithValue("$ex", (object?)exception ?? DBNull.Value);
        command.Parameters.AddWithValue("$ctx", (object?)sourceContext ?? DBNull.Value);
        command.ExecuteNonQuery();
    }

    private Mutex? TryOpenReplayMutex()
    {
        try
        {
            // Per-database name (hashed to stay short and free of characters that are illegal in
            // kernel object names) so two instances sharing one fallback file never replay it
            // twice; Local scope keeps different user sessions independent.
            string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_connectionString)))[..16];
            return new Mutex(initiallyOwned: false, @"Local\Kaeo.SystemLogReplay." + hash);
        }
        catch (Exception ex)
        {
            SelfLog.WriteLine("SystemLogDbSink could not open the replay mutex: {0}", ex);
            return null;
        }
    }

    private void CleanupStaleDoneFiles()
    {
        try
        {
            string? directory = Path.GetDirectoryName(_fallbackFilePath);
            if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
                return;

            foreach (string donePath in Directory.EnumerateFiles(directory, Path.GetFileName(_fallbackFilePath) + ReplayDoneSuffix + "*"))
            {
                try
                {
                    File.Delete(donePath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Retried on the next sweep.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort — the sweep must never throw from cleanup.
        }
    }

    private static bool TryMove(string fromPath, string toPath)
    {
        try
        {
            File.Move(fromPath, toPath, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SelfLog.WriteLine("SystemLogDbSink could not move {0} to {1}: {2}", fromPath, toPath, ex.Message);
            return false;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SelfLog.WriteLine("SystemLogDbSink could not delete {0}: {1}", path, ex.Message);
        }
    }

    private sealed class ReplayedEvent
    {
        public required DateTimeOffset Timestamp { get; init; }
        public required string Level { get; init; }
        public required string Message { get; set; }
        public string? Exception { get; init; }
        public string? SourceContext { get; init; }
    }

    public void Dispose()
    {
        _replayTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _replayTimer.Dispose();

        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
        }

        // Bounded drain: let the writer flush what is already queued, then force-close.
        _channel.Writer.TryComplete();
        try
        {
            _writerTask.Wait(TimeSpan.FromSeconds(5));
        }
        catch (Exception ex)
        {
            SelfLog.WriteLine("SystemLogDbSink drain failed: {0}", ex);
        }

        lock (_lock)
        {
            _closed = true;
            CloseFallbackWriter();
        }

        long dropped = Interlocked.Read(ref _droppedEvents);
        if (dropped > 0)
            SelfLog.WriteLine("SystemLogDbSink dropped {0} log events over its lifetime (queue full).", dropped);
    }
}
