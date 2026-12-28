using System.Security.Cryptography;
using SteamKit2;

namespace WorkshopVault.Core.Engine;

/// <summary>
/// Session-local LRU cache for verified public manifests and chunks with single-flight coalescing.
/// Always disabled (<c>null</c>) for authenticated sessions.
/// Cancellation is isolated per caller: cancelling the flight owner does not abort coalesced waiters,
/// and cancelling a waiter unblocks immediately without waiting for the owner.
/// </summary>
public sealed class PublicCache(
    int manifestBytes = WorkshopOptions.DefaultManifestCacheBytes,
    int chunkBytes = WorkshopOptions.DefaultChunkCacheBytes)
{
    private readonly Recent<(uint, ulong), DepotManifest> _manifests = new(manifestBytes, 64);
    private readonly Recent<(string, uint), byte[]> _chunks = new(chunkBytes, 16384);
    private readonly Dictionary<(string, uint), Lazy<Task<byte[]>>> _pending = new();

    public static PublicCache? ForSession(bool isAuthenticated, WorkshopOptions? options = null) =>
        isAuthenticated
            ? null
            : new PublicCache(
                options?.ManifestCacheBytes ?? WorkshopOptions.DefaultManifestCacheBytes,
                options?.ChunkCacheBytes ?? WorkshopOptions.DefaultChunkCacheBytes);

    public DepotManifest? FindManifest(uint depotId, ulong manifestGid) => _manifests.Get((depotId, manifestGid));

    public static void CheckIdentity(uint depotId, ulong manifestGid, DepotManifest manifest)
    {
        if (manifest.ManifestGID != manifestGid ||
            manifest.DepotID != depotId ||
            manifest.FilenamesEncrypted ||
            manifest.Files == null)
        {
            throw new InvalidDataException("Steam manifest identity mismatch or encrypted filenames.");
        }
    }

    public void RememberManifest(uint depotId, ulong manifestGid, DepotManifest manifest, WorkshopOptions? options = null)
    {
        CheckIdentity(depotId, manifestGid, manifest);
        long cost = 512;
        foreach (var file in manifest.Files!)
        {
            cost += 512L + 2L * file.FileName.Length + 192L * file.Chunks.Count;
            if (cost > manifestBytes) return;
        }
        FileMaterializer.ValidateManifestFiles(manifest.Files, options);
        _manifests.Put((depotId, manifestGid), manifest, cost);
    }

    public Task<byte[]> GetOrFetchChunkAsync(
        DepotManifest.ChunkData chunk,
        Func<Task<byte[]>> fetch,
        Action<int>? onReused,
        CancellationToken ct = default) =>
        GetOrFetchChunkCoreAsync(chunk, fetch, onReused, ct, allowFallback: true);

    private async Task<byte[]> GetOrFetchChunkCoreAsync(
        DepotManifest.ChunkData chunk,
        Func<Task<byte[]>> fetch,
        Action<int>? onReused,
        CancellationToken ct,
        bool allowFallback)
    {
        ct.ThrowIfCancellationRequested();
        var key = (Convert.ToHexString(chunk.ChunkID!), chunk.UncompressedLength);
        Lazy<Task<byte[]>>? flight = null;
        var owner = false;
        byte[]? data;

        lock (_pending)
        {
            data = _chunks.Get(key);
            if (data == null && !_pending.TryGetValue(key, out flight))
            {
                owner = true;
                _pending[key] = flight = new Lazy<Task<byte[]>>(fetch);
            }
        }

        if (owner)
        {
            try
            {
                var task = flight!.Value;
                data = await task.WaitAsync(ct).ConfigureAwait(false);
                if (!MatchesChunkHash(data, chunk))
                    throw new InvalidDataException("Downloaded chunk failed SHA-1 verification.");
                _chunks.Put(key, data, data.Length);
                return data;
            }
            finally
            {
                RemoveFlight(key, flight!);
            }
        }

        if (data == null)
        {
            try
            {
                data = await flight!.Value.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (Exception) when (!ct.IsCancellationRequested && allowFallback)
            {
                // Owner's flight failed or was cancelled by another caller's token.
                // Evict the dead flight before recursing so we never re-coalesce onto it
                // if owner's finally hasn't run yet.
                RemoveFlight(key, flight!);
                return await GetOrFetchChunkCoreAsync(chunk, fetch, onReused, ct, allowFallback: false).ConfigureAwait(false);
            }

            if (!MatchesChunkHash(data, chunk))
                throw new InvalidDataException("Coalesced chunk failed SHA-1 verification.");
        }
        else if (!MatchesChunkHash(data, chunk))
        {
            _chunks.Remove(key);
            return await GetOrFetchChunkCoreAsync(chunk, fetch, onReused, ct, allowFallback).ConfigureAwait(false);
        }

        onReused?.Invoke(data.Length);
        return data;
    }

    private void RemoveFlight((string, uint) key, Lazy<Task<byte[]>> flight)
    {
        lock (_pending)
        {
            if (_pending.TryGetValue(key, out var current) && ReferenceEquals(current, flight))
                _pending.Remove(key);
        }
    }

    public static bool MatchesChunkHash(byte[] data, DepotManifest.ChunkData chunk) =>
        data.Length == chunk.UncompressedLength && SHA1.HashData(data).SequenceEqual(chunk.ChunkID!);

    private sealed class Recent<TKey, TValue>(int budget, int maxEntries)
        where TKey : notnull
        where TValue : class
    {
        private readonly LinkedList<TKey> _order = new();
        private readonly Dictionary<TKey, (TValue Value, long Cost, LinkedListNode<TKey> Node)> _entries = new();
        private long _used;

        public TValue? Get(TKey key)
        {
            lock (_order)
            {
                if (!_entries.TryGetValue(key, out var entry)) return null;
                _order.Remove(entry.Node);
                _order.AddLast(entry.Node);
                return entry.Value;
            }
        }

        public void Remove(TKey key)
        {
            lock (_order)
            {
                if (!_entries.Remove(key, out var entry)) return;
                _order.Remove(entry.Node);
                _used -= entry.Cost;
            }
        }

        public void Put(TKey key, TValue value, long cost)
        {
            if (cost > budget || maxEntries <= 0) return;
            lock (_order)
            {
                Remove(key);
                while (_entries.Count >= maxEntries || _used + cost > budget)
                {
                    if (_order.First == null) return;
                    Remove(_order.First.Value);
                }
                _entries.Add(key, (value, cost, _order.AddLast(key)));
                _used += cost;
            }
        }
    }
}
