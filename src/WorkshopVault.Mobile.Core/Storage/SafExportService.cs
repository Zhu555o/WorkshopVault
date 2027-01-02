using WorkshopVault.Core;

namespace WorkshopVault.Mobile.Core.Storage;

/// <summary>
/// Abstraction over an Android Storage Access Framework (SAF) <c>DocumentsContract</c> tree,
/// allowing pure <c>net10.0</c> streaming export logic to be unit-tested without Android APIs.
/// </summary>
public interface ISafDocumentTree
{
    string DisplayName { get; }
    string TreeUri { get; }
    ISafDocumentTree CreateOrOpenSubdirectory(string name);
    Stream OpenWriteFile(string name, string mimeType);
}

public sealed record SafExportResult(int FilesExported, long BytesExported, string DestinationName);

/// <summary>
/// Recursively exports a local app-private directory into a user-selected SAF tree
/// while rejecting any symlink or reparse point (Fail-Closed).
/// </summary>
public sealed class SafExportService
{
    public const int DefaultBufferSize = 81920; // 80 KiB

    public async Task<SafExportResult> ExportDirectoryAsync(
        string sourceDirectory,
        ISafDocumentTree destinationRoot,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(sourceDirectory))
            throw new WorkshopException(WorkshopErrorKind.InvalidArgument, "导出源目录不能为空。");
        ArgumentNullException.ThrowIfNull(destinationRoot);
        ct.ThrowIfCancellationRequested();

        var fullSource = Path.GetFullPath(sourceDirectory);
        ValidateDirectoryNotSymlink(fullSource, isRoot: true);

        var filesExported = 0;
        var bytesExported = 0L;
        var buffer = new byte[DefaultBufferSize];

        async Task WalkAsync(string currentSourceDir, ISafDocumentTree currentDestTree, string relativePrefix)
        {
            ct.ThrowIfCancellationRequested();

            string[] entries;
            try
            {
                entries = Directory.GetFileSystemEntries(currentSourceDir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new WorkshopException(WorkshopErrorKind.IoError, "无法读取导出源目录内容。", ex);
            }

            Array.Sort(entries, StringComparer.Ordinal);

            foreach (var entryPath in entries)
            {
                ct.ThrowIfCancellationRequested();

                FileAttributes attrs;
                try
                {
                    attrs = File.GetAttributes(entryPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    throw new WorkshopException(WorkshopErrorKind.IoError, "无法读取导出条目属性。", ex);
                }

                if ((attrs & FileAttributes.ReparsePoint) != 0)
                    throw new WorkshopException(WorkshopErrorKind.IoError, "安全限制：导出目录包含符号链接或重解析点，已中止导出。");

                var name = Path.GetFileName(entryPath);
                if (string.IsNullOrEmpty(name) || name is "." or "..")
                    throw new WorkshopException(WorkshopErrorKind.IoError, "检测到非法的导出条目名称。");

                var relativePath = string.IsNullOrEmpty(relativePrefix) ? name : $"{relativePrefix}/{name}";

                if ((attrs & FileAttributes.Directory) != 0)
                {
                    var dirInfo = new DirectoryInfo(entryPath);
                    if (dirInfo.LinkTarget != null)
                        throw new WorkshopException(WorkshopErrorKind.IoError, "安全限制：导出目录包含符号链接子目录，已中止导出。");

                    ISafDocumentTree childTree;
                    try
                    {
                        childTree = currentDestTree.CreateOrOpenSubdirectory(name);
                    }
                    catch (WorkshopException)
                    {
                        throw;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        throw new WorkshopException(WorkshopErrorKind.IoError, $"无法在目标共享目录中创建子目录：{relativePath}", ex);
                    }

                    await WalkAsync(entryPath, childTree, relativePath).ConfigureAwait(false);
                }
                else
                {
                    var fileInfo = new FileInfo(entryPath);
                    if (fileInfo.LinkTarget != null)
                        throw new WorkshopException(WorkshopErrorKind.IoError, "安全限制：导出目录包含符号链接文件，已中止导出。");

                    progress?.Report($"正在导出：{relativePath}");

                    try
                    {
                        await using var sourceStream = new FileStream(
                            entryPath,
                            new FileStreamOptions
                            {
                                Mode = FileMode.Open,
                                Access = FileAccess.Read,
                                Share = FileShare.Read,
                                BufferSize = DefaultBufferSize,
                                Options = FileOptions.Asynchronous | FileOptions.SequentialScan
                            });

                        // Re-check attributes on the opened handle / path to narrow TOCTOU window.
                        if ((File.GetAttributes(sourceStream.SafeFileHandle) & FileAttributes.ReparsePoint) != 0)
                            throw new WorkshopException(WorkshopErrorKind.IoError, "安全限制：检测到符号链接文件，已中止导出。");

                        var mimeType = GuessMimeType(name);
                        await using var destStream = currentDestTree.OpenWriteFile(name, mimeType);

                        int read;
                        while ((read = await sourceStream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false)) > 0)
                        {
                            ct.ThrowIfCancellationRequested();
                            await destStream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                            bytesExported += read;
                        }

                        await destStream.FlushAsync(ct).ConfigureAwait(false);
                        filesExported++;
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (WorkshopException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        throw new WorkshopException(WorkshopErrorKind.IoError, $"导出文件失败：{relativePath}", ex);
                    }
                }
            }
        }

        await WalkAsync(fullSource, destinationRoot, "").ConfigureAwait(false);
        return new SafExportResult(filesExported, bytesExported, destinationRoot.DisplayName);
    }

    private static void ValidateDirectoryNotSymlink(string fullPath, bool isRoot)
    {
        FileAttributes attrs;
        try
        {
            attrs = File.GetAttributes(fullPath);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new WorkshopException(
                WorkshopErrorKind.IoError,
                isRoot ? "导出源目录不存在。" : "导出子目录不存在。",
                ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new WorkshopException(WorkshopErrorKind.IoError, "无法访问导出源目录。", ex);
        }

        if ((attrs & FileAttributes.ReparsePoint) != 0 || new DirectoryInfo(fullPath).LinkTarget != null)
            throw new WorkshopException(WorkshopErrorKind.IoError, "安全限制：拒绝导出符号链接或重解析点目录。");

        if ((attrs & FileAttributes.Directory) == 0)
            throw new WorkshopException(WorkshopErrorKind.IoError, "导出源路径不是目录。");
    }

    private static string GuessMimeType(string fileName)
    {
        var ext = Path.GetExtension(fileName);
        return ext.ToLowerInvariant() switch
        {
            ".txt" or ".md" or ".log" or ".ini" or ".cfg" => "text/plain",
            ".json" => "application/json",
            ".xml" => "application/xml",
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".webp" => "image/webp",
            ".gif" => "image/gif",
            ".svg" => "image/svg+xml",
            ".zip" => "application/zip",
            ".pdf" => "application/pdf",
            _ => "application/octet-stream"
        };
    }
}
