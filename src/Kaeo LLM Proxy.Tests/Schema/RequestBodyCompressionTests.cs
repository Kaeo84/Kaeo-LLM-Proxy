using Kaeo.LlmProxy.Core.Models;
using Kaeo.LlmProxy.Infrastructure;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Kaeo.LlmProxy.Tests.Schema;

/// <summary>
/// Request bodies, upstream bodies, and header blocks dominate a request log row's size, so they
/// are stored gzipped and gunzipped only when the detail view loads that specific row. These tests
/// pin the storage format (BLOB values in the existing TEXT-declared columns), the transparent
/// read of plain-text values written before compression existed, the throttled background rewrite
/// of back-data, and the incremental auto-vacuum that keeps pruned pages from accumulating as
/// dead space.
/// </summary>
public sealed class RequestBodyCompressionTests
{
    private static string NewDatabasePath() =>
        Path.Combine(Path.GetTempPath(), $"kaeo-bodycomp-{Guid.NewGuid():N}.db");

    private static AppDatabase OpenDatabase(string path) =>
        new(new LoggingSettings { ApplicationDatabasePath = path });

    private static string LargeText(string tag)
    {
        string fragment = $"{{\"role\":\"user\",\"content\":\"{tag} payload segment with a repeated structure\"}}";
        return string.Join("\n", Enumerable.Repeat(fragment, 4_000));
    }

    [Fact]
    public void LargeBodies_AreStoredCompressed_AndRoundTripThroughLoadFullLogEntry()
    {
        string path = NewDatabasePath();
        DateTime timestamp = new(2026, 9, 22, 11, 42, 30, DateTimeKind.Local);

        using (AppDatabase database = OpenDatabase(path))
        {
            database.Insert(new RequestLog
            {
                Timestamp = timestamp,
                Method = "POST",
                OllamaPath = "/v1/chat/completions",
                StatusCode = 200,
                Status = RequestStatus.Success,
                RequestBody = LargeText("client"),
                UpstreamRequestBody = LargeText("upstream"),
                ResponseBody = LargeText("response"),
                UpstreamResponseBody = LargeText("upstream-response"),
                RequestHeaders = LargeText("request-headers"),
                ResponseHeaders = LargeText("response-headers"),
            });

            Assert.Equal("blob", ScalarText(path, "SELECT typeof(request_body) FROM requests"));
            Assert.Equal("blob", ScalarText(path, "SELECT typeof(upstream_request_body) FROM requests"));
            Assert.Equal("blob", ScalarText(path, "SELECT typeof(response_body) FROM requests"));
            Assert.Equal("blob", ScalarText(path, "SELECT typeof(upstream_response_body) FROM requests"));
            Assert.Equal("blob", ScalarText(path, "SELECT typeof(request_headers) FROM requests"));
            Assert.Equal("blob", ScalarText(path, "SELECT typeof(response_headers) FROM requests"));
        }

        using (AppDatabase reopened = OpenDatabase(path))
        {
            RequestLog? full = reopened.LoadFullLogEntry(timestamp);

            Assert.NotNull(full);
            Assert.Equal(LargeText("client"), full.RequestBody);
            Assert.Equal(LargeText("upstream"), full.UpstreamRequestBody);
            Assert.Equal(LargeText("response"), full.ResponseBody);
            Assert.Equal(LargeText("upstream-response"), full.UpstreamResponseBody);
            Assert.Equal(LargeText("request-headers"), full.RequestHeaders);
            Assert.Equal(LargeText("response-headers"), full.ResponseHeaders);
        }
    }

    [Fact]
    public void SmallBodies_StayPlainText_AndStillRoundTrip()
    {
        string path = NewDatabasePath();
        DateTime timestamp = new(2026, 9, 24, 8, 0, 0, DateTimeKind.Local);

        using (AppDatabase database = OpenDatabase(path))
        {
            database.Insert(new RequestLog
            {
                Timestamp = timestamp,
                Method = "POST",
                OllamaPath = "/v1/chat/completions",
                StatusCode = 200,
                Status = RequestStatus.Success,
                RequestBody = "{\"model\":\"mini\"}",
                RequestHeaders = "Content-Type: application/json",
            });

            // Below the threshold gzip overhead can exceed the savings, so small values stay text.
            Assert.Equal("text", ScalarText(path, "SELECT typeof(request_body) FROM requests"));
            Assert.Equal("text", ScalarText(path, "SELECT typeof(request_headers) FROM requests"));
        }

        using (AppDatabase reopened = OpenDatabase(path))
        {
            RequestLog? full = reopened.LoadFullLogEntry(timestamp);

            Assert.NotNull(full);
            Assert.Equal("{\"model\":\"mini\"}", full.RequestBody);
            Assert.Equal("Content-Type: application/json", full.RequestHeaders);
        }
    }

    [Fact]
    public async Task LegacyPlainTextRows_AreReadUnchanged()
    {
        string path = NewDatabasePath();
        DateTime timestamp = new(2026, 9, 25, 10, 30, 0, DateTimeKind.Local);
        string legacyBody = new('x', 4_000);

        using (AppDatabase database = OpenDatabase(path))
        {
            database.Insert(new RequestLog
            {
                Timestamp = timestamp,
                Method = "POST",
                OllamaPath = "/v1/chat/completions",
                StatusCode = 200,
                Status = RequestStatus.Success,
            });

            // Settle the fresh-database backfill pass first: it scans for a plain-text backlog and
            // marks the ledger, so the plain value injected below is left untouched by design.
            Assert.NotNull(database.BodyCompressionBackfillTask);
            #pragma warning disable VSTHRD003 // The backfill task is started by AppDatabase; xUnit tests run without a synchronization context, so the deadlock this guards against cannot occur.
            await database.BodyCompressionBackfillTask!;
            #pragma warning restore VSTHRD003
        }

        // Simulate a row written by a pre-compression binary while the ledger already marks the
        // migration applied: the value stays plain text at rest and must still read back verbatim.
        Execute(path, "UPDATE requests SET request_body = $body", "$body", legacyBody);

        using (AppDatabase reopened = OpenDatabase(path))
        {
            Assert.Equal("text", ScalarText(path, "SELECT typeof(request_body) FROM requests"));

            RequestLog? full = reopened.LoadFullLogEntry(timestamp);

            Assert.NotNull(full);
            Assert.Equal(legacyBody, full.RequestBody);
        }
    }

    [Fact]
    public async Task CompressionMigration_RewritesExistingPlainBodiesInBatches_AndRunsOnce()
    {
        string path = NewDatabasePath();
        DateTime timestamp = new(2026, 9, 27, 14, 45, 0, DateTimeKind.Local);
        string legacyBody = LargeText("legacy");
        const int rowCount = 25;

        using (AppDatabase database = OpenDatabase(path))
        {
            for (int i = 0; i < rowCount; i++)
            {
                database.Insert(new RequestLog
                {
                    Timestamp = timestamp.AddMinutes(i),
                    Method = "POST",
                    OllamaPath = "/v1/chat/completions",
                    StatusCode = 200,
                    Status = RequestStatus.Success,
                });
            }

            // Settle the fresh-database pass so its scan and ledger write cannot race the plain
            // value injected below or the ledger row dropped below.
            Assert.NotNull(database.BodyCompressionBackfillTask);
            #pragma warning disable VSTHRD003 // The backfill task is started by AppDatabase; xUnit tests run without a synchronization context, so the deadlock this guards against cannot occur.
            await database.BodyCompressionBackfillTask!;
            #pragma warning restore VSTHRD003
        }

        // A database written by the previous release: plain text at rest, no compression ledger.
        Execute(path, "UPDATE requests SET request_body = $body", "$body", legacyBody);
        DropMigrationLedgerRow(path, AppDatabase.RequestBodyCompressionMigrationId);

        using (AppDatabase upgraded = OpenDatabase(path))
        {
            // The rewrite runs as a throttled background task so startup is never delayed; the
            // tests await it rather than polling the database for the rewrite to appear.
            Assert.NotNull(upgraded.BodyCompressionBackfillTask);
            #pragma warning disable VSTHRD003 // The backfill task is started by AppDatabase; xUnit tests run without a synchronization context, so the deadlock this guards against cannot occur.
            await upgraded.BodyCompressionBackfillTask!;
            #pragma warning restore VSTHRD003
            Assert.Equal(rowCount, ScalarLong(path, "SELECT COUNT(*) FROM requests WHERE typeof(request_body) = 'blob'"));

            RequestLog? full = upgraded.LoadFullLogEntry(timestamp);

            Assert.NotNull(full);
            Assert.Equal(legacyBody, full.RequestBody);
        }

        // Reopening must not rewrite (or re-log) anything: the ledger marks it applied exactly once.
        using (AppDatabase reopened = OpenDatabase(path))
        {
            Assert.NotNull(reopened);
            Assert.Equal(1, ScalarLong(path,
                $"SELECT COUNT(*) FROM schema_migrations WHERE id = '{AppDatabase.RequestBodyCompressionMigrationId}'"));
            Assert.Equal("blob", ScalarText(path, "SELECT typeof(request_body) FROM requests"));
        }
    }

    [Fact]
    public async Task Backfill_OnAFreshDatabase_MarksTheLedgerWithoutRewritingAnything()
    {
        string path = NewDatabasePath();

        using (AppDatabase database = OpenDatabase(path))
        {
            // A fresh database has no plain-text backlog, but the ledger is only written after the
            // background pass confirms that, so the task still runs once and completes cleanly.
            Assert.NotNull(database.BodyCompressionBackfillTask);
            #pragma warning disable VSTHRD003 // The backfill task is started by AppDatabase; xUnit tests run without a synchronization context, so the deadlock this guards against cannot occur.
            await database.BodyCompressionBackfillTask!;
            #pragma warning restore VSTHRD003
        }

        Assert.Equal(1, ScalarLong(path,
            $"SELECT COUNT(*) FROM schema_migrations WHERE id = '{AppDatabase.RequestBodyCompressionMigrationId}'"));
    }

    [Fact]
    public async Task Backfill_DoesNotStartWhenTheLedgerIsAlreadyApplied()
    {
        string path = NewDatabasePath();

        using (AppDatabase first = OpenDatabase(path))
        {
            Assert.NotNull(first.BodyCompressionBackfillTask);
            #pragma warning disable VSTHRD003 // The backfill task is started by AppDatabase; xUnit tests run without a synchronization context, so the deadlock this guards against cannot occur.
            await first.BodyCompressionBackfillTask!;
            #pragma warning restore VSTHRD003
        }

        using AppDatabase reopened = OpenDatabase(path);

        Assert.Null(reopened.BodyCompressionBackfillTask);
    }

    [Fact]
    public async Task OpeningExistingDatabase_DoesNotRebuildItToChangeAutoVacuumMode()
    {
        string path = NewDatabasePath();
        using (SqliteConnection connection = new($"Data Source={path}"))
        {
            await connection.OpenAsync();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "PRAGMA auto_vacuum = NONE; CREATE TABLE preserved (value TEXT NOT NULL); INSERT INTO preserved VALUES ('keep');";
            await command.ExecuteNonQueryAsync();
        }

        using (AppDatabase database = OpenDatabase(path))
        {
            Assert.Equal(0, ScalarLong(path, "PRAGMA auto_vacuum"));
            Assert.Equal("keep", ScalarText(path, "SELECT value FROM preserved"));
            Assert.NotNull(database.BodyCompressionBackfillTask);
            #pragma warning disable VSTHRD003 // The backfill task is started by AppDatabase; xUnit tests run without a synchronization context, so the deadlock this guards against cannot occur.
            await database.BodyCompressionBackfillTask!;
            #pragma warning restore VSTHRD003
        }
    }

    [Fact]
    public void AutoVacuum_IsEnabled_AndReclaimsPagesAfterRetentionPrune()
    {
        string path = NewDatabasePath();

        using (AppDatabase database = OpenDatabase(path))
        {
            // 0 = NONE, 1 = FULL, 2 = INCREMENTAL.
            Assert.Equal(2, ScalarLong(path, "PRAGMA auto_vacuum"));

            DateTime timestamp = new(2026, 9, 26, 9, 0, 0, DateTimeKind.Local);
            for (int i = 0; i < 20; i++)
            {
                database.Insert(new RequestLog
                {
                    Timestamp = timestamp.AddMinutes(i),
                    Method = "POST",
                    OllamaPath = "/v1/chat/completions",
                    StatusCode = 200,
                    Status = RequestStatus.Success,
                    RequestBody = LargeText($"row-{i}"),
                    ResponseBody = LargeText($"response-{i}"),
                });
            }

            long beforePrune = ScalarLong(path, "PRAGMA page_count");

            int pruned = database.DeleteOlderThan(timestamp.AddHours(2));

            Assert.Equal(20, pruned);

            // The prune's built-in incremental vacuum must hand the freed pages back to the OS
            // instead of leaving them on the freelist inside a file that never shrinks.
            long afterPrune = ScalarLong(path, "PRAGMA page_count");
            Assert.True(afterPrune < beforePrune,
                $"Expected page_count to shrink after prune+vacuum (before={beforePrune}, after={afterPrune}).");
        }
    }

    private static string ScalarText(string path, string sql)
    {
        using SqliteConnection connection = new($"Data Source={path}");
        connection.Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar()?.ToString() ?? string.Empty;
    }

    private static long ScalarLong(string path, string sql)
    {
        using SqliteConnection connection = new($"Data Source={path}");
        connection.Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        return (long)command.ExecuteScalar()!;
    }

    private static void Execute(string path, string sql, string parameterName, object? parameterValue)
    {
        using SqliteConnection connection = new($"Data Source={path}");
        connection.Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue(parameterName, parameterValue ?? DBNull.Value);
        command.ExecuteNonQuery();
    }

    private static void DropMigrationLedgerRow(string path, string migrationId) =>
        Execute(path, "DELETE FROM schema_migrations WHERE id = $id", "$id", migrationId);
}