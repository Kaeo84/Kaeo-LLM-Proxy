using Kaeo.LlmProxy.Core.Models;
using Kaeo.LlmProxy.Infrastructure;
using Kaeo.LlmProxy.Services;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Kaeo.LlmProxy.Tests;

/// <summary>
/// Pins the application schema baseline. The schema is no longer built up by incremental
/// migrations: a single baseline DDL creates the complete current schema, and every statement in it
/// is <c>IF NOT EXISTS</c> so opening an existing database leaves its data alone.
/// </summary>
/// <remarks>
/// These tests exist because the baseline is now the only schema authority. Anything reached solely
/// through a migration would be invisible, and a column that a reader needs but the baseline omits
/// would only surface at runtime as "no such column". The round-trip tests therefore cover every
/// setting the runtime reader consumes, which is what makes an ordinal shift or a missing column a
/// test failure rather than a launch-time crash.
/// </remarks>
public class AppDatabaseSchemaTests
{
    /// <summary>
    /// Randomized per test so runs never contend over a file. Databases are intentionally left in
    /// the temp directory rather than deleted, so a failed run can still be inspected.
    /// </summary>
    private static string NewDatabasePath() =>
        Path.Combine(Path.GetTempPath(), $"kaeo-schema-{Guid.NewGuid():N}.db");

    private static AppDatabase OpenDatabase(string path) =>
        new(new LoggingSettings { ApplicationDatabasePath = path });

    private static List<string> ReadColumnNames(string path, string table)
    {
        using SqliteConnection connection = new($"Data Source={path}");
        connection.Open();

        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info({table});";

        List<string> columns = [];
        using SqliteDataReader reader = command.ExecuteReader();
        while (reader.Read())
            columns.Add(reader.GetString(1));

        return columns;
    }

    // ── The baseline creates the complete schema ──────────────────────────

    [Fact]
    public void FreshDatabaseCreatesEveryTable()
    {
        string path = NewDatabasePath();

        using AppDatabase database = OpenDatabase(path);

        using SqliteConnection connection = new($"Data Source={path}");
        connection.Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table';";

        List<string> tables = [];
        using SqliteDataReader reader = command.ExecuteReader();
        while (reader.Read())
            tables.Add(reader.GetString(0));

        foreach (string expected in new[]
        {
            "exceptions", "requests", "mcp_requests", "non_proxied_requests",
            "model_mappings", "stored_prompts", "credentials", "sse_keep_alive",
            "runtime_settings", "module_registry", "mcp_server_settings", "system_logs",
        })
        {
            Assert.Contains(expected, tables);
        }
    }

    [Fact]
    public void RuntimeSettingsBaselineCarriesEveryColumnTheReaderConsumes()
    {
        // The regression this guards: enable_copilot_compaction_routing was added to the SELECT, the
        // INSERT and a migration but was omitted from the baseline CREATE TABLE, so a brand-new
        // database failed at LoadRuntimeSettings with "no such column".
        string path = NewDatabasePath();

        using AppDatabase database = OpenDatabase(path);
        List<string> columns = ReadColumnNames(path, "runtime_settings");

        Assert.Contains("enable_copilot_compaction_routing", columns);
        Assert.Contains("copilot_compaction_model_name", columns);
        Assert.Contains("collect_non_proxied_categories", columns);
        Assert.Contains("enable_ir_translation", columns);
        Assert.Contains("compaction_fallback_context_tokens", columns);
        Assert.Contains("allow_multiple_instances_v2", columns);
        Assert.Contains("enable_model_auto_discovery", columns);
        Assert.Contains("model_auto_discovery_interval_seconds", columns);
        Assert.Contains("model_auto_discovery_offline_minutes", columns);
        Assert.Contains("enable_include_usage", columns);
        Assert.Contains("module_directory", columns);
    }

    [Fact]
    public void ModuleDirectorySurvivesASaveAndReload()
    {
        string path = NewDatabasePath();

        using (AppDatabase setup = OpenDatabase(path))
        {
            setup.SaveRuntimeSettings(new RuntimeSettings
            {
                DebugMode = true,
                ModuleDirectory = @"D:\modules",
            });
        }

        using AppDatabase database = OpenDatabase(path);
        RuntimeSettings reloaded = database.LoadRuntimeSettings();

        Assert.Equal(@"D:\modules", reloaded.ModuleDirectory);

        AppSettings app = new();
        app.ApplyRuntimeSettings(reloaded);
        Assert.Equal(@"D:\modules", app.ModuleDirectory);

        // Null is a real value here: it means folder scanning is off and must not read back as an
        // empty string, which the GUI would render as a configured but blank path.
        database.SaveRuntimeSettings(new RuntimeSettings { DebugMode = true });
        Assert.Null(database.LoadRuntimeSettings().ModuleDirectory);
    }

    [Fact]
    public void RequestTablesBaselineCarryUserIdForUsageAttribution()
    {
        string path = NewDatabasePath();

        using AppDatabase database = OpenDatabase(path);

        foreach (string table in new[] { "requests", "mcp_requests", "non_proxied_requests" })
            Assert.Contains("user_id", ReadColumnNames(path, table));
    }

    [Fact]
    public void UsageCoveringIndex_IsCreatedOnFreshAndLegacyDatabases()
    {
        // The Usage aggregate reads the request range straight out of this index; if it is ever
        // dropped from the startup path the report still works, just by scanning the whole table.
        string fresh = NewDatabasePath();
        using (AppDatabase database = OpenDatabase(fresh)) { }
        Assert.Contains("idx_requests_usage", ReadIndexNames(fresh, "requests"));

        // A database written before user_id existed must still end up with the index: it is built
        // after column reconciliation, not with the baseline DDL that runs before it.
        string legacy = NewDatabasePath();
        using (AppDatabase database = OpenDatabase(legacy)) { }
        using (SqliteConnection connection = new($"Data Source={legacy}"))
        {
            connection.Open();
            using SqliteCommand drop = connection.CreateCommand();
            drop.CommandText = "DROP INDEX IF EXISTS idx_requests_usage; ALTER TABLE requests DROP COLUMN user_id;";
            drop.ExecuteNonQuery();
        }
        Assert.DoesNotContain("user_id", ReadColumnNames(legacy, "requests"));

        using (AppDatabase upgraded = OpenDatabase(legacy)) { }
        Assert.Contains("user_id", ReadColumnNames(legacy, "requests"));
        Assert.Contains("idx_requests_usage", ReadIndexNames(legacy, "requests"));
    }

    private static List<string> ReadIndexNames(string path, string table)
    {
        using SqliteConnection connection = new($"Data Source={path}");
        connection.Open();

        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'index' AND tbl_name = $table;";
        command.Parameters.AddWithValue("$table", table);

        List<string> indexes = [];
        using SqliteDataReader reader = command.ExecuteReader();
        while (reader.Read())
            indexes.Add(reader.GetString(0));

        return indexes;
    }

    [Fact]
    public void RequestTables_LegacyWithoutUserId_AreReconciledOnOpen()
    {
        string path = NewDatabasePath();

        using (AppDatabase setup = OpenDatabase(path))
        {
            setup.Insert(new RequestLog { Model = "legacy", PromptTokens = 5, CompletionTokens = 2, TotalTokens = 7 });
        }

        using (SqliteConnection connection = new($"Data Source={path}"))
        {
            connection.Open();
            // A database from before API-key attribution has neither the column nor any index that
            // names it, so the usage covering index goes first — SQLite refuses to drop a column an
            // index still references.
            using (SqliteCommand dropIndex = connection.CreateCommand())
            {
                dropIndex.CommandText = "DROP INDEX IF EXISTS idx_requests_usage;";
                dropIndex.ExecuteNonQuery();
            }
            foreach (string table in new[] { "requests", "mcp_requests", "non_proxied_requests" })
            {
                using SqliteCommand command = connection.CreateCommand();
                command.CommandText = $"ALTER TABLE {table} DROP COLUMN user_id;";
                command.ExecuteNonQuery();
            }
        }

        using AppDatabase database = OpenDatabase(path);
        foreach (string table in new[] { "requests", "mcp_requests", "non_proxied_requests" })
            Assert.Contains("user_id", ReadColumnNames(path, table));

        // Pre-attribution rows survive the upgrade and read back unattributed.
        RequestLog legacy = database.LoadRecent(1).Single();
        Assert.Null(legacy.UserId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AllowMultipleInstancesSurvivesASaveAndReload(bool allowed)
    {
        string path = NewDatabasePath();

        using (AppDatabase setup = OpenDatabase(path))
        {
            setup.SaveRuntimeSettings(new RuntimeSettings
            {
                DebugMode = true,
                AllowMultipleInstances = allowed,
            });
        }

        using AppDatabase database = OpenDatabase(path);
        RuntimeSettings reloaded = database.LoadRuntimeSettings();

        Assert.Equal(allowed, reloaded.AllowMultipleInstances);
        Assert.True(reloaded.DebugMode);

        AppSettings app = new();
        app.ApplyRuntimeSettings(reloaded);
        Assert.Equal(allowed, app.AllowMultipleInstances);
    }

    [Fact]
    public void AllowMultipleInstances_LegacyRowWithoutV2Value_ReadsAsNewDefault()
    {
        // Rows written before the v2 column existed only ever hold the old unreachable default
        // (the setting was checked before the database loaded), so NULL must read as the new
        // default of true rather than resurrecting the stale legacy value.
        string path = NewDatabasePath();

        using (AppDatabase setup = OpenDatabase(path))
        {
            setup.SaveRuntimeSettings(new RuntimeSettings { AllowMultipleInstances = false });
        }

        using (SqliteConnection connection = new($"Data Source={path}"))
        {
            connection.Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "UPDATE runtime_settings SET allow_multiple_instances_v2 = NULL;";
            command.ExecuteNonQuery();
        }

        using AppDatabase database = OpenDatabase(path);
        Assert.True(database.LoadRuntimeSettings().AllowMultipleInstances);
    }

    [Fact]
    public void ModelMappingsBaselineCarriesEveryColumnTheReaderConsumes()
    {
        string path = NewDatabasePath();

        using AppDatabase database = OpenDatabase(path);
        List<string> columns = ReadColumnNames(path, "model_mappings");

        Assert.Contains("hidden", columns);
        Assert.Contains("context_summarize_model_name", columns);
        Assert.Contains("context_summarize_model_id", columns);
        Assert.Contains("enable_copilot_compatibility", columns);
        Assert.Contains("auto_managed", columns);
        Assert.Contains("auto_missing_since_utc", columns);
        Assert.Contains("auto_disabled_utc", columns);
        Assert.Contains("auto_disabled_reason", columns);
    }

    [Fact]
    public void ModelMappingsBaselineDropsTheRetiredColumns()
    {
        // These are gone from the schema entirely: supports_reasoning_effort and adaptive_thinking
        // were never read by anything, and copilot_compatible_compaction was retired when Copilot
        // compaction became an installation-wide setting.
        string path = NewDatabasePath();

        using AppDatabase database = OpenDatabase(path);
        List<string> columns = ReadColumnNames(path, "model_mappings");

        Assert.DoesNotContain("copilot_compatible_compaction", columns);
        Assert.DoesNotContain("supports_reasoning_effort", columns);
        Assert.DoesNotContain("adaptive_thinking", columns);
    }

    // ── Settings survive a save and reload ────────────────────────────────

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CopilotCompactionRoutingSurvivesASaveAndReload(bool enabled)
    {
        string path = NewDatabasePath();

        using (AppDatabase setup = OpenDatabase(path))
        {
            setup.SaveRuntimeSettings(new RuntimeSettings
            {
                CopilotCompactionModelName = "global-compact",
                EnableCopilotCompactionRouting = enabled,
            });
        }

        using AppDatabase database = OpenDatabase(path);
        RuntimeSettings reloaded = database.LoadRuntimeSettings();

        Assert.Equal(enabled, reloaded.EnableCopilotCompactionRouting);
        Assert.Equal("global-compact", reloaded.CopilotCompactionModelName);

        // Reload through the settings facade too, since that is the hop the proxy actually reads.
        AppSettings app = new();
        app.ApplyRuntimeSettings(reloaded);

        Assert.Equal(enabled, app.EnableCopilotCompactionRouting);
        Assert.Equal("global-compact", app.CopilotCompactionModelName);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void IrTranslationSurvivesASaveAndReload(bool enabled)
    {
        string path = NewDatabasePath();

        using (AppDatabase setup = OpenDatabase(path))
        {
            setup.SaveRuntimeSettings(new RuntimeSettings
            {
                DebugMode = true,
                SseKeepAliveIntervalSeconds = 45,
                HeartbeatIntervalSeconds = 333,
                CompactionFallbackContextTokens = 4096,
                EnableIrTranslation = enabled,
            });
        }

        using AppDatabase database = OpenDatabase(path);
        RuntimeSettings reloaded = database.LoadRuntimeSettings();

        Assert.Equal(enabled, reloaded.EnableIrTranslation);

        // The neighbours must read correctly too, which is what catches an ordinal shift.
        Assert.True(reloaded.DebugMode);
        Assert.Equal(45, reloaded.SseKeepAliveIntervalSeconds);
        Assert.Equal(333, reloaded.HeartbeatIntervalSeconds);
        Assert.Equal(4096, reloaded.CompactionFallbackContextTokens);

        AppSettings app = new();
        app.ApplyRuntimeSettings(reloaded);
        Assert.Equal(enabled, app.UseIrTranslation);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EnableIncludeUsageSurvivesASaveAndReload(bool enabled)
    {
        string path = NewDatabasePath();

        using (AppDatabase setup = OpenDatabase(path))
        {
            setup.SaveRuntimeSettings(new RuntimeSettings { EnableIncludeUsage = enabled });
        }

        using AppDatabase database = OpenDatabase(path);
        RuntimeSettings reloaded = database.LoadRuntimeSettings();
        Assert.Equal(enabled, reloaded.EnableIncludeUsage);

        AppSettings app = new();
        app.ApplyRuntimeSettings(reloaded);
        Assert.Equal(enabled, app.EnableIncludeUsage);
    }

    [Fact]
    public void ModelMappingSurfaceSurvivesASaveAndReload()
    {
        string path = NewDatabasePath();

        ModelMapping mapping = new()
        {
            ProxyName = "main",
            ModelName = "main-upstream",
            UpstreamUrl = "http://localhost:8080",
            Hidden = true,
            ContextWindowTokens = 65536,
            AutoCompactPaths = AutoCompactPaths.ProxyOnly,
            RedirectManualCompaction = true,
            ContextSummarizeModelName = "compactor",
            ContextSummarizeModelId = 42,
            ProactiveOverflowPercent = 85,
            ProactiveOverflowTokens = 12000,
            EnableCopilotCompatibility = false,
            EnableIncludeUsage = true,
            UpstreamConnectRetries = 4,
            UpstreamConnectRetryBackoffMs = 250,
        };
        mapping.EnsureId();

        using (AppDatabase setup = OpenDatabase(path))
            setup.SaveModelMappings([mapping]);

        using AppDatabase database = OpenDatabase(path);
        IReadOnlyList<ModelMapping> loaded = database.LoadModelMappings();

        ModelMapping reloaded = Assert.Single(loaded);
        Assert.Equal("main", reloaded.ProxyName);
        Assert.True(reloaded.Hidden);
        Assert.Equal(65536, reloaded.ContextWindowTokens);
        Assert.Equal(AutoCompactPaths.ProxyOnly, reloaded.AutoCompactPaths);
        Assert.True(reloaded.RedirectManualCompaction);
        Assert.Equal("compactor", reloaded.ContextSummarizeModelName);
        Assert.Equal(42, reloaded.ContextSummarizeModelId);
        Assert.Equal(85, reloaded.ProactiveOverflowPercent);
        Assert.Equal(12000, reloaded.ProactiveOverflowTokens);
        Assert.False(reloaded.EnableCopilotCompatibility);
        Assert.True(reloaded.EnableIncludeUsage);
        Assert.Equal(4, reloaded.UpstreamConnectRetries);
        Assert.Equal(250, reloaded.UpstreamConnectRetryBackoffMs);
    }

    [Fact]
    public void ModelAutoDiscoverySurfaceSurvivesASaveAndReload()
    {
        string path = NewDatabasePath();
        DateTime missingSince = new(2026, 4, 2, 8, 30, 0, DateTimeKind.Utc);

        ModelMapping mapping = new()
        {
            ProxyName = "qwen3",
            ModelName = "qwen3",
            UpstreamUrl = "http://localhost:1234",
            AutoManaged = true,
            AutoMissingSinceUtc = missingSince,
            AutoDisabledUtc = missingSince.AddMinutes(10),
            AutoDisabledReason = "Not present in the upstream model list.",
            IsEnabled = false,
        };
        mapping.EnsureId();

        using (AppDatabase setup = OpenDatabase(path))
        {
            setup.SaveModelMappings([mapping]);
            setup.SaveRuntimeSettings(new RuntimeSettings
            {
                EnableModelAutoDiscovery = false,
                ModelAutoDiscoveryIntervalSeconds = 120,
                ModelAutoDiscoveryOfflineMinutes = 45,
            });
        }

        using AppDatabase database = OpenDatabase(path);
        ModelMapping reloaded = Assert.Single(database.LoadModelMappings());
        Assert.True(reloaded.AutoManaged);
        Assert.Equal(missingSince, reloaded.AutoMissingSinceUtc);
        Assert.Equal(missingSince.AddMinutes(10), reloaded.AutoDisabledUtc);
        Assert.Equal("Not present in the upstream model list.", reloaded.AutoDisabledReason);
        Assert.False(reloaded.IsEnabled);

        RuntimeSettings runtime = database.LoadRuntimeSettings();
        Assert.False(runtime.EnableModelAutoDiscovery);
        Assert.Equal(120, runtime.ModelAutoDiscoveryIntervalSeconds);
        Assert.Equal(45, runtime.ModelAutoDiscoveryOfflineMinutes);

        AppSettings app = new();
        app.ApplyRuntimeSettings(runtime);
        Assert.False(app.EnableModelAutoDiscovery);
        Assert.Equal(120, app.ModelAutoDiscoveryIntervalSeconds);
        Assert.Equal(45, app.ModelAutoDiscoveryOfflineMinutes);
    }

    [Fact]
    public void ReopeningAPopulatedDatabasePreservesItsRows()
    {
        // Every baseline statement is IF NOT EXISTS, so reopening must never recreate or clear a
        // table. A mapping that survived two opens proves the DDL is genuinely additive.
        string path = NewDatabasePath();

        ModelMapping mapping = new()
        {
            ProxyName = "persisted",
            ModelName = "persisted-upstream",
            UpstreamUrl = "http://localhost:8080",
        };
        mapping.EnsureId();

        using (AppDatabase first = OpenDatabase(path))
            first.SaveModelMappings([mapping]);

        using (AppDatabase second = OpenDatabase(path))
            Assert.Single(second.LoadModelMappings());

        using AppDatabase third = OpenDatabase(path);
        ModelMapping reloaded = Assert.Single(third.LoadModelMappings());
        Assert.Equal("persisted", reloaded.ProxyName);
    }

    // ── A table that predates a column is brought up to the baseline ──────

        [Fact]
        public void ATableMissingBaselineColumnsGainsThemOnOpen()
        {
            // The reported crash: a database whose runtime_settings ended before
            // copilot_compaction_model_name made LoadRuntimeSettings throw "no such column", because
            // CREATE TABLE IF NOT EXISTS never revisits an existing table. Reconciliation must add the
            // missing columns rather than leaving the file unusable.
            string path = NewDatabasePath();

            using (SqliteConnection connection = new($"Data Source={path}"))
            {
                connection.Open();
                using SqliteCommand create = connection.CreateCommand();
                create.CommandText =
                    """
                    CREATE TABLE runtime_settings (
                        id TEXT PRIMARY KEY,
                        auto_start_proxy INTEGER NOT NULL,
                        enable_ir_translation INTEGER NOT NULL DEFAULT 0
                    );
                    INSERT INTO runtime_settings (id, auto_start_proxy, enable_ir_translation) VALUES ('current', 1, 1);
                    """;
                create.ExecuteNonQuery();
            }

            using AppDatabase database = OpenDatabase(path);

            List<string> columns = ReadColumnNames(path, "runtime_settings");
            Assert.Contains("enable_copilot_compaction_routing", columns);
            Assert.Contains("copilot_compaction_model_name", columns);

            // And the reader that used to throw now succeeds, preserving the value it did have.
            RuntimeSettings loaded = database.LoadRuntimeSettings();
            Assert.True(loaded.EnableIrTranslation);
        }

        [Fact]
        public void ReconciliationAddsOnlyMissingColumnsAndPreservesRows()
        {
            string path = NewDatabasePath();

            using (SqliteConnection connection = new($"Data Source={path}"))
            {
                connection.Open();
                using SqliteCommand create = connection.CreateCommand();
                create.CommandText =
                    """
                    CREATE TABLE model_mappings (
                        id INTEGER NOT NULL DEFAULT 0,
                        proxy_name TEXT PRIMARY KEY,
                        is_enabled INTEGER NOT NULL,
                        model_name TEXT NOT NULL
                    );
                    INSERT INTO model_mappings (id, proxy_name, is_enabled, model_name) VALUES (7, 'keepme', 1, 'kept-upstream');
                    """;
                create.ExecuteNonQuery();
            }

            using AppDatabase database = OpenDatabase(path);

            ModelMapping reloaded = Assert.Single(database.LoadModelMappings());
            Assert.Equal("keepme", reloaded.ProxyName);
            Assert.Equal("kept-upstream", reloaded.ModelName);
            Assert.Equal(7, reloaded.Id);
        }

        [Fact]
        public void ReconciliationIsIdempotentAcrossReopens()
        {
            string path = NewDatabasePath();

            // Open twice so the second pass sees a table already at the baseline.
            using (AppDatabase first = OpenDatabase(path))
                Assert.NotEmpty(ReadColumnNames(path, "runtime_settings"));

            using AppDatabase second = OpenDatabase(path);
                    RuntimeSettings loaded = second.LoadRuntimeSettings();

                    Assert.True(loaded.EnableCopilotCompactionRouting);
                }

    [Fact]
    public void ProxyApiKeys_LegacyTableWithoutKeySecret_IsReconciledOnOpen()
    {
        // Keys created before reveal/regenerate existed have a hash and prefix only. Opening such a
        // database must add key_secret (so new writes work) and read the old rows back as
        // unrevealable rather than throwing "no such column".
        string path = NewDatabasePath();

        using (SqliteConnection connection = new($"Data Source={path}"))
        {
            connection.Open();
            using SqliteCommand create = connection.CreateCommand();
            create.CommandText =
                """
                CREATE TABLE proxy_api_keys (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    user_id INTEGER NOT NULL,
                    label TEXT NOT NULL DEFAULT '',
                    key_hash TEXT NOT NULL UNIQUE,
                    key_prefix TEXT NOT NULL DEFAULT '',
                    created_utc TEXT NOT NULL,
                    last_used_utc TEXT NULL,
                    allowed_models TEXT NOT NULL DEFAULT '[]',
                    mcp_access INTEGER NOT NULL DEFAULT 0
                );
                INSERT INTO proxy_api_keys (user_id, label, key_hash, key_prefix, created_utc)
                VALUES (1, 'legacy', 'deadbeef', 'kaeo-legacy01', '2026-01-01T00:00:00.0000000Z');
                """;
            create.ExecuteNonQuery();
        }

        using AppDatabase database = OpenDatabase(path);

        Assert.Contains("key_secret", ReadColumnNames(path, "proxy_api_keys"));
        Assert.Contains("expires_utc", ReadColumnNames(path, "proxy_api_keys"));
        ProxyApiKey key = Assert.Single(database.LoadProxyApiKeys());
        Assert.Equal("legacy", key.Label);
        Assert.Null(key.KeySecret);
        Assert.Null(key.ExpiresUtc);

        ProxyAccessService access = new(database);
        Assert.Null(access.RevealKey(key));

        // Regenerating the legacy row stores recoverable material in the reconciled column.
        (string plainText, string hash, string prefix, string? secret) = access.GenerateKeyMaterial();
        database.UpdateProxyApiKeyMaterial(key.Id, hash, prefix, secret, DateTime.UtcNow);

        ProxyApiKey reloaded = Assert.Single(database.LoadProxyApiKeys());
        Assert.Equal(plainText, access.RevealKey(reloaded));
    }

    [Fact]
    public void ProxyApiKeys_ExpiresUtc_IsInTheBaseline_AndRoundTripsBetweenNullAndAValue()
    {
        string path = NewDatabasePath();
        using AppDatabase database = OpenDatabase(path);

        // The reader consumes expires_utc by ordinal, so a baseline that omits it would only show up
        // at runtime as "no such column". Pin both the column and its null handling here instead.
        Assert.Contains("expires_utc", ReadColumnNames(path, "proxy_api_keys"));

        ProxyUser user = new()
        {
            Name = "Ada",
            Email = "ada@example.com",
            CreatedUtc = new DateTime(2026, 3, 4, 5, 6, 7, DateTimeKind.Utc),
            IsEnabled = true,
            DashboardRole = "readOnly",
        };
        database.InsertProxyUser(user);

        DateTime expiry = new(2031, 8, 9, 10, 11, 12, DateTimeKind.Utc);
        database.InsertProxyApiKey(new ProxyApiKey
        {
            UserId = user.Id,
            Label = "limited",
            KeyHash = "hash-limited",
            KeyPrefix = "kaeo-limited01",
            CreatedUtc = new DateTime(2026, 3, 4, 5, 6, 7, DateTimeKind.Utc),
            ExpiresUtc = expiry,
        });
        database.InsertProxyApiKey(new ProxyApiKey
        {
            UserId = user.Id,
            Label = "unlimited",
            KeyHash = "hash-unlimited",
            KeyPrefix = "kaeo-unlimited01",
            CreatedUtc = new DateTime(2026, 3, 4, 5, 6, 7, DateTimeKind.Utc),
        });

        IReadOnlyList<ProxyApiKey> keys = database.LoadProxyApiKeys();
        Assert.Equal(2, keys.Count);
        Assert.Equal(expiry, Assert.Single(keys, k => k.Label == "limited").ExpiresUtc);
        Assert.Null(Assert.Single(keys, k => k.Label == "unlimited").ExpiresUtc);

        // Reopening the same file must not disturb the stored lifetime.
        database.Dispose();
        using AppDatabase reopened = OpenDatabase(path);
        Assert.Equal(expiry, Assert.Single(reopened.LoadProxyApiKeys(), k => k.Label == "limited").ExpiresUtc);
    }
}
