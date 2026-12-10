using System.Collections.Concurrent;
using System.Net;
using System.Security;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Identity.Client;
using Microsoft.SharePoint.Client;
using SPO2SQL.Logging;

namespace SPO2SQL.SharePoint;

public sealed class SPOUser : IDisposable
{
    private const string WellKnownClientId = "9bc3ab49-b65d-410a-85ad-de819febfddc";

    private readonly string _plainPassword;
    private readonly SecureString? _securePassword;
    private readonly IPublicClientApplication? _publicApp;
    private readonly IConfidentialClientApplication? _confidentialApp;
    private readonly X509Certificate2? _certificate;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);

    // One cached token per OAuth scope. The previous single-slot cache thrashed
    // (a token POST per request) when parallel lists spanned multiple sites.
    private readonly ConcurrentDictionary<string, AuthenticationResult> _tokens = new(StringComparer.OrdinalIgnoreCase);
    private int _disposed;

    public string Username { get; }

    internal ICredentials? Credentials { get; }

    /// <summary>
    /// Legacy username/password (ROPC) authentication. Kept for environments that
    /// cannot yet use an app-only service principal.
    /// </summary>
    public SPOUser(string username, string password)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(username);
        ArgumentNullException.ThrowIfNull(password);

        Username = username;
        _plainPassword = password;
        Credentials = new NetworkCredential(username, password);

        var securePassword = new SecureString();
        foreach (char c in password)
        {
            securePassword.AppendChar(c);
        }

        securePassword.MakeReadOnly();
        _securePassword = securePassword;

        _publicApp = PublicClientApplicationBuilder.Create(WellKnownClientId)
            .WithAuthority("https://login.microsoftonline.com/organizations")
            .Build();
    }

    /// <summary>
    /// App-only authentication with a certificate. This is the recommended mode for
    /// unattended jobs because it is not blocked by MFA or Conditional Access.
    /// </summary>
    public SPOUser(AppOnlyAuthSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentException.ThrowIfNullOrWhiteSpace(settings.TenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(settings.ClientId);
        ArgumentException.ThrowIfNullOrWhiteSpace(settings.CertificatePath);

        _plainPassword = string.Empty;
        Username = $"app:{settings.ClientId}";

        _certificate = X509CertificateLoader.LoadPkcs12FromFile(
            settings.CertificatePath,
            string.IsNullOrWhiteSpace(settings.CertificatePassword) ? null : settings.CertificatePassword);

        _confidentialApp = ConfidentialClientApplicationBuilder.Create(settings.ClientId)
            .WithAuthority($"https://login.microsoftonline.com/{settings.TenantId}")
            .WithCertificate(_certificate)
            .Build();

        Logger.LogInformation($"Using app-only authentication for client {settings.ClientId}");
    }

    /// <summary>SharePoint scope for a site URL: <c>{scheme}://{host}/.default</c>.</summary>
    internal static string GetSharePointScope(string siteUrl)
    {
        var uri = new Uri(siteUrl);
        return $"{uri.Scheme}://{uri.Host}/.default";
    }

    public Task<string> GetAccessTokenAsync(string siteUrl)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(siteUrl);
        return GetAccessTokenAsync(siteUrl, GetSharePointScope(siteUrl));
    }

    /// <summary>
    /// Token for an explicit scope (e.g. <c>https://graph.microsoft.com/.default</c>
    /// for the Graph spike reader). Tokens are cached per scope, so different
    /// site paths on the same host share one SharePoint token.
    /// </summary>
    public async Task<string> GetAccessTokenAsync(string siteUrl, string scope)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(siteUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);

        // Lock-free fast path: cache hits are the norm after the first request
        // per scope, and CSOM invokes this synchronously on every web request.
        if (_tokens.TryGetValue(scope, out AuthenticationResult? cached) &&
            cached.ExpiresOn > DateTimeOffset.UtcNow.AddMinutes(5))
        {
            return cached.AccessToken;
        }

        await _tokenLock.WaitAsync().ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);

            if (_tokens.TryGetValue(scope, out cached) &&
                cached.ExpiresOn > DateTimeOffset.UtcNow.AddMinutes(5))
            {
                return cached.AccessToken;
            }

            AuthenticationResult result;
            if (_confidentialApp != null)
            {
                result = await _confidentialApp
                    .AcquireTokenForClient([scope])
                    .ExecuteAsync()
                    .ConfigureAwait(false);
            }
            else
            {
                try
                {
#pragma warning disable CS0618 // ROPC is kept only as a fallback for legacy tenants.
                    result = await _publicApp!
                        .AcquireTokenByUsernamePassword([scope], Username, _plainPassword)
                        .ExecuteAsync()
                        .ConfigureAwait(false);
#pragma warning restore CS0618
                }
                catch (MsalUiRequiredException ex)
                {
                    Logger.LogError("Interactive login required. MFA or Conditional Access is blocking ROPC.", ex);
                    throw new InvalidOperationException(
                        "SharePoint Online authentication failed: MFA or Conditional Access policy requires interactive login. " +
                        "Configure app-only authentication (TenantId, ClientId and CertificatePath).", ex);
                }
            }

            _tokens[scope] = result;
            Logger.LogDebug("OAuth token acquired successfully for " + scope);
            return result.AccessToken;
        }
        finally
        {
            try
            {
                _tokenLock.Release();
            }
            catch (ObjectDisposedException)
            {
                // Dispose raced an in-flight acquisition; the disposed check on
                // the next call surfaces the real state.
            }
        }
    }

    public void ApplyAuthentication(ClientContext ctx, string siteUrl)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ArgumentException.ThrowIfNullOrWhiteSpace(siteUrl);

        ctx.ExecutingWebRequest += (_, e) =>
        {
            string token = GetAccessTokenAsync(siteUrl).GetAwaiter().GetResult();
            e.WebRequestExecutor.RequestHeaders["Authorization"] = "Bearer " + token;
        };
    }

    public void Dispose()
    {
        // Flag first (atomic): concurrent token acquisitions must observe
        // disposal before the semaphore/certificate are torn down.
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        _securePassword?.Dispose();
        _certificate?.Dispose();
        _tokenLock.Dispose();
        GC.SuppressFinalize(this);
    }
}
