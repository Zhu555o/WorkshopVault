namespace WorkshopVault.Core.Auth;

/// <summary>
/// Injectable UI callback contract for interactive Steam logins (CLI or GUI).
/// Supports QR Code challenge rendering, Email/Mobile Steam Guard codes, and Device Confirmation.
/// </summary>
public interface ILoginPrompt
{
    /// <summary>Called when a QR login challenge URL is available or refreshed.</summary>
    Task OnQrCodeAsync(string challengeUrl, CancellationToken ct);

    /// <summary>Called when the QR challenge ends (approved, cancelled, or timed out).</summary>
    Task OnQrClosedAsync(CancellationToken ct) => Task.CompletedTask;

    /// <summary>Requests a 5-character Steam Guard Mobile Authenticator (TOTP) code.</summary>
    Task<string> GetDeviceCodeAsync(bool previousCodeWasIncorrect, CancellationToken ct);

    /// <summary>Requests a Steam Guard code sent to the account's email address.</summary>
    Task<string> GetEmailCodeAsync(string emailHint, bool previousCodeWasIncorrect, CancellationToken ct);

    /// <summary>
    /// Asks whether the user wants to approve the sign-in via the Steam Mobile App confirmation prompt
    /// instead of typing a TOTP code. Return <c>true</c> to wait for mobile app approval.
    /// </summary>
    Task<bool> AcceptDeviceConfirmationAsync(CancellationToken ct);
}

public enum SteamLoginMode
{
    Anonymous = 0,
    SavedToken = 1,
    QrCode = 2,
    Credentials = 3
}

public sealed record SteamAuthStatus(
    bool IsLoggedIn,
    bool IsAnonymous,
    string? AccountName,
    ulong SteamId,
    uint CellId,
    bool HasSavedLogin,
    string? SavedAccountName);
