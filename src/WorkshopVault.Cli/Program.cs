using System.Text;
using WorkshopVault.App.Cli;

namespace WorkshopVault.Cli;

/// <summary>
/// Cross-platform headless CLI entry point (zero WPF / Win32 dependencies).
/// </summary>
public static class Program
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static int Main(string[] args)
    {
        args ??= [];

        ConfigureStreams();

        using var cts = new CancellationTokenSource();
        ConsoleCancelEventHandler onCancel = (_, e) =>
        {
            e.Cancel = true;
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        };

        try { Console.CancelKeyPress += onCancel; }
        catch (Exception) { }

        int exitCode;
        try
        {
            var runner = new CliRunner(
                Console.Out,
                Console.Error,
                Console.In,
                new SystemConsoleInteraction(!Console.IsInputRedirected, !Console.IsErrorRedirected),
                headless: true);
            exitCode = runner.RunAsync(args, cts.Token).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            try { Console.Error.WriteLine("fatal: " + ex.Message); } catch { }
            exitCode = CliExitCodes.Failure;
        }
        finally
        {
            try { Console.CancelKeyPress -= onCancel; } catch { }
            try { Console.Out.Flush(); } catch { }
            try { Console.Error.Flush(); } catch { }
        }

        return exitCode;
    }

    private static void ConfigureStreams()
    {
        if (Console.IsOutputRedirected)
            Console.SetOut(TextWriter.Synchronized(new StreamWriter(Console.OpenStandardOutput(), Utf8NoBom, 16 * 1024) { AutoFlush = true }));
        if (Console.IsErrorRedirected)
            Console.SetError(TextWriter.Synchronized(new StreamWriter(Console.OpenStandardError(), Utf8NoBom, 16 * 1024) { AutoFlush = true }));
        if (Console.IsInputRedirected)
            Console.SetIn(new StreamReader(Console.OpenStandardInput(), Utf8NoBom));

        if (!Console.IsOutputRedirected || !Console.IsInputRedirected)
        {
            try
            {
                if (!Console.IsOutputRedirected) Console.OutputEncoding = Utf8NoBom;
                if (!Console.IsInputRedirected) Console.InputEncoding = Utf8NoBom;
            }
            catch (IOException) { }
            catch (PlatformNotSupportedException) { }
        }
    }
}
