namespace Kaeo.LlmProxy.Infrastructure;

/// <summary>
/// On-disk footprint of the application database: the main file plus the two SQLite sidecars it
/// keeps beside it while the write-ahead log journal mode is active.
/// </summary>
/// <remarks>
/// <para>
/// The three files are always <c>{name}.db</c>, <c>{name}.db-wal</c> and <c>{name}.db-shm</c>. The
/// WAL holds rows that are committed but not yet folded back into the main file by a checkpoint, so
/// it grows under write load and shrinks on its own; the shared-memory file is only an index over
/// the WAL and stays near a fixed size. Reading all three is the only way to report what the
/// database actually costs on disk.
/// </para>
/// <para>
/// Sizes are file metadata, not sampled metrics, so they stay meaningful when performance sampling
/// is switched off.
/// </para>
/// </remarks>
/// <param name="DatabasePath">Absolute path of the main database file as configured.</param>
/// <param name="DatabaseBytes">Size of the main <c>.db</c> file.</param>
/// <param name="WalBytes">Size of the <c>.db-wal</c> write-ahead log.</param>
/// <param name="SharedMemoryBytes">Size of the <c>.db-shm</c> write-ahead log index.</param>
/// <param name="IsInMemory">
/// True when this instance degraded to a private in-memory database, which owns no files at all.
/// Every size is then zero and the path is only what the instance tried to open.
/// </param>
internal sealed record DatabaseStorageInfo(
    string DatabasePath,
    long DatabaseBytes,
    long WalBytes,
    long SharedMemoryBytes,
    bool IsInMemory)
{
    /// <summary>Combined footprint of the database and both sidecars.</summary>
    public long TotalBytes => DatabaseBytes + WalBytes + SharedMemoryBytes;
}
