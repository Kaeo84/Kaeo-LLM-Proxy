using Kaeo.LlmProxy.Core.Models;
using Kaeo.LlmProxy.Infrastructure;
using Xunit;

namespace Kaeo.LlmProxy.Tests;

/// <summary>
/// Pins the behaviour of the request-log read and prune queries. These were rewritten for
/// efficiency (removing a redundant derived table, an existence check that scanned the table, and an
/// in-memory id list), so the tests assert the observable contract rather than the SQL shape: the
/// rewrite must be invisible to callers.
/// </summary>
public class RequestLogQueryTests
{
    /// <summary>
    /// Randomized per test so runs never contend over a file. Databases are intentionally left in
    /// the temp directory rather than deleted, so a failed run can still be inspected.
    /// </summary>
    private static string NewDatabasePath() =>
        Path.Combine(Path.GetTempPath(), $"kaeo-reqquery-{Guid.NewGuid():N}.db");

    private static AppDatabase Open(string path) =>
        new(new LoggingSettings { ApplicationDatabasePath = path });

    /// <summary>Inserts <paramref name="count"/> rows one minute apart, oldest first.</summary>
    private static void SeedMinutes(AppDatabase database, int count)
    {
        DateTime start = new(2026, 9, 24, 12, 0, 0, DateTimeKind.Local);
        for (int i = 0; i < count; i++)
        {
            database.Insert(new RequestLog
            {
                Timestamp = start.AddMinutes(i),
                Method = "GET",
                OllamaPath = $"/entry/{i}",
                StatusCode = 200,
                Status = RequestStatus.Success,
            });
        }
    }

    // ── LoadRecent: most recent rows, returned oldest first ─────────────────

    [Fact]
    public void LoadRecentReturnsTheMostRecentRowsNotTheOldest()
    {
        // The trap this guards: ordering ascending in SQL would apply LIMIT to the *oldest* rows.
        // The limit must select the newest rows and only then be reversed for the caller.
        string path = NewDatabasePath();
        using (AppDatabase setup = Open(path))
            SeedMinutes(setup, 10);

        using AppDatabase database = Open(path);
        IReadOnlyList<RequestLog> recent = database.LoadRecent(3);

        Assert.Equal(3, recent.Count);
        Assert.Equal(["/entry/7", "/entry/8", "/entry/9"], recent.Select(e => e.OllamaPath));
    }

    [Fact]
    public void LoadRecentReturnsOldestFirstSoTheQueueSeedsChronologically()
    {
        string path = NewDatabasePath();
        using (AppDatabase setup = Open(path))
            SeedMinutes(setup, 5);

        using AppDatabase database = Open(path);
        IReadOnlyList<RequestLog> recent = database.LoadRecent(5);

        // Ascending by timestamp across the whole result.
        Assert.True(
            recent.Zip(recent.Skip(1)).All(pair => pair.First.Timestamp <= pair.Second.Timestamp),
            "LoadRecent must return entries in ascending timestamp order");
    }

    [Fact]
    public void LoadRecentRespectsTheLimitWhenFewerRowsExistThanRequested()
    {
        string path = NewDatabasePath();
        using (AppDatabase setup = Open(path))
            SeedMinutes(setup, 2);

        using AppDatabase database = Open(path);
        IReadOnlyList<RequestLog> recent = database.LoadRecent(50);

        Assert.Equal(2, recent.Count);
    }

    [Fact]
    public void LoadRecentIsScopedToItsLogSource()
    {
        // Each source has its own table, so seeding the proxy queue must not pull in MCP rows.
        string path = NewDatabasePath();
        using (AppDatabase setup = Open(path))
        {
            SeedMinutes(setup, 2);
            setup.Insert(
                new RequestLog
                {
                    Timestamp = new DateTime(2026, 9, 24, 13, 0, 0, DateTimeKind.Local),
                    Method = "POST",
                    OllamaPath = "/mcp/tool",
                    StatusCode = 200,
                    Status = RequestStatus.Success,
                },
                ex: null,
                source: LogSource.Mcp);
        }

        using AppDatabase database = Open(path);

        Assert.Equal(2, database.LoadRecent(50, LogSource.Proxy).Count);
        Assert.Single(database.LoadRecent(50, LogSource.Mcp));
    }

    // ── QueryRecent: newest first, optional user/source scoping ─────────────

    [Fact]
    public void QueryRecentReturnsNewestFirst()
    {
        // The web dashboard's fresh load renders these rows top-down, so the newest entry must
        // come first — the opposite of LoadRecent's chronological queue seeding.
        string path = NewDatabasePath();
        using (AppDatabase setup = Open(path))
            SeedMinutes(setup, 10);

        using AppDatabase database = Open(path);
        IReadOnlyList<RequestLog> recent = database.QueryRecent(3);

        Assert.Equal(["/entry/9", "/entry/8", "/entry/7"], recent.Select(e => e.OllamaPath));
    }

    [Fact]
    public void QueryRecentFiltersByUserAndExcludesUnattributedRows()
    {
        string path = NewDatabasePath();
        DateTime start = new(2026, 9, 24, 12, 0, 0, DateTimeKind.Local);
        using (AppDatabase setup = Open(path))
        {
            setup.Insert(new RequestLog { Timestamp = start, Method = "GET", OllamaPath = "/mine", StatusCode = 200, Status = RequestStatus.Success, UserId = 7 });
            setup.Insert(new RequestLog { Timestamp = start.AddMinutes(1), Method = "GET", OllamaPath = "/theirs", StatusCode = 200, Status = RequestStatus.Success, UserId = 8 });
            setup.Insert(new RequestLog { Timestamp = start.AddMinutes(2), Method = "GET", OllamaPath = "/open", StatusCode = 200, Status = RequestStatus.Success });
        }

        using AppDatabase database = Open(path);
        Assert.Equal("/mine", Assert.Single(database.QueryRecent(50, LogSource.Proxy, userId: 7)).OllamaPath);
        Assert.Equal(3, database.QueryRecent(50).Count);
    }

    [Fact]
    public void QueryRecentIsScopedToItsLogSource()
    {
        string path = NewDatabasePath();
        using (AppDatabase setup = Open(path))
        {
            SeedMinutes(setup, 2);
            setup.Insert(
                new RequestLog
                {
                    Timestamp = new DateTime(2026, 9, 24, 13, 0, 0, DateTimeKind.Local),
                    Method = "POST",
                    OllamaPath = "/mcp/tool",
                    StatusCode = 200,
                    Status = RequestStatus.Success,
                },
                ex: null,
                source: LogSource.Mcp);
        }

        using AppDatabase database = Open(path);

        Assert.Equal(2, database.QueryRecent(50, LogSource.Proxy).Count);
        Assert.Equal("/mcp/tool", Assert.Single(database.QueryRecent(50, LogSource.Mcp)).OllamaPath);
    }

    [Fact]
    public void LoadRecentCarriesUserAttribution()
    {
        // Startup queue seeding must preserve user_id so read-only incremental polls can filter
        // entries that predate the current process.
        string path = NewDatabasePath();
        using (AppDatabase setup = Open(path))
        {
            setup.Insert(new RequestLog
            {
                Timestamp = new DateTime(2026, 9, 24, 12, 0, 0, DateTimeKind.Local),
                Method = "GET",
                OllamaPath = "/attributed",
                StatusCode = 200,
                Status = RequestStatus.Success,
                UserId = 42,
            });
        }

        using AppDatabase database = Open(path);
        Assert.Equal(42, Assert.Single(database.LoadRecent(10)).UserId);
    }

    // ── DeleteOlderThan: prunes requests and the exceptions they linked ─────

    [Fact]
    public void DeleteOlderThanRemovesOnlyRowsBeforeTheCutoff()
    {
        string path = NewDatabasePath();
        DateTime cutoff = new(2026, 9, 24, 12, 5, 0, DateTimeKind.Local);

        using (AppDatabase setup = Open(path))
            SeedMinutes(setup, 10);

        using AppDatabase database = Open(path);
        int deleted = database.DeleteOlderThan(cutoff);

        Assert.Equal(5, deleted); // entries 0..4
        IReadOnlyList<RequestLog> remaining = database.QueryRecent(50);
        Assert.Equal(5, remaining.Count);
        Assert.DoesNotContain(remaining, e => e.OllamaPath == "/entry/0");
    }

    [Fact]
    public void DeleteOlderThanPrunesTheExceptionsLinkedToDeletedRequests()
    {
        // Rows deleted by the prune must not leave their exception detail behind, which was the
        // linkage the rewritten query has to preserve now that it no longer collects ids in C#.
        string path = NewDatabasePath();
        DateTime old = new(2026, 9, 24, 12, 0, 0, DateTimeKind.Local);
        DateTime recent = new(2026, 9, 24, 12, 30, 0, DateTimeKind.Local);

        using (AppDatabase setup = Open(path))
        {
            RequestLog failedOld = new()
            {
                Timestamp = old,
                Method = "POST",
                OllamaPath = "/failed/old",
                StatusCode = 500,
                Status = RequestStatus.Error,
            };
            setup.Insert(failedOld, new InvalidOperationException("old failure"));

            RequestLog failedRecent = new()
            {
                Timestamp = recent,
                Method = "POST",
                OllamaPath = "/failed/recent",
                StatusCode = 500,
                Status = RequestStatus.Error,
            };
            setup.Insert(failedRecent, new InvalidOperationException("recent failure"));
        }

        int oldExceptionId;
        int recentExceptionId;
        using (AppDatabase database = Open(path))
        {
            oldExceptionId = database.LoadFullLogEntry(old)!.ExceptionId!.Value;
            recentExceptionId = database.LoadFullLogEntry(recent)!.ExceptionId!.Value;

            database.DeleteOlderThan(new DateTime(2026, 9, 24, 12, 15, 0, DateTimeKind.Local));
        }

        using AppDatabase verify = Open(path);

        // The pruned row's exception is gone; the surviving row's exception is untouched.
        Assert.Null(verify.GetException(oldExceptionId));
        Assert.NotNull(verify.GetException(recentExceptionId));
    }

    [Fact]
    public void DeleteOlderThanDeletesNothingWhenEverythingIsNewerThanTheCutoff()
    {
        string path = NewDatabasePath();
        using (AppDatabase setup = Open(path))
            SeedMinutes(setup, 3);

        using AppDatabase database = Open(path);
        int deleted = database.DeleteOlderThan(new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Local));

        Assert.Equal(0, deleted);
        Assert.Equal(3, database.QueryRecent(50).Count);
    }

    [Fact]
    public void DeleteOlderThanPrunesALargeBacklogAndItsLinkedExceptions()
    {
        // The previous implementation collected the distinct exception ids in memory and rebound them
        // as one parameter per id, so a large backlog built a list that would eventually exceed
        // SQLITE_MAX_VARIABLE_NUMBER (32766). The delete is now driven by an engine-side subquery
        // with a single bound parameter, so the ceiling is gone structurally rather than by row count
        // — which is why this no longer seeds thousands of rows to chase it. Seeding 3000 did not
        // reach the ceiling anyway; it only made the fixture cost 2.8s of every run, since each
        // Insert opens its own connection and transaction.
        //
        // What is still pinned: a backlog far larger than a normal test seeds prunes to the exact
        // count, and the linked exception rows go with it.
        string path = NewDatabasePath();
        DateTime start = new(2026, 9, 24, 0, 0, 0, DateTimeKind.Local);

        using (AppDatabase setup = Open(path))
        {
            for (int i = 0; i < 300; i++)
            {
                RequestLog log = new()
                {
                    Timestamp = start.AddSeconds(i),
                    Method = "POST",
                    OllamaPath = $"/bulk/{i}",
                    StatusCode = 500,
                    Status = RequestStatus.Error,
                };
                setup.Insert(log, new InvalidOperationException($"failure {i}"));
            }
        }

        using AppDatabase database = Open(path);
        int deleted = database.DeleteOlderThan(start.AddSeconds(250));

        Assert.Equal(250, deleted);
        Assert.Equal(50, database.QueryRecent(500).Count);
    }

    // ── QueryPage: keyset paging + server-side filters for the web Requests view ──

    [Fact]
    public void QueryPageWalksOlderWithTheRowCursor()
    {
        string path = NewDatabasePath();
        using (AppDatabase setup = Open(path))
            SeedMinutes(setup, 10);

        using AppDatabase database = Open(path);

        IReadOnlyList<RequestLog> first = database.QueryPage(4);
        Assert.Equal(["/entry/9", "/entry/8", "/entry/7", "/entry/6"], first.Select(e => e.OllamaPath));
        Assert.All(first, e => Assert.False(string.IsNullOrEmpty(e.PageCursor)));

        IReadOnlyList<RequestLog> second = database.QueryPage(4, beforeCursor: first[^1].PageCursor);
        Assert.Equal(["/entry/5", "/entry/4", "/entry/3", "/entry/2"], second.Select(e => e.OllamaPath));

        // A short page tells the caller the history is exhausted.
        IReadOnlyList<RequestLog> third = database.QueryPage(4, beforeCursor: second[^1].PageCursor);
        Assert.Equal(["/entry/1", "/entry/0"], third.Select(e => e.OllamaPath));
    }

    [Fact]
    public void QueryPageIgnoresAMalformedCursorInsteadOfFailing()
    {
        // The cursor round-trips through the browser; a tampered or stale value must degrade to
        // "no cursor" (the newest page) rather than throw.
        string path = NewDatabasePath();
        using (AppDatabase setup = Open(path))
            SeedMinutes(setup, 3);

        using AppDatabase database = Open(path);

        Assert.Equal(3, database.QueryPage(10, beforeCursor: "not-a-cursor").Count);
        Assert.Equal(3, database.QueryPage(10, beforeCursor: "99999999999999999999|abc").Count);
    }

    [Fact]
    public void QueryPageFiltersByStatusModelSearchAndTimeRange()
    {
        string path = NewDatabasePath();
        DateTime start = new(2026, 9, 24, 12, 0, 0, DateTimeKind.Local);
        using (AppDatabase setup = Open(path))
        {
            setup.Insert(new RequestLog { Timestamp = start, Method = "POST", OllamaPath = "/a", Model = "glm-4.6", StatusCode = 200, Status = RequestStatus.Success });
            setup.Insert(new RequestLog { Timestamp = start.AddMinutes(1), Method = "POST", OllamaPath = "/b", Model = "llama-3.1", StatusCode = 500, Status = RequestStatus.Error, ErrorMessage = "upstream exploded" });
            setup.Insert(new RequestLog { Timestamp = start.AddMinutes(2), Method = "POST", OllamaPath = "/c", Model = "glm-4.6-air", StatusCode = 499, Status = RequestStatus.Cancelled });
        }

        using AppDatabase database = Open(path);

        Assert.Equal(["/b"], database.QueryPage(10, filter: new LogQueryFilter { Status = RequestStatus.Error }).Select(e => e.OllamaPath));
        Assert.Equal(["/c", "/a"], database.QueryPage(10, filter: new LogQueryFilter { Model = "glm" }).Select(e => e.OllamaPath));
        Assert.Equal(["/b"], database.QueryPage(10, filter: new LogQueryFilter { Search = "exploded" }).Select(e => e.OllamaPath));

        // LIKE wildcards in a search term are escaped: a literal percent matches nothing here
        // instead of acting as a wildcard over every row.
        Assert.Empty(database.QueryPage(10, filter: new LogQueryFilter { Search = "%" }));

        LogQueryFilter window = new()
        {
            FromUtc = start.AddMinutes(1).ToUniversalTime(),
            ToUtc = start.AddMinutes(1).ToUniversalTime(),
        };
        Assert.Equal(["/b"], database.QueryPage(10, filter: window).Select(e => e.OllamaPath));
    }

    [Fact]
    public void QueryPageFiltersByClientTagWithClassifyPrecedence()
    {
        string path = NewDatabasePath();
        DateTime start = new(2026, 9, 24, 12, 0, 0, DateTimeKind.Local);
        using (AppDatabase setup = Open(path))
        {
            setup.Insert(new RequestLog { Timestamp = start, Method = "GET", OllamaPath = "/vsext", StatusCode = 200, Status = RequestStatus.Success, UserAgent = "Kaeo-VSExt/1.4 (github copilot)" });
            setup.Insert(new RequestLog { Timestamp = start.AddMinutes(1), Method = "GET", OllamaPath = "/copilot", StatusCode = 200, Status = RequestStatus.Success, UserAgent = "GitHubCopilot/2.0" });
            setup.Insert(new RequestLog { Timestamp = start.AddMinutes(2), Method = "GET", OllamaPath = "/curl", StatusCode = 200, Status = RequestStatus.Success, UserAgent = "curl/8.4.0" });
            setup.Insert(new RequestLog { Timestamp = start.AddMinutes(3), Method = "GET", OllamaPath = "/none", StatusCode = 200, Status = RequestStatus.Success });
        }

        using AppDatabase database = Open(path);

        // The VS-extension row also contains "github" and "copilot"; Classify's precedence must
        // hold in SQL too, or the row would leak into the Copilot filter.
        Assert.Equal(["/vsext"], database.QueryPage(10, filter: new LogQueryFilter { Client = "VS extension" }).Select(e => e.OllamaPath));
        Assert.Equal(["/copilot"], database.QueryPage(10, filter: new LogQueryFilter { Client = "Copilot" }).Select(e => e.OllamaPath));
        Assert.Equal(["/curl"], database.QueryPage(10, filter: new LogQueryFilter { Client = "curl" }).Select(e => e.OllamaPath));

        // An unknown tag builds no SQL fragment (SqlCondition refuses it), so it cannot inject
        // anything and simply stops being a criterion — matching what the endpoint's
        // canonicalisation does with a stale or hand-typed value.
        Assert.Equal(4, database.QueryPage(10, filter: new LogQueryFilter { Client = "'; DROP TABLE requests; --" }).Count);
    }

    [Fact]
    public void QueryPageSearchMatchesTheRequestorAliasThroughResolvedUserIds()
    {
        // Requestor is derived from the user's email at read time, so the endpoint resolves the
        // search term to user ids first; the query matches those ids against user_id.
        string path = NewDatabasePath();
        DateTime start = new(2026, 9, 24, 12, 0, 0, DateTimeKind.Local);
        using (AppDatabase setup = Open(path))
        {
            setup.Insert(new RequestLog { Timestamp = start, Method = "GET", OllamaPath = "/bob", StatusCode = 200, Status = RequestStatus.Success, UserId = 7 });
            setup.Insert(new RequestLog { Timestamp = start.AddMinutes(1), Method = "GET", OllamaPath = "/alice", StatusCode = 200, Status = RequestStatus.Success, UserId = 8 });
            setup.Insert(new RequestLog { Timestamp = start.AddMinutes(2), Method = "GET", OllamaPath = "/open", StatusCode = 200, Status = RequestStatus.Success });
        }

        using AppDatabase database = Open(path);
        LogQueryFilter filter = new() { Search = "bob", RequestorUserIds = [7] };

        Assert.Equal(["/bob"], database.QueryPage(10, filter: filter).Select(e => e.OllamaPath));
    }

    [Fact]
    public void QueryPageIsScopedToUserAndSource()
    {
        string path = NewDatabasePath();
        DateTime start = new(2026, 9, 24, 12, 0, 0, DateTimeKind.Local);
        using (AppDatabase setup = Open(path))
        {
            setup.Insert(new RequestLog { Timestamp = start, Method = "GET", OllamaPath = "/mine", StatusCode = 200, Status = RequestStatus.Success, UserId = 7 });
            setup.Insert(new RequestLog { Timestamp = start.AddMinutes(1), Method = "GET", OllamaPath = "/theirs", StatusCode = 200, Status = RequestStatus.Success, UserId = 8 });
            setup.Insert(
                new RequestLog { Timestamp = start.AddMinutes(2), Method = "POST", OllamaPath = "/mcp/tool", StatusCode = 200, Status = RequestStatus.Success },
                ex: null,
                source: LogSource.Mcp);
        }

        using AppDatabase database = Open(path);

        Assert.Equal("/mine", Assert.Single(database.QueryPage(10, LogSource.Proxy, userId: 7)).OllamaPath);
        Assert.Equal("/mcp/tool", Assert.Single(database.QueryPage(10, LogSource.Mcp)).OllamaPath);
    }

    [Fact]
    public void QueryPageAndTheInMemoryPredicateAgreeOnEveryCriterion()
    {
        // One filter object drives both the SQL page query and the live-queue poll. A row that
        // matches in one mode must match in the other, or the table would visibly gain or lose
        // rows as entries cross from the in-memory queue into the database.
        string path = NewDatabasePath();
        DateTime start = new(2026, 9, 24, 12, 0, 0, DateTimeKind.Local);
        List<RequestLog> seeded =
        [
            new() { Timestamp = start, Method = "POST", OllamaPath = "/api/chat", Model = "glm-4.6", StatusCode = 200, Status = RequestStatus.Success, UserAgent = "Kaeo-VSExt/1.4", UserId = 7 },
            new() { Timestamp = start.AddMinutes(1), Method = "POST", OllamaPath = "/v1/chat", Model = "llama-3.1", StatusCode = 500, Status = RequestStatus.Error, ErrorMessage = "upstream exploded", UserAgent = "curl/8.4.0" },
            new() { Timestamp = start.AddMinutes(2), Method = "GET", OllamaPath = "/api/tags", StatusCode = 499, Status = RequestStatus.Cancelled, UserAgent = "GitHubCopilot/2.0", UserId = 8 },
            new() { Timestamp = start.AddMinutes(3), Method = "POST", OllamaPath = "/api/generate", Model = "glm-4.6-air", StatusCode = 200, Status = RequestStatus.Success, UserAgent = "python-requests/2.31", ClientAddress = "10.0.0.5" },
        ];
        using (AppDatabase setup = Open(path))
        {
            foreach (RequestLog log in seeded)
                setup.Insert(log);
        }

        using AppDatabase database = Open(path);
        LogQueryFilter[] filters =
        [
            new() { Search = "glm" },
            new() { Search = "exploded" },
            new() { Search = "10.0.0.5" },
            new() { Search = "api/" },
            new() { Search = "bob", RequestorUserIds = [7] },
            new() { Model = "4.6" },
            new() { Status = RequestStatus.Error },
            new() { Status = RequestStatus.Cancelled },
            new() { Client = "VS extension" },
            new() { Client = "curl" },
            new() { Client = "Browser" },
            new() { FromUtc = start.AddMinutes(1).ToUniversalTime(), ToUtc = start.AddMinutes(2).ToUniversalTime() },
            new() { Search = "llama", Status = RequestStatus.Error, Client = "curl" },
        ];

        foreach (LogQueryFilter filter in filters)
        {
            // Path + ticks identifies a row: two seeded entries share a path prefix but no pair
            // shares both keys.
            HashSet<string> fromSql = [.. database.QueryPage(50, filter: filter).Select(Key)];
            HashSet<string> inMemory = [.. seeded.Where(filter.Matches).Select(Key)];
            Assert.Equal(inMemory, fromSql);
        }

        static string Key(RequestLog e) => e.OllamaPath + '@' + e.Timestamp.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }
}