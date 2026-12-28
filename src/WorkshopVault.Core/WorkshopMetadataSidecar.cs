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

    public static async Task<string> WriteAsync(string folderPath, WorkshopMetadataSidecar sidecar, CancellationToken ct = default)
    {
        Directory.CreateDirectory(folderPath);
        var targetPath = GetPath(folderPath);
        var tempPath = targetPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(sidecar, JsonOptions);
            await File.WriteAllBytesAsync(tempPath, bytes, ct);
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
