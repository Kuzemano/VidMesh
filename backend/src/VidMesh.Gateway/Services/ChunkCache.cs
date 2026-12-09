using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace VidMesh.Gateway;

/// <summary>
/// In-memory store of chunks that have ALREADY been verified against their hash, so repeat views and seeking
/// don't go back to the nodes. It has its own <see cref="MemoryCache"/> with a size limit: with a limit set,
/// every entry must declare its size, which a shared cache used by other code could not guarantee.
/// </summary>
public sealed class ChunkCache : IDisposable
{
    private readonly MemoryCache _cache;

    public ChunkCache(IOptions<GatewayOptions> options)
    {
        _cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = options.Value.ChunkCacheMb * 1024L * 1024L });
    }

    public bool TryGet(string hash, out byte[] bytes)
    {
        if (_cache.TryGetValue(hash, out byte[]? found) && found is not null)
        {
            bytes = found;
            return true;
        }

        bytes = [];
        return false;
    }

    /// <summary>Only ever call this with bytes whose SHA-256 equals <paramref name="hash"/>.</summary>
    public void Set(string hash, byte[] bytes)
        => _cache.Set(hash, bytes, new MemoryCacheEntryOptions { Size = bytes.Length, SlidingExpiration = TimeSpan.FromMinutes(10) });

    public void Dispose() => _cache.Dispose();
}
