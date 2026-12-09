using Microsoft.Extensions.Options;
using VidMesh.Shared;

namespace VidMesh.StorageNode;

/// <summary>
/// The only class that touches the chunk files on disk. Chunks are stored by hash:
/// <c>DataPath/ab/cd/abcd...(64 hex chars)</c>. Register as a singleton.
/// </summary>
public class ChunkStore
{
    private const string TempSuffix = ".tmp";

    private readonly string _root;
    private readonly long _minFreeBytes;
    private readonly ILogger<ChunkStore> _logger;
    private readonly object _deleteLock = new();
    private int _count;

    public ChunkStore(IOptions<NodeOptions> options, ILogger<ChunkStore> logger)
    {
        _logger = logger;
        _root = Path.GetFullPath(options.Value.DataPath);
        _minFreeBytes = options.Value.MinFreeSpaceMb * 1024 * 1024;

        Directory.CreateDirectory(_root);

        // A crash in the middle of a write leaves a .tmp file. It is garbage (never a valid chunk): remove it.
        foreach (var leftover in Directory.EnumerateFiles(_root, "*" + TempSuffix, SearchOption.AllDirectories))
        {
            try { File.Delete(leftover); }
            catch (IOException ex) { _logger.LogWarning(ex, "Could not delete leftover temp file {File}", leftover); }
        }

        _count = ListAll().Count;
        _logger.LogInformation("ChunkStore ready at {Root} with {Count} chunks", _root, _count);
    }

    /// <summary>Number of chunks stored. Kept in memory so heartbeats don't scan the disk.</summary>
    public int Count => Volatile.Read(ref _count);

    public bool Exists(string hash) => File.Exists(PathFor(hash));

    /// <summary>Opens a chunk for streaming, or returns null if it isn't stored.</summary>
    public FileStream? OpenRead(string hash)
    {
        try
        {
            // FileShare.Delete: a DELETE arriving mid-download must not fail (or be blocked by) the reader.
            return new FileStream(PathFor(hash), FileMode.Open, FileAccess.Read,
                FileShare.Read | FileShare.Delete, bufferSize: 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    /// <summary>
    /// Stores a chunk. Never trusts the caller: it hashes the bytes itself and compares with <paramref name="hash"/>.
    /// The write goes to a temp file first and is renamed, so a crash can never leave a half-written chunk.
    /// </summary>
    public async Task<SaveResult> SaveAsync(string hash, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken = default)
    {
        var finalPath = PathFor(hash);

        if (File.Exists(finalPath))
            return SaveResult.AlreadyExists;

        if (FreeBytes() - bytes.Length < _minFreeBytes)
            return SaveResult.DiskFull;

        if (!ChunkHash.Matches(bytes.Span, hash))
            return SaveResult.HashMismatch;

        Directory.CreateDirectory(Path.GetDirectoryName(finalPath)!);

        // Unique name: two simultaneous PUTs of the same chunk must not write the same temp file.
        // Same folder as the final file: the rename is then atomic.
        var tempPath = $"{finalPath}.{Guid.NewGuid():N}{TempSuffix}";
        try
        {
            await using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                             bufferSize: 81920, FileOptions.Asynchronous))
            {
                await stream.WriteAsync(bytes, cancellationToken);
                stream.Flush(flushToDisk: true); // survive a power cut, not just a process crash
            }

            File.Move(tempPath, finalPath, overwrite: false);
            Interlocked.Increment(ref _count);
            return SaveResult.Created;
        }
        catch (IOException) when (File.Exists(finalPath))
        {
            // Another request stored the same chunk between our check and our rename.
            return SaveResult.AlreadyExists;
        }
        catch (IOException) when (FreeBytes() < bytes.Length)
        {
            // The disk filled up while writing (another writer, or our estimate was off).
            return SaveResult.DiskFull;
        }
        finally
        {
            TryDelete(tempPath); // no-op after a successful rename
        }
    }

    /// <summary>Removes a chunk. Safe to repeat. Returns true if a file was actually deleted.</summary>
    public bool Delete(string hash)
    {
        var path = PathFor(hash);
        lock (_deleteLock) // exists-check + delete + counter must be one step, or two deletes could double-decrement
        {
            if (!File.Exists(path))
                return false;

            File.Delete(path);
            Interlocked.Decrement(ref _count);
            return true;
        }
    }

    /// <summary>Every stored chunk's hash. Ignores temp files and anything that isn't a valid hash name.</summary>
    public IReadOnlyList<string> ListAll()
        => Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)
            .Select(Path.GetFileName)
            .Where(name => ChunkHash.IsValid(name))
            .Select(name => name!)
            .ToList();

    public long FreeSpaceMb() => FreeBytes() / 1024 / 1024;

    private long FreeBytes() => new DriveInfo(_root).AvailableFreeSpace;

    /// <summary>
    /// Maps a hash to its file path. Throws on a malformed hash: the file name comes straight from a URL,
    /// so this is the last line of defence against path traversal like "../../secret".
    /// </summary>
    private string PathFor(string hash)
    {
        if (!ChunkHash.IsValid(hash))
            throw new ArgumentException("Not a valid chunk hash.", nameof(hash));

        return Path.Combine(_root, hash[..2], hash[2..4], hash);
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { /* best effort; a leftover .tmp is removed at next startup */ }
    }
}
