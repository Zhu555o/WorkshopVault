namespace WorkshopVault.Core.Engine;

/// <summary>
/// Manages sibling <c>.wv-&lt;id&gt;-&lt;guid&gt;.partial</c> directories so interrupted downloads
/// can resume verified chunks across retries and only publish atomically via <see cref="Directory.Move"/>.
/// Each active partial holds an exclusive sibling lock file so concurrent downloads of the same
/// item never adopt or delete each other's in-progress directories.
/// </summary>
public sealed class PartialStore : IDisposable
{
    public const string PrefixFormat = ".wv-{0}-";
    private const string Suffix = ".partial";
    private const string LockSuffix = ".lock";

    private readonly List<FileStream> _resumeLocks = [];
    private FileStream? _outputLock;
    private bool _disposed;

    public string OutputPath { get; }
    public string[] ResumeSources { get; } = [];
    public string DestinationPath { get; }

    public PartialStore(string destinationPath, ulong publishedFileId, bool resume)
    {
        DestinationPath = Path.GetFullPath(destinationPath);
        OutputPath = DestinationPath;

        var parent = Directory.GetParent(DestinationPath);
        if (!resume || parent == null) return;

        var prefix = string.Format(PrefixFormat, publishedFileId);
        try
        {
            var outputPath = "";
            FileStream? outputLock = null;
            for (var attempt = 0; attempt < 4 && outputLock == null; attempt++)
            {
                outputPath = Path.Combine(parent.FullName, prefix + Guid.NewGuid().ToString("N") + Suffix);
                outputLock = TryAcquireLock(outputPath);
            }
            if (outputLock == null)
                return;

            _outputLock = outputLock;
            OutputPath = outputPath;

            if (parent.Exists)
            {
                var candidates = parent.GetDirectories(prefix + "*" + Suffix)
                    .Where(d => !Path.GetFullPath(d.FullName).Equals(outputPath, StringComparison.OrdinalIgnoreCase) &&
                                d.Name.Length == prefix.Length + 32 + Suffix.Length &&
                                Guid.TryParseExact(d.Name.AsSpan(prefix.Length, 32), "N", out _) &&
                                (d.Attributes & FileAttributes.ReparsePoint) == 0)
                    .OrderByDescending(d => d.LastWriteTimeUtc)
                    .ToArray();

                var adopted = new List<string>(2);
                foreach (var dir in candidates)
                {
                    var candidateLock = TryAcquireLock(dir.FullName);
                    if (candidateLock == null)
                    {
                        // Owned by another active download: never adopt or delete.
                        continue;
                    }

                    if (adopted.Count < 2)
                    {
                        adopted.Add(dir.FullName);
                        _resumeLocks.Add(candidateLock);
                    }
                    else
                    {
                        Discard(dir.FullName);
                        ReleaseAndCleanupLock(candidateLock, dir.FullName);
                    }
                }

                ResumeSources = adopted.ToArray();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ReleaseAllLocks();
            OutputPath = DestinationPath;
            ResumeSources = [];
        }
    }

    public void Publish(bool overwriteExisting = false)
    {
        if (OutputPath == DestinationPath)
        {
            ReleaseAllLocks();
            return;
        }

        var parent = Path.GetDirectoryName(DestinationPath);
        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);

        if (overwriteExisting && Directory.Exists(DestinationPath))
        {
            var backup = DestinationPath + ".bak-" + Guid.NewGuid().ToString("N");
            Directory.Move(DestinationPath, backup);
            try
            {
                Directory.Move(OutputPath, DestinationPath);
                Discard(backup);
            }
            catch
            {
                if (!Directory.Exists(DestinationPath) && Directory.Exists(backup))
                    Directory.Move(backup, DestinationPath);
                throw;
            }
        }
        else
        {
            Directory.Move(OutputPath, DestinationPath);
        }

        if (_outputLock != null)
        {
            ReleaseAndCleanupLock(_outputLock, OutputPath);
            _outputLock = null;
        }

        for (var i = 0; i < ResumeSources.Length; i++)
        {
            Discard(ResumeSources[i]);
            if (i < _resumeLocks.Count)
                ReleaseAndCleanupLock(_resumeLocks[i], ResumeSources[i]);
        }
        _resumeLocks.Clear();
    }

    public void DiscardOutput()
    {
        if (OutputPath != DestinationPath)
        {
            Discard(OutputPath);
            if (_outputLock != null)
            {
                ReleaseAndCleanupLock(_outputLock, OutputPath);
                _outputLock = null;
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ReleaseAllLocks();
    }

    private void ReleaseAllLocks()
    {
        if (_outputLock != null)
        {
            try { _outputLock.Dispose(); } catch { }
            _outputLock = null;
        }
        foreach (var handle in _resumeLocks)
        {
            try { handle.Dispose(); } catch { }
        }
        _resumeLocks.Clear();
    }

    private static string GetLockPath(string partialDir) => partialDir + LockSuffix;

    private static FileStream? TryAcquireLock(string partialDir)
    {
        try
        {
            var lockPath = GetLockPath(partialDir);
            var dir = Path.GetDirectoryName(lockPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            // DeleteOnClose works safely with FileShare.None on Windows NTFS so abandoned locks vanish on close/crash.
            var options = OperatingSystem.IsWindows() ? FileOptions.DeleteOnClose : FileOptions.None;
            return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, bufferSize: 1, options);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static void ReleaseAndCleanupLock(FileStream handle, string partialDir)
    {
        try { handle.Dispose(); } catch { }
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                var lockPath = GetLockPath(partialDir);
                if (File.Exists(lockPath)) File.Delete(lockPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    public static void Discard(string path)
    {
        try
        {
            if (Directory.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0)
                Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}

/// <summary>
/// Single-slot speculative manifest prefetch. Failures gracefully fall back to foreground loading.
/// </summary>
public sealed class Lookahead<T>(Func<ulong, Task<T>> load) where T : class
{
    private Task<T?>? _pending;
    private ulong _expectedId;

    private async Task<T?> TryLoadAsync(ulong id)
    {
        try { return await load(id); }
        catch { return null; }
    }

    public void Start(ulong id)
    {
        if (_pending != null) throw new InvalidOperationException("Lookahead slot is already occupied.");
        _expectedId = id;
        _pending = TryLoadAsync(id);
    }

    public async Task<T?> TakeAsync(ulong id)
    {
        if (_pending == null) return null;
        if (id != _expectedId) throw new InvalidOperationException("Lookahead item ID mismatch.");
        var task = _pending;
        _pending = null;
        return await task;
    }
}
