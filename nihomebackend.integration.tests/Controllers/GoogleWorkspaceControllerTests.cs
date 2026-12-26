using System.Text.Json;
using Google.Apis.Auth;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using NihomeBackend.Data;
using NihomeBackend.Models;
using NihomeBackend.Services;

namespace NihomeBackend.IntegrationTests.Controllers;

public sealed class GoogleWorkspaceControllerTests
{
    private sealed class TestProvider : IGoogleWorkspaceIdentityProvider
    {
        public string Nonce { get; set; } = "";
        public string Email { get; set; } = "workspace-test@nicon.vn";
        public int Calls { get; private set; }

        public Task<GoogleJsonWebSignature.Payload?> ExchangeAsync(string code, string verifier, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult<GoogleJsonWebSignature.Payload?>(new()
            {
                Subject = "test-subject",
                Email = Email,
                EmailVerified = true,
                HostedDomain = "nicon.vn",
                Nonce = Nonce,
            });
        }
    }

    [Fact]
    public async Task Unconfigured_DisallowsStartAndComplete()
    {
        await using var factory = new NihomeWebApplicationFactory();
        using var client = CreateClient(factory);
        using var config = await client.GetAsync("/api/auth/google/config");
        Assert.False((await config.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("enabled").GetBoolean());
        using var start = await client.PostAsync("/api/auth/google/start", null);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, start.StatusCode);
        Assert.False(start.Headers.Contains("Set-Cookie"));
        using var complete = await client.PostAsJsonAsync("/api/auth/google/complete", new { code = "code", state = "state" });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, complete.StatusCode);
        Assert.False(complete.Headers.Contains("Set-Cookie"));
    }

    [Fact]
    public async Task ValidWorkspaceIdentity_RequiresMfaBeforeIssuingSession()
    {
        await using var original = new NihomeWebApplicationFactory();
        var provider = new TestProvider();
        await using var factory = Configured(original, provider);
        using var client = CreateClient(factory);
        var id = AddUser(factory);
        var state = await Start(client, provider);
        using var denied = await client.PostAsJsonAsync("/api/auth/google/complete", new { code = "code", state = "wrong" });
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        Assert.Equal(0, provider.Calls);
        Assert.False(HasRefresh(factory, id));

        using var complete = await client.PostAsJsonAsync("/api/auth/google/complete", new { code = "code", state });
        Assert.Equal(HttpStatusCode.OK, complete.StatusCode);
        Assert.Equal(1, provider.Calls);
        var challenge = await complete.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("setup", challenge.GetProperty("twoFactor").GetString());
        Assert.False(challenge.TryGetProperty("accessToken", out _));
        Assert.False(HasRefresh(factory, id));

        var secret = DecodeBase32(challenge.GetProperty("secret").GetString()!);
        using var verified = await client.PostAsJsonAsync("/api/auth/two-factor", new
        {
            challenge = challenge.GetProperty("challenge").GetString(),
            code = Totp.Code(secret, Totp.StepAt(DateTimeOffset.UtcNow)),
        });
        Assert.Equal(HttpStatusCode.OK, verified.StatusCode);
        var auth = await verified.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(id, auth.GetProperty("userId").GetInt32());
        Assert.False(string.IsNullOrEmpty(auth.GetProperty("accessToken").GetString()));
        Assert.True(HasRefresh(factory, id));

        // The completed flow deleted the browser correlation cookie.
        using var replay = await client.PostAsJsonAsync("/api/auth/google/complete", new { code = "code", state });
        Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode);
        Assert.Equal(1, provider.Calls);
    }

    private static WebApplicationFactory<Program> Configured(NihomeWebApplicationFactory factory, TestProvider provider) =>
        factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.PostConfigure<GoogleWorkspaceOptions>(options =>
            {
                options.ClientId = "test-client";
                options.ClientSecret = "test-secret";
                options.RedirectUri = "https://localhost/login";
            });
            services.RemoveAll<IGoogleWorkspaceIdentityProvider>();
            services.AddSingleton<IGoogleWorkspaceIdentityProvider>(provider);
        }));

    private static HttpClient CreateClient(WebApplicationFactory<Program> factory) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false,
            HandleCookies = true,
        });

    private static int AddUser(WebApplicationFactory<Program> factory)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var user = new ApplicationUser
        {
            PhoneNumber = "0987654123",
            Email = "workspace-test@nicon.vn",
            FullName = "Workspace test",
            PasswordHash = "unused",
            IsActive = true,
            TwoFactorRequiredByAdmin = true,
        };
        db.Users.Add(user);
        db.SaveChanges();
        return user.Id;
    }

    private static bool HasRefresh(WebApplicationFactory<Program> factory, int id)
    {
        using var scope = factory.Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<AppDbContext>().RefreshTokens.Any(t => t.UserId == id);
    }

    private static async Task<string> Start(HttpClient client, TestProvider provider)
    {
        using var response = await client.PostAsync("/api/auth/google/start", null);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var cookie = Assert.Single(response.Headers.GetValues("Set-Cookie"));
        Assert.Contains("__Host-Nicon.GoogleWorkspace=", cookie);
        Assert.Contains("secure", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        var query = QueryHelpers.ParseQuery(new Uri(body.GetProperty("authorizationUrl").GetString()!).Query);
        provider.Nonce = query["nonce"].ToString();
        return query["state"].ToString();
    }

    private static byte[] DecodeBase32(string secret)
    {
        var key = new byte[20];
        var bit = 0;
        foreach (var character in secret)
        {
            var value = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567".IndexOf(character);
            for (var shift = 4; shift >= 0; shift--, bit++)
                key[bit / 8] |= (byte)(((value >> shift) & 1) << (7 - bit % 8));
        }
        return key;
    }
}
