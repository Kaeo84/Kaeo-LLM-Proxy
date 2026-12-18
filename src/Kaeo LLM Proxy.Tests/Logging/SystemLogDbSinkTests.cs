using System.Diagnostics;
using System.Text.Json;
using Kaeo.LlmProxy.Infrastructure;
using Microsoft.Data.Sqlite;
using Serilog.Events;
using Serilog.Parsing;
using Xunit;

namespace Kaeo.LlmProxy.Tests.Logging;

/// <summary>
/// Tests for the system-log database sink's degraded-mode behavior: fallback files written as
/// CLEF JSON when the database is unavailable, release of the fallback file handle once the
/// database is healthy again, and the replay sweep that imports fallback-file events back into
/// the database and deletes the file once fully imported.
/// </summary>
public sealed class SystemLogDbSinkTests
{
    private static string NewDatabasePath() =>
        Path.Combine(Path.GetTempPath(), $"kaeo-sink-{Guid.NewGuid():N}.db");

    private static string NewFallbackPath() =>
        Path.Combine(Path.GetTempPath(), $"kaeo-sink-fallback-{Guid.NewGuid():N}.clef");

    private static string UnusableDatabasePath() =>
        Path.Combine(Path.GetTempPath(), $"kaeo-sink-missing-{Guid.NewGuid():N}", "sink.db");

    private static void Emit(SystemLogDbSink sink, string message, LogEventLevel level = LogEventLevel.Information,
        Exception? exception = null, string? sourceContext = null)
    {
        List<LogEventProperty> properties = [];
        if (sourceContext is not null)
            properties.Add(new LogEventProperty("$sourceContext", new ScalarValue(sourceContext)));

        sink.Emit(new LogEvent(DateTimeOffset.Now, level, exception, new MessageTemplateParser().Parse(message), properties));
    }

    private static async Task WaitForAsync(Func<bool> condition, string because, int timeoutSeconds = 15)
    {
        Stopwatch stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < TimeSpan.FromSeconds(timeoutSeconds))
        {
            if (condition())
                return;

            await Task.Delay(50);
        }

        Assert.True(condition(), because);
    }

    private static SqliteConnection Open(string dbPath)
    {
        SqliteConnection connection = new(new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
        }.ToString());
        connection.Open();
        return connection;
    }

    private static void EnsureSystemLogTable(string dbPath)
    {
        using SqliteConnection connection = Open(dbPath);
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = SystemLogSchema.CreateSql;
        command.ExecuteNonQuery();
    }

    private static long CountSystemLogs(string dbPath, string? message = null)
    {
        try
        {
            using SqliteConnection connection = Open(dbPath);
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = message is null
                ? "SELECT COUNT(*) FROM system_logs"
                : "SELECT COUNT(*) FROM system_logs WHERE message = $m";
            if (message is not null)
                command.Parameters.AddWithValue("$m", message);
            return (long)command.ExecuteScalar()!;
        }
        catch (SqliteException)
        {
            // The sink creates the table lazily on its first successful write; during polling it
            // may not exist yet.
            return 0;
        }
    }

    private static List<(string Level, string Message, string? Exception, string? SourceContext)> LoadRows(string dbPath)
    {
        using SqliteConnection connection = Open(dbPath);
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT level, message, exception, source_context FROM system_logs ORDER BY id";
        using SqliteDataReader reader = command.ExecuteReader();
        List<(string, string, string?, string?)> rows = [];
        while (reader.Read())
            rows.Add((reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3)));
        return rows;
    }

    [Fact]
    public async Task DatabaseWriteFailure_WritesClefJsonFallbackFile()
    {
        string fallbackPath = NewFallbackPath();
        using SystemLogDbSink sink = new(UnusableDatabasePath(), fallbackPath);

        Emit(sink, "degraded write", LogEventLevel.Error, sourceContext: "Test.Source");

        await WaitForAsync(() => File.Exists(fallbackPath), "the fallback file should appear once the database write fails");
        string[] lines = File.ReadAllLines(fallbackPath);
        Dictionary<string, JsonElement>? payload = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(lines.Single());

        Assert.NotNull(payload);
        Assert.Equal("Error", payload!["@l"].GetString());
        Assert.Equal("degraded write", payload["@m"].GetString());
        Assert.Equal("Test.Source", payload["$sourceContext"].GetString());
        Assert.True(DateTimeOffset.TryParse(payload["@t"].GetString(), out _));
    }

    [Fact]
    public async Task FallbackFile_IsReleased_OnceDatabaseWritesSucceedAgain()
    {
        string dbPath = NewDatabasePath();
        string fallbackPath = NewFallbackPath();
        using SystemLogDbSink sink = new(dbPath, fallbackPath);

        // Hold the SQLite file exclusively so sink writes fail while the database is otherwise fine.
        using (FileStream lockStream = new(dbPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
        {
            Emit(sink, "written while the database file was locked");
            await WaitForAsync(() => File.Exists(fallbackPath), "the failed write should land in the fallback file");
        }

        Emit(sink, "written after the lock was released");
        await WaitForAsync(() => CountSystemLogs(dbPath) == 1, "the post-recovery event should reach the database");

        // An exclusive open by the test proves the sink no longer holds a handle on the file.
        await WaitForAsync(() =>
        {
            try
            {
                using FileStream probe = new(fallbackPath, FileMode.Open, FileAccess.Read, FileShare.None);
                return true;
            }
            catch (IOException)
            {
                return false;
            }
        }, "the sink must release the fallback file once the database is healthy");
    }

    [Fact]
    public async Task Replay_ImportsFallbackEvents_AndDeletesTheFile()
    {
        string dbPath = NewDatabasePath();
        string fallbackPath = NewFallbackPath();
        EnsureSystemLogTable(dbPath);
        string timestamp = DateTimeOffset.UtcNow.ToString("O");
        string first = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["@t"] = timestamp,
            ["@l"] = "Error",
            ["@m"] = "replayed while the database was down",
            ["@x"] = "System.Exception: boom",
            ["$sourceContext"] = "Test.Source",
        });
        string second = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["@t"] = timestamp,
            ["@l"] = "Warning",
            ["@m"] = "second replayed event",
        });
        File.WriteAllLines(fallbackPath, [first, second]);

        using SystemLogDbSink sink = new(dbPath, fallbackPath);
        sink.ReplayPendingFallbackFiles();

        Assert.False(File.Exists(fallbackPath));
        Assert.False(File.Exists(fallbackPath + ".replay"));
        Assert.False(File.Exists(fallbackPath + ".replay.done"));

        await WaitForAsync(() => CountSystemLogs(dbPath, "replayed while the database was down") == 1, "the first replayed event should be imported");
        await WaitForAsync(() => CountSystemLogs(dbPath, "second replayed event") == 1, "the second replayed event should be imported");

        List<(string Level, string Message, string? Exception, string? SourceContext)> rows = LoadRows(dbPath);
        Assert.Contains(rows, r => r.Level == "Error" && r.Message == "replayed while the database was down"
            && r.Exception == "System.Exception: boom" && r.SourceContext == "Test.Source");
        Assert.Contains(rows, r => r.Level == "Warning" && r.Message == "second replayed event"
            && r.Exception is null && r.SourceContext is null);
    }

    [Fact]
    public async Task Replay_ParsesLegacyPlainTextFallbackFiles()
    {
        string dbPath = NewDatabasePath();
        string fallbackPath = NewFallbackPath();
        EnsureSystemLogTable(dbPath);
        File.WriteAllLines(fallbackPath,
        [
            $"[{DateTimeOffset.UtcNow:O}] [Error] legacy failure System.Exception: detail",
            "continuation of the legacy message",
            $"[{DateTimeOffset.UtcNow:O}] [Warning] second legacy event",
        ]);

        using SystemLogDbSink sink = new(dbPath, fallbackPath);
        sink.ReplayPendingFallbackFiles();

        Assert.False(File.Exists(fallbackPath));
        string expectedFirstMessage = "legacy failure System.Exception: detail" + Environment.NewLine + "continuation of the legacy message";
        await WaitForAsync(() => CountSystemLogs(dbPath, expectedFirstMessage) == 1, "the legacy event and its continuation line should be imported as one row");
        await WaitForAsync(() => CountSystemLogs(dbPath, "second legacy event") == 1, "the second legacy event should be imported");
    }

    [Fact]
    public async Task Replay_PreservesTheFile_WhenAnyLineCannotBeParsed()
    {
        string dbPath = NewDatabasePath();
        string fallbackPath = NewFallbackPath();
        EnsureSystemLogTable(dbPath);
        string good = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["@t"] = DateTimeOffset.UtcNow.ToString("O"),
            ["@l"] = "Information",
            ["@m"] = "imported before the garbage line",
        });
        File.WriteAllLines(fallbackPath, [good, "{not json"]);

        using SystemLogDbSink sink = new(dbPath, fallbackPath);
        sink.ReplayPendingFallbackFiles();

        Assert.True(File.Exists(fallbackPath + ".failed"), "the raw file must be preserved when a line cannot be parsed");
        Assert.False(File.Exists(fallbackPath));
        Assert.False(File.Exists(fallbackPath + ".replay"));
        await WaitForAsync(() => CountSystemLogs(dbPath, "imported before the garbage line") == 1, "the parseable event should still be imported");
    }

    [Fact]
    public async Task Replay_DoesNotDuplicateEvents_WhenRunTwice()
    {
        string dbPath = NewDatabasePath();
        string fallbackPath = NewFallbackPath();
        EnsureSystemLogTable(dbPath);
        File.WriteAllText(fallbackPath, JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["@t"] = DateTimeOffset.UtcNow.ToString("O"),
            ["@l"] = "Information",
            ["@m"] = "solo replayed event",
        }));

        using SystemLogDbSink sink = new(dbPath, fallbackPath);
        sink.ReplayPendingFallbackFiles();
        sink.ReplayPendingFallbackFiles();

        await WaitForAsync(() => CountSystemLogs(dbPath, "solo replayed event") == 1, "the event must be imported exactly once");
        Assert.Equal(1, CountSystemLogs(dbPath, "solo replayed event"));
    }

    [Fact]
    public void Replay_LeavesTheFallbackFilePending_WhenTheDatabaseIsUnavailable()
    {
        string fallbackPath = NewFallbackPath();
        string line = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["@t"] = DateTimeOffset.UtcNow.ToString("O"),
            ["@l"] = "Error",
            ["@m"] = "stranded while the database was down",
        });
        File.WriteAllText(fallbackPath, line);

        using SystemLogDbSink sink = new(UnusableDatabasePath(), fallbackPath);
        sink.ReplayPendingFallbackFiles();

        // The file is claimed as .replay and kept for the next sweep — never lost, never duplicated.
        Assert.True(File.Exists(fallbackPath + ".replay"));
        Assert.Equal(line, File.ReadAllLines(fallbackPath + ".replay").Single());
    }

    [Fact]
    public void Replay_Cadence_IsStartupDelayedThenPeriodic()
    {
        Assert.Equal(TimeSpan.FromMinutes(5), SystemLogDbSink.ReplayInitialDelay);
        Assert.Equal(TimeSpan.FromMinutes(15), SystemLogDbSink.ReplayInterval);
    }
}