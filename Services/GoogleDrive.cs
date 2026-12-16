using Google.Apis.Auth.OAuth2;
using Google.Apis.Auth.OAuth2.Flows;
using Google.Apis.Auth.OAuth2.Responses;
using Google.Apis.Drive.v3;
using Google.Apis.Services;
using Google.Apis.Util.Store;

namespace ArtMockups;

/// <summary>
/// Google Drive sign-in (OAuth for a desktop app).
/// The client id/secret live in data/google-client.json and the stored sign-in (refresh token) in
/// data/google-token/. Both are gitignored and neither is ever logged or returned by the API.
/// </summary>
public sealed class GoogleDriveAuth(AppPaths paths)
{
    // Full Drive scope: needed to replace and delete files that were uploaded outside this app.
    static readonly string[] Scopes = [DriveService.Scope.Drive];
    const string User = "user";
    static readonly TimeSpan SignInTimeout = TimeSpan.FromMinutes(3);

    readonly SemaphoreSlim _signInLock = new(1, 1);

    string ClientFile => Path.Combine(paths.DataDir, "google-client.json");
    string TokenDir => Path.Combine(paths.DataDir, "google-token");

    ClientSecrets LoadSecrets()
    {
        if (!File.Exists(ClientFile))
            throw new FileNotFoundException("Google client file not found. Save the OAuth client JSON as data/google-client.json.");
        using var s = File.OpenRead(ClientFile);
        return GoogleClientSecrets.FromStream(s).Secrets;
    }

    FileDataStore Store => new(TokenDir, fullPath: true);

    GoogleAuthorizationCodeFlow NewFlow() => new(new GoogleAuthorizationCodeFlow.Initializer
    {
        ClientSecrets = LoadSecrets(),
        Scopes = Scopes,
        DataStore = Store,
    });

    /// <summary>The stored sign-in, or null if there is none. Never opens a browser.</summary>
    async Task<UserCredential?> StoredCredentialAsync(CancellationToken ct)
    {
        var flow = NewFlow();
        var token = await flow.LoadTokenAsync(User, ct);
        return token == null ? null : new UserCredential(flow, User, token);
    }

    static DriveService NewDrive(UserCredential cred) =>
        new(new BaseClientService.Initializer { HttpClientInitializer = cred, ApplicationName = "Art Mockup Batch Generator" });

    /// <summary>A ready Drive client. Throws InvalidOperationException if the user is not signed in or the sign-in expired.</summary>
    public async Task<DriveService> ConnectAsync(CancellationToken ct = default)
    {
        var cred = await StoredCredentialAsync(ct) ?? throw new InvalidOperationException("Not signed in to Google Drive.");
        try
        {
            // Refreshes the access token if needed; fails if the refresh token expired or was revoked.
            await cred.GetAccessTokenForRequestAsync(cancellationToken: ct);
        }
        catch (TokenResponseException)
        {
            throw new InvalidOperationException("The Google sign-in expired. Sign in again.");
        }
        return NewDrive(cred);
    }

    /// <summary>A fresh OAuth access token, for raw HTTP calls (e.g. Drive thumbnails). Never log or return it.</summary>
    public async Task<string> AccessTokenAsync(CancellationToken ct = default)
    {
        var cred = await StoredCredentialAsync(ct) ?? throw new InvalidOperationException("Not signed in to Google Drive.");
        try { return await cred.GetAccessTokenForRequestAsync(cancellationToken: ct); }
        catch (TokenResponseException) { throw new InvalidOperationException("The Google sign-in expired. Sign in again."); }
    }

    public async Task<DriveStatus> StatusAsync(CancellationToken ct = default)
    {
        if (!File.Exists(ClientFile)) return new DriveStatus(false, false, false, null, null);
        try
        {
            using var drive = await ConnectAsync(ct);
            var req = drive.About.Get();
            req.Fields = "user(displayName,emailAddress)";
            var about = await req.ExecuteAsync(ct);
            return new DriveStatus(true, true, false, about.User?.EmailAddress, about.User?.DisplayName);
        }
        catch (InvalidOperationException e) when (e.Message.StartsWith("The Google sign-in expired"))
        {
            return new DriveStatus(true, false, true, null, null);
        }
        catch (InvalidOperationException)
        {
            return new DriveStatus(true, false, false, null, null);
        }
    }

    /// <summary>Opens the browser for Google sign-in and waits for the user to finish (up to 3 minutes).</summary>
    public async Task<DriveStatus> SignInAsync(CancellationToken ct = default)
    {
        if (!await _signInLock.WaitAsync(0, ct)) throw new InvalidOperationException("A sign-in is already in progress.");
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(SignInTimeout);
            try
            {
                await GoogleWebAuthorizationBroker.AuthorizeAsync(LoadSecrets(), Scopes, User, timeout.Token, Store);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new InvalidOperationException("Sign-in timed out. Try again.");
            }
            catch (TokenResponseException e)
            {
                throw new InvalidOperationException($"Google refused the sign-in ({e.Error?.Error}).");
            }
            return await StatusAsync(ct);
        }
        finally { _signInLock.Release(); }
    }

    /// <summary>Revokes the token at Google (best effort) and deletes the stored sign-in.</summary>
    public async Task SignOutAsync(CancellationToken ct = default)
    {
        try
        {
            if (File.Exists(ClientFile) && await StoredCredentialAsync(ct) is { } cred)
                await cred.RevokeTokenAsync(ct);
        }
        catch { /* already revoked or offline: still remove the local copy */ }
        if (Directory.Exists(TokenDir)) Directory.Delete(TokenDir, recursive: true);
    }
}

public sealed record DriveStatus(bool ClientFile, bool SignedIn, bool Expired, string? Email, string? Name);
