using Kaeo.LlmProxy.Core.Models;
using Kaeo.LlmProxy.Infrastructure;
using Xunit;

namespace Kaeo.LlmProxy.Tests;

/// <summary>
/// Covers the database footprint the dashboards report on their Performance card: the main database
/// file plus the two SQLite write-ahead-log sidecars.
/// </summary>
/// <remarks>
/// The probe is deliberately file metadata only, so a dashboard can poll it on its refresh interval
/// without adding database work. These tests pin the things that could silently go wrong: the
/// sidecar file names, the total, and the behaviour when a sidecar is absent.
/// </remarks>
public class DatabaseStorageInfoTests
{
    /// <summary>
    /// Randomized per test so runs never contend over a file, matching the other database tests.
    /// </summary>
    private static string NewDatabaseDirectory()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"kaeo-storage-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static AppDatabase OpenDatabase(string path) =>
        new(new LoggingSettings { ApplicationDatabasePath = path });

    private static RequestLog Entry(int index) => new()
    {
        Timestamp = new DateTime(2026, 3, 4, 12, 0, 0, DateTimeKind.Local).AddSeconds(index),
        Method = "POST",
        OllamaPath = $"/api/chat/{index}",
        Model = "glm-4.6",
        StatusCode = 200,
        Status = RequestStatus.Success,
    };

    // ── The main database file ─────────────────────────────────────────────

    [Fact]
    public void GetStorageInfoReportsTheConfiguredPathAndNoInMemoryStore()
    {
        string directory = NewDatabaseDirectory();
        string path = Path.Combine(directory, "kaeo.db");

        using AppDatabase database = OpenDatabase(path);

        DatabaseStorageInfo storage = database.GetStorageInfo();

        Assert.Equal(path, storage.DatabasePath);
        Assert.False(storage.IsInMemory);
    }

    [Fact]
    public void GetStorageInfoMatchesTheMainDatabaseFileLength()
    {
        string directory = NewDatabaseDirectory();
        string path = Path.Combine(directory, "kaeo.db");

        using AppDatabase database = OpenDatabase(path);
        for (int i = 0; i < 40; i++)
            database.Insert(Entry(i));

        DatabaseStorageInfo storage = database.GetStorageInfo();

        Assert.True(storage.DatabaseBytes > 0, "a database holding rows must report a size");
        Assert.Equal(new FileInfo(path).Length, storage.DatabaseBytes);
    }

    [Fact]
    public void GetStorageInfoTotalIsTheSumOfTheThreeFiles()
    {
        string directory = NewDatabaseDirectory();
        string path = Path.Combine(directory, "kaeo.db");

        using AppDatabase database = OpenDatabase(path);

        DatabaseStorageInfo storage = database.GetStorageInfo();

        Assert.Equal(storage.DatabaseBytes + storage.WalBytes + storage.SharedMemoryBytes, storage.TotalBytes);
    }

    // ── The write-ahead-log sidecars ───────────────────────────────────────

    [Fact]
    public void GetStorageInfoCountsTheWriteAheadLogSeparatelyFromTheMainFile()
    {
        string directory = NewDatabaseDirectory();
        string path = Path.Combine(directory, "kaeo.db");

        using AppDatabase database = OpenDatabase(path);

        // Enough rows to leave frames behind that have not been folded back into the main file. A
        // probe that only looked at the database file itself would report zero for both sidecars.
        for (int i = 0; i < 200; i++)
            database.Insert(Entry(i));

        DatabaseStorageInfo storage = database.GetStorageInfo();

        Assert.True(
            storage.WalBytes > 0,
            $"expected a non-empty write-ahead log, found {storage.WalBytes} bytes");
        Assert.True(
            storage.SharedMemoryBytes > 0,
            $"expected the shared-memory index while the database is open, found {storage.SharedMemoryBytes} bytes");
    }

    [Fact]
    public void GetStorageInfoMatchesTheSidecarFilesOnDisk()
    {
        string directory = NewDatabaseDirectory();
        string path = Path.Combine(directory, "kaeo.db");

        using AppDatabase database = OpenDatabase(path);
        for (int i = 0; i < 200; i++)
            database.Insert(Entry(i));

        DatabaseStorageInfo storage = database.GetStorageInfo();

        // Reading the wrong sidecar names would report zero while the real files hold data.
        Assert.Equal(new FileInfo(path + "-wal").Length, storage.WalBytes);
        Assert.Equal(new FileInfo(path + "-shm").Length, storage.SharedMemoryBytes);
    }

    // ── The file-name contract ───────────────────────────────────────────

    [Fact]
    public void ProbeStorageInfoUsesTheWalAndSharedMemorySuffixes()
    {
        string directory = NewDatabaseDirectory();
        string path = Path.Combine(directory, "kaeo.db");

        // SQLite names the sidecars by appending those suffixes to the database file name, so files
        // written at exactly those paths are what the probe has to find.
        File.WriteAllBytes(path, new byte[8192]);
        File.WriteAllBytes(path + "-wal", new byte[4096]);
        File.WriteAllBytes(path + "-shm", new byte[32768]);

        DatabaseStorageInfo storage = AppDatabase.ProbeStorageInfo(path);

        Assert.Equal(8192, storage.DatabaseBytes);
        Assert.Equal(4096, storage.WalBytes);
        Assert.Equal(32768, storage.SharedMemoryBytes);
        Assert.Equal(45056, storage.TotalBytes);
        Assert.Equal(path, storage.DatabasePath);
        Assert.False(storage.IsInMemory);
    }

    [Fact]
    public void ProbeStorageInfoReportsZeroForFilesThatDoNotExist()
    {
        // A journal mode other than WAL, or a database that has not been written since it was
        // created, has no sidecars at all. The card must show 0 rather than fail.
        string path = Path.Combine(NewDatabaseDirectory(), "missing.db");

        DatabaseStorageInfo storage = AppDatabase.ProbeStorageInfo(path);

        Assert.Equal(0, storage.DatabaseBytes);
        Assert.Equal(0, storage.WalBytes);
        Assert.Equal(0, storage.SharedMemoryBytes);
        Assert.Equal(0, storage.TotalBytes);
        Assert.False(storage.IsInMemory);
    }
}
