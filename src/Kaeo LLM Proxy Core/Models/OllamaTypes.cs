using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kaeo.LlmProxy.Core.Models;

// ─────────────────────────── Tool / function calling ──────────────────────

internal sealed class OllamaToolFunction
{
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("description")] public string? Description { get; set; }
    [JsonPropertyName("parameters")] public object? Parameters { get; set; }
}

internal sealed class OllamaTool
{
    [JsonPropertyName("type")] public string Type { get; set; } = "function";
    [JsonPropertyName("function")] public OllamaToolFunction? Function { get; set; }
}

internal sealed class OllamaToolCallFunction
{
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("arguments")] public object? Arguments { get; set; }
}

internal sealed class OllamaToolCall
{
    /// <summary>Optional id returned by upstream so we can correlate the
    /// subsequent role:"tool" reply back to its originating call.</summary>
    [JsonPropertyName("id")] public string? Id { get; set; }
    [JsonPropertyName("function")] public OllamaToolCallFunction? Function { get; set; }
}

// ─────────────────────────── Shared message ───────────────────────────────

/// <summary>
/// Ollama message. Content may be null when the model returns a tool_calls delta.
/// </summary>
internal sealed class OllamaMessage
{
    [JsonPropertyName("role")] public string Role { get; set; } = string.Empty;
    [JsonPropertyName("content")] public string? Content { get; set; }

    /// <summary>Optional deliberate thinking trace (Ollama <c>message.thinking</c>) for thinking models.</summary>
    [JsonPropertyName("thinking")] public string? Thinking { get; set; }

    [JsonPropertyName("tool_calls")] public List<OllamaToolCall>? ToolCalls { get; set; }
    [JsonPropertyName("tool_call_id")] public string? ToolCallId { get; set; }

    /// <summary>Optional name of the tool whose result this message carries (Ollama <c>message.tool_name</c>).</summary>
    [JsonPropertyName("tool_name")] public string? ToolName { get; set; }

    /// <summary>Optional base64-encoded images (Ollama <c>message.images</c>) for multimodal models.</summary>
    [JsonPropertyName("images")] public List<string>? Images { get; set; }

    [JsonConstructor]
    public OllamaMessage() { }

    public OllamaMessage(string role, string? content) { Role = role; Content = content; }
}

// ─────────────────────────── /api/generate ────────────────────────────────

internal sealed class OllamaGenerateRequest
{
    [JsonPropertyName("model")] public string Model { get; set; } = string.Empty;
    [JsonPropertyName("prompt")] public string Prompt { get; set; } = string.Empty;
    [JsonPropertyName("system")] public string? System { get; set; }
    [JsonPropertyName("stream")] public bool Stream { get; set; } = true;
    [JsonPropertyName("format")] public object? Format { get; set; }
    [JsonPropertyName("options")] public OllamaOptions? Options { get; set; }

    /// <summary>Base64-encoded images for multimodal models (Ollama <c>images</c>).</summary>
    [JsonPropertyName("images")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Images { get; set; }

    /// <summary>Text appended after the generated response (fill-in-the-middle suffix).</summary>
    [JsonPropertyName("suffix")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Suffix { get; set; }

    /// <summary>Raw mode: no prompt templating; the prompt is fed to the model verbatim.</summary>
    [JsonPropertyName("raw")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Raw { get; set; }

    /// <summary>Conversation context tokens returned by a previous generate response.</summary>
    [JsonPropertyName("context")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<int>? Context { get; set; }

    /// <summary>How long the model stays loaded after the request: duration string ("5m") or seconds.</summary>
    [JsonPropertyName("keep_alive")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public object? KeepAlive { get; set; }
}

internal sealed class OllamaGenerateResponse
{
    [JsonPropertyName("model")] public string Model { get; set; } = string.Empty;
    [JsonPropertyName("created_at")] public string CreatedAt { get; set; } = DateTime.UtcNow.ToString("o");
    [JsonPropertyName("response")] public string Response { get; set; } = string.Empty;
    [JsonPropertyName("done")] public bool Done { get; set; }
    [JsonPropertyName("done_reason")] public string? DoneReason { get; set; }
    [JsonPropertyName("total_duration")] public long? TotalDuration { get; set; }

    /// <summary>Time spent loading the model, in nanoseconds. 0 for proxied (hosted) upstreams.</summary>
    [JsonPropertyName("load_duration")] public long? LoadDuration { get; set; }
    [JsonPropertyName("prompt_eval_count")] public int? PromptEvalCount { get; set; }

    /// <summary>Time spent evaluating the prompt, in nanoseconds. Null when the upstream does not report it.</summary>
    [JsonPropertyName("prompt_eval_duration")] public long? PromptEvalDuration { get; set; }
    [JsonPropertyName("eval_count")] public int? EvalCount { get; set; }

    /// <summary>Time spent generating the response, in nanoseconds.</summary>
    [JsonPropertyName("eval_duration")] public long? EvalDuration { get; set; }

    /// <summary>
    /// Present only on terminal error chunks: a human-readable description of the upstream
    /// failure (timeout, network error, etc.) that caused the stream to terminate early.
    /// Mirrors Ollama's native <c>error</c> field on error responses.
    /// </summary>
    [JsonPropertyName("error")] public string? Error { get; set; }
}

// ─────────────────────────── /api/chat ────────────────────────────────────

internal sealed class OllamaChatRequest
{
    [JsonPropertyName("model")] public string Model { get; set; } = string.Empty;
    [JsonPropertyName("messages")] public List<OllamaMessage> Messages { get; set; } = [];
    [JsonPropertyName("stream")] public bool Stream { get; set; } = true;

    /// <summary>
    /// Ollama's thinking switch for thinking models: a boolean or a level
    /// ("low"/"medium"/"high"/"max"). Mapped to the upstream OpenAI <c>reasoning_effort</c>
    /// under Client App priority; the mapping's configured value overrides under Proxy
    /// priority.
    /// </summary>
    [JsonPropertyName("think")] public object? Think { get; set; }

    [JsonPropertyName("tools")] public List<OllamaTool>? Tools { get; set; }
    [JsonPropertyName("format")] public object? Format { get; set; }
    [JsonPropertyName("options")] public OllamaOptions? Options { get; set; }

    /// <summary>How long the model stays loaded after the request: duration string ("5m") or seconds.</summary>
    [JsonPropertyName("keep_alive")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public object? KeepAlive { get; set; }
}

internal sealed class OllamaChatResponse
{
    [JsonPropertyName("model")] public string Model { get; set; } = string.Empty;
    [JsonPropertyName("created_at")] public string CreatedAt { get; set; } = DateTime.UtcNow.ToString("o");
    [JsonPropertyName("message")] public OllamaMessage? Message { get; set; }
    [JsonPropertyName("done")] public bool Done { get; set; }
    [JsonPropertyName("done_reason")] public string? DoneReason { get; set; }
    [JsonPropertyName("total_duration")] public long? TotalDuration { get; set; }

    /// <summary>Time spent loading the model, in nanoseconds. 0 for proxied (hosted) upstreams.</summary>
    [JsonPropertyName("load_duration")] public long? LoadDuration { get; set; }
    [JsonPropertyName("prompt_eval_count")] public int? PromptEvalCount { get; set; }

    /// <summary>Time spent evaluating the prompt, in nanoseconds. Null when the upstream does not report it.</summary>
    [JsonPropertyName("prompt_eval_duration")] public long? PromptEvalDuration { get; set; }
    [JsonPropertyName("eval_count")] public int? EvalCount { get; set; }

    /// <summary>Time spent generating the response, in nanoseconds.</summary>
    [JsonPropertyName("eval_duration")] public long? EvalDuration { get; set; }

    /// <summary>
    /// Present only on terminal error chunks: a human-readable description of the upstream
    /// failure (timeout, network error, etc.) that caused the stream to terminate early.
    /// Mirrors Ollama's native <c>error</c> field on error responses.
    /// </summary>
    [JsonPropertyName("error")] public string? Error { get; set; }
}

// ─────────────────────────── /api/tags ────────────────────────

internal sealed class OllamaTagsResponse
{
    [JsonPropertyName("models")] public List<OllamaModelEntry> Models { get; set; } = [];
}

internal sealed class OllamaModelEntry
{
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("model")] public string Model { get; set; } = string.Empty;
    [JsonPropertyName("modified_at")] public string ModifiedAt { get; set; } = DateTime.UtcNow.ToString("o");
    [JsonPropertyName("size")] public long Size { get; set; }
    [JsonPropertyName("digest")] public string Digest { get; set; } = string.Empty;
    [JsonPropertyName("details")] public OllamaModelDetails? Details { get; set; }

    /// <summary>Ollama-style capability tokens (e.g. completion, tools, vision) advertised for this model.</summary>
    [JsonPropertyName("capabilities")] public List<string>? Capabilities { get; set; }

    /// <summary>Effective context window (tokens) advertised for this model, used by clients for compaction thresholds.</summary>
    [JsonPropertyName("context_length")] public int? ContextLength { get; set; }
}

internal sealed class OllamaModelDetails
{
    [JsonPropertyName("parent_model")] public string ParentModel { get; set; } = string.Empty;
    [JsonPropertyName("format")] public string Format { get; set; } = "gguf";
    [JsonPropertyName("family")] public string Family { get; set; } = string.Empty;
    /// <summary>Real Ollama clients read the families[] array as well as family.</summary>
    [JsonPropertyName("families")] public List<string>? Families { get; set; }
    [JsonPropertyName("parameter_size")] public string ParameterSize { get; set; } = string.Empty;
    [JsonPropertyName("quantization_level")] public string QuantizationLevel { get; set; } = string.Empty;

    /// <summary>Effective context window in tokens. Matches Ollama's <c>ModelDetails.ContextLength</c>.</summary>
    [JsonPropertyName("context_length")] public int ContextLength { get; set; }

    /// <summary>Embedding dimension. Matches Ollama's <c>ModelDetails.EmbeddingLength</c>.</summary>
    [JsonPropertyName("embedding_length")] public int EmbeddingLength { get; set; }
}

// ─────────────────────────── /api/show ────────────────────────

internal sealed class OllamaShowRequest
{
    [JsonPropertyName("model")] public string Model { get; set; } = string.Empty;
    [JsonPropertyName("name")] public string? Name { get; set; }
}

internal sealed class OllamaShowResponse
{
    [JsonPropertyName("model")] public string Model { get; set; } = string.Empty;
    [JsonPropertyName("modified_at")] public string ModifiedAt { get; set; } = DateTime.UtcNow.ToString("o");
    [JsonPropertyName("details")] public OllamaModelDetails? Details { get; set; }
    /// <summary>Real Ollama uses snake_case "model_info"; clients depend on that name.</summary>
    [JsonPropertyName("model_info")] public Dictionary<string, object>? ModelInfo { get; set; }
    [JsonPropertyName("capabilities")] public List<string>? Capabilities { get; set; }
}

// ─────────────────────────── /api/embeddings ──────────────────────────────

internal sealed class OllamaEmbeddingsRequest
{
    [JsonPropertyName("model")] public string Model { get; set; } = string.Empty;
    /// <summary>Legacy single-string form (Ollama &lt; 0.3).</summary>
    [JsonPropertyName("prompt")] public string? Prompt { get; set; }
    /// <summary>New batch form: string or string[] (Ollama >= 0.3).</summary>
    [JsonPropertyName("input")] public object? Input { get; set; }
    [JsonPropertyName("options")] public OllamaOptions? Options { get; set; }
}

internal sealed class OllamaEmbeddingsResponse
{
    [JsonPropertyName("model")] public string? Model { get; set; }
    /// <summary>Single-vector legacy response.</summary>
    [JsonPropertyName("embedding")] public float[]? Embedding { get; set; }
    /// <summary>Multi-vector batch response.</summary>
    [JsonPropertyName("embeddings")] public List<float[]>? Embeddings { get; set; }
    [JsonPropertyName("prompt_eval_count")] public int? PromptEvalCount { get; set; }
    [JsonPropertyName("total_duration")] public long? TotalDuration { get; set; }
}

// ─────────────────────────── Options ──────────────────────────

/// <summary>
/// Generation options shared between /api/generate and /api/chat.
/// Fields map to llama.cpp OpenAI-compatible parameters.
/// Reference: lms-shared-types/LLMPredictionConfig.ts
/// </summary>
internal sealed class OllamaOptions
{
    [JsonPropertyName("temperature")] public double? Temperature { get; set; }
    [JsonPropertyName("top_p")] public float? TopP { get; set; }
    [JsonPropertyName("top_k")] public int? TopK { get; set; }
    [JsonPropertyName("min_p")] public float? MinP { get; set; }
    [JsonPropertyName("repeat_penalty")] public float? RepeatPenalty { get; set; }
    [JsonPropertyName("num_predict")] public int? NumPredict { get; set; }
    [JsonPropertyName("stop")] public List<string>? Stop { get; set; }
    [JsonPropertyName("seed")] public int? Seed { get; set; }
    [JsonPropertyName("num_ctx")] public int? NumCtx { get; set; }
    [JsonPropertyName("presence_penalty")] public float? PresencePenalty { get; set; }
    [JsonPropertyName("frequency_penalty")] public float? FrequencyPenalty { get; set; }
    [JsonPropertyName("tfs_z")] public float? TfsZ { get; set; }
    [JsonPropertyName("mirostat")] public int? Mirostat { get; set; }
    [JsonPropertyName("mirostat_tau")] public float? MirostatTau { get; set; }
    [JsonPropertyName("mirostat_eta")] public float? MirostatEta { get; set; }

    /// <summary>Locally typical sampling probability mass (llama.cpp <c>typical_p</c>).</summary>
    [JsonPropertyName("typical_p")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public float? TypicalP { get; set; }

    /// <summary>Number of layers to offload to the GPU (llama.cpp <c>n_gpu_layers</c>).</summary>
    [JsonPropertyName("num_gpu")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? NumGpu { get; set; }

    /// <summary>Prompt processing batch size (llama.cpp <c>n_batch</c>).</summary>
    [JsonPropertyName("num_batch")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? NumBatch { get; set; }

    /// <summary>Whether newline tokens are penalized by the repeat penalty.</summary>
    [JsonPropertyName("penalize_newline")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? PenalizeNewline { get; set; }
}

// ─────────────────────────── llama.cpp / OpenAI types ─────────────────────

internal sealed class LlamaCppModel
{
    [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
    [JsonPropertyName("object")] public string Object { get; set; } = "model";
    [JsonPropertyName("created")] public long Created { get; set; }
    [JsonPropertyName("owned_by")] public string OwnedBy { get; set; } = "llama.cpp";

    /// <summary>Effective context window (tokens) advertised by the proxy for this model.</summary>
    [JsonPropertyName("context_length")] public int? ContextLength { get; set; }

    /// <summary>Capability tokens advertised for this model (e.g. text, chat, vision, function_calling).</summary>
    [JsonPropertyName("capabilities")] public List<string>? Capabilities { get; set; }
}

internal sealed class LlamaCppModelsResponse
{
    [JsonPropertyName("object")] public string Object { get; set; } = "list";
    [JsonPropertyName("data")] public List<LlamaCppModel> Data { get; set; } = [];
}

internal sealed class LlamaCppToolFunction
{
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("description")] public string? Description { get; set; }
    [JsonPropertyName("parameters")] public object? Parameters { get; set; }
}

internal sealed class LlamaCppTool
{
    [JsonPropertyName("type")] public string Type { get; set; } = "function";
    [JsonPropertyName("function")] public LlamaCppToolFunction? Function { get; set; }
}

internal sealed class LlamaCppToolCallFunction
{
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("arguments")] public string? Arguments { get; set; }
}

internal sealed class LlamaCppToolCall
{
    [JsonPropertyName("index")] public int? Index { get; set; }
    /// <summary>Null when the upstream did not supply an id, so no empty id is emitted.</summary>
    [JsonPropertyName("id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Id { get; set; }
    [JsonPropertyName("type")] public string Type { get; set; } = "function";
    [JsonPropertyName("function")] public LlamaCppToolCallFunction? Function { get; set; }
}

internal sealed class LlamaCppResponseFormat
{
    [JsonPropertyName("type")] public string Type { get; set; } = "text";
    /// <summary>Used when Type == "json_schema" to pass a strict OpenAI JSON-schema object.</summary>
    [JsonPropertyName("json_schema")] public object? JsonSchema { get; set; }
}

/// <summary>OpenAI-compatible message used in requests to llama.cpp.</summary>
internal sealed class LlamaCppMessage
{
    [JsonPropertyName("role")] public string Role { get; set; } = string.Empty;

    /// <summary>
    /// Plain text, or an OpenAI content-parts array (e.g. text + image_url parts for vision).
    /// Typed <c>object?</c> so multimodal parts can be represented; the converter keeps the
    /// wire shape identical for plain strings (and restores them as <c>string</c> on read).
    /// </summary>
    [JsonPropertyName("content")]
    [JsonConverter(typeof(LlamaCppMessageContentConverter))]
    public object? Content { get; set; }

    [JsonPropertyName("tool_calls")] public List<LlamaCppToolCall>? ToolCalls { get; set; }
    [JsonPropertyName("tool_call_id")] public string? ToolCallId { get; set; }

    /// <summary>String view of <see cref="Content"/> for text-only consumers; null for non-text parts.</summary>
    [JsonIgnore]
    public string? ContentText => Content switch
    {
        string s => s,
        JsonElement { ValueKind: JsonValueKind.String } je => je.GetString(),
        _ => null,
    };

    [JsonConstructor]
    public LlamaCppMessage() { }

    public LlamaCppMessage(string role, string? content) { Role = role; Content = content; }
}

/// <summary>
/// Keeps <see cref="LlamaCppMessage.Content"/> backward-compatible: JSON strings deserialize
/// as <see cref="string"/> (not <see cref="JsonElement"/>), arrays/objects as
/// <see cref="JsonElement"/>, and serialization writes the runtime shape unchanged.
/// </summary>
internal sealed class LlamaCppMessageContentConverter : System.Text.Json.Serialization.JsonConverter<object?>
{
    public override object? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType switch
        {
            JsonTokenType.String => reader.GetString(),
            JsonTokenType.Null => null,
            _ => JsonElement.ParseValue(ref reader),
        };

    public override void Write(Utf8JsonWriter writer, object? value, JsonSerializerOptions options)
    {
        switch (value)
        {
            case null:
                writer.WriteNullValue();
                break;
            case string s:
                writer.WriteStringValue(s);
                break;
            case JsonElement je:
                je.WriteTo(writer);
                break;
            default:
                JsonSerializer.Serialize(writer, value, value.GetType(), options);
                break;
        }
    }
}

internal sealed class LlamaCppChatRequest : ILlamaCppSamplingRequest
{
    [JsonPropertyName("model")] public string Model { get; set; } = string.Empty;
    [JsonPropertyName("messages")] public List<LlamaCppMessage> Messages { get; set; } = [];
    [JsonPropertyName("stream")] public bool Stream { get; set; } = true;
    [JsonPropertyName("tools")] public List<LlamaCppTool>? Tools { get; set; }
    [JsonPropertyName("tool_choice")] public object? ToolChoice { get; set; }
    [JsonPropertyName("response_format")] public LlamaCppResponseFormat? ResponseFormat { get; set; }
    [JsonPropertyName("temperature")] public float? Temperature { get; set; }
    [JsonPropertyName("top_p")] public float? TopP { get; set; }
    [JsonPropertyName("top_k")] public int? TopK { get; set; }
    [JsonPropertyName("min_p")] public float? MinP { get; set; }
    [JsonPropertyName("max_tokens")] public int? MaxTokens { get; set; }
    /// <summary>OpenAI's newer completion-token cap; some hosted providers reject <c>max_tokens</c>.</summary>
    [JsonPropertyName("max_completion_tokens")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MaxCompletionTokens { get; set; }
    [JsonPropertyName("stop")] public List<string>? Stop { get; set; }
    [JsonPropertyName("seed")] public int? Seed { get; set; }
    [JsonPropertyName("presence_penalty")] public float? PresencePenalty { get; set; }
    [JsonPropertyName("frequency_penalty")] public float? FrequencyPenalty { get; set; }
    [JsonPropertyName("repeat_penalty")] public float? RepeatPenalty { get; set; }
    [JsonPropertyName("mirostat")] public int? Mirostat { get; set; }
    [JsonPropertyName("mirostat_tau")] public float? MirostatTau { get; set; }
    [JsonPropertyName("mirostat_eta")] public float? MirostatEta { get; set; }
    /// <summary>Forwarded to llama.cpp-compatible upstreams that accept it (mapped from num_ctx).</summary>
    [JsonPropertyName("n_ctx")] public int? NCtx { get; set; }
    /// <summary>Non-standard reasoning intensity hint supported by some hosted providers.</summary>
    [JsonPropertyName("reasoning_effort")] public string? ReasoningEffort { get; set; }
    /// <summary>Modern nested reasoning object (<c>reasoning.enable</c> + <c>reasoning.thinking_level</c>) used by newer OpenAI models.</summary>
    [JsonPropertyName("reasoning")] public LlamaCppReasoning? Reasoning { get; set; }
    /// <summary>Qwen Cloud wrapper carrying <c>enable_thinking</c> alongside <c>reasoning_effort</c>.</summary>
    [JsonPropertyName("extra_body")] public LlamaCppExtraBody? ExtraBody { get; set; }
    /// <summary>Chat template kwargs carrying <c>reasoning_effort</c> for llama.cpp/vLLM-style local servers.</summary>
    [JsonPropertyName("chat_template_kwargs")] public LlamaCppChatTemplateKwargs? ChatTemplateKwargs { get; set; }
}

/// <summary>Modern OpenAI reasoning object carrying the thinking level and enable flag.</summary>
internal sealed class LlamaCppReasoning
{
    [JsonPropertyName("enable")] public bool? Enable { get; set; }
    [JsonPropertyName("thinking_level")] public string? ThinkingLevel { get; set; }
}

/// <summary>
/// Qwen Cloud request wrapper: the thinking switch plus the reasoning effort travel together
/// inside an <c>extra_body</c> object rather than as top-level fields.
/// </summary>
internal sealed class LlamaCppExtraBody
{
    [JsonPropertyName("enable_thinking")] public bool? EnableThinking { get; set; }
    [JsonPropertyName("reasoning_effort")] public string? ReasoningEffort { get; set; }
}

/// <summary>
/// Chat template keyword arguments understood by llama.cpp, vLLM, and similar local inference
/// servers; the Jinja chat template receives them and can branch on the reasoning effort.
/// </summary>
internal sealed class LlamaCppChatTemplateKwargs
{
    [JsonPropertyName("enable_thinking")] public bool? EnableThinking { get; set; }
    [JsonPropertyName("reasoning_effort")] public string? ReasoningEffort { get; set; }
}

internal sealed class LlamaCppCompletionRequest : ILlamaCppSamplingRequest
{
    [JsonPropertyName("model")] public string Model { get; set; } = string.Empty;
    [JsonPropertyName("prompt")] public string Prompt { get; set; } = string.Empty;
    [JsonPropertyName("stream")] public bool Stream { get; set; } = true;
    [JsonPropertyName("response_format")] public LlamaCppResponseFormat? ResponseFormat { get; set; }
    [JsonPropertyName("temperature")] public float? Temperature { get; set; }
    [JsonPropertyName("top_p")] public float? TopP { get; set; }
    [JsonPropertyName("top_k")] public int? TopK { get; set; }
    [JsonPropertyName("min_p")] public float? MinP { get; set; }
    [JsonPropertyName("max_tokens")] public int? MaxTokens { get; set; }
    [JsonPropertyName("stop")] public List<string>? Stop { get; set; }
    [JsonPropertyName("seed")] public int? Seed { get; set; }
    [JsonPropertyName("presence_penalty")] public float? PresencePenalty { get; set; }
    [JsonPropertyName("frequency_penalty")] public float? FrequencyPenalty { get; set; }
    [JsonPropertyName("repeat_penalty")] public float? RepeatPenalty { get; set; }
}

/// <summary>
/// Sampling knobs shared by the completions and chat wire shapes. Lets the proxy apply the
/// client/mapping priority rules once for both request types instead of duplicating the block.
/// </summary>
internal interface ILlamaCppSamplingRequest
{
    float? Temperature { get; set; }
    float? TopP { get; set; }
    int? TopK { get; set; }
    float? MinP { get; set; }
    int? MaxTokens { get; set; }
    List<string>? Stop { get; set; }
    int? Seed { get; set; }
    float? PresencePenalty { get; set; }
    float? FrequencyPenalty { get; set; }
    float? RepeatPenalty { get; set; }
}

internal sealed class LlamaCppStreamChunk
{
    [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
    [JsonPropertyName("object")] public string Object { get; set; } = string.Empty;
    [JsonPropertyName("choices")] public List<LlamaCppChoice> Choices { get; set; } = [];
    [JsonPropertyName("usage")] public LlamaCppUsage? Usage { get; set; }
    [JsonPropertyName("timings")] public LlamaCppTimings? Timings { get; set; }

    /// <summary>Model name echoed by OpenAI-compatible upstreams on every chunk.</summary>
    [JsonPropertyName("model")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Model { get; set; }

    /// <summary>Unix creation timestamp echoed by OpenAI-compatible upstreams.</summary>
    [JsonPropertyName("created")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? Created { get; set; }

    /// <summary>Backend configuration fingerprint sent by some hosted providers.</summary>
    [JsonPropertyName("system_fingerprint")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SystemFingerprint { get; set; }
}

internal sealed class LlamaCppTimings
{
    [JsonPropertyName("cache_n")] public int CacheN { get; set; }
    [JsonPropertyName("prompt_n")] public int PromptN { get; set; }
    [JsonPropertyName("prompt_ms")] public double PromptMs { get; set; }
    [JsonPropertyName("prompt_per_second")] public double PromptPerSecond { get; set; }
    [JsonPropertyName("predicted_n")] public int PredictedN { get; set; }
    [JsonPropertyName("predicted_ms")] public double PredictedMs { get; set; }
    [JsonPropertyName("predicted_per_token_ms")] public double PredictedPerTokenMs { get; set; }
    [JsonPropertyName("predicted_per_second")] public double PredictedPerSecond { get; set; }
    [JsonPropertyName("draft_n")] public int DraftN { get; set; }
    [JsonPropertyName("draft_n_accepted")] public int DraftNAccepted { get; set; }
}

internal sealed class LlamaCppChoice
{
    [JsonPropertyName("index")] public int Index { get; set; }
    [JsonPropertyName("delta")] public LlamaCppDelta? Delta { get; set; }
    /// <summary>Present on non-streaming /v1/chat/completions choices.</summary>
    [JsonPropertyName("message")] public LlamaCppDelta? Message { get; set; }
    [JsonPropertyName("text")] public string? Text { get; set; }
    [JsonPropertyName("finish_reason")] public string? FinishReason { get; set; }
}

internal sealed class LlamaCppDelta
{
    [JsonPropertyName("role")] public string? Role { get; set; }
    [JsonPropertyName("content")] public string? Content { get; set; }
    [JsonPropertyName("reasoning_content")] public string? ReasoningContent { get; set; }
    [JsonPropertyName("tool_calls")] public List<LlamaCppToolCall>? ToolCalls { get; set; }
}

internal sealed class LlamaCppUsage
{
    [JsonPropertyName("prompt_tokens")] public int PromptTokens { get; set; }
    [JsonPropertyName("completion_tokens")] public int CompletionTokens { get; set; }
    [JsonPropertyName("total_tokens")] public int TotalTokens { get; set; }
    [JsonPropertyName("prompt_tokens_details")] public LlamaCppPromptTokensDetails? PromptTokensDetails { get; set; }
    [JsonPropertyName("completion_tokens_details")] public LlamaCppCompletionTokensDetails? CompletionTokensDetails { get; set; }
}

/// <summary>OpenAI-style prompt token breakdown (e.g. Qwen Cloud reports cached/text tokens).</summary>
internal sealed class LlamaCppPromptTokensDetails
{
    [JsonPropertyName("cached_tokens")] public int CachedTokens { get; set; }
    [JsonPropertyName("text_tokens")] public int TextTokens { get; set; }
}

/// <summary>OpenAI-style completion token breakdown (e.g. Qwen Cloud reports reasoning/text tokens).</summary>
internal sealed class LlamaCppCompletionTokensDetails
{
    [JsonPropertyName("reasoning_tokens")] public int ReasoningTokens { get; set; }
    [JsonPropertyName("text_tokens")] public int TextTokens { get; set; }
}

internal sealed class LlamaCppEmbeddingsRequest
{
    [JsonPropertyName("model")] public string Model { get; set; } = string.Empty;

    /// <summary>
    /// Single string or array of strings. Deliberately typed <c>object</c>: this request is only
    /// ever serialized — System.Text.Json writes the runtime type (<c>string</c> or
    /// <c>string[]</c>), which is exactly the polymorphic shape upstream <c>/v1/embeddings</c>
    /// expects. There is no deserialization path for this type, so no converter is needed.
    /// </summary>
    [JsonPropertyName("input")] public object Input { get; set; } = string.Empty;
}

internal sealed class LlamaCppEmbeddingsResponse
{
    [JsonPropertyName("model")] public string? Model { get; set; }
    [JsonPropertyName("data")] public List<LlamaCppEmbeddingData> Data { get; set; } = [];
    [JsonPropertyName("usage")] public LlamaCppUsage? Usage { get; set; }
}

internal sealed class LlamaCppEmbeddingData
{
    [JsonPropertyName("embedding")] public float[] Embedding { get; set; } = [];
}

// ─────────────────────────── Error responses ──────────────────────────────

/// <summary>Standard error response from llama.cpp / OpenAI-compatible endpoints.</summary>
internal sealed class LlamaCppErrorResponse
{
    [JsonPropertyName("error")] public LlamaCppErrorDetail? Error { get; set; }
}

internal sealed class LlamaCppErrorDetail
{
    [JsonPropertyName("message")] public string? Message { get; set; }
    [JsonPropertyName("type")] public string? Type { get; set; }

    /// <summary>
    /// Error code as sent by the upstream: a number for llama.cpp/OpenAI, but a string
    /// (e.g. "context_length_exceeded") for many hosted providers. JsonElement accepts both
    /// so a string code never fails the whole error-body deserialization.
    /// </summary>
    [JsonPropertyName("code")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? Code { get; set; }
}

