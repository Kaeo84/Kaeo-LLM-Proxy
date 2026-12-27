using System.Reflection;
using System.Security.Cryptography;
using Kaeo.LlmProxy.Core.Modules;
using Serilog;

namespace Kaeo.LlmProxy.Module.CodeVector;

public sealed partial class CodeVectorModule : IKaeoModule, IMcpToolModule, IRunnableModule
{
	public const string Version = "1.0.0";

	private ModuleContext? _context;
	private CodeVectorRepository? _repository;
	// L7: volatile so the unsynchronized first read in the double-checked Ensure* methods
	// cannot observe a partially published object on weak memory models (ARM64).
	private volatile CodeVectorDatabase? _vectorDb;
	private CodeVectorSettings _settings = new();
	private volatile IEmbeddingBackend? _embeddingBackend;
	private volatile IndexingEngine? _indexingEngine;
	private volatile GitMirrorManager? _mirrorManager;
	private volatile VectorSearchEngine? _searchEngine;
	private CodeVectorActivityLogger? _activity;
    private readonly object _vectorDatabaseLock = new();
    private string? _moduleDataDir;
    private string? _dataDirectory;
    private bool _started;

	public string Id => "kaeo.codevector";
	public string Name => "Code Vector Store";
	// The assembly version carries the CI build number; Version is only the floor for an unstamped DLL.
	string IKaeoModule.Version => ModuleVersion.Of<CodeVectorModule>(Version);
	public string Description => "Embeddings + vector store for code search via MCP tools. "
		+ "Supports remote HTTP and local ONNX CPU embedding backends, "
		+ "agent-push indexing, and server-side git mirrors with LibGit2Sharp.";

	internal CodeVectorRepository Repository =>
		_repository ?? throw new InvalidOperationException("Module not initialized.");
    internal CodeVectorDatabase VectorDb => EnsureVectorDatabase();
	internal IEmbeddingBackend EmbeddingBackend =>
		_embeddingBackend ?? throw new InvalidOperationException("Embedding backend not initialized.");
    internal IndexingEngine Indexer => EnsureIndexingEngine();
    /// <summary>M13: read-only accessor for status polling — never creates or starts the engine.</summary>
    internal IndexingEngine? IndexerOrNull => _indexingEngine;
    internal GitMirrorManager MirrorManager => EnsureMirrorManager();
    internal VectorSearchEngine SearchEngine => EnsureSearchEngine();
	internal CodeVectorActivityLogger Activity =>
		_activity ?? throw new InvalidOperationException("Module not initialized.");
	internal ISecretProvider Secrets =>
		_context?.Secrets ?? throw new InvalidOperationException("Module not initialized.");
	internal HostInfo Host =>
		_context?.Host ?? throw new InvalidOperationException("Module not initialized.");
	internal CodeVectorSettings Settings => _settings;

	/// <summary>
	/// Disposes the cached vector database and dependent engines so the next access
	/// re-resolves the path from the updated <see cref="Settings.VectorDatabasePath"/>.
	/// </summary>
	internal async Task InvalidateVectorDatabaseAsync()
	{
		// Stop the indexing engine BEFORE disposing the database it writes to, so no worker
		// task is mid-write against a disposed connection (native access-violation risk).
		await StopEngineAsync("vector database changed").ConfigureAwait(false);
		// The mirror manager also holds the old database/indexer references; stop its cycle too.
		var mirrorManager = _mirrorManager;
		if (mirrorManager is not null)
			await mirrorManager.StopTimerAsync().ConfigureAwait(false);
		lock (_vectorDatabaseLock)
		{
			_mirrorManager = null;
			_searchEngine = null;
			_indexingEngine = null;
			_vectorDb?.Dispose();
			_vectorDb = null;
		}
	}

	/// <summary>
	/// Disposes the cached embedding backend and dependent engines, then recreates the
	/// backend from the current settings. Call when the backend type or ONNX model folder changes.
	/// </summary>
	internal async Task InvalidateEmbeddingBackendAsync()
	{
		// H8: build the replacement FIRST so a bad model folder / endpoint throws before the
		// working backend is disposed; the caller keeps a usable backend on failure.
		var replacement = EmbeddingBackendFactory.Create(_settings, Secrets, Host);
		await StopEngineAsync("embedding backend changed").ConfigureAwait(false);
		var mirrorManager = _mirrorManager;
		if (mirrorManager is not null)
			await mirrorManager.StopTimerAsync().ConfigureAwait(false);
		lock (_vectorDatabaseLock)
		{
			_mirrorManager = null;
			_searchEngine = null;
			_indexingEngine = null;
			var old = _embeddingBackend;
			_embeddingBackend = replacement;
			old?.Dispose();
		}
	}

	/// <summary>
	/// Stops and disposes the cached mirror manager so the next access recreates it
	/// with the updated sync interval.
	/// </summary>
	internal async Task InvalidateMirrorManagerAsync()
	{
		var mirrorManager = _mirrorManager;
		if (mirrorManager is not null)
			await mirrorManager.StopTimerAsync().ConfigureAwait(false);
		lock (_vectorDatabaseLock)
		{
			_mirrorManager = null;
		}
	}

	/// <summary>
	/// Restarts only the indexing engine (stop, drop, recreate) so settings that affect the
	/// worker pool — e.g. remote parallelism — take effect without disposing the embedding
	/// backend or vector database (H7).
	/// </summary>
	internal async Task RestartEngineAsync(string reason)
	{
		await StopEngineAsync(reason).ConfigureAwait(false);
		lock (_vectorDatabaseLock)
		{
			_indexingEngine = null;
		}
		if (_started)
			EnsureIndexingEngine();
	}

	public void Initialize(ModuleContext context)
	{
		ArgumentNullException.ThrowIfNull(context);
		_context = context;
		CodeVectorRepository.ApplySharedSchema(context.Database);
		_repository = new CodeVectorRepository(context.Database);
		_settings = _repository.LoadSettings();

		_dataDirectory = context.DataDirectory;
		_moduleDataDir = Path.Combine(context.DataDirectory, "codevector");
		_activity = new CodeVectorActivityLogger(context.ActivityLog, () => _settings.McpLogLevel);
		try
		{
			_embeddingBackend = EmbeddingBackendFactory.Create(_settings, context.Secrets, context.Host);
		}
		catch (Exception ex)
		{
			// H8: a bad ONNX folder / remote config must not prevent the module (and host) from
			// loading; leave the backend null and surface the error when it is first used.
			Log.Warning(ex, "CodeVector embedding backend could not be created at startup; fix settings and save to retry.");
			_embeddingBackend = null;
		}

		// Make the embedded LibGit2Sharp native library available before any git operation
		// triggers its first native load (Repository.Clone/Fetch, etc.).
		EnsureLibGit2NativeLibraryAvailable();
	}

	/// <summary>
	/// Makes the embedded LibGit2Sharp native library (git2-*.dll) available to the native
	/// loader. The native DLL is embedded into this module's assembly at build time as a
	/// 'moduledep/' manifest resource (see ModuleBuild.targets). At init we extract it to a
	/// stable directory under the module data dir and point LibGit2Sharp at it via
	/// GlobalSettings.NativeLibraryPath, which its DllImport resolver consults on the first
	/// native load. This keeps the module self-contained: no separate native file needs to
	/// sit beside the module DLL.
	/// </summary>
	private void EnsureLibGit2NativeLibraryAvailable()
	{
		try
		{
			string? moduleDataDir = _moduleDataDir;
			if (moduleDataDir is null)
				return;

			// The native file name is platform-specific: git2-*.dll on Windows, libgit2-*.so on
			// Linux, libgit2-*.dylib on macOS. Match only the current platform's asset; when it was
			// not embedded (the usual framework-dependent build keeps natives on disk under
			// runtimes/{rid}/native), fall back to the on-disk resolution below.
			string nativePrefix = OperatingSystem.IsWindows() ? "git2-" : "libgit2-";
			string nativeExtension = OperatingSystem.IsWindows() ? ".dll"
				: OperatingSystem.IsMacOS() ? ".dylib" : ".so";
			Assembly moduleAssembly = Assembly.GetExecutingAssembly();
			string? resourceName = moduleAssembly.GetManifestResourceNames()
				.FirstOrDefault(n => n.StartsWith("moduledep/" + nativePrefix, StringComparison.OrdinalIgnoreCase)
					&& n.EndsWith(nativeExtension, StringComparison.OrdinalIgnoreCase));

			if (resourceName is null)
			{
				// Not embedded (e.g. built before the embedding change); fall back to the
				// on-disk resolution handled by the module load context.
				Log.Debug("No embedded LibGit2Sharp native resource found; relying on on-disk resolution.");
				return;
			}

			string nativeFileName = Path.GetFileName(resourceName);

            using Stream? stream = moduleAssembly.GetManifestResourceStream(resourceName);
            if (stream is null)
            {
                Log.Warning("Embedded resource {Resource} not found at runtime.", resourceName);
                return;
            }
            long size = stream.Length;
            // L8: extract into a content-hash-named subdirectory so a different build with an
            // identical file size can never be mistaken for the current native binary.
            string hash = Convert.ToHexString(SHA256.HashData(stream))[..16].ToLowerInvariant();
            stream.Position = 0;
            string nativeDir = Path.Combine(moduleDataDir, "native", hash);
            Directory.CreateDirectory(nativeDir);
            string nativePath = Path.Combine(nativeDir, nativeFileName);
            if (!File.Exists(nativePath) || new FileInfo(nativePath).Length != size)
            {
                using var file = File.Create(nativePath);
                stream.CopyTo(file);
                Log.Information("Extracted LibGit2Sharp native library to {Path}", nativePath);
            }

            // Point LibGit2Sharp at the extracted directory via its built-in
            // GlobalSettings.NativeLibraryPath (LibGit2Sharp appends the git2 file name
            // itself). Must be set before the first native call. Do NOT register our own
            // NativeLibrary.SetDllImportResolver here: LibGit2Sharp's NativeMethods type
            // initializer registers its own resolver, and a pre-existing registration makes
            // that initializer throw InvalidOperationException — the exact
            // "type initializer for 'LibGit2Sharp.Core.NativeMethods' threw an exception"
            // failure this method is meant to prevent.
            try
            {
                LibGit2Sharp.GlobalSettings.NativeLibraryPath = nativeDir;
                Log.Debug("Set LibGit2Sharp GlobalSettings.NativeLibraryPath = {Dir}", nativeDir);
            }
            catch (LibGit2Sharp.LibGit2SharpException ex)
            {
                Log.Warning(ex, "Could not set LibGit2Sharp NativeLibraryPath; relying on default resolution.");
            }
        }
		catch (Exception ex)
		{
			Log.Warning(ex, "Failed to prepare LibGit2Sharp native library; git mirrors may fail to load.");
		}
	}

	public IReadOnlyList<object> CreateMcpToolTargets(McpSessionInfo session) => [new CodeVectorTools(this, session)];
	public bool IsRunning => _indexingEngine?.IsRunning == true;
	public event EventHandler<string>? StatusChanged;

	/// <summary>Why the indexing engine last stopped, or null while it is running.</summary>
	internal string? EngineStopReason => _indexingEngine?.StopReason;

	/// <summary>
	/// Starts (or restarts) only the indexing engine. Does not touch the mirror sync timer or
	/// dispose the embedding backend / vector database.
	/// </summary>
	internal void StartEngine()
	{
		Indexer.Start();
	}

	/// <summary>
	/// Stops only the indexing engine, recording why. Does not dispose the embedding backend or
	/// vector database, so search and re-indexing remain available after a stop.
	/// </summary>
	internal Task StopEngineAsync(string? reason = null)
	{
		if (_indexingEngine is not { IsRunning: true })
			return Task.CompletedTask;
		return _indexingEngine.StopAsync(reason);
	}

	public Task StartAsync(CancellationToken cancellationToken = default)
	{
		_started = true;
		lock (_vectorDatabaseLock)
		{
			_indexingEngine?.Start();
			_mirrorManager?.StartTimer();
		}
		StatusChanged?.Invoke(this, "Running");
		return Task.CompletedTask;
	}

	public async Task StopAsync()
	{
		_started = false;
		var mirrorManager = _mirrorManager;
		if (mirrorManager is not null)
			await mirrorManager.StopTimerAsync().ConfigureAwait(false);
		if (_indexingEngine is { IsRunning: true })
			await _indexingEngine.StopAsync("module stopped").ConfigureAwait(false);
		// Null the cached fields under the lock so a later StartAsync / Ensure* recreates
		// fresh instances instead of reusing the disposed backend / database.
		lock (_vectorDatabaseLock)
		{
			_searchEngine = null;
			_indexingEngine = null;
			_mirrorManager = null;
			_embeddingBackend?.Dispose();
			_embeddingBackend = null;
			_vectorDb?.Dispose();
			_vectorDb = null;
		}
		StatusChanged?.Invoke(this, "Stopped");
	}

    private CodeVectorDatabase EnsureVectorDatabase()
    {
        if (_vectorDb is not null)
            return _vectorDb;

        lock (_vectorDatabaseLock)
        {
            if (_vectorDb is not null)
                return _vectorDb;

            string moduleDataDir = _moduleDataDir ?? throw new InvalidOperationException("Module not initialized.");
            string vectorDbPath = string.IsNullOrWhiteSpace(_settings.VectorDatabasePath)
                ? Path.Combine(moduleDataDir, "codevectordb")
                : (Path.IsPathRooted(_settings.VectorDatabasePath)
                    ? _settings.VectorDatabasePath
                    : Path.Combine(moduleDataDir, _settings.VectorDatabasePath));
            string? vectorDbDirectory = Path.GetDirectoryName(vectorDbPath);
            if (!string.IsNullOrWhiteSpace(vectorDbDirectory))
                Directory.CreateDirectory(vectorDbDirectory);

            Log.Information("Vector database: {Path}", vectorDbPath);
            _vectorDb = new CodeVectorDatabase(vectorDbPath);
            return _vectorDb;
        }
    }

    private IndexingEngine EnsureIndexingEngine()
    {
        if (_indexingEngine is not null)
            return _indexingEngine;

        lock (_vectorDatabaseLock)
        {
            _indexingEngine ??= new IndexingEngine(EnsureVectorDatabase(), EmbeddingBackend, _settings, _activity);
            if (_started)
                _indexingEngine.Start();
            return _indexingEngine;
        }
    }

    private GitMirrorManager EnsureMirrorManager()
    {
        if (_mirrorManager is not null)
            return _mirrorManager;

        lock (_vectorDatabaseLock)
        {
            string moduleDataDir = _moduleDataDir ?? throw new InvalidOperationException("Module not initialized.");
            if (_mirrorManager is null)
            {
                var indexer = EnsureIndexingEngine();
                _mirrorManager = new GitMirrorManager(moduleDataDir, Repository, EnsureVectorDatabase(), indexer, _settings, _activity, Secrets);
                // H5: let the Reindex job re-walk registered mirrors instead of only logging.
                indexer.ReindexFromSource = _mirrorManager.ReindexCollectionAsync;
            }
            if (_started)
                _mirrorManager.StartTimer();
            return _mirrorManager;
        }
    }

    private VectorSearchEngine EnsureSearchEngine()
    {
        if (_searchEngine is not null)
            return _searchEngine;

        lock (_vectorDatabaseLock)
        {
			_searchEngine ??= new VectorSearchEngine(EnsureVectorDatabase());
			return _searchEngine;
		}
	}
}
