using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using SteamKit2;

namespace WorkshopVault.Core.Engine;

public sealed record ManifestComparisonResult(
    int Added,
    int Modified,
    int Removed,
    long EstimatedDownloadBytes,
    List<string> Paths);

public sealed record InspectionResult(
    long TotalBytes,
    long ReusedBytes,
    int DamagedOrMissing,
    int ExtraFiles,
    IReadOnlyList<FileDifference> Differences);

/// <summary>
/// High-performance, game-agnostic depot file materializer, delta chunk reuser,
/// manifest comparator, and integrity verifier.
/// Enforces path traversal protection, Windows reserved device names, symlink rejection,
/// SHA-1 chunk + full-file verification, and configurable safety limits.
/// </summary>
public static class FileMaterializer
{
    public static readonly WorkshopOptions DefaultOptions = new();

    public static string ResolveLocalPath(string root, string manifestRelativePath, IReadOnlyList<string>? forbiddenNames = null)
    {
        if (string.IsNullOrEmpty(manifestRelativePath))
            throw new InvalidDataException("Manifest entry has an empty file path.");

        var parts = manifestRelativePath.Replace('\\', '/').TrimEnd('/').Split('/');
        foreach (var part in parts)
        {
            if (part.Length == 0 ||
                part is "." or ".." ||
                part.Contains(':') ||
                part.EndsWith('.') ||
                part.EndsWith(' ') ||
                part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                OutputNaming.IsReservedDeviceName(part))
            {
                throw new InvalidDataException($"Unsafe or non-portable manifest path segment: '{part}'.");
            }

            if (forbiddenNames is { Count: > 0 } &&
                forbiddenNames.Any(f => part.Equals(f, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidDataException($"Manifest path segment is forbidden by configuration: '{part}'.");
            }
        }

        return Path.Combine(root, Path.Combine(parts));
    }

    public static void ValidateManifestFiles(IReadOnlyCollection<DepotManifest.FileData> files, WorkshopOptions? options = null)
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "wv-validate-" + Guid.NewGuid().ToString("N"));
        PlanFiles(tempRoot, files, options ?? DefaultOptions, allowExistingRoot: true);
    }

    public static ManifestComparisonResult CompareManifests(
        IReadOnlyCollection<DepotManifest.FileData> before,
        IReadOnlyCollection<DepotManifest.FileData> after,
        WorkshopOptions? options = null)
    {
        var opts = options ?? DefaultOptions;
        var root = Path.Combine(Path.GetTempPath(), "wv-compare-" + Guid.NewGuid().ToString("N"));
        var oldFiles = PlanFiles(root, before, opts, allowExistingRoot: true)
            .ToDictionary(x => x.Path, x => x.File, StringComparer.OrdinalIgnoreCase);

        var paths = new List<string>();
        int added = 0, modified = 0;
        long downloadBytes = 0;

        foreach (var (path, file) in PlanFiles(root, after, opts, allowExistingRoot: true))
        {
            if (!oldFiles.Remove(path, out var prior))
            {
                added++;
                downloadBytes += checked((long)file.TotalSize);
                paths.Add("+ " + file.FileName);
                continue;
            }

            if (file.TotalSize == prior.TotalSize && file.FileHash!.SequenceEqual(prior.FileHash!))
                continue;

            modified++;
            paths.Add("~ " + file.FileName);
            var priorChunks = prior.Chunks.ToDictionary(c => c.Offset);
            foreach (var chunk in file.Chunks)
            {
                if (!priorChunks.TryGetValue(chunk.Offset, out var prev) ||
                    chunk.UncompressedLength != prev.UncompressedLength ||
                    !chunk.ChunkID!.SequenceEqual(prev.ChunkID!))
                {
                    downloadBytes += chunk.UncompressedLength;
                }
            }
        }

        paths.AddRange(oldFiles.Values.Select(f => "- " + f.FileName));
        return new ManifestComparisonResult(added, modified, oldFiles.Count, downloadBytes, paths);
    }

    public static async Task<InspectionResult> InspectAsync(
        string stagingOrVirtualRoot,
        IReadOnlyCollection<DepotManifest.FileData> files,
        string? installedFolder,
        WorkshopOptions? options = null,
        bool checkExtraFiles = false,
        CancellationToken ct = default,
        Action<DepotManifest.FileData, string, string>? onDifference = null)
    {
        var opts = options ?? DefaultOptions;
        var plan = PlanFiles(stagingOrVirtualRoot, files, opts, allowExistingRoot: true);
        long totalBytes = 0;
        long reusedBytes = 0;
        int damaged = 0;
        var diffs = new ConcurrentBag<FileDifference>();
        var expectedRelative = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in plan)
            expectedRelative.Add(NormalizeRelative(entry.File.FileName));

        await Parallel.ForEachAsync(
            plan,
            new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
            async (entry, token) =>
            {
                var file = entry.File;
                using var handle = OpenReadOnlyIfOrdinary(installedFolder, file.FileName, opts.ForbiddenNames);
                long matchedBytes = 0;
                long actualBytes = 0;

                if (handle != null)
                {
                    actualBytes = RandomAccess.GetLength(handle);
                    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
                    foreach (var chunk in file.Chunks.OrderBy(c => c.Offset))
                    {
                        var data = await ReadVerifiedChunkAsync(handle, chunk, token);
                        if (data == null) continue;
                        hash.AppendData(data);
                        matchedBytes += data.Length;
                    }

                    if (matchedBytes == (long)file.TotalSize &&
                        !(matchedBytes == 0 && file.FileHash!.All(b => b == 0)) &&
                        !hash.GetHashAndReset().SequenceEqual(file.FileHash!))
                    {
                        throw new InvalidDataException($"Manifest hash contradiction detected for '{file.FileName}'.");
                    }
                }

                Interlocked.Add(ref totalBytes, (long)file.TotalSize);
                Interlocked.Add(ref reusedBytes, matchedBytes);

                if (handle == null || matchedBytes != (long)file.TotalSize || actualBytes != matchedBytes)
                {
                    Interlocked.Increment(ref damaged);
                    var kind = handle == null ? "missing" : "modified";
                    string? actualSha256 = null;
                    if (handle != null)
                    {
                        await using var stream = new FileStream(handle, FileAccess.Read, bufferSize: 65536, isAsync: true);
                        stream.Position = 0;
                        actualSha256 = Convert.ToHexString(await SHA256.HashDataAsync(stream, token));
                    }

                    diffs.Add(new FileDifference(
                        NormalizeRelative(file.FileName),
                        kind,
                        actualSha256,
                        file.FileHash != null ? Convert.ToHexString(file.FileHash) : null,
                        (long)file.TotalSize,
                        actualBytes));

                    onDifference?.Invoke(file, kind, actualSha256 ?? "");
                }
            });

        var extraCount = 0;
        if (checkExtraFiles && installedFolder != null && Directory.Exists(installedFolder) && IsOrdinary(installedFolder))
        {
            foreach (var diskFile in Directory.EnumerateFiles(installedFolder, "*", SearchOption.AllDirectories))
            {
                ct.ThrowIfCancellationRequested();
                var rel = NormalizeRelative(Path.GetRelativePath(installedFolder, diskFile));
                if (rel.Equals(WorkshopMetadataSidecarStore.FileName, StringComparison.OrdinalIgnoreCase)) continue;
                if (!expectedRelative.Contains(rel))
                {
                    extraCount++;
                    long len = 0;
                    try { len = new FileInfo(diskFile).Length; } catch (IOException) { }
                    diffs.Add(new FileDifference(rel, "extra", null, null, 0, len));
                }
            }
        }

        return new InspectionResult(
            totalBytes,
            reusedBytes,
            damaged,
            extraCount,
            diffs.OrderBy(d => d.RelativePath, StringComparer.OrdinalIgnoreCase).ToArray());
    }

    public static async Task MaterializeAsync(
        string outputRoot,
        IReadOnlyCollection<DepotManifest.FileData> files,
        Func<DepotManifest.ChunkData, byte[], Task<int>> fetchChunk,
        Action<int> onBytesWritten,
        CancellationToken ct,
        WorkshopOptions? options = null,
        IReadOnlyList<string>? reuseFolders = null,
        Action<int>? onBytesReused = null,
        TransferWindow? sharedWindow = null,
        IReadOnlySet<string>? repairNames = null,
        PublicCache? cache = null,
        DateTimeOffset? lastWriteTimeUtc = null)
    {
        var opts = options ?? DefaultOptions;
        var plan = PlanFiles(outputRoot, files, opts, allowExistingRoot: false);
        DateTimeOffset? targetTimestamp = lastWriteTimeUtc is { } ts && ts > DateTimeOffset.UnixEpoch
            ? ts.ToUniversalTime()
            : null;

        if (repairNames != null)
        {
            plan.RemoveAll(entry => !repairNames.Contains(entry.File.FileName));
            if (plan.Count == 0 || plan.Count != repairNames.Count)
                throw new InvalidDataException("Repair target file set does not match manifest.");
        }

        async Task<byte[]> FetchVerifiedAsync(DepotManifest.ChunkData chunk, CancellationToken token)
        {
            async Task<byte[]> DownloadAsync()
            {
                var buffer = new byte[chunk.UncompressedLength];
                var read = await fetchChunk(chunk, buffer);
                if (read != buffer.Length)
                    throw new InvalidDataException("CDN returned truncated chunk length.");
                return buffer;
            }

            if (cache != null)
                return await cache.GetOrFetchChunkAsync(chunk, DownloadAsync, onBytesReused, token);

            var data = await DownloadAsync();
            if (!PublicCache.MatchesChunkHash(data, chunk))
                throw new InvalidDataException("Downloaded chunk failed SHA-1 verification.");
            return data;
        }

        static (string, uint) ChunkKey(DepotManifest.ChunkData chunk) =>
            (Convert.ToHexString(chunk.ChunkID!), chunk.UncompressedLength);

        var sharedChunks = new Dictionary<(string, uint), Lazy<Task<byte[]>>>();
        var seenChunks = new HashSet<(string, uint)>();
        var remainingBudget = opts.SharedChunkBudgetBytes;
        var width = opts.EffectiveParallelism;

        foreach (var chunk in plan.SelectMany(x => x.File.Chunks))
        {
            if (chunk.UncompressedLength > 1_048_576 && width > 16) width = 16;
            if (remainingBudget < chunk.UncompressedLength || seenChunks.Count >= 200_000) continue;
            var key = ChunkKey(chunk);
            if (seenChunks.Add(key) || sharedChunks.ContainsKey(key)) continue;
            sharedChunks[key] = new Lazy<Task<byte[]>>(() => FetchVerifiedAsync(chunk, ct));
            remainingBudget -= chunk.UncompressedLength;
        }
        seenChunks.Clear();

        using var ownWindow = sharedWindow == null ? new TransferWindow(width) : null;
        var slots = sharedWindow ?? ownWindow!;
        if (width < opts.EffectiveParallelism) slots.Clamp(width);

        var activeReuse = reuseFolders?.Where(f => !string.IsNullOrWhiteSpace(f)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray() ?? [];
        var fileOptions = new ParallelOptions { MaxDegreeOfParallelism = width, CancellationToken = ct };

        await Parallel.ForEachAsync(plan, fileOptions, async (entry, fileToken) =>
        {
            var (path, file) = entry;
            fileToken.ThrowIfCancellationRequested();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var handle = File.OpenHandle(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, FileOptions.Asynchronous);

            var openSources = new List<SafeFileHandle>();
            try
            {
                foreach (var folder in activeReuse)
                {
                    var old = OpenReadOnlyIfOrdinary(folder, file.FileName, opts.ForbiddenNames);
                    if (old != null) openSources.Add(old);
                }

                async ValueTask WriteChunkAsync(DepotManifest.ChunkData chunk, CancellationToken token)
                {
                    await slots.EnterAsync(token);
                    long writeMs = 0;
                    try
                    {
                        byte[]? data = null;
                        foreach (var src in openSources)
                        {
                            data = await ReadVerifiedChunkAsync(src, chunk, token);
                            if (data != null) break;
                        }

                        if (data != null)
                        {
                            onBytesReused?.Invoke(data.Length);
                        }
                        else
                        {
                            data = await (sharedChunks.Count > 0 && sharedChunks.TryGetValue(ChunkKey(chunk), out var once)
                                ? once.Value
                                : FetchVerifiedAsync(chunk, token));
                        }

                        var start = Stopwatch.GetTimestamp();
                        await RandomAccess.WriteAsync(handle, data, (long)chunk.Offset, token);
                        writeMs = (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                        onBytesWritten(data.Length);
                    }
                    finally
                    {
                        slots.Leave(writeMs);
                    }
                }

                if (file.Chunks.Count == 1)
                {
                    await WriteChunkAsync(file.Chunks[0], fileToken);
                }
                else if (file.Chunks.Count > 1)
                {
                    await Parallel.ForEachAsync(
                        file.Chunks,
                        new ParallelOptions { MaxDegreeOfParallelism = width, CancellationToken = fileToken },
                        WriteChunkAsync);
                }
            }
            finally
            {
                foreach (var src in openSources) src.Dispose();
            }

            await using (var stream = new FileStream(handle, FileAccess.Read, bufferSize: 65536, isAsync: true))
            {
                stream.Position = 0;
                var isEmptySentinel = file.TotalSize == 0 && file.Chunks.Count == 0 && stream.Length == 0 && file.FileHash!.All(b => b == 0);
                if (!isEmptySentinel)
                {
                    var actualHash = await SHA1.HashDataAsync(stream, fileToken);
                    if (!actualHash.SequenceEqual(file.FileHash!))
                        throw new InvalidDataException($"Final SHA-1 verification failed for '{file.FileName}'.");
                }

                // FileStream(SafeFileHandle, ...) disposes handle when the stream closes, so set mtime
                // on the open handle before leaving the using block.
                if (targetTimestamp.HasValue)
                    TrySetFileLastWriteTimeUtc(handle, targetTimestamp.Value);
            }
        });

        if (targetTimestamp.HasValue)
            ApplyDirectoryTimestampsBottomUp(outputRoot, targetTimestamp.Value);
    }

    internal static bool TrySetFileLastWriteTimeUtc(SafeFileHandle handle, DateTimeOffset lastWriteTimeUtc)
    {
        ArgumentNullException.ThrowIfNull(handle);
        if (lastWriteTimeUtc <= DateTimeOffset.UnixEpoch)
            return false;

        try
        {
            File.SetLastWriteTimeUtc(handle, lastWriteTimeUtc.UtcDateTime);
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException or ArgumentOutOfRangeException)
        {
            return false;
        }
    }

    /// <summary>
    /// Applies <paramref name="lastWriteTimeUtc"/> to ordinary (non-symlink/non-reparse-point)
    /// subdirectories and <paramref name="rootDirectory"/> bottom-up (deepest subdirectories first,
    /// root last). Never traverses or stamps symlinks/reparse points, and stays fail-safe if a
    /// restricted filesystem rejects directory mtime updates.
    /// </summary>
    public static void ApplyDirectoryTimestampsBottomUp(string rootDirectory, DateTimeOffset lastWriteTimeUtc)
    {
        if (lastWriteTimeUtc <= DateTimeOffset.UnixEpoch || string.IsNullOrWhiteSpace(rootDirectory))
            return;
        if (!IsOrdinaryDirectory(rootDirectory))
            return;

        var discovered = new List<string>();
        var pending = new Queue<string>();
        pending.Enqueue(rootDirectory);

        while (pending.Count > 0)
        {
            var current = pending.Dequeue();
            if (!IsOrdinaryDirectory(current))
                continue;

            discovered.Add(current);
            try
            {
                foreach (var child in Directory.EnumerateDirectories(current))
                {
                    if (IsOrdinaryDirectory(child))
                        pending.Enqueue(child);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        // BFS discovers shallower directories before deeper ones; reverse iteration stamps deepest first, root last.
        for (var i = discovered.Count - 1; i >= 0; i--)
            TrySetDirectoryLastWriteTimeUtc(discovered[i], lastWriteTimeUtc);
    }

    internal static bool TrySetDirectoryLastWriteTimeUtc(string directoryPath, DateTimeOffset lastWriteTimeUtc)
    {
        if (lastWriteTimeUtc <= DateTimeOffset.UnixEpoch || string.IsNullOrWhiteSpace(directoryPath))
            return false;

        try
        {
            if (!IsOrdinaryDirectory(directoryPath))
                return false;
            Directory.SetLastWriteTimeUtc(directoryPath, lastWriteTimeUtc.UtcDateTime);
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException or ArgumentOutOfRangeException)
        {
            return false;
        }
    }

    private static bool IsOrdinaryDirectory(string path)
    {
        try
        {
            var attrs = File.GetAttributes(path);
            return (attrs & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Discovers sibling already-downloaded folders for the same Workshop item (by sidecar metadata
    /// or <c>{id}-*</c> prefix) to maximize delta chunk reuse across versions.
    /// </summary>
    public static string[] FindSiblingVersionFolders(string outputParentDir, ulong publishedFileId, string? excludePath = null, int maxFolders = 3)
    {
        if (string.IsNullOrWhiteSpace(outputParentDir) || !Directory.Exists(outputParentDir) || !IsOrdinary(outputParentDir))
            return [];

        var prefix = publishedFileId.ToString() + "-";
        var fullExclude = excludePath != null ? Path.GetFullPath(excludePath) : null;
        try
        {
            return new DirectoryInfo(outputParentDir).EnumerateDirectories()
                .Where(d =>
                    (d.Attributes & FileAttributes.ReparsePoint) == 0 &&
                    !d.Name.StartsWith(".wv-", StringComparison.OrdinalIgnoreCase) &&
                    (d.Name.Equals(publishedFileId.ToString(), StringComparison.OrdinalIgnoreCase) ||
                     d.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                     MatchesSidecarId(d.FullName, publishedFileId)) &&
                    (fullExclude == null || !Path.GetFullPath(d.FullName).Equals(fullExclude, StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(d => d.LastWriteTimeUtc)
                .Take(maxFolders)
                .Select(d => d.FullName)
                .ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static bool MatchesSidecarId(string folder, ulong id)
    {
        try
        {
            var meta = WorkshopMetadataSidecarStore.GetPath(folder);
            if (!File.Exists(meta)) return false;
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(meta));
            return doc.RootElement.TryGetProperty("publishedFileId", out var prop) &&
                   prop.TryGetUInt64(out var found) && found == id;
        }
        catch
        {
            return false;
        }
    }

    private static List<(string Path, DepotManifest.FileData File)> PlanFiles(
        string root,
        IReadOnlyCollection<DepotManifest.FileData> files,
        WorkshopOptions options,
        bool allowExistingRoot)
    {
        if (files.Count > options.MaxFileCount)
            throw new InvalidDataException($"Manifest contains {files.Count} entries, exceeding limit ({options.MaxFileCount}).");
        if (!allowExistingRoot && (Directory.Exists(root) || File.Exists(root)))
            throw new InvalidDataException($"Output staging directory already exists: '{root}'.");

        ulong total = 0;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var plan = new List<(string Path, DepotManifest.FileData File)>();

        foreach (var file in files)
        {
            var localPath = ResolveLocalPath(root, file.FileName, options.ForbiddenNames);
            if (!seen.Add(localPath))
                throw new InvalidDataException($"Duplicate manifest path (case-insensitive collision): '{file.FileName}'.");
            if (file.Flags.HasFlag(EDepotFileFlag.Symlink) || !string.IsNullOrEmpty(file.LinkTarget))
                throw new InvalidDataException($"Symlink entries are rejected for safety: '{file.FileName}'.");
            if (file.Flags.HasFlag(EDepotFileFlag.Directory))
                continue;
            if (file.TotalSize > options.MaxTotalBytes - total || file.FileHash?.Length != 20)
                throw new InvalidDataException($"Manifest exceeds size limit or has invalid SHA-1 hash for '{file.FileName}'.");

            total += file.TotalSize;
            ulong nextOffset = 0;
            foreach (var chunk in file.Chunks.OrderBy(c => c.Offset))
            {
                if (chunk.ChunkID?.Length != 20 ||
                    chunk.Offset != nextOffset ||
                    chunk.UncompressedLength == 0 ||
                    chunk.UncompressedLength > options.MaxChunkBytes)
                {
                    throw new InvalidDataException($"Invalid chunk layout in '{file.FileName}'.");
                }
                nextOffset += chunk.UncompressedLength;
            }
            if (nextOffset != file.TotalSize)
                throw new InvalidDataException($"Chunk total length mismatch in '{file.FileName}'.");

            plan.Add((localPath, file));
        }

        if (options.RequireAboutXml)
        {
            var aboutPath = Path.Combine(root, "About", "About.xml");
            if (!plan.Any(x => x.Path.Equals(aboutPath, StringComparison.OrdinalIgnoreCase) && x.File.TotalSize > 0))
                throw new InvalidDataException("Required non-empty About/About.xml was not found in manifest.");
        }

        return plan;
    }

    private static bool IsOrdinary(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static SafeFileHandle? OpenReadOnlyIfOrdinary(string? root, string manifestName, IReadOnlyList<string>? forbiddenNames)
    {
        if (string.IsNullOrEmpty(root) || !IsOrdinary(root)) return null;
        string target;
        try { target = ResolveLocalPath(root, manifestName, forbiddenNames); }
        catch (InvalidDataException) { return null; }

        var walk = root;
        foreach (var part in Path.GetRelativePath(root, target).Split(Path.DirectorySeparatorChar))
        {
            walk = Path.Combine(walk, part);
            if (!IsOrdinary(walk)) return null;
        }

        try
        {
            return File.OpenHandle(target, FileMode.Open, FileAccess.Read, FileShare.Read,
                FileOptions.Asynchronous | FileOptions.RandomAccess);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static async Task<byte[]?> ReadVerifiedChunkAsync(SafeFileHandle handle, DepotManifest.ChunkData chunk, CancellationToken ct)
    {
        try
        {
            var offset = (long)chunk.Offset;
            if (RandomAccess.GetLength(handle) < offset + chunk.UncompressedLength) return null;
            var data = new byte[chunk.UncompressedLength];
            var position = 0;
            while (position < data.Length)
            {
                var read = await RandomAccess.ReadAsync(handle, data.AsMemory(position), offset + position, ct);
                if (read == 0) return null;
                position += read;
            }
            return SHA1.HashData(data).SequenceEqual(chunk.ChunkID!) ? data : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string NormalizeRelative(string path) => path.Replace('\\', '/').TrimStart('/');
}
