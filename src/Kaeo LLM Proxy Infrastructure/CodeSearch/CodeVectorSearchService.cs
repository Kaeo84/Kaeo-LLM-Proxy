using Kaeo.LlmProxy.Core.Models;
using Kaeo.LlmProxy.Core.Modules;
using Kaeo.LlmProxy.Infrastructure.Modules;
using Kaeo.LlmProxy.Module.CodeVector;
using Serilog;

namespace Kaeo.LlmProxy.Infrastructure;

/// <summary>
/// Host-side code search over the code-vector store, so decision flows (and anything else on the
/// host) can search code with no module loaded. The engine, embeddings, and database live in Core
/// (CodeVector/); this service wires them to the host database and settings the same way the
/// Code Vector Store module does, and degrades to "no results" when the store is empty or the
/// embedding backend cannot start.
/// </summary>
internal sealed class CodeVectorSearchService : IDisposable
{
    private readonly AppDatabase _database;
    private readonly AppSettings _settings;
    private readonly Lazy<SearchState?> _state;
    private CodeVectorDatabase? _ownedDatabase;

    private sealed record SearchState(VectorSearchEngine Engine, IEmbeddingBackend Backend);

    public CodeVectorSearchService(AppDatabase database, AppSettings settings)
    {
        _database = database ?? throw new ArgumentNullException(nameof(database));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _state = new Lazy<SearchState?>(TryInit, isThreadSafe: true);
    }

    /// <summary>True once the store has been opened; false when the engine could not start.</summary>
    public bool IsAvailable => _state.Value is not null;

    public async Task<IReadOnlyList<SearchResult>> SearchAsync(string query, int topK, CancellationToken cancellationToken = default)
    {
        SearchState? state = _state.Value;
        if (state is null)
            return [];
        try
        {
            return await state.Engine.SearchAsync(query, state.Backend, null, topK, null, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warning(ex, "Code-vector search failed; flow continues without RAG context");
            return [];
        }
    }

    private SearchState? TryInit()
    {
        try
        {
            CodeVectorSettings settings = new CodeVectorRepository(new ModuleDatabaseGateway(_database)).LoadSettings();
            string dataDirectory = Path.GetDirectoryName(_database.DatabasePath) ?? AppContext.BaseDirectory;
            string moduleDirectory = Path.Combine(dataDirectory, "codevector");
            string databasePath = string.IsNullOrWhiteSpace(settings.VectorDatabasePath)
                ? Path.Combine(moduleDirectory, "codevectordb")
                : Path.IsPathRooted(settings.VectorDatabasePath)
                    ? settings.VectorDatabasePath
                    : Path.Combine(moduleDirectory, settings.VectorDatabasePath);

            IEmbeddingBackend backend = EmbeddingBackendFactory.Create(
                settings,
                new ModuleSecretProvider(_settings),
                new HostInfo("localhost", _settings.ListenPort, apiExplorerEnabled: false, openApiSpecUrl: null));

            _ownedDatabase = new CodeVectorDatabase(databasePath);
            return new SearchState(new VectorSearchEngine(_ownedDatabase), backend);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Code-vector search unavailable; decision flows will skip Stage 1");
            return null;
        }
    }

    public void Dispose()
    {
        _ownedDatabase?.Dispose();
        if (_state.IsValueCreated && _state.Value is { } state)
            state.Backend.Dispose();
    }
}