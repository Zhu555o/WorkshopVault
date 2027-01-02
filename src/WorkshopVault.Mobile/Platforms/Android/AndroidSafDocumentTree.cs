using Android.Content;
using AndroidX.DocumentFile.Provider;
using WorkshopVault.Mobile.Core.Storage;
using AndroidUri = Android.Net.Uri;

namespace WorkshopVault.Mobile.Platforms.Android;

/// <summary>
/// Android Storage Access Framework (SAF) <see cref="ISafDocumentTree"/> adapter backed by
/// <see cref="DocumentFile"/> and <see cref="ContentResolver.OpenOutputStream(AndroidUri, string)"/>.
/// </summary>
public sealed class AndroidSafDocumentTree : ISafDocumentTree
{
    private readonly Context _context;
    private readonly DocumentFile _directory;

    private AndroidSafDocumentTree(Context context, DocumentFile directory, string treeUri)
    {
        _context = context;
        _directory = directory;
        TreeUri = treeUri;
    }

    public string DisplayName => string.IsNullOrWhiteSpace(_directory.Name) ? TreeUri : _directory.Name!;

    public string TreeUri { get; }

    public static AndroidSafDocumentTree FromTreeUri(Context context, AndroidUri treeUri)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(treeUri);

        var appContext = context.ApplicationContext ?? context;
        var root = DocumentFile.FromTreeUri(appContext, treeUri);
        if (root == null || !root.Exists() || !root.IsDirectory)
            throw new IOException("无法访问所选的 SAF 共享目录，请重新选择可读写的目录。");

        return new AndroidSafDocumentTree(appContext, root, treeUri.ToString() ?? string.Empty);
    }

    public ISafDocumentTree CreateOrOpenSubdirectory(string name)
    {
        ValidateSegmentName(name);

        var existing = _directory.FindFile(name);
        if (existing != null && existing.Exists())
        {
            if (!existing.IsDirectory)
                throw new IOException($"目标 SAF 路径中已存在同名文件，无法创建目录：{name}");

            return new AndroidSafDocumentTree(_context, existing, existing.Uri?.ToString() ?? TreeUri);
        }

        var created = _directory.CreateDirectory(name);
        if (created == null || !created.Exists() || !created.IsDirectory)
            throw new IOException($"无法在 SAF 目录中创建子目录：{name}");

        return new AndroidSafDocumentTree(_context, created, created.Uri?.ToString() ?? TreeUri);
    }

    public Stream OpenWriteFile(string name, string mimeType)
    {
        ValidateSegmentName(name);

        var existing = _directory.FindFile(name);
        if (existing != null && existing.Exists())
        {
            if (existing.IsDirectory)
                throw new IOException($"目标 SAF 路径中已存在同名目录，无法写入文件：{name}");

            if (!existing.Delete())
                throw new IOException($"无法替换目标 SAF 目录中的已有文件：{name}");
        }

        // Always pass "application/octet-stream" so Android ExternalStorageProvider /
        // DocumentsContract.createDocument never appends an extra extension (e.g. ".txt")
        // to exported mod filenames such as "config.ini" or "README.md".
        _ = mimeType;
        var created = _directory.CreateFile("application/octet-stream", name);
        if (created?.Uri == null)
            throw new IOException($"无法在 SAF 目录中创建文件：{name}");

        var output = _context.ContentResolver?.OpenOutputStream(created.Uri, "wt");
        if (output == null)
            throw new IOException($"无法打开 SAF 文件输出流：{name}");

        return output;
    }

    private static void ValidateSegmentName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)
            || name is "." or ".."
            || name.Contains('/')
            || name.Contains('\\')
            || name.Contains('\0'))
        {
            throw new IOException($"非法 SAF 路径段：{name}");
        }
    }
}
