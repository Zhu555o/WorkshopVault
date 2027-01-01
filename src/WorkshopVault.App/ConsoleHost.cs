using System.Runtime.InteropServices;
using System.Text;

namespace WorkshopVault.App;

/// <summary>
/// Console plumbing for a <c>WinExe</c> that also acts as a CLI. Attach to the parent console
/// independently of redirection on other streams. Reopen console handles on
/// <c>CONOUT$</c>/<c>CONIN$</c> with UTF-16 console I/O so CJK text
/// renders correctly without changing the parent's code page. Redirected streams (files, pipes) are
/// left untouched and written as UTF-8 without BOM so <c>&gt; out.json</c> and captured stdout work.
/// </summary>
internal sealed partial class ConsoleHost : IDisposable
{
    private const int AttachParentProcess = -1;
    internal const int StdInputHandle = -10;
    internal const int StdOutputHandle = -11;
    internal const int StdErrorHandle = -12;
    private const uint FileTypeDisk = 0x0001;
    private const uint FileTypeChar = 0x0002;
    private const uint FileTypePipe = 0x0003;
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint FileShareRead = 0x1;
    private const uint FileShareWrite = 0x2;
    private const uint OpenExisting = 3;
    private static readonly IntPtr InvalidHandleValue = new(-1);

    private readonly INativeConsole _native;
    private readonly List<(int Which, IntPtr PreviousHandle, IntPtr OwnedHandle)> _ownedHandles = [];
    private bool _attached;
    private bool _releaseFailed;
    private bool _disposed;

    private ConsoleHost(INativeConsole native) => _native = native;

    /// <summary>Prompts depend on the current stdin handle, including after AttachConsole.</summary>
    public bool InputIsInteractive => ClassifyHandle(_native, _native.GetStdHandle(StdInputHandle)) == StdHandleKind.Console;

    /// <summary>True when stderr is a live console (progress bars and prompts are drawn there).</summary>
    public bool ErrorIsInteractive => ClassifyHandle(_native, _native.GetStdHandle(StdErrorHandle)) == StdHandleKind.Console;

    internal int OwnedHandleCount => _ownedHandles.Count;

    internal static ConsoleHost Acquire(INativeConsole? native = null)
    {
        var host = new ConsoleHost(native ?? Win32NativeConsole.Instance);
        try
        {
            host.Initialize();
            return host;
        }
        catch
        {
            host.ReleaseHandles(streamsBound: false);
            throw;
        }
    }

    private void Initialize()
    {
        // AttachConsole can replace the entire standard handle table. Save each pipe/file
        // before attaching and restore it before .NET first inspects any console stream.
        var originals = ReadStandardHandles();
        var origInput = originals[StdInputHandle];
        var origOutput = originals[StdOutputHandle];
        var origError = originals[StdErrorHandle];
        var input = ClassifyHandle(_native, origInput) == StdHandleKind.Redirected ? origInput : IntPtr.Zero;
        var output = ClassifyHandle(_native, origOutput) == StdHandleKind.Redirected ? origOutput : IntPtr.Zero;
        var error = ClassifyHandle(_native, origError) == StdHandleKind.Redirected ? origError : IntPtr.Zero;

        if (input == IntPtr.Zero || output == IntPtr.Zero || error == IntPtr.Zero)
        {
            if (_native.GetConsoleWindow() == IntPtr.Zero)
                _attached = _native.AttachConsole(AttachParentProcess);

            if (_attached || _native.GetConsoleWindow() != IntPtr.Zero)
            {
                // Attempt every redirect before allocating any replacement or binding Console.
                var restored = RestoreRedirect(StdInputHandle, input)
                             & RestoreRedirect(StdOutputHandle, output)
                             & RestoreRedirect(StdErrorHandle, error);
                if (!restored)
                    throw new IOException("Could not restore redirected standard handles after attaching the console.");
                if (input == IntPtr.Zero) OpenConsole(StdInputHandle, originals, "CONIN$");
                if (output == IntPtr.Zero) OpenConsole(StdOutputHandle, originals, "CONOUT$");
                if (error == IntPtr.Zero) OpenConsole(StdErrorHandle, originals, "CONOUT$");
                _native.ConfigureConsoleEncoding();
            }
        }

        _native.RedirectStdStreams(
            outputRedirected: output != IntPtr.Zero,
            outputMissing: output == IntPtr.Zero && ClassifyHandle(_native, _native.GetStdHandle(StdOutputHandle)) == StdHandleKind.None,
            errorRedirected: error != IntPtr.Zero,
            errorMissing: error == IntPtr.Zero && ClassifyHandle(_native, _native.GetStdHandle(StdErrorHandle)) == StdHandleKind.None,
            inputRedirected: input != IntPtr.Zero);
    }

    private static TextWriter CreateUtf8Writer(Stream stream) =>
        TextWriter.Synchronized(new StreamWriter(stream, new UTF8Encoding(false), 16 * 1024) { AutoFlush = true });

    private bool RestoreRedirect(int which, IntPtr redirected) =>
        redirected == IntPtr.Zero || _native.GetStdHandle(which) == redirected || _native.SetStdHandle(which, redirected);

    private void OpenConsole(int which, Dictionary<int, IntPtr> originals, string device)
    {
        var opened = _native.CreateConsoleHandle(device);
        if (opened == IntPtr.Zero || opened == InvalidHandleValue)
            return;

        // Even a failed install can reuse a value needed by a later restoration.
        // In that case keep ownership until the whole table has been restored.
        if (!_native.SetStdHandle(which, opened) && !originals.ContainsValue(opened))
        {
            if (!TryCloseDetached(opened, ReadStandardHandles())) _releaseFailed = true;
            return;
        }

        _ownedHandles.Add((which, originals[which], opened));
    }

    internal enum StdHandleKind
    {
        None,
        Console,
        Redirected
    }

    internal static StdHandleKind ClassifyStdHandle(int which) =>
        ClassifyHandle(Win32NativeConsole.Instance, Win32NativeConsole.Instance.GetStdHandle(which));

    private static StdHandleKind ClassifyHandle(INativeConsole native, IntPtr handle)
    {
        if (handle == IntPtr.Zero || handle == InvalidHandleValue) return StdHandleKind.None;
        var type = native.GetFileType(handle) & ~0x8000u;
        return type switch
        {
            FileTypeDisk or FileTypePipe => StdHandleKind.Redirected,
            FileTypeChar => native.GetConsoleMode(handle, out _) ? StdHandleKind.Console : StdHandleKind.Redirected, // NUL device is a char file
            _ => StdHandleKind.None
        };
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try { _native.FlushStreams(); }
        finally { ReleaseHandles(streamsBound: true); }
    }

    private Dictionary<int, IntPtr> ReadStandardHandles() => new()
    {
        [StdInputHandle] = _native.GetStdHandle(StdInputHandle),
        [StdOutputHandle] = _native.GetStdHandle(StdOutputHandle),
        [StdErrorHandle] = _native.GetStdHandle(StdErrorHandle)
    };

    private bool TryCloseDetached(IntPtr handle, Dictionary<int, IntPtr> table) =>
        !table.ContainsValue(InvalidHandleValue) && !table.ContainsValue(handle) && _native.CloseHandle(handle);

    private void ReleaseHandles(bool streamsBound)
    {
        if (_ownedHandles.Count > 0)
        {
            // A pre-attach value can be reused by ANY replacement. Restore the entire
            // table before deciding which handles are safe to close.
            var expected = new Dictionary<int, IntPtr>();
            foreach (var (which, previous, owned) in _ownedHandles)
            {
                var current = _native.GetStdHandle(which);
                if (current == InvalidHandleValue)
                    _releaseFailed = true;
                else if (current != owned)
                    expected[which] = current;
                else if (previous != InvalidHandleValue && previous != owned && _native.SetStdHandle(which, previous))
                    expected[which] = previous;
            }

            // Reset cached writers before closing handles. Encoding changes can flush
            // streams, so never reset them on a failed initialization.
            if (streamsBound && !_releaseFailed && expected.Count != 0)
                _native.ResetConsoleStreams(expected.ContainsKey(StdInputHandle),
                    expected.ContainsKey(StdOutputHandle) || expected.ContainsKey(StdErrorHandle));

            var table = ReadStandardHandles();
            if (_releaseFailed || table.ContainsValue(InvalidHandleValue)) return;

            foreach (var (which, _, owned) in _ownedHandles)
            {
                if (!expected.TryGetValue(which, out var restored) || table[which] != restored ||
                    !TryCloseDetached(owned, table))
                    _releaseFailed = true;
            }
            _ownedHandles.Clear();
        }

        if (_attached && !_releaseFailed)
        {
            _attached = false;
            _native.FreeConsole();
        }
    }

    internal interface INativeConsole
    {
        bool AttachConsole(int processId);
        bool FreeConsole();
        IntPtr GetConsoleWindow();
        IntPtr GetStdHandle(int which);
        bool SetStdHandle(int which, IntPtr handle);
        uint GetFileType(IntPtr handle);
        bool GetConsoleMode(IntPtr handle, out uint mode);
        IntPtr CreateConsoleHandle(string device);
        bool CloseHandle(IntPtr handle);
        void ConfigureConsoleEncoding();
        void ResetConsoleStreams(bool resetInput, bool resetOutput);
        void RedirectStdStreams(bool outputRedirected, bool outputMissing, bool errorRedirected, bool errorMissing, bool inputRedirected);
        void FlushStreams();
    }

    private sealed class Win32NativeConsole : INativeConsole
    {
        public static readonly Win32NativeConsole Instance = new();

        public bool AttachConsole(int processId) => ConsoleHost.AttachConsole(processId);
        public bool FreeConsole() => ConsoleHost.FreeConsole();
        public IntPtr GetConsoleWindow() => ConsoleHost.GetConsoleWindow();
        public IntPtr GetStdHandle(int which) => ConsoleHost.GetStdHandle(which);
        public bool SetStdHandle(int which, IntPtr handle) => ConsoleHost.SetStdHandle(which, handle);
        public uint GetFileType(IntPtr handle) => ConsoleHost.GetFileType(handle);
        public bool GetConsoleMode(IntPtr handle, out uint mode) => ConsoleHost.GetConsoleMode(handle, out mode);
        public IntPtr CreateConsoleHandle(string device) =>
            CreateFileW(device, GenericRead | GenericWrite, FileShareRead | FileShareWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        public bool CloseHandle(IntPtr handle) => ConsoleHost.CloseHandle(handle);

        public void ConfigureConsoleEncoding()
        {
            try
            {
                // UTF-16 makes .NET use WriteConsoleW/ReadConsoleW and does not touch the parent's code page.
                Console.OutputEncoding = Encoding.Unicode;
                Console.InputEncoding = Encoding.Unicode;
            }
            catch (IOException) { }
            catch (PlatformNotSupportedException) { }
        }

        public void ResetConsoleStreams(bool resetInput, bool resetOutput)
        {
            try
            {
                if (resetOutput) Console.OutputEncoding = Encoding.Unicode;
                if (resetInput) Console.InputEncoding = Encoding.Unicode;
            }
            catch (IOException) { }
            catch (PlatformNotSupportedException) { }
        }

        public void RedirectStdStreams(bool outputRedirected, bool outputMissing, bool errorRedirected, bool errorMissing, bool inputRedirected)
        {
            if (outputRedirected)
                Console.SetOut(CreateUtf8Writer(Console.OpenStandardOutput()));
            else if (outputMissing)
                Console.SetOut(TextWriter.Null);

            if (errorRedirected)
                Console.SetError(CreateUtf8Writer(Console.OpenStandardError()));
            else if (errorMissing)
                Console.SetError(TextWriter.Null);

            if (inputRedirected)
                Console.SetIn(new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false)));
        }

        public void FlushStreams()
        {
            try { Console.Out.Flush(); } catch { }
            try { Console.Error.Flush(); } catch { }
        }
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AttachConsole(int dwProcessId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FreeConsole();

    [LibraryImport("kernel32.dll")]
    private static partial IntPtr GetConsoleWindow();

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial IntPtr GetStdHandle(int nStdHandle);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetStdHandle(int nStdHandle, IntPtr hHandle);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial uint GetFileType(IntPtr hFile);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetConsoleMode(IntPtr hConsoleHandle, out uint lpMode);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(IntPtr hObject);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial IntPtr CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);
}
