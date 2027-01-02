using System.Text.Json;

namespace WorkshopVault.Core;

public static class WorkshopMetadataSidecarStore
{
    public const string FileName = ".workshopvault-meta.json";
    public const int CurrentSchemaVersion = 1;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static string GetPath(string folderPath) => Path.Combine(folderPath, FileName);

    public static async Task<string> WriteAsync(
        string folderPath,
        WorkshopMetadataSidecar sidecar,
        CancellationToken ct = default,
        DateTimeOffset? lastWriteTimeUtc = null)
    {
        Directory.CreateDirectory(folderPath);
        if ((File.GetAttributes(folderPath) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            throw new IOException($"Refusing to write metadata sidecar into a reparse point or non-directory: '{folderPath}'.");

        var targetPath = GetPath(folderPath);
        if (File.Exists(targetPath) && (File.GetAttributes(targetPath) & FileAttributes.ReparsePoint) != 0)
            throw new IOException($"Refusing to overwrite a symlink/reparse point metadata sidecar: '{targetPath}'.");

        var tempPath = targetPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(sidecar, JsonOptions);
            await using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous))
            {
                await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
                if (lastWriteTimeUtc is { } ts && ts > DateTimeOffset.UnixEpoch)
                    Engine.FileMaterializer.TrySetFileLastWriteTimeUtc(stream.SafeFileHandle, ts);
            }
            File.Move(tempPath, targetPath, overwrite: true);
            return targetPath;
        }
        finally
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    public static async Task<WorkshopMetadataSidecar?> ReadAsync(string folderPath, CancellationToken ct = default)
    {
        var path = GetPath(folderPath);
        if (!File.Exists(path)) return null;
        try
        {
            var bytes = await File.ReadAllBytesAsync(path, ct);
            return JsonSerializer.Deserialize<WorkshopMetadataSidecar>(bytes, JsonOptions);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }
}
