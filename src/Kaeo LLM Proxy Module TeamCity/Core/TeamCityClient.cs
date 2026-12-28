using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Kaeo.LlmProxy.Module.TeamCity.Core;

/// <summary>A TeamCity REST failure expressed as a message that is safe to hand to a model.</summary>
public sealed class TeamCityException : Exception
{
    public HttpStatusCode? StatusCode { get; }

    public TeamCityException(string message, HttpStatusCode? statusCode = null)
        : base(message) => StatusCode = statusCode;
}

/// <summary>
/// Minimal TeamCity REST client: builds every request from the configured base URL, sends the
/// access token as a bearer header, and turns failures into safe messages.
/// </summary>
/// <remarks>
/// Security posture, all enforced here rather than left to the caller:
/// <list type="bullet">
/// <item>https everywhere except loopback, so the bearer token never travels in clear text.</item>
/// <item>Redirects are never followed. A 3xx is reported instead, which stops the token being
/// replayed to a host the operator never configured.</item>
/// <item>Every path and query value is percent-encoded, so a build name or branch cannot break out
/// of the path it belongs to.</item>
/// <item>Response bodies are capped while streaming. Structured responses are an error when they
/// exceed the cap; build logs and artifact files are read up to the cap and the shortfall is
/// reported, because a partial log is still evidence while a partial JSON document is not.</item>
/// <item>The token appears only in a header. It is never interpolated into a URL or a message.</item>
/// </list>
/// </remarks>
public sealed class TeamCityClient : IDisposable
{
    private const string RestRoot = "/app/rest";

    internal const string BuildTypeFields =
        "buildType(id,name,projectName,status,building,statusText)";

    internal const string BuildFields =
        "build(id,buildTypeId,state,status,running,cancelled,personal,branchName,statusText,webUrl,"
        + "queueDate,startDate,finishDate,buildType(id,name,projectName))";

    /// <summary>
    /// The same field list without the <c>build(...)</c> wrapper. Since 2026.x a single-object GET
    /// that asks for a wrapped root silently returns an empty object, so direct addressing has to
    /// request the fields bare; collections still take the wrapper.
    /// </summary>
    internal const string BuildFieldsBare =
        "id,buildTypeId,state,status,running,cancelled,personal,branchName,statusText,webUrl,"
        + "queueDate,startDate,finishDate,buildType(id,name,projectName)";

    internal const string QueueFields =
        "build(id,state,status,running,cancelled,branchName,startDate,waitingReason(text),"
        + "buildType(id,name,projectName))";

    /// <summary>
    /// Field list for the <c>artifacts/children</c> endpoint, which replaced <c>artifacts/entries</c>
    /// in 2026.x. The array is called <c>file</c> for directories as well as files; a node is a
    /// directory when it offers <c>children</c> and no <c>content</c>.
    /// </summary>
    internal const string ArtifactEntryFields =
        "file(name,size,modificationTime,content(href),children(href))";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowReadingFromString,
    };

    private readonly HttpClient _http;
    private readonly Uri _base;
    private readonly int _maxLogBytes;
    private readonly int _maxArtifactBytes;

    public TeamCityClient(TeamCitySettings settings, string token, HttpMessageHandler? handler = null)
    {
        ArgumentNullException.ThrowIfNull(settings);

        _base = ValidateBase(settings.ServerUrl);
        _maxLogBytes = settings.MaxLogBytes;
        _maxArtifactBytes = Math.Clamp(settings.MaxArtifactBytes, 1_000, 5_000_000);

        HttpClient http = handler is null ? new HttpClient(CreateHandler()) : new HttpClient(handler);
        http.Timeout = TimeSpan.FromSeconds(Math.Clamp(settings.TimeoutSeconds, 5, 300));
        http.BaseAddress = _base;
        http.DefaultRequestHeaders.Accept.Clear();
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (!string.IsNullOrWhiteSpace(token))
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.Trim());

        _http = http;
    }

    /// <summary>
    /// Redirects are disabled at the handler level as well as handled per response, so a
    /// misconfigured proxy cannot leak the bearer header to another host.
    /// </summary>
    private static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(15),
    };

    // ── Endpoint validation ──────────────────────────────────────────────────

    /// <summary>
    /// Validates and normalises the configured server URL. https is required; plain http is allowed
    /// only for loopback, where the request never leaves the machine.
    /// </summary>
    public static Uri ValidateBase(string? serverUrl)
    {
        string raw = (serverUrl ?? string.Empty).Trim();
        if (raw.Length == 0)
            throw new TeamCityException("No TeamCity server URL is configured. Set it on the TeamCity settings page.");

        if (!Uri.TryCreate(raw, UriKind.Absolute, out Uri? candidate) || string.IsNullOrEmpty(candidate.Host))
            throw new TeamCityException($"The configured TeamCity server URL '{raw}' is not a valid absolute URL.");

        if (candidate.Scheme == Uri.UriSchemeHttps)
        {
            // fine
        }
        else if (candidate.Scheme == Uri.UriSchemeHttp && IsLoopback(candidate.Host))
        {
            // Loopback only: a local TeamCity for testing is a normal thing to have and the
            // request never crosses a network.
        }
        else
        {
            throw new TeamCityException(
                $"The TeamCity server URL must use https (or http for a loopback address), but '{raw}' does not.");
        }

        if (candidate.Query.Length > 1 || candidate.Fragment.Length > 1)
            throw new TeamCityException("The configured TeamCity server URL must not carry a query string or fragment.");

        string path = candidate.AbsolutePath.EndsWith("/", StringComparison.Ordinal)
            ? candidate.AbsolutePath.TrimEnd('/')
            : candidate.AbsolutePath;

        // A base that already ends in /app/rest would double the root.
        if (path.EndsWith(RestRoot, StringComparison.OrdinalIgnoreCase))
            path = path[..^RestRoot.Length];

        return new UriBuilder(candidate.Scheme, candidate.Host, candidate.Port, path + RestRoot + "/").Uri;
    }

    private static bool IsLoopback(string host) =>
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
        || host.Equals("loopback", StringComparison.OrdinalIgnoreCase)
        || host.Equals("[::1]", StringComparison.OrdinalIgnoreCase)
        || host.Equals("::1", StringComparison.OrdinalIgnoreCase)
        || (IPAddress.TryParse(host, out IPAddress? address) && IPAddress.IsLoopback(address));

    // ── Requests ─────────────────────────────────────────────────────────────

    public async Task<TeamCityServerInfo> GetServerInfoAsync(CancellationToken cancellationToken)
    {
        using JsonDocument doc = await GetJsonAsync("server", null, 64_000, cancellationToken).ConfigureAwait(false);
        return doc.RootElement.Deserialize<TeamCityServerInfo>(JsonOptions) ?? new TeamCityServerInfo();
    }

    public async Task<IReadOnlyList<TeamCityBuildTypeRef>> GetBuildTypesAsync(
        string project, CancellationToken cancellationToken)
    {
        string locator = $"project:{project}";
        using JsonDocument doc = await GetJsonAsync(
            "buildTypes", $"locator={Encode(locator)}&fields={Encode(BuildTypeFields)}",
            1_000_000, cancellationToken).ConfigureAwait(false);

        TeamCityBuildTypeList? list = doc.RootElement.Deserialize<TeamCityBuildTypeList>(JsonOptions);
        return list?.BuildTypes ?? [];
    }

    /// <param name="scope">
    /// The leading locator term, e.g. <c>buildType:Project_Build</c> or <c>project:MyProject</c>.
    /// The caller supplies the whole term so a project-wide query is not mistaken for a build type id.
    /// </param>
    public async Task<IReadOnlyList<TeamCityBuild>> GetBuildsAsync(
        string scope, string? branch, int count, CancellationToken cancellationToken)
    {
        List<string> parts = [scope, $"count:{count}"];
        if (!string.IsNullOrWhiteSpace(branch)) parts.Add($"branch:{branch.Trim()}");

        string locator = string.Join(",", parts);
        using JsonDocument doc = await GetJsonAsync(
            "builds", $"locator={Encode(locator)}&fields={Encode(BuildFields)}",
            2_000_000, cancellationToken).ConfigureAwait(false);

        TeamCityBuildList? list = doc.RootElement.Deserialize<TeamCityBuildList>(JsonOptions);
        return list?.Builds ?? [];
    }

    public async Task<TeamCityBuild> GetBuildAsync(string idOrLocator, CancellationToken cancellationToken)
    {
        string id = (idOrLocator ?? string.Empty).Trim();
        if (id.Length == 0) throw new TeamCityException("A build id is required.");

        // A bare number addresses the build directly; anything else is treated as a locator and
        // percent-encoded so it cannot inject further locator terms. The direct path needs bare
        // field names (a wrapped root returns an empty object); the locator path answers with a
        // collection envelope whose single element is the build.
        string path;
        string query;
        bool enveloped;
        if (long.TryParse(id, out long numeric))
        {
            path = $"builds/id:{numeric}";
            query = $"fields={Encode(BuildFieldsBare)}";
            enveloped = false;
        }
        else
        {
            path = "builds";
            query = $"locator={Encode(id)}&fields={Encode(BuildFields)}";
            enveloped = true;
        }

        using JsonDocument doc = await GetJsonAsync(path, query, 1_000_000, cancellationToken).ConfigureAwait(false);

        JsonElement body = doc.RootElement;
        if (enveloped && body.ValueKind == JsonValueKind.Object
            && body.TryGetProperty("build", out JsonElement wrapped))
        {
            if (wrapped.ValueKind != JsonValueKind.Array || wrapped.GetArrayLength() == 0)
                throw new TeamCityException($"TeamCity has no build matching '{id}'. Check the id or locator.");
            body = wrapped[0];
        }

        TeamCityBuild? build = body.Deserialize<TeamCityBuild>(JsonOptions);
        return build ?? throw new TeamCityException("TeamCity returned an unreadable build record.");
    }

    public async Task<IReadOnlyList<TeamCityQueuedBuild>> GetQueueAsync(
        string project, CancellationToken cancellationToken)
    {
        string locator = $"project:{project}";
        using JsonDocument doc = await GetJsonAsync(
            "buildQueue", $"locator={Encode(locator)}&fields={Encode(QueueFields)}",
            2_000_000, cancellationToken).ConfigureAwait(false);

        TeamCityQueueList? list = doc.RootElement.Deserialize<TeamCityQueueList>(JsonOptions);
        return list?.Builds ?? [];
    }

    /// <summary>
    /// Reads part of a build log. TeamCity serves the whole log, which on a real build is
    /// megabytes, so the response is streamed and the read stops once the configured byte budget
    /// is spent. Running out of budget is reported in the result rather than thrown: a model
    /// asking about a long build is better served by the part it can act on, plus an honest
    /// statement of what was skipped, than by an exception that names no lines at all.
    /// </summary>
    /// <param name="startLine">1-based first line of a window; zero means no lower bound.</param>
    /// <param name="endLine">1-based last line of a window, inclusive; zero means no upper bound.</param>
    /// <param name="search">Case-insensitive substring; when set, only matching lines are returned.</param>
    /// <param name="tailLines">Trailing lines to keep when neither a window nor a search is given.</param>
    public async Task<TeamCityLogRead> GetLogAsync(
        long buildId, int startLine, int endLine, string? search, int tailLines,
        CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await OpenLogResponseAsync(buildId, cancellationToken)
            .ConfigureAwait(false);

        bool windowed = startLine > 0 || endLine > 0;
        bool searching = !string.IsNullOrWhiteSpace(search);
        long first = startLine > 0 ? startLine : 1;
        long last = endLine > 0 ? Math.Max(endLine, first) : long.MaxValue;
        int keep = Math.Max(1, tailLines);

        List<string> selected = [];
        Queue<string> tail = new();
        long selectedChars = 0;
        long tailChars = 0;
        long scanned = 0;
        long number = 0;
        bool stoppedAtLimit = false;
        bool outputTruncated = false;

        await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using StreamReader reader = new(stream);

        // Adds a line to the selected output unless it would push past the byte budget.
        bool Accept(string text)
        {
            if (selectedChars + text.Length + 1 > _maxLogBytes)
            {
                outputTruncated = true;
                return false;
            }

            selected.Add(text);
            selectedChars += text.Length + 1;
            return true;
        }

        string? line;
        while ((line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false)) is not null)
        {
            scanned += line.Length + 1;
            if (scanned > _maxLogBytes)
            {
                stoppedAtLimit = true;
                break;
            }
            number++;

            if (windowed)
            {
                if (number > last) break;
                if (number >= first && !Accept(line)) break;
            }
            else if (searching)
            {
                if (line.Contains(search!, StringComparison.OrdinalIgnoreCase) && !Accept(line)) break;
            }
            else
            {
                // Sliding window: keep the last N lines rather than buffering the whole log.
                tail.Enqueue(line);
                tailChars += line.Length + 1;
                while (tail.Count > keep && tail.Count > 1) tailChars -= tail.Dequeue().Length + 1;
                if (tailChars > _maxLogBytes)
                {
                    outputTruncated = true;
                    while (tailChars > _maxLogBytes && tail.Count > 1) tailChars -= tail.Dequeue().Length + 1;
                }
            }
        }

        IReadOnlyList<string> lines = windowed || searching ? selected : [.. tail];
        return new TeamCityLogRead(lines, number, stoppedAtLimit, outputTruncated);
    }

    /// <summary>
    /// Requests a build log. 2026.x removed the REST log sub-resource; when the REST path answers
    /// 404 the web UI's download endpoint is tried instead — it serves the same plain-text log and
    /// accepts the same bearer token — rather than reporting a log that does exist as missing.
    /// </summary>
    private async Task<HttpResponseMessage> OpenLogResponseAsync(long buildId, CancellationToken cancellationToken)
    {
        HttpResponseMessage response = await SendAsync(
            HttpMethod.Get, $"builds/id:{buildId}/log", null, null, HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);

        try
        {
            await EnsureSuccessAsync(response, $"log for build {buildId}", cancellationToken)
                .ConfigureAwait(false);
            return response;
        }
        catch (TeamCityException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            response.Dispose();
            response = await SendAsync(
                HttpMethod.Get, "../../downloadBuildLog.html", $"buildId={buildId}", null,
                HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            await EnsureSuccessAsync(response, $"log for build {buildId}", cancellationToken)
                .ConfigureAwait(false);
            return response;
        }
    }

    // ── Artifacts ────────────────────────────────────────────────────────────

    /// <summary>
    /// Lists the artifacts a build published. A depth greater than one walks subdirectories
    /// breadth-first, bounded by <paramref name="maxEntries"/>, so a build that publishes ten
    /// thousand files cannot flood the response.
    /// </summary>
    public async Task<IReadOnlyList<TeamCityArtifactEntry>> GetArtifactEntriesAsync(
        long buildId, string? path, int depth, int maxEntries, CancellationToken cancellationToken)
    {
        int maxDepth = Math.Clamp(depth, 1, 5);
        int cap = Math.Clamp(maxEntries, 1, 1_000);

        List<TeamCityArtifactEntry> found = [];
        Queue<string> pending = new();
        pending.Enqueue(NormalizeArtifactPath(path));
        int level = 0;

        while (pending.Count > 0 && level < maxDepth)
        {
            int breadth = pending.Count;
            for (int i = 0; i < breadth && found.Count < cap; i++)
            {
                string directory = pending.Dequeue();
                foreach (TeamCityArtifactEntry entry in
                         await GetArtifactDirectoryAsync(buildId, directory, cancellationToken).ConfigureAwait(false))
                {
                    entry.Path = directory.Length == 0 ? entry.Name : directory + "/" + entry.Name;
                    found.Add(entry);
                    if (entry.IsDirectory && level + 1 < maxDepth) pending.Enqueue(entry.Path);
                    if (found.Count >= cap) break;
                }
            }

            level++;
        }

        return found;
    }

    /// <summary>
    /// Reads the start of one artifact file. The read stops at the configured byte budget and says
    /// so instead of failing, because the first part of an application log is usually the part that
    /// explains the failure.
    /// </summary>
    public async Task<TeamCityArtifactContent> GetArtifactContentAsync(
        long buildId, string path, CancellationToken cancellationToken)
    {
        string normalized = NormalizeArtifactPath(path);
        if (normalized.Length == 0)
            throw new TeamCityException("No artifact file was named. Give the path shown by a listing.");

        // Each segment is encoded on its own so a caller cannot escape the build's artifact tree,
        // while the separators between them stay intact.
        string encoded = string.Join('/', normalized
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(segment => Encode(segment)));

        using HttpResponseMessage response = await SendAsync(
            HttpMethod.Get, $"builds/id:{buildId}/artifacts/content/{encoded}", null, null,
            HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);

        await EnsureSuccessAsync(response, $"artifact '{normalized}' of build {buildId}", cancellationToken)
            .ConfigureAwait(false);

        await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);

        // One byte more than the budget, so "exactly full" and "there is more" are distinguishable.
        byte[] buffer = new byte[_maxArtifactBytes + 1];
        int total = 0;
        int read;
        while (total < buffer.Length
               && (read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), cancellationToken)
                   .ConfigureAwait(false)) > 0)
        {
            total += read;
        }

        bool truncated = total > _maxArtifactBytes || response.Content.Headers.ContentLength > _maxArtifactBytes;
        int used = Math.Min(total, _maxArtifactBytes);
        byte[] head = buffer.AsSpan(0, used).ToArray();

        // A NUL byte in the first block means this is not text; dumping it would be noise at best.
        if (head.Contains((byte)0))
            return new TeamCityArtifactContent(string.Empty, used, truncated, true);

        return new TeamCityArtifactContent(Encoding.UTF8.GetString(head), used, truncated, false);
    }

    private async Task<IReadOnlyList<TeamCityArtifactEntry>> GetArtifactDirectoryAsync(
        long buildId, string path, CancellationToken cancellationToken)
    {
        // 2026.x replaced artifacts/entries with artifacts/children, which addresses the directory
        // through the URL instead of a query parameter. Segments are encoded individually so a
        // caller cannot escape the build's artifact tree.
        string encoded = string.Join('/', path
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(segment => Encode(segment)));

        using JsonDocument doc = await GetJsonAsync(
            encoded.Length == 0
                ? $"builds/id:{buildId}/artifacts/children"
                : $"builds/id:{buildId}/artifacts/children/{encoded}",
            $"fields={Encode(ArtifactEntryFields)}", 1_000_000, cancellationToken).ConfigureAwait(false);

        TeamCityArtifactEntryList? list = doc.RootElement.Deserialize<TeamCityArtifactEntryList>(JsonOptions);
        return list?.All ?? [];
    }

    /// <summary>
    /// Normalises a caller-supplied artifact path and rejects traversal, so the worst a caller can
    /// address is a path inside the build's own artifact directory.
    /// </summary>
    internal static string NormalizeArtifactPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;

        string[] segments = path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (Array.IndexOf(segments, "..") >= 0)
            throw new TeamCityException("Artifact paths must stay inside the build's artifact directory.");

        return string.Join('/', segments);
    }

    /// <summary>
    /// Adds a build to the queue. Returns the queued build's id, which the caller then watches with
    /// <c>ci_wait</c>.
    /// </summary>
    public async Task<long> TriggerAsync(
        string buildTypeId, string? comment, IReadOnlyDictionary<string, string>? properties,
        CancellationToken cancellationToken)
    {
        StringBuilder body = new();
        body.Append("{\"buildType\":{\"id\":\"")
            .Append(EscapeJson(buildTypeId))
            .Append('"');

        if (!string.IsNullOrWhiteSpace(comment))
            body.Append(",\"comment\":\"").Append(EscapeJson(comment.Trim())).Append('"');

        if (properties is { Count: > 0 })
        {
            body.Append(",\"property\":[");
            bool first = true;
            foreach ((string name, string value) in properties)
            {
                if (!first) body.Append(',');
                first = false;
                body.Append("{\"name\":\"").Append(EscapeJson(name))
                    .Append("\",\"value\":\"").Append(EscapeJson(value)).Append("\"}");
            }
            body.Append(']');
        }

        body.Append("}}");

        using HttpResponseMessage response = await SendAsync(
            HttpMethod.Post, "queue", null,
            new StringContent(body.ToString(), Encoding.UTF8, "application/json"),
            HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);

        await EnsureSuccessAsync(response, $"triggering a build of {buildTypeId}", cancellationToken).ConfigureAwait(false);

        string text = await ReadCappedAsync(response, 200_000, cancellationToken).ConfigureAwait(false);
        using JsonDocument doc = ParseJson(text, "the queue response");
        if (doc.RootElement.TryGetProperty("id", out JsonElement id)
            && long.TryParse(id.ToString(), out long queuedId))
        {
            return queuedId;
        }

        throw new TeamCityException("TeamCity accepted the trigger request but did not return a queued build id.");
    }

    // ── Writes ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Creates a resource. TeamCity answers with the entity it created, which is where a generated
    /// id comes from; the caller reads the returned text.
    /// </summary>
    public Task<string> PostAsync(string path, string body, string what, CancellationToken cancellationToken) =>
        WriteAsync(HttpMethod.Post, path, body, what, cancellationToken);

    /// <summary>Replaces an existing resource.</summary>
    public Task<string> PutAsync(string path, string body, string what, CancellationToken cancellationToken) =>
        WriteAsync(HttpMethod.Put, path, body, what, cancellationToken);

    /// <summary>
    /// Deletes a resource. TeamCity answers 204 with no body, so there is nothing to parse here.
    /// </summary>
    public async Task DeleteAsync(string path, string what, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await SendAsync(
            HttpMethod.Delete, path, null, null, HttpCompletionOption.ResponseContentRead, cancellationToken)
            .ConfigureAwait(false);

        await EnsureSuccessAsync(response, $"deleting {what}", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Fetches a document as text. Unlike the read paths, the caller parses it, which suits the
    /// configuration endpoints whose shapes are only ever reported back as text.
    /// </summary>
    public async Task<string> ReadAsync(
        string path, string? query, int maxBytes, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await SendAsync(
            HttpMethod.Get, path, query, null, HttpCompletionOption.ResponseContentRead, cancellationToken)
            .ConfigureAwait(false);

        await EnsureSuccessAsync(response, path, cancellationToken).ConfigureAwait(false);
        return await ReadCappedAsync(response, maxBytes, cancellationToken).ConfigureAwait(false);
    }

    private async Task<string> WriteAsync(
        HttpMethod method, string path, string body, string what, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await SendAsync(
            method, path, null,
            new StringContent(body, Encoding.UTF8, "application/json"),
            HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);

        await EnsureSuccessAsync(response, what, cancellationToken).ConfigureAwait(false);
        return await ReadCappedAsync(response, 400_000, cancellationToken).ConfigureAwait(false);
    }

    // ── Plumbing ─────────────────────────────────────────────────────────────

    private async Task<JsonDocument> GetJsonAsync(
        string path, string? query, int maxBytes, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await SendAsync(
            HttpMethod.Get, path, query, null, HttpCompletionOption.ResponseContentRead, cancellationToken)
            .ConfigureAwait(false);

        await EnsureSuccessAsync(response, path, cancellationToken).ConfigureAwait(false);

        string text = await ReadCappedAsync(response, maxBytes, cancellationToken).ConfigureAwait(false);
        return ParseJson(text, path);
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method, string path, string? query, HttpContent? content,
        HttpCompletionOption completion, CancellationToken cancellationToken)
    {
        Uri target = BuildUri(path, query);

        using HttpRequestMessage request = new(method, target);
        if (content is not null) request.Content = content;

        try
        {
            return await _http.SendAsync(request, completion, cancellationToken).ConfigureAwait(false);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TeamCityException(
                $"The request to TeamCity timed out after {_http.Timeout.TotalSeconds:0} seconds.");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (HttpRequestException ex)
        {
            throw new TeamCityException(
                $"Could not reach TeamCity at {target.Scheme}://{target.Authority}: {ex.Message}");
        }
    }

    /// <summary>
    /// Combines the validated base with a fixed path and an already-encoded query. Only the
    /// module's own path segments reach here; caller text is percent-encoded before it is used.
    /// </summary>
    internal Uri BuildUri(string path, string? query)
    {
        string relative = path.TrimStart('/');
        string url = query is null ? relative : $"{relative}?{query}";
        return new Uri(_base, url);
    }

    private static async Task EnsureSuccessAsync(
        HttpResponseMessage response, string what, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode) return;

        int status = (int)response.StatusCode;

        if (status is >= 300 and < 400)
        {
            string target = response.Headers.Location?.Host ?? "an unknown host";
            throw new TeamCityException(
                $"TeamCity replied with a redirect to '{target}' when asked for {what}. Redirects are not "
                + "followed; update the configured server URL to the redirect target instead.");
        }

        string detail = string.Empty;
        try
        {
            string body = await ReadCappedAsync(response, 4_000, cancellationToken).ConfigureAwait(false);
            detail = SummarizeErrorBody(body);
        }
        catch (Exception ex) when (ex is TeamCityException or NotSupportedException or IOException)
        {
            // The failure status matters more than the body we could not read.
        }

        string message = status switch
        {
            401 or 403 => "TeamCity rejected the access token. Check the credential selected on the "
                + "TeamCity settings page — the token must be valid and allowed to read the project.",
            404 => string.IsNullOrWhiteSpace(detail)
                ? $"TeamCity has no {what}. Check the build name or id."
                : $"TeamCity has no {what}: {detail}",
            400 => $"TeamCity rejected the request for {what}: {Fallback(detail, "the request was malformed.")}",
            >= 500 => $"The TeamCity server failed while handling {what} (HTTP {status}).",
            _ => $"TeamCity returned HTTP {status} for {what}.{(detail.Length > 0 ? " " + detail : string.Empty)}",
        };

        throw new TeamCityException(message.Trim(), response.StatusCode);
    }

    /// <summary>Extracts TeamCity's <c>{ "error": "..." }</c> text, or a flattened snippet.</summary>
    internal static string SummarizeErrorBody(string body)
    {
        string text = body.Trim();
        if (text.Length == 0) return string.Empty;

        if (text.StartsWith('{'))
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(text);
                if (doc.RootElement.TryGetProperty("error", out JsonElement error)
                    && error.ValueKind == JsonValueKind.String)
                {
                    return (error.GetString() ?? string.Empty).Trim();
                }
            }
            catch (JsonException)
            {
                // Fall through to the raw snippet.
            }
        }

        string flat = text.Replace("\r", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal);
        return flat.Length > 300 ? flat[..300] + "…" : flat;
    }

    private static string Fallback(string value, string fallback) =>
        string.IsNullOrWhiteSpace(value) ? fallback : value;

    private static async Task<string> ReadCappedAsync(
        HttpResponseMessage response, int maxBytes, CancellationToken cancellationToken)
    {
        long? declared = response.Content.Headers.ContentLength;
        if (declared > maxBytes)
            throw new TeamCityException(
                $"TeamCity sent a {declared.Value:N0} byte response, over the {maxBytes:N0} byte limit.");

        await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using MemoryStream buffer = new();

        byte[] chunk = new byte[8192];
        int read;
        long total = 0;
        while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (total > maxBytes)
                throw new TeamCityException(
                    $"TeamCity sent more than the {maxBytes:N0} byte response limit configured for this module.");
            buffer.Write(chunk, 0, read);
        }

        return System.Text.Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static JsonDocument ParseJson(string text, string what)
    {
        if (string.IsNullOrWhiteSpace(text))
            throw new TeamCityException($"TeamCity returned an empty response for {what}.");

        try
        {
            return JsonDocument.Parse(text);
        }
        catch (JsonException)
        {
            string snippet = text.Trim().Length > 200 ? text.Trim()[..200] : text.Trim();
            throw new TeamCityException(
                $"TeamCity returned something that is not JSON for {what}. It usually means the server URL "
                + "points at a login page or a proxy rather than the REST API. First characters: " + snippet);
        }
    }

    /// <summary>Percent-encodes a whole query value so caller text cannot inject locator terms.</summary>
    internal static string Encode(string value) => Uri.EscapeDataString(value);

    private static string EscapeJson(string value)
    {
        StringBuilder sb = new(value.Length + 8);
        foreach (char c in value)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                    else sb.Append(c);
                    break;
            }
        }
        return sb.ToString();
    }

    public void Dispose() => _http.Dispose();
}
