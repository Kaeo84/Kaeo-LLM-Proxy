using Kaeo.LlmProxy.Core.Modules;
using System.Data.Common;

namespace Kaeo.LlmProxy.Module.CodeVector;

internal sealed class CodeVectorRepository
{
    private readonly IModuleDatabase _db;
    public CodeVectorRepository(IModuleDatabase db) { _db = db ?? throw new ArgumentNullException(nameof(db)); }

    public CodeVectorSettings LoadSettings()
    {
        var s = new CodeVectorSettings();
        var rows = _db.Query("SELECT key, value FROM mcp_codevector_settings",
            r => (Key: r.GetString(0), Value: r.GetString(1)));
        foreach (var (k, v) in rows)
        {
            switch (k)
            {
                case "backend_type": if (Enum.TryParse<BackendType>(v, true, out var bt)) s.BackendType = bt; break;
                case "remote_url": s.RemoteUrl = v; break;
                case "remote_model": s.RemoteModel = v; break;
                case "remote_credential": s.RemoteCredentialName = v; break;
                case "remote_timeout": if (int.TryParse(v, out var rt)) s.RemoteTimeoutSeconds = rt; break;
                case "onnx_folder": s.OnnxModelFolder = v; break;
                case "onnx_max_seq": if (int.TryParse(v, out var ms)) s.OnnxMaxSequenceLength = ms; break;
                case "onnx_threads": if (int.TryParse(v, out var mt)) s.OnnxMaxThreads = mt; break;
                case "chunk_lines": if (int.TryParse(v, out var cl)) s.ChunkLines = cl; break;
                case "chunk_overlap": if (int.TryParse(v, out var co)) s.ChunkOverlapLines = co; break;
                case "max_file_kb": if (int.TryParse(v, out var mf)) s.MaxFileSizeKb = mf; break;
                case "default_top_k": if (int.TryParse(v, out var tk)) s.DefaultTopK = tk; break;
                case "default_collection": s.DefaultCollection = v; break;
                case "search_enabled": s.SearchEnabled = v == "1"; break;
                case "index_enabled": s.IndexEnabled = v == "1"; break;
                case "sync_enabled": s.SyncRepoEnabled = v == "1"; break;
                case "status_enabled": s.StatusEnabled = v == "1"; break;
                case "remove_enabled": s.RemoveEnabled = v == "1"; break;
                case "reindex_enabled": s.ReindexEnabled = v == "1"; break;
                case "sync_interval": if (int.TryParse(v, out var si)) s.GitSyncIntervalMinutes = si; break;
                case "log_level": if (Enum.TryParse<CodeVectorMcpLogLevel>(v, true, out var ll)) s.McpLogLevel = ll; break;
                case "remote_parallelism": if (int.TryParse(v, out var rp)) s.RemoteParallelism = rp; break;
                case "vector_database_path": s.VectorDatabasePath = v; break;
            }
        }
        return s;
    }

    public void SaveSetting(string key, string value)
    {
        _db.Execute("INSERT INTO mcp_codevector_settings (key, value) VALUES ($key, $value) ON CONFLICT(key) DO UPDATE SET value = excluded.value",
            cmd => { AddParam(cmd, "$key", key); AddParam(cmd, "$value", value); });
    }

    /// <summary>
    /// The full settings object as key/value rows. Shared by the WinForms config page (diff save)
    /// and the JSON settings surface so the two editors cannot drift apart.
    /// </summary>
    public static Dictionary<string, string> SettingsToValues(CodeVectorSettings s) => new()
    {
        ["backend_type"] = s.BackendType.ToString(),
        ["remote_url"] = s.RemoteUrl,
        ["remote_model"] = s.RemoteModel,
        ["remote_credential"] = s.RemoteCredentialName,
        ["remote_timeout"] = s.RemoteTimeoutSeconds.ToString(),
        ["remote_parallelism"] = s.RemoteParallelism.ToString(),
        ["onnx_folder"] = s.OnnxModelFolder,
        ["onnx_max_seq"] = s.OnnxMaxSequenceLength.ToString(),
        ["onnx_threads"] = s.OnnxMaxThreads.ToString(),
        ["chunk_lines"] = s.ChunkLines.ToString(),
        ["chunk_overlap"] = s.ChunkOverlapLines.ToString(),
        ["max_file_kb"] = s.MaxFileSizeKb.ToString(),
        ["default_top_k"] = s.DefaultTopK.ToString(),
        ["default_collection"] = s.DefaultCollection,
        ["sync_interval"] = s.GitSyncIntervalMinutes.ToString(),
        ["log_level"] = s.McpLogLevel.ToString(),
        ["search_enabled"] = s.SearchEnabled ? "1" : "0",
        ["index_enabled"] = s.IndexEnabled ? "1" : "0",
        ["sync_enabled"] = s.SyncRepoEnabled ? "1" : "0",
        ["status_enabled"] = s.StatusEnabled ? "1" : "0",
        ["remove_enabled"] = s.RemoveEnabled ? "1" : "0",
        ["reindex_enabled"] = s.ReindexEnabled ? "1" : "0",
        ["vector_database_path"] = s.VectorDatabasePath,
    };

    /// <summary>
    /// Writes every settings key in one transaction so a failure or a concurrent writer cannot
    /// leave a partially updated configuration (same policy as the other modules' settings saves).
    /// </summary>
    public void SaveSettings(CodeVectorSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _db.ExecuteInTransaction((connection, transaction) =>
        {
            foreach (var (key, value) in SettingsToValues(settings))
            {
                using DbCommand command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = "INSERT INTO mcp_codevector_settings (key, value) VALUES ($key, $value) ON CONFLICT(key) DO UPDATE SET value = excluded.value";
                AddParam(command, "$key", key);
                AddParam(command, "$value", value);
                command.ExecuteNonQuery();
            }
        });
    }

    private const string MirrorSelectColumns = "SELECT id, collection_name, remote_url, branch, credential_name, mirror_path, path_prefix, source_kind, source_path, last_sync_utc, last_sync_status FROM mcp_codevector_repos";

    private static MirrorRegistration ReadMirror(DbDataReader r) => new()
    {
        Id = r.GetInt32(0),
        CollectionName = r.GetString(1),
        RemoteUrl = r.GetString(2),
        Branch = r.GetString(3),
        CredentialName = r.IsDBNull(4) ? null : r.GetString(4),
        MirrorPath = r.IsDBNull(5) ? null : r.GetString(5),
        PathPrefix = r.IsDBNull(6) ? null : r.GetString(6),
        SourceKind = r.IsDBNull(7) ? MirrorRegistration.SourceKindGit : r.GetString(7),
        SourcePath = r.IsDBNull(8) ? null : r.GetString(8),
        LastSyncUtc = r.IsDBNull(9) ? null : r.GetString(9),
        LastSyncStatus = r.IsDBNull(10) ? null : r.GetString(10),
    };

    public IReadOnlyList<MirrorRegistration> LoadMirrors()
        => _db.Query(MirrorSelectColumns, ReadMirror);

    public MirrorRegistration UpsertMirror(string collectionName, string remoteUrl, string branch, string? credentialName, string? mirrorPath = null, string? pathPrefix = null, string sourceKind = MirrorRegistration.SourceKindGit, string? sourcePath = null)
    {
        _db.Execute(
            "INSERT INTO mcp_codevector_repos (collection_name, remote_url, branch, credential_name, mirror_path, path_prefix, source_kind, source_path) VALUES ($col, $url, $branch, $cred, $path, $prefix, $kind, $src) " +
            "ON CONFLICT(collection_name) DO UPDATE SET remote_url = excluded.remote_url, branch = excluded.branch, credential_name = excluded.credential_name, mirror_path = excluded.mirror_path, path_prefix = excluded.path_prefix, source_kind = excluded.source_kind, source_path = excluded.source_path",
            cmd => { AddParam(cmd, "$col", collectionName); AddParam(cmd, "$url", remoteUrl); AddParam(cmd, "$branch", branch); AddParam(cmd, "$cred", (object?)credentialName ?? DBNull.Value); AddParam(cmd, "$path", (object?)mirrorPath ?? DBNull.Value); AddParam(cmd, "$prefix", (object?)pathPrefix ?? DBNull.Value); AddParam(cmd, "$kind", sourceKind); AddParam(cmd, "$src", (object?)sourcePath ?? DBNull.Value); });
        // L11: read back only the upserted row; a concurrent delete gets a clear message
        // instead of .First()'s generic "sequence contains no elements".
        var rows = _db.Query(MirrorSelectColumns + " WHERE collection_name = $col", ReadMirror,
            cmd => AddParam(cmd, "$col", collectionName));
        return rows.FirstOrDefault()
            ?? throw new InvalidOperationException($"Mirror '{collectionName}' was removed by another instance during registration.");
    }

    public void UpdateMirrorSync(int id, string? lastSyncUtc, string? lastSyncStatus)
    {
        _db.Execute("UPDATE mcp_codevector_repos SET last_sync_utc = $ts, last_sync_status = $st WHERE id = $id",
            cmd => { AddParam(cmd, "$ts", (object?)lastSyncUtc ?? DBNull.Value); AddParam(cmd, "$st", (object?)lastSyncStatus ?? DBNull.Value); AddParam(cmd, "$id", id); });
    }

    public void DeleteMirror(string collectionName)
    {
        _db.Execute("DELETE FROM mcp_codevector_repos WHERE collection_name = $col",
            cmd => AddParam(cmd, "$col", collectionName));
    }

    /// <summary>
    /// Brings the registered sources in line with a whole list, matched by collection name. Applied
    /// as a diff rather than delete-then-insert so an interrupted save cannot unregister everything
    /// while leaving the indexed data behind.
    /// </summary>
    public void ReplaceMirrors(IEnumerable<MirrorRegistration> mirrors)
    {
        var desired = new Dictionary<string, MirrorRegistration>(StringComparer.OrdinalIgnoreCase);
        foreach (MirrorRegistration m in mirrors)
        {
            string collection = (m.CollectionName ?? string.Empty).Trim();
            if (collection.Length == 0 || desired.ContainsKey(collection)) continue;
            m.CollectionName = collection;
            desired[collection] = m;
        }

        foreach (MirrorRegistration existing in LoadMirrors())
        {
            if (!desired.ContainsKey(existing.CollectionName))
                DeleteMirror(existing.CollectionName);
        }

        foreach (MirrorRegistration m in desired.Values)
        {
            UpsertMirror(m.CollectionName, m.RemoteUrl, m.Branch, m.CredentialName, m.MirrorPath,
                m.PathPrefix, m.SourceKind, m.SourcePath);
        }
    }

    private static void AddParam(DbCommand cmd, string name, object? value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.Value = value ?? DBNull.Value;
        cmd.Parameters.Add(p);
    }

    /// <summary>
    /// Creates the module's shared tables in the host database and applies additive
    /// column migrations for older databases.
    /// </summary>
    internal static void ApplySharedSchema(IModuleDatabase db)
    {
        db.ExecuteSchemaScript(SharedSchema);
        var columns = db.Query("PRAGMA table_info(mcp_codevector_repos)", r => r.GetString(1));
        if (!columns.Contains("mirror_path", StringComparer.OrdinalIgnoreCase))
            db.Execute("ALTER TABLE mcp_codevector_repos ADD COLUMN mirror_path TEXT NULL", _ => { });
        if (!columns.Contains("path_prefix", StringComparer.OrdinalIgnoreCase))
            db.Execute("ALTER TABLE mcp_codevector_repos ADD COLUMN path_prefix TEXT NULL", _ => { });
        if (!columns.Contains("source_kind", StringComparer.OrdinalIgnoreCase))
            db.Execute("ALTER TABLE mcp_codevector_repos ADD COLUMN source_kind TEXT NOT NULL DEFAULT 'git'", _ => { });
        if (!columns.Contains("source_path", StringComparer.OrdinalIgnoreCase))
            db.Execute("ALTER TABLE mcp_codevector_repos ADD COLUMN source_path TEXT NULL", _ => { });
    }

    private const string SharedSchema = """
        CREATE TABLE IF NOT EXISTS mcp_codevector_settings (
        key TEXT PRIMARY KEY, value TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS mcp_codevector_repos (
        id INTEGER PRIMARY KEY AUTOINCREMENT,
        collection_name TEXT NOT NULL UNIQUE,
        remote_url TEXT NOT NULL,
        branch TEXT NOT NULL DEFAULT 'main',
        credential_name TEXT NULL,
        mirror_path TEXT NULL,
        path_prefix TEXT NULL,
        source_kind TEXT NOT NULL DEFAULT 'git',
        source_path TEXT NULL,
        last_sync_utc TEXT NULL,
        last_sync_status TEXT NULL);
        """;
}
