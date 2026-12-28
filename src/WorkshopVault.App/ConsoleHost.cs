using System.Runtime.InteropServices;
using System.Text;

namespace WorkshopVault.App;

/// <summary>
/// Console plumbing for a <c>WinExe</c> that also acts as a CLI. When neither stdout nor stderr is
/// redirected, the parent console is attached (<c>AttachConsole(ATTACH_PARENT_PROCESS)</c>) and the
/// standard handles are re-opened on <c>CONOUT$</c>/<c>CONIN$</c> with UTF-16 console I/O so CJK text
/// renders correctly without changing the parent's code page. Redirected streams (files, pipes) are
/// left untouched and written as UTF-8 without BOM so <c>&gt; out.json</c> and captured stdout work.
/// </summary>
internal sealed partial class ConsoleHost : IDisposable
{
    private const int AttachParentProcess = -1;
    private const int StdInputHandle = -10;
    private const int StdOutputHandle = -11;
    private const int StdErrorHandle = -12;
    private const uint FileTypeDisk = 0x0001;
    private const uint FileTypeChar = 0x0002;
    private const uint FileTypePipe = 0x0003;
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint FileShareRead = 0x1;
    private const uint FileShareWrite = 0x2;
    private const uint OpenExisting = 3;

    private bool _attached;

    public bool Attached => _attached;

    /// <summary>True when stdout is a live console the user can see (attached or inherited).</summary>
    public bool IsInteractive { get; private set; }

    /// <summary>True when stderr is a live console (progress bars and prompts are drawn there).</summary>
    public bool ErrorIsInteractive { get; private set; }

    public static ConsoleHost Acquire()
    {
        var host = new ConsoleHost();
        host.Initialize();
        return host;
    }

    private void Initialize()
    {
        var outKind = ClassifyStdHandle(StdOutputHandle);
        var errKind = ClassifyStdHandle(StdErrorHandle);
        var outRedirected = outKind == StdHandleKind.Redirected;
        var errRedirected = errKind == StdHandleKind.Redirected;

        if (!outRedirected && !errRedirected)
        {
            // Either no handles were inherited (typical GUI-subsystem launch from a shell) or they are
            // console handles; attach to the parent's console so output appears where the user typed.
            if (outKind == StdHandleKind.Console && errKind == StdHandleKind.Console && HasConsoleWindowAccess())
            {
                IsInteractive = true;
                ErrorIsInteractive = true;
                ConfigureConsoleEncoding();
                return;
            }

            if (AttachConsole(AttachParentProcess))
            {
                _attached = true;
                ReopenConsoleHandles();
                IsInteractive = true;
                ErrorIsInteractive = true;
                ConfigureConsoleEncoding();
                return;
            }

            // No parent console (e.g. launched from Explorer with arguments): output is discarded.
            Console.SetOut(TextWriter.Null);
            Console.SetError(TextWriter.Null);
            return;
        }

        // At least one stream is redirected: never attach, keep the redirected handles as-is.
        if (outRedirected)
            Console.SetOut(CreateUtf8Writer(Console.OpenStandardOutput()));
        else if (outKind == StdHandleKind.None)
            Console.SetOut(TextWriter.Null);

        if (errRedirected)
            Console.SetError(CreateUtf8Writer(Console.OpenStandardError()));
        else if (errKind == StdHandleKind.None)
            Console.SetError(TextWriter.Null);
        else
            ErrorIsInteractive = errKind == StdHandleKind.Console;

        if (ClassifyStdHandle(StdInputHandle) == StdHandleKind.Redirected)
            Console.SetIn(new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false)));
    }

    private static TextWriter CreateUtf8Writer(Stream stream) =>
        TextWriter.Synchronized(new StreamWriter(stream, new UTF8Encoding(false), 16 * 1024) { AutoFlush = true });

    private static void ConfigureConsoleEncoding()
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

    private static bool HasConsoleWindowAccess() => GetConsoleWindow() != IntPtr.Zero;

    private static void ReopenConsoleHandles()
    {
        var conOut = CreateFileW("CONOUT$", GenericRead | GenericWrite, FileShareRead | FileShareWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (conOut != IntPtr.Zero && conOut != new IntPtr(-1))
        {
            SetStdHandle(StdOutputHandle, conOut);
            SetStdHandle(StdErrorHandle, conOut);
        }

        var conIn = CreateFileW("CONIN$", GenericRead | GenericWrite, FileShareRead | FileShareWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (conIn != IntPtr.Zero && conIn != new IntPtr(-1))
            SetStdHandle(StdInputHandle, conIn);
    }

    internal enum StdHandleKind
    {
        None,
        Console,
        Redirected
    }

    internal static StdHandleKind ClassifyStdHandle(int which)
    {
        var handle = GetStdHandle(which);
        if (handle == IntPtr.Zero || handle == new IntPtr(-1)) return StdHandleKind.None;
        var type = GetFileType(handle) & ~0x8000u;
        return type switch
        {
            FileTypeDisk or FileTypePipe => StdHandleKind.Redirected,
            FileTypeChar => GetConsoleMode(handle, out _) ? StdHandleKind.Console : StdHandleKind.Redirected, // NUL device is a char file
            _ => StdHandleKind.None
        };
    }

    public void Dispose()
    {
        try { Console.Out.Flush(); } catch { }
        try { Console.Error.Flush(); } catch { }
        if (_attached)
        {
            _attached = false;
            FreeConsole();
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
