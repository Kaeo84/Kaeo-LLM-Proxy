using Kaeo.LlmProxy.Core.Models;
using Kaeo.LlmProxy.Infrastructure;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Kaeo.LlmProxy.Tests.Schema;

/// <summary>
/// Whole-body log redaction used to default to on, so an operator who enabled request and response
/// capture still stored only a marker and reasonably concluded that capture was broken. Redaction is
/// opt-in now, and the startup migration flips the stored flags once so an upgraded database matches
/// what its settings say it does. These tests pin both halves: the flip happens, and it never happens
/// again on top of a choice the operator has since made.
/// </summary>
public sealed class BodyRedactionMigrationTests
{
    private static string NewDatabasePath() =>
        Path.Combine(Path.GetTempPath(), $"kaeo-redaction-{Guid.NewGuid():N}.db");

    private static AppDatabase OpenDatabase(string path) =>
        new(new LoggingSettings { ApplicationDatabasePath = path });

    [Fact]
    public void LegacyRedactionFlags_AreFlippedToOptInOnTheNextStart()
    {
        string path = NewDatabasePath();

        using (AppDatabase database = OpenDatabase(path))
            Assert.All(database.LoadModelMappings(), mapping => Assert.False(mapping.RedactRequestBodies));

        WriteRedactionFlags(path, redactRequest: true, redactResponse: true);

        // A database written by the previous release has no ledger at all, so the migration has not
        // run against it. Without this the first start would already have recorded it and the test
        // would be asserting the wrong thing.
        DropMigrationLedger(path);

        using (AppDatabase upgraded = OpenDatabase(path))
        {
            List<ModelMapping> mappings = [.. upgraded.LoadModelMappings()];
            Assert.NotEmpty(mappings);
            Assert.All(mappings, mapping => Assert.False(mapping.RedactRequestBodies));
            Assert.All(mappings, mapping => Assert.False(mapping.RedactResponseBodies));

            // The migration only un-masks whole bodies. Field-level masking of credentials and
            // known sensitive JSON fields is a separate switch and must stay as it was.
            Assert.All(mappings, mapping => Assert.True(mapping.RedactSensitiveJsonFields));
        }
    }

    [Fact]
    public void RedactionReEnabledAfterTheMigration_IsNotResurrectedOnALaterStart()
    {
        string path = NewDatabasePath();

        using (AppDatabase database = OpenDatabase(path))
            Assert.NotNull(database);

        // The operator deliberately turns body redaction back on after upgrading.
        WriteRedactionFlags(path, redactRequest: true, redactResponse: true);

        using (AppDatabase reopened = OpenDatabase(path))
        {
            Assert.All(
                reopened.LoadModelMappings(),
                mapping => Assert.True(mapping.RedactRequestBodies && mapping.RedactResponseBodies));
        }
    }

    [Fact]
    public void Migration_RunsOnceAcrossRepeatedStarts()
    {
        string path = NewDatabasePath();

        using (AppDatabase first = OpenDatabase(path))
            Assert.NotNull(first);
        Assert.Equal(1, CountLedgerRows(path));

        using (AppDatabase second = OpenDatabase(path))
            Assert.NotNull(second);
        using (AppDatabase third = OpenDatabase(path))
            Assert.NotNull(third);

        Assert.Equal(1, CountLedgerRows(path));
    }

    /// <summary>
    /// Writes the flags the way the previous release stored them, straight through SQL, so the test
    /// exercises exactly the state an upgraded database is in.
    /// </summary>
    private static void WriteRedactionFlags(string path, bool redactRequest, bool redactResponse)
    {
        using SqliteConnection connection = new($"Data Source={path}");
        connection.Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText =
            """
            UPDATE model_mappings
            SET redact_request_bodies = $request, redact_response_bodies = $response;
            """;
        command.Parameters.AddWithValue("$request", redactRequest ? 1 : 0);
        command.Parameters.AddWithValue("$response", redactResponse ? 1 : 0);
        Assert.True(command.ExecuteNonQuery() > 0);
    }

    private static int CountLedgerRows(string path)
    {
        using SqliteConnection connection = new($"Data Source={path}");
        connection.Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM schema_migrations WHERE id = $id;";
        command.Parameters.AddWithValue("$id", AppDatabase.BodyRedactionOptInMigrationId);
        return Convert.ToInt32(command.ExecuteScalar());
    }

    /// <summary>
    /// Removes the ledger the way an older build left it, i.e. not present. The baseline schema
    /// recreates it on the next open, so only the record of having migrated disappears.
    /// </summary>
    private static void DropMigrationLedger(string path)
    {
        using SqliteConnection connection = new($"Data Source={path}");
        connection.Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "DROP TABLE IF EXISTS schema_migrations;";
        command.ExecuteNonQuery();
    }
}
