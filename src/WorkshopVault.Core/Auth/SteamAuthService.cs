using System.Security.Cryptography;
using SteamKit2;
using SteamKit2.Authentication;

namespace WorkshopVault.Core.Auth;

/// <summary>
/// Manages SteamKit2 authentication across Anonymous, Saved DPAPI Token, QR Code,
/// and Username/Password + Steam Guard (Email, TOTP, Device Confirmation) flows.
/// </summary>
public sealed class SteamAuthService(WorkshopOptions options, ICredentialStore? credentialStore = null)
{
    private readonly ICredentialStore _store = credentialStore ?? new DpapiCredentialStore(options.ResolvedCredentialPath);

    public ICredentialStore CredentialStore => _store;
    public bool HasSavedLogin() => _store.HasSavedLogin();
    public string? GetSavedAccountName() => _store.GetSavedAccountName();
    public bool ForgetLogin() => _store.Forget();

    public bool RejectSavedIfDefinitive(CredentialRecord approved, EResult result) =>
        result is EResult.Expired or EResult.Revoked or EResult.InvalidPassword &&
        _store.ForgetMatching(approved);

    internal async Task<PreparedLogOn> PrepareQrLoginAsync(
        SteamClient client,
        ILoginPrompt prompt,
        bool remember,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        var previous = _store.Load();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(options.AuthTimeout);
        var token = deadline.Token;

        QrAuthSession session;
        try
        {
            session = await client.Authentication.BeginAuthSessionViaQRAsync(new AuthSessionDetails
            {
                DeviceFriendlyName = options.DeviceFriendlyName,
                IsPersistentSession = remember
            }).WaitAsync(token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new WorkshopException(WorkshopErrorKind.Timeout, "Timed out starting Steam QR login session.");
        }
        catch (AuthenticationException ex)
        {
            throw new WorkshopException(WorkshopErrorKind.AuthFailed, $"Steam rejected QR login initialization ({ex.Result}).", ex, (int)ex.Result);
        }

        AuthPollResult auth;
        try
        {
            await prompt.OnQrCodeAsync(session.ChallengeURL, token);
            session.ChallengeURLChanged = () =>
            {
                try { _ = prompt.OnQrCodeAsync(session.ChallengeURL, token); }
                catch { /* UI callback failures must not crash SteamKit callback thread. */ }
            };
            auth = await session.PollingWaitForResultAsync(token).WaitAsync(token);
        }
        catch (OperationCanceledException)
        {
            throw ct.IsCancellationRequested
                ? new WorkshopException(WorkshopErrorKind.AuthCancelled, "Steam QR login was cancelled.")
                : new WorkshopException(WorkshopErrorKind.Timeout, "Steam QR login timed out before approval.");
        }
        catch (AuthenticationException ex)
        {
            throw new WorkshopException(WorkshopErrorKind.AuthFailed, $"Steam QR login failed ({ex.Result}).", ex, (int)ex.Result);
        }
        finally
        {
            session.ChallengeURLChanged = null;
            try { await prompt.OnQrClosedAsync(CancellationToken.None); }
            catch { }
        }

        var creds = new CredentialRecord(auth.AccountName, auth.RefreshToken);
        var save = _store is DpapiCredentialStore dpapi
            ? dpapi.CreateDeferredSave(creds, remember, previous)
            : remember
                ? new Action(() => _store.Save(creds, previous, checkExpectedPrevious: true))
                : null;

        return new PreparedLogOn(creds, remember, save, IsSavedToken: false);
    }

    internal async Task<PreparedLogOn> PrepareCredentialLoginAsync(
        SteamClient client,
        string username,
        string password,
        ILoginPrompt prompt,
        bool remember,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password))
            throw new WorkshopException(WorkshopErrorKind.InvalidArgument, "Username and password are required.");
        ArgumentNullException.ThrowIfNull(prompt);

        var previous = _store.Load();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(options.AuthTimeout);
        var token = deadline.Token;

        CredentialsAuthSession session;
        try
        {
            session = await client.Authentication.BeginAuthSessionViaCredentialsAsync(new AuthSessionDetails
            {
                Username = username.Trim(),
                Password = password,
                DeviceFriendlyName = options.DeviceFriendlyName,
                IsPersistentSession = remember,
                Authenticator = new PromptAuthenticatorAdapter(prompt, token)
            }).WaitAsync(token);
        }
        catch (OperationCanceledException)
        {
            throw ct.IsCancellationRequested
                ? new WorkshopException(WorkshopErrorKind.AuthCancelled, "Steam login was cancelled.")
                : new WorkshopException(WorkshopErrorKind.Timeout, "Timed out starting Steam credential login.");
        }
        catch (AuthenticationException ex)
        {
            throw new WorkshopException(WorkshopErrorKind.AuthFailed, $"Steam rejected username/password login ({ex.Result}).", ex, (int)ex.Result);
        }

        AuthPollResult auth;
        try
        {
            auth = await session.PollingWaitForResultAsync(token).WaitAsync(token);
        }
        catch (OperationCanceledException)
        {
            throw ct.IsCancellationRequested
                ? new WorkshopException(WorkshopErrorKind.AuthCancelled, "Steam Guard verification was cancelled.")
                : new WorkshopException(WorkshopErrorKind.Timeout, "Steam Guard verification timed out.");
        }
        catch (AuthenticationException ex)
        {
            throw new WorkshopException(WorkshopErrorKind.AuthFailed, $"Steam Guard verification failed ({ex.Result}).", ex, (int)ex.Result);
        }

        var creds = new CredentialRecord(auth.AccountName, auth.RefreshToken);
        var save = _store is DpapiCredentialStore dpapi
            ? dpapi.CreateDeferredSave(creds, remember, previous)
            : remember
                ? new Action(() => _store.Save(creds, previous, checkExpectedPrevious: true))
                : null;

        return new PreparedLogOn(creds, remember, save, IsSavedToken: false);
    }

    internal PreparedLogOn PrepareSavedLogin()
    {
        var saved = _store.Load();
        if (saved == null)
        {
            throw new WorkshopException(
                WorkshopErrorKind.RequiresLogin,
                "No saved Steam login is available on this device. Sign in with QR code or credentials.");
        }
        return new PreparedLogOn(saved, Remember: true, DeferredSave: null, IsSavedToken: true);
    }

    internal static void LogOnWithToken(SteamClient client, PreparedLogOn prepared)
    {
        client.GetHandler<SteamUser>()!.LogOn(new SteamUser.LogOnDetails
        {
            Username = prepared.Credentials.AccountName,
            AccessToken = prepared.Credentials.RefreshToken,
            LoginID = (uint)RandomNumberGenerator.GetInt32(1, int.MaxValue),
            ShouldRememberPassword = prepared.Remember
        });
    }

    internal sealed record PreparedLogOn(
        CredentialRecord Credentials,
        bool Remember,
        Action? DeferredSave,
        bool IsSavedToken);

    private sealed class PromptAuthenticatorAdapter(ILoginPrompt prompt, CancellationToken ct) : IAuthenticator
    {
        public Task<string> GetDeviceCodeAsync(bool previousCodeWasIncorrect) =>
            prompt.GetDeviceCodeAsync(previousCodeWasIncorrect, ct);

        public Task<string> GetEmailCodeAsync(string email, bool previousCodeWasIncorrect) =>
            prompt.GetEmailCodeAsync(email, previousCodeWasIncorrect, ct);

        public Task<bool> AcceptDeviceConfirmationAsync() =>
            prompt.AcceptDeviceConfirmationAsync(ct);
    }
}
