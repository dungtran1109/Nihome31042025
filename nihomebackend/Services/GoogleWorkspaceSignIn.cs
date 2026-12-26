using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Google.Apis.Auth;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NihomeBackend.Data;
using NihomeBackend.Models;

namespace NihomeBackend.Services;

public sealed class GoogleWorkspaceOptions
{
    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
    public string? RedirectUri { get; set; }

    public bool Enabled => !string.IsNullOrWhiteSpace(ClientId) &&
        !string.IsNullOrWhiteSpace(ClientSecret) &&
        Uri.TryCreate(RedirectUri, UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)) &&
        uri.AbsolutePath == "/login" && string.IsNullOrEmpty(uri.Query) &&
        string.IsNullOrEmpty(uri.Fragment) && string.IsNullOrEmpty(uri.UserInfo);
}

public interface IGoogleWorkspaceIdentityProvider
{
    Task<GoogleJsonWebSignature.Payload?> ExchangeAsync(string code, string verifier, CancellationToken ct);
}

public sealed class GoogleWorkspaceIdentityProvider(
    HttpClient client, IOptions<GoogleWorkspaceOptions> options) : IGoogleWorkspaceIdentityProvider
{
    private sealed record TokenResponse([property: JsonPropertyName("id_token")] string? IdToken);

    public async Task<GoogleJsonWebSignature.Payload?> ExchangeAsync(string code, string verifier, CancellationToken ct)
    {
        var settings = options.Value;
        if (!settings.Enabled) return null;
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = settings.ClientId!,
            ["client_secret"] = settings.ClientSecret!,
            ["redirect_uri"] = settings.RedirectUri!,
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["code_verifier"] = verifier,
        });
        try
        {
            using var response = await client.PostAsync("https://oauth2.googleapis.com/token", form, ct);
            if (!response.IsSuccessStatusCode) return null;
            var token = await response.Content.ReadFromJsonAsync<TokenResponse>(cancellationToken: ct);
            if (string.IsNullOrWhiteSpace(token?.IdToken)) return null;

            return await GoogleJsonWebSignature.ValidateAsync(token.IdToken, new GoogleJsonWebSignature.ValidationSettings
            {
                Audience = [settings.ClientId!],
            }).WaitAsync(TimeSpan.FromSeconds(15), ct);
        }
        catch (Exception ex) when (ex is InvalidJwtException or JsonException or HttpRequestException or TimeoutException ||
            ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            // Provider errors may include credentials or claims; do not log the response or exception.
            return null;
        }
    }
}

public sealed class GoogleWorkspaceSignIn(
    IOptions<GoogleWorkspaceOptions> options,
    IDataProtectionProvider protection,
    IGoogleWorkspaceIdentityProvider provider,
    AppDbContext db,
    CompanyEmailRule companyEmail)
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);
    private readonly ITimeLimitedDataProtector _state =
        protection.CreateProtector("Nicon.GoogleWorkspace.Login.v1").ToTimeLimitedDataProtector();

    private sealed record Correlation(string State, string Nonce, string Verifier);

    public bool Enabled => options.Value.Enabled;
    private bool Secure => options.Value.RedirectUri?.StartsWith("https://", StringComparison.OrdinalIgnoreCase) == true;
    private string CookieName => Secure ? "__Host-Nicon.GoogleWorkspace" : "Nicon.GoogleWorkspace";
    private CookieOptions Cookie() => new()
    {
        HttpOnly = true,
        Secure = Secure,
        SameSite = SameSiteMode.Lax,
        Path = "/",
    };

    private static string RandomValue() => WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));

    public async Task<string?> StartAsync(HttpContext context, CancellationToken ct)
    {
        if (!Enabled) return null;
        var settings = options.Value;
        var domain = (await companyEmail.GetAsync(ct)).Domain;
        var correlation = new Correlation(RandomValue(), RandomValue(), RandomValue());
        var cookie = Cookie();
        cookie.MaxAge = Lifetime;
        context.Response.Cookies.Append(CookieName, _state.Protect(JsonSerializer.Serialize(correlation), Lifetime), cookie);
        return QueryHelpers.AddQueryString("https://accounts.google.com/o/oauth2/v2/auth",
            new Dictionary<string, string?>
            {
                ["client_id"] = settings.ClientId,
                ["redirect_uri"] = settings.RedirectUri,
                ["response_type"] = "code",
                ["scope"] = "openid email",
                ["prompt"] = "select_account",
                ["hd"] = domain,
                ["state"] = correlation.State,
                ["nonce"] = correlation.Nonce,
                ["code_challenge"] = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(correlation.Verifier))),
                ["code_challenge_method"] = "S256",
            });
    }

    public async Task<ApplicationUser?> ResolveUserAsync(HttpContext context, string code, string state, CancellationToken ct)
    {
        if (!Enabled || !context.Request.Cookies.TryGetValue(CookieName, out var protectedState))
            return null;

        Correlation? correlation;
        try
        {
            correlation = JsonSerializer.Deserialize<Correlation>(_state.Unprotect(protectedState));
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException)
        {
            return null;
        }
        if (correlation == null || correlation.State != state) return null;

        // An authorization code is single-use at Google. Clear the browser correlation before exchanging it.
        context.Response.Cookies.Delete(CookieName, Cookie());
        var identity = await provider.ExchangeAsync(code, correlation.Verifier, ct);
        var domain = (await companyEmail.GetAsync(ct)).Domain;
        if (identity == null || string.IsNullOrEmpty(identity.Subject) || identity.Nonce != correlation.Nonce ||
            !identity.EmailVerified || !string.Equals(identity.HostedDomain, domain, StringComparison.OrdinalIgnoreCase) ||
            !CompanyEmailRule.Matches(identity.Email, domain))
            return null;

        var email = EmailUniqueness.Normalize(identity.Email);
        return await db.Users.SingleOrDefaultAsync(u => u.Email == email && u.IsActive, ct);
    }
}
