using Android.Content;
using Android.Provider;
using WorkshopVault.Mobile.Core.Storage;
using AndroidUri = Android.Net.Uri;

namespace WorkshopVault.Mobile.Platforms.Android;

/// <summary>
/// Android Storage Access Framework (SAF) <see cref="ISafDocumentTree"/> adapter backed directly by
/// Android's built-in <see cref="DocumentsContract"/> and
/// <see cref="ContentResolver.OpenOutputStream(AndroidUri, string)"/>.
/// </summary>
public sealed class AndroidSafDocumentTree : ISafDocumentTree
{
    private static readonly string[] RootProjection =
    [
        DocumentsContract.Document.ColumnDisplayName,
        DocumentsContract.Document.ColumnMimeType
    ];

    private static readonly string[] ChildProjection =
    [
        DocumentsContract.Document.ColumnDocumentId,
        DocumentsContract.Document.ColumnDisplayName,
        DocumentsContract.Document.ColumnMimeType
    ];

    private readonly Context _context;
    private readonly AndroidUri _treeUri;
    private readonly string _documentId;
    private readonly AndroidUri _documentUri;
    private readonly string _displayName;

    private AndroidSafDocumentTree(
        Context context,
        AndroidUri treeUri,
        string documentId,
        AndroidUri documentUri,
        string? displayName)
    {
        _context = context;
        _treeUri = treeUri;
        _documentId = documentId;
        _documentUri = documentUri;
        TreeUri = documentUri.ToString() ?? treeUri.ToString() ?? string.Empty;
        _displayName = string.IsNullOrWhiteSpace(displayName) ? TreeUri : displayName;
    }

    public string DisplayName => _displayName;

    public string TreeUri { get; }

    public static AndroidSafDocumentTree FromTreeUri(Context context, AndroidUri treeUri)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(treeUri);

        var appContext = context.ApplicationContext ?? context;
        var resolver = appContext.ContentResolver
            ?? throw new IOException("无法获取 Android ContentResolver。");

        string? treeDocId;
        try
        {
            treeDocId = DocumentsContract.GetTreeDocumentId(treeUri);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new IOException("无法访问所选的 SAF 共享目录，请重新选择可读写的目录。", ex);
        }

        if (string.IsNullOrWhiteSpace(treeDocId))
            throw new IOException("无法访问所选的 SAF 共享目录，请重新选择可读写的目录。");

        var docUri = DocumentsContract.BuildDocumentUriUsingTree(treeUri, treeDocId);
        if (docUri == null)
            throw new IOException("无法访问所选的 SAF 共享目录，请重新选择可读写的目录。");

        string? displayName;
        string? mimeType;
        using (var cursor = resolver.Query(docUri, RootProjection, null, null, null))
        {
            if (cursor == null || !cursor.MoveToFirst())
                throw new IOException("无法访问所选的 SAF 共享目录，请重新选择可读写的目录。");

            var nameIdx = cursor.GetColumnIndex(DocumentsContract.Document.ColumnDisplayName);
            var mimeIdx = cursor.GetColumnIndex(DocumentsContract.Document.ColumnMimeType);
            displayName = nameIdx >= 0 && !cursor.IsNull(nameIdx) ? cursor.GetString(nameIdx) : null;
            mimeType = mimeIdx >= 0 && !cursor.IsNull(mimeIdx) ? cursor.GetString(mimeIdx) : null;
        }

        if (!string.Equals(mimeType, DocumentsContract.Document.MimeTypeDir, StringComparison.Ordinal))
            throw new IOException("无法访问所选的 SAF 共享目录，请重新选择可读写的目录。");

        return new AndroidSafDocumentTree(appContext, treeUri, treeDocId, docUri, displayName);
    }

    public ISafDocumentTree CreateOrOpenSubdirectory(string name)
    {
        ValidateSegmentName(name);
        var resolver = RequireContentResolver();

        var existing = FindChild(resolver, name);
        if (existing is { } child)
        {
            if (!string.Equals(child.MimeType, DocumentsContract.Document.MimeTypeDir, StringComparison.Ordinal))
                throw new IOException($"目标 SAF 路径中已存在同名文件，无法创建目录：{name}");

            var existingUri = DocumentsContract.BuildDocumentUriUsingTree(_treeUri, child.DocId)
                ?? throw new IOException($"无法打开 SAF 子目录 URI：{name}");
            return new AndroidSafDocumentTree(_context, _treeUri, child.DocId, existingUri, name);
        }

        var createdUri = DocumentsContract.CreateDocument(
            resolver,
            _documentUri,
            DocumentsContract.Document.MimeTypeDir,
            name);
        var createdDocId = createdUri != null ? DocumentsContract.GetDocumentId(createdUri) : null;
        if (createdUri == null || string.IsNullOrWhiteSpace(createdDocId))
            throw new IOException($"无法在 SAF 目录中创建子目录：{name}");

        var childUri = DocumentsContract.BuildDocumentUriUsingTree(_treeUri, createdDocId) ?? createdUri;
        return new AndroidSafDocumentTree(_context, _treeUri, createdDocId, childUri, name);
    }

    public Stream OpenWriteFile(string name, string mimeType)
    {
        ValidateSegmentName(name);
        var resolver = RequireContentResolver();

        var existing = FindChild(resolver, name);
        if (existing is { } child)
        {
            if (string.Equals(child.MimeType, DocumentsContract.Document.MimeTypeDir, StringComparison.Ordinal))
                throw new IOException($"目标 SAF 路径中已存在同名目录，无法写入文件：{name}");

            var existingDocUri = DocumentsContract.BuildDocumentUriUsingTree(_treeUri, child.DocId)
                ?? throw new IOException($"无法定位 SAF 已有文件：{name}");
            if (!DocumentsContract.DeleteDocument(resolver, existingDocUri))
                throw new IOException($"无法替换目标 SAF 目录中的已有文件：{name}");
        }

        // Always pass "application/octet-stream" so Android ExternalStorageProvider /
        // DocumentsContract.createDocument never appends an extra extension (e.g. ".txt")
        // to exported mod filenames such as "config.ini" or "README.md".
        _ = mimeType;
        var createdUri = DocumentsContract.CreateDocument(
            resolver,
            _documentUri,
            "application/octet-stream",
            name);
        if (createdUri == null)
            throw new IOException($"无法在 SAF 目录中创建文件：{name}");

        var output = resolver.OpenOutputStream(createdUri, "wt");
        if (output == null)
            throw new IOException($"无法打开 SAF 文件输出流：{name}");

        return output;
    }

    private ContentResolver RequireContentResolver() =>
        _context.ContentResolver ?? throw new IOException("无法获取 Android ContentResolver。");

    private (string DocId, string MimeType)? FindChild(ContentResolver resolver, string name)
    {
        var childrenUri = DocumentsContract.BuildChildDocumentsUriUsingTree(_treeUri, _documentId);
        if (childrenUri == null)
            throw new IOException("无法枚举 SAF 目录子项。");

        using var cursor = resolver.Query(childrenUri, ChildProjection, null, null, null);
        if (cursor == null)
            return null;

        var idIdx = cursor.GetColumnIndex(DocumentsContract.Document.ColumnDocumentId);
        var nameIdx = cursor.GetColumnIndex(DocumentsContract.Document.ColumnDisplayName);
        var mimeIdx = cursor.GetColumnIndex(DocumentsContract.Document.ColumnMimeType);
        if (idIdx < 0 || nameIdx < 0)
            return null;

        while (cursor.MoveToNext())
        {
            var docId = cursor.IsNull(idIdx) ? null : cursor.GetString(idIdx);
            var displayName = cursor.IsNull(nameIdx) ? null : cursor.GetString(nameIdx);
            var mimeType = mimeIdx >= 0 && !cursor.IsNull(mimeIdx) ? cursor.GetString(mimeIdx) : null;

            if (!string.IsNullOrWhiteSpace(docId)
                && string.Equals(displayName, name, StringComparison.Ordinal))
            {
                return (docId, mimeType ?? string.Empty);
            }
        }

        return null;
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
