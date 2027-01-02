using System.Security.Cryptography;
using System.Text;
using WorkshopVault.Core;
using WorkshopVault.Mobile.Core.Storage;
using Xunit;

namespace WorkshopVault.Mobile.Tests;

public sealed class SafExportServiceTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(
        Path.GetTempPath(),
        "wv-mobile-saf-tests-" + Guid.NewGuid().ToString("N"));

    public SafExportServiceTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
        }
    }

    [Fact]
    public async Task ExportDirectoryAsync_CopiesNestedTreeByteExactWithAccurateCounts()
    {
        var sourceDir = Path.Combine(_tempDir, "mod-2009463077");
        Directory.CreateDirectory(Path.Combine(sourceDir, "About"));
        Directory.CreateDirectory(Path.Combine(sourceDir, "Assemblies", "1.6"));

        var aboutBytes = Encoding.UTF8.GetBytes("<ModMetaData><name>Harmony</name></ModMetaData>");
        var largeBinary = RandomNumberGenerator.GetBytes(200_000); // > 80 KiB chunk buffer
        var emptyBytes = Array.Empty<byte>();
        var metaBytes = Encoding.UTF8.GetBytes("{\"schemaVersion\":1}");

        await File.WriteAllBytesAsync(Path.Combine(sourceDir, ".workshopvault-meta.json"), metaBytes);
        await File.WriteAllBytesAsync(Path.Combine(sourceDir, "About", "About.xml"), aboutBytes);
        await File.WriteAllBytesAsync(Path.Combine(sourceDir, "Assemblies", "1.6", "Harmony.dll"), largeBinary);
        await File.WriteAllBytesAsync(Path.Combine(sourceDir, "Assemblies", "empty.txt"), emptyBytes);

        var tree = new FakeSafDocumentTree("Download", "content://com.android.externalstorage.documents/tree/primary%3ADownload");
        var reports = new List<string>();
        var progress = new SyncProgress<string>(reports.Add);
        var service = new SafExportService();

        var result = await service.ExportDirectoryAsync(sourceDir, tree, progress);

        Assert.Equal(4, result.FilesExported);
        Assert.Equal(aboutBytes.Length + largeBinary.Length + emptyBytes.Length + metaBytes.Length, result.BytesExported);
        Assert.Equal("Download", result.DestinationName);
        Assert.Equal(4, reports.Count);

        Assert.Equal(metaBytes, tree.ReadFile(".workshopvault-meta.json"));
        Assert.Equal("application/json", tree.GetMimeType(".workshopvault-meta.json"));
        Assert.Equal(aboutBytes, tree.Subdirectories["About"].ReadFile("About.xml"));
        Assert.Equal("application/xml", tree.Subdirectories["About"].GetMimeType("About.xml"));
        Assert.Equal(largeBinary, tree.Subdirectories["Assemblies"].Subdirectories["1.6"].ReadFile("Harmony.dll"));
        Assert.Equal("application/octet-stream", tree.Subdirectories["Assemblies"].Subdirectories["1.6"].GetMimeType("Harmony.dll"));
        Assert.Equal(emptyBytes, tree.Subdirectories["Assemblies"].ReadFile("empty.txt"));
        Assert.Equal("text/plain", tree.Subdirectories["Assemblies"].GetMimeType("empty.txt"));
    }

    [Fact]
    public async Task ExportDirectoryAsync_RejectsReparsePointSubdirectoryAndRoot()
    {
        var outsideDir = Path.Combine(_tempDir, "outside-secret");
        Directory.CreateDirectory(outsideDir);
        await File.WriteAllTextAsync(Path.Combine(outsideDir, "secret.txt"), "do-not-export");

        var sourceDir = Path.Combine(_tempDir, "source-with-link");
        Directory.CreateDirectory(sourceDir);
        var linkSubdir = Path.Combine(sourceDir, "escape");
        AndroidKeystoreCredentialStoreTests.CreateDirectoryReparsePoint(linkSubdir, outsideDir);

        var service = new SafExportService();
        try
        {
            var tree = new FakeSafDocumentTree("Download", "content://tree/1");
            var ex = await Assert.ThrowsAsync<WorkshopException>(() => service.ExportDirectoryAsync(sourceDir, tree));
            Assert.Equal(WorkshopErrorKind.IoError, ex.Kind);
            Assert.False(tree.Subdirectories.ContainsKey("escape"));

            // Also reject when root itself is a reparse point.
            var rootLink = Path.Combine(_tempDir, "root-link");
            AndroidKeystoreCredentialStoreTests.CreateDirectoryReparsePoint(rootLink, outsideDir);
            try
            {
                var exRoot = await Assert.ThrowsAsync<WorkshopException>(() => service.ExportDirectoryAsync(rootLink, tree));
                Assert.Equal(WorkshopErrorKind.IoError, exRoot.Kind);
            }
            finally
            {
                AndroidKeystoreCredentialStoreTests.TryDeleteDirectoryReparsePoint(rootLink);
            }
        }
        finally
        {
            AndroidKeystoreCredentialStoreTests.TryDeleteDirectoryReparsePoint(linkSubdir);
        }
    }

    [Fact]
    public async Task ExportDirectoryAsync_RejectsSymlinkFileWhenSupported()
    {
        var outsideFile = Path.Combine(_tempDir, "outside.txt");
        await File.WriteAllTextAsync(outsideFile, "outside-data");

        var sourceDir = Path.Combine(_tempDir, "source-file-link");
        Directory.CreateDirectory(sourceDir);
        var linkFile = Path.Combine(sourceDir, "linked.txt");

        var created = false;
        try
        {
            File.CreateSymbolicLink(linkFile, outsideFile);
            created = true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            // Non-elevated Windows without Developer Mode cannot create file symlinks; directory junctions are always tested above.
        }

        if (!created)
            return;

        var service = new SafExportService();
        var tree = new FakeSafDocumentTree("Download", "content://tree/2");
        var err = await Assert.ThrowsAsync<WorkshopException>(() => service.ExportDirectoryAsync(sourceDir, tree));
        Assert.Equal(WorkshopErrorKind.IoError, err.Kind);
        Assert.False(tree.Files.ContainsKey("linked.txt"));
    }

    [Fact]
    public async Task ExportDirectoryAsync_RespectsCancellationBeforeAndDuringExport()
    {
        var sourceDir = Path.Combine(_tempDir, "cancel-source");
        Directory.CreateDirectory(sourceDir);
        await File.WriteAllBytesAsync(Path.Combine(sourceDir, "a.bin"), new byte[16]);
        await File.WriteAllBytesAsync(Path.Combine(sourceDir, "b.bin"), new byte[16]);

        var service = new SafExportService();

        // Pre-cancelled token.
        using (var preCts = new CancellationTokenSource())
        {
            preCts.Cancel();
            var tree = new FakeSafDocumentTree("Download", "content://tree/3");
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.ExportDirectoryAsync(sourceDir, tree, ct: preCts.Token));
        }

        // Mid-export cancellation after first file starts.
        using (var midCts = new CancellationTokenSource())
        {
            var tree = new FakeSafDocumentTree("Download", "content://tree/4")
            {
                OnOpenWriteFile = _ => midCts.Cancel()
            };
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.ExportDirectoryAsync(sourceDir, tree, ct: midCts.Token));
        }
    }

    [Fact]
    public async Task ExportDirectoryAsync_FailsOnMissingSourceOrRegularFile()
    {
        var service = new SafExportService();
        var tree = new FakeSafDocumentTree("Download", "content://tree/5");

        var missing = Path.Combine(_tempDir, "does-not-exist");
        var ex1 = await Assert.ThrowsAsync<WorkshopException>(() => service.ExportDirectoryAsync(missing, tree));
        Assert.Equal(WorkshopErrorKind.IoError, ex1.Kind);

        var regularFile = Path.Combine(_tempDir, "plain.txt");
        await File.WriteAllTextAsync(regularFile, "hello");
        var ex2 = await Assert.ThrowsAsync<WorkshopException>(() => service.ExportDirectoryAsync(regularFile, tree));
        Assert.Equal(WorkshopErrorKind.IoError, ex2.Kind);
    }

    internal sealed class FakeSafDocumentTree(string displayName, string treeUri) : ISafDocumentTree
    {
        public string DisplayName { get; } = displayName;
        public string TreeUri { get; } = treeUri;
        public Dictionary<string, FakeSafDocumentTree> Subdirectories { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, (MemoryStream Buffer, string MimeType)> Files { get; } = new(StringComparer.Ordinal);
        public Action<string>? OnOpenWriteFile { get; set; }

        public ISafDocumentTree CreateOrOpenSubdirectory(string name)
        {
            if (!Subdirectories.TryGetValue(name, out var sub))
            {
                sub = new FakeSafDocumentTree(name, $"{TreeUri}/{Uri.EscapeDataString(name)}")
                {
                    OnOpenWriteFile = OnOpenWriteFile
                };
                Subdirectories[name] = sub;
            }
            return sub;
        }

        public Stream OpenWriteFile(string name, string mimeType)
        {
            OnOpenWriteFile?.Invoke(name);
            var ms = new NonClosingMemoryStream();
            Files[name] = (ms, mimeType);
            return ms;
        }

        public byte[] ReadFile(string name) => Files[name].Buffer.ToArray();
        public string GetMimeType(string name) => Files[name].MimeType;

        private sealed class NonClosingMemoryStream : MemoryStream
        {
            protected override void Dispose(bool disposing)
            {
                // Keep buffer readable after caller disposes the stream.
            }
        }
    }

    private sealed class SyncProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }
}
