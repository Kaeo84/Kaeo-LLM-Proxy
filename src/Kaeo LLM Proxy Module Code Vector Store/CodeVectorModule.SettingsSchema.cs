using static Kaeo.LlmProxy.Core.Modules.ModuleField;
using Kaeo.LlmProxy.Core.Modules;

namespace Kaeo.LlmProxy.Module.CodeVector;

/// <summary>
/// Describes the code vector settings page for the web dashboard: the embedding backend and its
/// options, chunking and search limits, the tool toggles, the registered sources, and the probes the
/// WinForms page offers as buttons.
/// </summary>
/// <remarks>
/// The two backends need entirely different settings, so each group is shown only while its backend
/// is selected — the same conditional layout the desktop page builds in code.
/// </remarks>
public sealed partial class CodeVectorModule : IModuleSettingsSchema
{
    ModuleSettingsSchema IModuleSettingsSchema.GetSettingsSchema() => new()
    {
        Notice = "Changing the vector database path, the embedding backend or the parallelism "
            + "restarts the affected engines; indexing continues afterwards.",
        Groups =
        [
            Group("Embedding backend",
                Enum("backendType", "Backend",
                    "Remote calls an OpenAI-compatible /v1/embeddings endpoint. ONNX runs a local "
                    + "model on the CPU with no network traffic.",
                    ("remote", "Remote (OpenAI-compatible endpoint)"),
                    ("onnx", "ONNX (local, CPU)"))),

            Group("Remote endpoint",
                Text("remoteUrl", "Embeddings URL",
                    "Full URL including /v1/embeddings, or the base URL of the server.")
                    .When("backendType", "remote"),
                Text("remoteModel", "Embedding model",
                    "An embedding model, not a chat model — use Fetch models below to list what the "
                    + "endpoint offers.")
                    .When("backendType", "remote"),
                Credential("remoteCredentialName", "Credential",
                    "Sent as a bearer token. Held in the proxy's credential store.")
                    .When("backendType", "remote"),
                Int("remoteTimeoutSeconds", "Request timeout (seconds)", 1, 3_600, null)
                    .When("backendType", "remote"),
                Int("remoteParallelism", "Parallel requests", 1, 16,
                    "Embedding requests in flight at once. Changing this restarts the engine.")
                    .When("backendType", "remote")),

            Group("ONNX model",
                Text("onnxModelFolder", "Model folder",
                    "Folder holding the ONNX model files.")
                    .When("backendType", "onnx"),
                Int("onnxMaxSequenceLength", "Maximum sequence length", 1, 8_192, null)
                    .When("backendType", "onnx"),
                Int("onnxMaxThreads", "Maximum threads", 1, 64,
                    "CPU threads the model may use.")
                    .When("backendType", "onnx")),

            Group("Indexing and search",
                Int("chunkLines", "Chunk size (lines)", 1, 10_000,
                    "Lines of source per indexed chunk."),
                Int("chunkOverlapLines", "Chunk overlap (lines)", 0, 9_999,
                    "Lines repeated between chunks. Must be less than the chunk size."),
                Int("maxFileSizeKb", "Maximum file size (KB)", 1, 102_400,
                    "Larger files are skipped while indexing."),
                Int("defaultTopK", "Default results (top K)", 1, 1_000,
                    "Matches returned by a search that does not ask for a number."),
                Int("gitSyncIntervalMinutes", "Sync interval (minutes)", 1, 1_440,
                    "How often registered sources are refreshed."),
                Text("defaultCollection", "Default collection",
                    "Collection searched when a request does not name one."),
                ReadOnlyText("vectorDatabasePath", "Vector database path",
                    "Set in the host's configuration; changing it here is not supported."),
                Enum("mcpLogLevel", "Activity logging", null,
                    ("none", "None"),
                    ("errors", "Errors only"),
                    ("connectivity", "Connectivity and errors"),
                    ("full", "Full (verbose)"))),

            Group("Tools",
                Bool("searchEnabled", "code_search tool"),
                Bool("indexEnabled", "index code tool"),
                Bool("syncRepoEnabled", "sync repository tool"),
                Bool("statusEnabled", "index status tool"),
                Bool("removeEnabled", "remove collection tool"),
                Bool("reindexEnabled", "reindex tool")),

            Group("Registered sources",
                Records("repositories", "Collections", "collectionName",
                    "Each collection is either a git mirror or a local directory. Removing one here "
                    + "unregisters it; it does not delete the index.",
                    addLabel: "Add collection", itemKeyImmutable: true,
                    fields: [
                        ReadOnlyText("collectionName", "Collection"),
                        Text("remoteUrl", "Remote URL",
                            "Leave blank when indexing a local directory instead.")
                            .When("sourcePath", ""),
                        Text("branch", "Branch", null, "main")
                            .When("sourcePath", ""),
                        Credential("credentialName", "Credential",
                            "For a private repository, the token or password used to clone it.")
                            .When("sourcePath", ""),
                        Text("mirrorPath", "Mirror path",
                            "Where to keep the clone. Blank uses the module's data folder.")
                            .When("sourcePath", ""),
                        Text("pathPrefix", "Path prefix",
                            "Prefix added to indexed paths so several repositories can share a collection."),
                        Text("sourcePath", "Local source path",
                            "A local directory or file share to index instead of cloning a repository."),
                        ReadOnlyText("lastSyncStatus", "Last sync",
                            "Refresh the page after a sync to see the latest result."),
                    ])),
        ],
        Actions =
        [
            Action("testConnection", "Test connection",
                "Contacts the remote embedding endpoint and posts a test embedding.", "Remote endpoint"),
            Action("fetchModels", "Fetch models",
                "Lists the models the remote endpoint offers and fills the model dropdown.", "Remote endpoint"),
            ActionFor("sync", "Sync now", "repositories",
                "Fetches the selected source into its mirror.", "Registered sources"),
        ],
    };
}
