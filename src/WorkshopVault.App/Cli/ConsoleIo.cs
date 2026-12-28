using System.Globalization;
using System.Text;
using WorkshopVault.App.Services;
using WorkshopVault.Core;
using WorkshopVault.Core.Auth;

namespace WorkshopVault.App.Cli;

/// <summary>Console input abstraction so login prompts can be scripted in tests.</summary>
public interface IConsoleInteraction
{
    /// <summary>True when the user can answer prompts (stdin is a console or a readable pipe).</summary>
    bool CanPrompt { get; }

    /// <summary>True when stderr is a live console (progress bars use carriage returns).</summary>
    bool ErrorIsInteractive { get; }

    string? ReadLine();

    /// <summary>Reads a secret without echoing it (masked with '*').</summary>
    string? ReadSecret();
}

public sealed class SystemConsoleInteraction(bool interactive, bool errorInteractive) : IConsoleInteraction
{
    public bool CanPrompt => interactive || Console.IsInputRedirected;
    public bool ErrorIsInteractive => errorInteractive;

    public string? ReadLine() => Console.ReadLine();

    public string? ReadSecret()
    {
        if (Console.IsInputRedirected) return Console.ReadLine();
        var sb = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
            {
                Console.Error.WriteLine();
                return sb.ToString();
            }
            if (key.Key == ConsoleKey.Escape)
            {
                Console.Error.WriteLine();
                return null;
            }
            if (key.Key == ConsoleKey.Backspace)
            {
                if (sb.Length > 0)
                {
                    sb.Length--;
                    Console.Error.Write("\b \b");
                }
                continue;
            }
            if (!char.IsControl(key.KeyChar))
            {
                sb.Append(key.KeyChar);
                Console.Error.Write('*');
            }
        }
    }
}

/// <summary>
/// CLI implementation of <see cref="ILoginPrompt"/>: ASCII QR via QRCoder, Steam Guard email/TOTP
/// codes and Steam Mobile App confirmation. All prompts go to stderr so stdout stays machine-clean.
/// </summary>
public sealed class ConsoleLoginPrompt(CliOutput output, IConsoleInteraction interaction) : ILoginPrompt
{
    private int _qrCount;

    public string? LastChallengeUrl { get; private set; }
    public string? QrPngPath { get; private set; }

    public Task OnQrCodeAsync(string challengeUrl, CancellationToken ct)
    {
        LastChallengeUrl = challengeUrl;
        var n = Interlocked.Increment(ref _qrCount);
        var err = output.Err;
        lock (err)
        {
            err.WriteLine();
            err.WriteLine(n == 1
                ? "Scan this QR code with the Steam Mobile App (Steam Guard → scan QR code):"
                : "The QR code was refreshed. Scan the new code:");
            try { err.WriteLine(QrRenderer.RenderAscii(challengeUrl)); }
            catch (Exception ex) { err.WriteLine("(could not render QR: " + ex.Message + ")"); }

            try
            {
                var path = Path.Combine(Path.GetTempPath(), "workshopvault-login-qr.png");
                File.WriteAllBytes(path, QrRenderer.RenderPng(challengeUrl, 10));
                QrPngPath = path;
                err.WriteLine("QR image: " + path);
            }
            catch (Exception) { /* PNG is a convenience only. */ }

            err.WriteLine("Waiting for approval… (Ctrl+C to cancel)");
        }
        output.Event("qr", new { url = challengeUrl, png = QrPngPath, refresh = n > 1 });
        return Task.CompletedTask;
    }

    public Task OnQrClosedAsync(CancellationToken ct)
    {
        var path = QrPngPath;
        if (!string.IsNullOrEmpty(path))
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            QrPngPath = null;
        }
        return Task.CompletedTask;
    }

    public Task<string> GetDeviceCodeAsync(bool previousCodeWasIncorrect, CancellationToken ct) =>
        AskCodeAsync(previousCodeWasIncorrect
            ? "Incorrect code. Enter the current Steam Guard code from your mobile authenticator: "
            : "Enter the Steam Guard code from your mobile authenticator: ", ct);

    public Task<string> GetEmailCodeAsync(string emailHint, bool previousCodeWasIncorrect, CancellationToken ct) =>
        AskCodeAsync(previousCodeWasIncorrect
            ? $"Incorrect code. Enter the Steam Guard code sent to {emailHint}: "
            : $"Enter the Steam Guard code sent to {emailHint}: ", ct);

    public Task<bool> AcceptDeviceConfirmationAsync(CancellationToken ct)
    {
        if (!interaction.CanPrompt)
        {
            output.Note("Approve this sign-in in the Steam Mobile App…");
            return Task.FromResult(true);
        }
        return Task.Run(() =>
        {
            output.Err.Write("Approve the sign-in in the Steam Mobile App? [Y = wait for app / n = type a code]: ");
            var answer = interaction.ReadLine()?.Trim();
            var accept = string.IsNullOrEmpty(answer) || answer.StartsWith('y') || answer.StartsWith('Y');
            if (accept) output.Note("Waiting for confirmation in the Steam Mobile App…");
            return accept;
        }, ct);
    }

    private Task<string> AskCodeAsync(string prompt, CancellationToken ct)
    {
        if (!interaction.CanPrompt)
            throw new WorkshopException(WorkshopErrorKind.AuthCancelled, "A Steam Guard code is required but no interactive console is available.");
        return Task.Run(() =>
        {
            output.Err.Write(prompt);
            var code = interaction.ReadLine();
            if (string.IsNullOrWhiteSpace(code))
                throw new WorkshopException(WorkshopErrorKind.AuthCancelled, "No Steam Guard code entered.");
            return code.Trim().ToUpperInvariant();
        }, ct);
    }
}

/// <summary>
/// Download progress renderer: an in-place bar (percentage, MB/s, reused-chunk savings) on an
/// interactive stderr, periodic lines otherwise, NDJSON <c>progress</c> events in machine mode.
/// </summary>
public sealed class ConsoleProgress(CliOutput output, bool interactive, Func<ulong, string?>? titleOf = null) : IProgress<DownloadProgress>
{
    private readonly object _gate = new();
    private readonly Dictionary<ulong, string> _lastPhase = [];
    private long _lastDrawTicks;
    private bool _lineOpen;
    private int _lastWidth;

    public void Report(DownloadProgress value)
    {
        if (output.Mode == OutputMode.Ndjson)
        {
            output.Event("progress", CliDto.Progress(value));
            return;
        }
        if (output.Mode == OutputMode.Json) return; // keep stderr quiet; stdout gets one envelope

        lock (_gate)
        {
            var phaseChanged = !_lastPhase.TryGetValue(value.PublishedFileId, out var prev) || prev != value.Phase;
            _lastPhase[value.PublishedFileId] = value.Phase;
            var terminal = value.Phase is "complete" or "verified";
            var now = Environment.TickCount64;

            if (interactive)
            {
                if (!terminal && !phaseChanged && now - _lastDrawTicks < 120) return;
                _lastDrawTicks = now;
                var line = RenderBar(value, titleOf?.Invoke(value.PublishedFileId));
                var width = ConsoleWidth();
                if (line.Length > width - 1) line = line[..Math.Max(0, width - 1)];
                var pad = Math.Max(0, _lastWidth - line.Length);
                output.Err.Write("\r" + line + new string(' ', pad));
                _lastWidth = line.Length;
                _lineOpen = true;
                if (terminal)
                {
                    output.Err.WriteLine();
                    _lineOpen = false;
                    _lastWidth = 0;
                }
            }
            else if (phaseChanged || terminal)
            {
                output.Err.WriteLine(RenderBar(value, titleOf?.Invoke(value.PublishedFileId)));
            }
        }
    }

    public void Finish()
    {
        lock (_gate)
        {
            if (_lineOpen)
            {
                output.Err.WriteLine();
                _lineOpen = false;
                _lastWidth = 0;
            }
        }
    }

    public static string RenderBar(DownloadProgress p, string? title, int barWidth = 24)
    {
        var ratio = Format.ProgressRatio(p);
        var filled = (int)Math.Round(ratio * barWidth);
        var bar = new string('█', filled) + new string('░', barWidth - filled);
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"[{bar}] {ratio * 100,5:0.0}%");
        if (p.TotalBytes > 0)
            sb.Append(CultureInfo.InvariantCulture, $"  {Format.Bytes(p.BytesDownloaded + p.BytesReused)}/{Format.Bytes(p.TotalBytes)}");
        if (p.ElapsedMs > 0 && p.BytesDownloaded > 0)
            sb.Append("  ").Append(Format.Speed(p.BytesDownloaded, p.ElapsedMs));
        if (p.BytesReused > 0)
        {
            var pct = p.TotalBytes > 0 ? p.BytesReused * 100.0 / p.TotalBytes : 0;
            sb.Append(CultureInfo.InvariantCulture, $"  reused {Format.Bytes(p.BytesReused)} ({pct:0}%)");
        }
        sb.Append("  ").Append(p.Phase);
        var label = string.IsNullOrWhiteSpace(title) ? p.PublishedFileId.ToString(CultureInfo.InvariantCulture) : title;
        sb.Append("  ").Append(label);
        return sb.ToString();
    }

    private static int ConsoleWidth()
    {
        try
        {
            var w = Console.WindowWidth;
            return w > 20 ? w : 120;
        }
        catch (Exception)
        {
            return 120;
        }
    }
}
