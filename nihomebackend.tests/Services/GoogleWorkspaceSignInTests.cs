using Google.Apis.Auth;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;
using Moq;
using NihomeBackend.Data;
using NihomeBackend.Models;
using NihomeBackend.Services;
using nihomebackend.tests.Helpers;

namespace nihomebackend.tests.Services;

public class GoogleWorkspaceSignInTests : IDisposable
{
    private readonly AppDbContext _db = DbContextFactory.Create();
    private readonly EphemeralDataProtectionProvider _protection = new();
    private readonly Mock<IGoogleWorkspaceIdentityProvider> _provider = new(MockBehavior.Strict);

    public void Dispose() => _db.Dispose();

    private GoogleWorkspaceSignIn Create(GoogleWorkspaceOptions? options = null) =>
        new(Options.Create(options ?? Config()), _protection, _provider.Object, _db,
            new CompanyEmailRule(_db, new PermissionService(_db), new NoOpAuditLogger()));

    private static GoogleWorkspaceOptions Config(string redirect = "https://nih.example/login") => new()
    {
        ClientId = "test-client",
        ClientSecret = "test-secret",
        RedirectUri = redirect,
    };

    [Theory]
    [InlineData("https://nih.example/login", true)]
    [InlineData("http://localhost:5043/login", true)]
    [InlineData("http://nih.example/login", false)]
    [InlineData("https://nih.example/login?x=y", false)]
    [InlineData("https://nih.example/login#x", false)]
    [InlineData("https://nih.example/other", false)]
    public void Configuration_RequiresSafeCallback(string redirect, bool enabled) =>
        Assert.Equal(enabled, Config(redirect).Enabled);

    [Fact]
    public async Task Unconfigured_CannotStartOrResolve()
    {
        var service = Create(new GoogleWorkspaceOptions());
        var context = new DefaultHttpContext();
        Assert.Null(await service.StartAsync(context, default));
        Assert.False(context.Response.Headers.ContainsKey("Set-Cookie"));
        Assert.Null(await service.ResolveUserAsync(context, "code", "state", default));
        _provider.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Start_UsesPkceAndProtectedCookie()
    {
        var context = new DefaultHttpContext();
        var url = Assert.IsType<string>(await Create().StartAsync(context, default));
        var uri = new Uri(url);
        var query = QueryHelpers.ParseQuery(uri.Query);
        Assert.Equal("accounts.google.com", uri.Host);
        Assert.Equal("S256", query["code_challenge_method"].ToString());
        Assert.Equal("openid email", query["scope"].ToString());
        Assert.Equal("nicon.vn", query["hd"].ToString());
        Assert.DoesNotContain("test-secret", url);
        var cookie = Assert.Single(context.Response.Headers.SetCookie)!;
        Assert.Contains("__Host-Nicon.GoogleWorkspace=", cookie);
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("secure", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=lax", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(query["nonce"].ToString(), cookie);
    }

    [Theory]
    [InlineData("staff@nicon.vn", "nicon.vn", true, true, true, true)]
    [InlineData("STAFF@NICON.VN", "NICON.VN", true, true, true, true)]
    [InlineData("staff@other.test", "nicon.vn", true, true, true, false)]
    [InlineData("staff@nicon.vn.evil.test", "nicon.vn", true, true, true, false)]
    [InlineData("staff@nicon.vn", "other.test", true, true, true, false)]
    [InlineData("staff@nicon.vn", null, true, true, true, false)]
    [InlineData("staff@nicon.vn", "nicon.vn", false, true, true, false)]
    [InlineData("staff@nicon.vn", "nicon.vn", true, false, true, false)]
    [InlineData("staff@nicon.vn", "nicon.vn", true, true, false, false)]
    [InlineData("unregistered@nicon.vn", "nicon.vn", true, true, true, false)]
    public async Task Resolve_RequiresVerifiedWorkspaceIdentityAndExistingActiveAccount(
        string email, string? domain, bool verified, bool nonceMatches, bool active, bool allowed)
    {
        var staff = new ApplicationUser
        {
            Email = "staff@nicon.vn",
            PhoneNumber = "0123456789",
            FullName = "Staff",
            PasswordHash = "unused",
            IsActive = active,
        };
        _db.Users.Add(staff);
        await _db.SaveChangesAsync();
        var service = Create();
        var (context, query) = await Start(service);
        _provider.Setup(p => p.ExchangeAsync("code", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GoogleJsonWebSignature.Payload
            {
                Subject = "google-test-subject",
                Email = email,
                EmailVerified = verified,
                HostedDomain = domain,
                Nonce = nonceMatches ? query["nonce"].ToString() : "wrong",
            });

        var resolved = await service.ResolveUserAsync(context, "code", query["state"].ToString(), default);
        Assert.Equal(allowed ? staff.Id : (int?)null, resolved?.Id);
        Assert.Single(_db.Users);
        Assert.Contains("expires=", Assert.Single(context.Response.Headers.SetCookie)!, StringComparison.OrdinalIgnoreCase);
        _provider.Verify(p => p.ExchangeAsync("code", It.Is<string>(verifier =>
            WebEncoders.Base64UrlEncode(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.ASCII.GetBytes(verifier))) == query["code_challenge"].ToString()),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task InvalidState_NeverExchangesCode()
    {
        var service = Create();
        var (context, _) = await Start(service);
        Assert.Null(await service.ResolveUserAsync(context, "code", "wrong", default));
        Assert.Null(await service.ResolveUserAsync(new DefaultHttpContext(), "code", "wrong", default));
        var corrupt = new DefaultHttpContext();
        corrupt.Request.Headers.Cookie = "__Host-Nicon.GoogleWorkspace=invalid";
        Assert.Null(await service.ResolveUserAsync(corrupt, "code", "wrong", default));
        _provider.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ExpiredCorrelation_NeverExchangesCode()
    {
        var service = Create();
        var protector = _protection.CreateProtector("Nicon.GoogleWorkspace.Login.v1").ToTimeLimitedDataProtector();
        var expired = protector.Protect(
            """{"State":"state","Nonce":"nonce","Verifier":"verifier"}""", DateTimeOffset.UtcNow.AddMinutes(-1));
        var context = new DefaultHttpContext();
        context.Request.Headers.Cookie = "__Host-Nicon.GoogleWorkspace=" + expired;
        Assert.Null(await service.ResolveUserAsync(context, "code", "state", default));
        _provider.VerifyNoOtherCalls();
    }

    private static async Task<(DefaultHttpContext Context, Dictionary<string, Microsoft.Extensions.Primitives.StringValues> Query)>
        Start(GoogleWorkspaceSignIn service)
    {
        var start = new DefaultHttpContext();
        var url = Assert.IsType<string>(await service.StartAsync(start, default));
        var context = new DefaultHttpContext();
        context.Request.Headers.Cookie = Assert.Single(start.Response.Headers.SetCookie)!.Split(';')[0];
        return (context, QueryHelpers.ParseQuery(new Uri(url).Query));
    }
}
