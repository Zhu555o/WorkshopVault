using WorkshopVault.App.Cli;

namespace WorkshopVault.App;

/// <summary>
/// Dual-mode entry point: no arguments (or <c>--gui</c> / <c>-g</c>) starts the WPF desktop GUI,
/// anything else runs the command-line interface and returns its exit code.
/// </summary>
public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        args ??= [];
        if (AppModeRouter.Decide(args) == AppMode.Gui)
            return RunGui();

        return RunCli(args);
    }

    private static int RunGui()
    {
        var app = new Gui.GuiApp();
        app.InitializeComponent();
        return app.Run();
    }

    internal static int RunCli(string[] args, ConsoleHost.INativeConsole? native = null)
    {
        try
        {
            using var console = ConsoleHost.Acquire(native);
            using var cts = new CancellationTokenSource();
            ConsoleCancelEventHandler onCancel = (_, e) =>
            {
                e.Cancel = true;
                try { cts.Cancel(); } catch (ObjectDisposedException) { }
            };

            try { Console.CancelKeyPress += onCancel; }
            catch (Exception) { /* No console attached (e.g. redirected from a GUI parent). */ }
            try
            {
                var runner = new CliRunner(
                    Console.Out,
                    Console.Error,
                    Console.In,
                    new SystemConsoleInteraction(console.InputIsInteractive, console.ErrorIsInteractive));
                return runner.RunAsync(args, cts.Token).GetAwaiter().GetResult();
            }
            catch (Exception ex) when (ex is not IOException)
            {
                Console.Error.WriteLine("fatal: " + ex.Message);
                return CliExitCodes.Failure;
            }
            finally
            {
                try { Console.CancelKeyPress -= onCancel; } catch { }
            }
        }
        catch (Exception)
        {
            // Console acquisition, output or teardown failed. No stream is safe for diagnostics.
            return CliExitCodes.Failure;
        }
    }
}

public enum AppMode
{
    Gui,
    Cli
}

/// <summary>Decides between GUI and CLI mode from raw process arguments.</summary>
public static class AppModeRouter
{
    public static AppMode Decide(IReadOnlyList<string> args)
    {
        if (args.Count == 0) return AppMode.Gui;
        if (args.Count == 1)
        {
            var single = args[0].Trim();
            if (single.Length == 0) return AppMode.Gui;
            if (single.Equals("--gui", StringComparison.OrdinalIgnoreCase) ||
                single.Equals("-g", StringComparison.OrdinalIgnoreCase) ||
                single.Equals("/gui", StringComparison.OrdinalIgnoreCase))
                return AppMode.Gui;
        }

        return AppMode.Cli;
    }
}
