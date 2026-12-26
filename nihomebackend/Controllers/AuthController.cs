using Microsoft.AspNetCore.Mvc;
using AutoMapper;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NihomeBackend.Data;
using NihomeBackend.Models;
using NihomeBackend.Models.DTOs.Requests.Auth;
using NihomeBackend.Models.DTOs.Responses;
using NihomeBackend.Services;
using NihomeBackend.Services.Audit;

namespace NihomeBackend.Controllers;

[ApiController]
[Route("api/[controller]")]
[Route("api/v1/[controller]")]
public class AuthController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly PasswordService _passwordService;
    private readonly JwtService _jwtService;
    private readonly RefreshTokenService _refreshTokenService;
    private readonly OtpService _otpService;
    private readonly IMapper _mapper;
    private readonly JwtOptions _jwtOptions;
    private readonly IAuditLogger _audit;
    private readonly ILogger<AuthController> _logger;
    private readonly IHostEnvironment _env;
    private readonly LoginThrottle _loginThrottle;
    private readonly TwoFactorService _twoFactor;
    private readonly CompanyEmailRule _companyEmail;

    public AuthController(
        AppDbContext db,
        PasswordService passwordService,
        JwtService jwtService,
        RefreshTokenService refreshTokenService,
        OtpService otpService,
        IMapper mapper,
        IOptions<JwtOptions> jwtOptions,
        IAuditLogger audit,
        ILogger<AuthController> logger,
        IHostEnvironment env,
        LoginThrottle loginThrottle,
        TwoFactorService twoFactor,
        CompanyEmailRule companyEmail)
    {
        _db = db;
        _passwordService = passwordService;
        _jwtService = jwtService;
        _refreshTokenService = refreshTokenService;
        _otpService = otpService;
        _mapper = mapper;
        _jwtOptions = jwtOptions.Value;
        _audit = audit;
        _logger = logger;
        _env = env;
        _loginThrottle = loginThrottle;
        _twoFactor = twoFactor;
        _companyEmail = companyEmail;
    }

    [HttpPost("login")]
    public async Task<IActionResult> Login(LoginRequest request, CancellationToken ct = default)
    {
        var identifierError = ContactValidation.ValidateLoginIdentifier(request.Identifier);
        if (identifierError != null)
        {
            return BadRequest(new { message = identifierError });
        }

        var user = await AuthIdentifier.FindUserAsync(_db, request.Identifier, ct);
        var address = HttpContext.Connection.RemoteIpAddress;
        using var turn = user == null ? null : await _loginThrottle.WaitForTurnAsync(user.Id, address, ct);
        if (user != null && _loginThrottle.IsBlocked(user.Id, address))
        {
            _audit.Log(new AuditEvent
            {
                Action = "auth.login",
                ResourceType = "User",
                ResourceId = user.Id.ToString(),
                Message = $"Login blocked after repeated failures for {user.PhoneNumber}",
                Status = AuditStatus.Denied,
                FailureReason = "too_many_failures",
            });
            return StatusCode(StatusCodes.Status429TooManyRequests,
                new { message = "Too many failed logins. Please try again later." });
        }

        if (user == null || !_passwordService.Verify(user, request.Password))
        {
            if (user != null) _loginThrottle.RecordFailure(user.Id, address);
            _audit.Log(new AuditEvent
            {
                Action = "auth.login",
                ResourceType = "User",
                ResourceId = user?.Id.ToString(),
                Message = $"Failed login for {request.Identifier}",
                Status = AuditStatus.Failure,
                FailureReason = "invalid_credentials",
                Metadata = new { identifier = request.Identifier },
            });
            return Unauthorized(new { message = "Invalid credentials." });
        }

        return await FinishSignInAsync(user, request.Identifier, null, ct);
    }

    [HttpGet("google/config")]
    public IActionResult GoogleConfig([FromServices] GoogleWorkspaceSignIn google)
    {
        Response.Headers.CacheControl = "no-store";
        return Ok(new { enabled = google.Enabled });
    }

    [HttpPost("google/start")]
    public async Task<IActionResult> GoogleStart([FromServices] GoogleWorkspaceSignIn google, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        var url = await google.StartAsync(HttpContext, ct);
        return url == null ? GoogleUnavailable() : Ok(new { authorizationUrl = url });
    }

    [HttpPost("google/complete")]
    public async Task<IActionResult> GoogleComplete(GoogleWorkspaceLoginRequest request,
        [FromServices] GoogleWorkspaceSignIn google, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        if (!google.Enabled) return GoogleUnavailable();
        var user = await google.ResolveUserAsync(HttpContext, request.Code, request.State, ct);
        if (user == null)
        {
            _audit.Log(new AuditEvent
            {
                Action = "auth.login",
                ResourceType = "User",
                Message = "Google Workspace sign-in denied",
                Status = AuditStatus.Denied,
                FailureReason = "google_sign_in_denied",
            });
            return Unauthorized(new { message = "Google Workspace sign-in failed. Use your approved company account or sign in with your password." });
        }

        var address = HttpContext.Connection.RemoteIpAddress;
        using var turn = await _loginThrottle.WaitForTurnAsync(user.Id, address, ct);
        if (_loginThrottle.IsBlocked(user.Id, address))
            return StatusCode(StatusCodes.Status429TooManyRequests,
                new { message = "Too many failed logins. Please try again later." });

        var verifiedEmail = user.Email;
        await _db.Entry(user).ReloadAsync(ct);
        if (_db.Entry(user).State == EntityState.Detached)
            return Unauthorized(new { message = "Invalid credentials." });
        return await FinishSignInAsync(user, user.PhoneNumber, verifiedEmail, ct);
    }

    private ObjectResult GoogleUnavailable() => StatusCode(StatusCodes.Status503ServiceUnavailable,
        new { message = "Google Workspace sign-in is unavailable. Sign in with your password." });

    private async Task<IActionResult> FinishSignInAsync(ApplicationUser user, string identifier, string? googleEmail, CancellationToken ct)
    {
        if (!user.IsActive)
        {
            _audit.Log(new AuditEvent
            {
                Action = "auth.login",
                ResourceType = "User",
                ResourceId = user.Id.ToString(),
                Message = $"Inactive account login attempt for {user.PhoneNumber}",
                Status = AuditStatus.Denied,
                FailureReason = "account_inactive",
            });
            return Unauthorized(new { message = "Account is inactive." });
        }

        if (!await _companyEmail.AllowsAsync(user.Email, ct) ||
            (googleEmail != null && (googleEmail != user.Email ||
                !CompanyEmailRule.Matches(googleEmail, (await _companyEmail.GetAsync(ct)).Domain))))
        {
            _audit.Log(new AuditEvent
            {
                Action = "auth.login",
                ResourceType = "User",
                ResourceId = user.Id.ToString(),
                Message = "Login blocked by company email domain",
                Status = AuditStatus.Denied,
                FailureReason = CompanyEmailRule.NotAllowed,
            });
            return DomainNotAllowed();
        }

        var challenge = await _twoFactor.StartAsync(user, ct, googleEmail);
        if (challenge != null) return Ok(challenge);

        _logger.LogInformation("Login successful for {Identifier}", identifier);
        AuditLogin(user);
        return Ok(await BuildAuthResponseAsync(user, secondFactorPassed: false));
    }

    private ObjectResult DomainNotAllowed() => StatusCode(StatusCodes.Status403Forbidden,
        new { code = CompanyEmailRule.NotAllowed, message = CompanyEmailRule.NotAllowedMessage });

    [HttpPost("two-factor")]
    public async Task<IActionResult> TwoFactor(TwoFactorRequest request, CancellationToken ct)
    {
        var result = await _twoFactor.CompleteAsync(request.Challenge, request.Code, HttpContext.Connection.RemoteIpAddress, ct);
        switch (result.Outcome)
        {
            case TwoFactorOutcome.DomainNotAllowed:
                return DomainNotAllowed();
            case TwoFactorOutcome.Expired:
                return BadRequest(new { code = "TWO_FACTOR_EXPIRED", message = "The sign-in request expired. Sign in again." });
            case TwoFactorOutcome.Invalid:
                return BadRequest(new { code = "TWO_FACTOR_CODE_INVALID", message = "The code is invalid or already used. Try a new code." });
            case TwoFactorOutcome.Throttled:
                return StatusCode(StatusCodes.Status429TooManyRequests,
                    new { code = "TWO_FACTOR_THROTTLED", message = "Too many failed attempts. Try again in 15 minutes." });
            case TwoFactorOutcome.Locked:
                return StatusCode(StatusCodes.Status403Forbidden,
                    new { code = "TWO_FACTOR_LOCKED", message = "Authenticator codes are disabled. Use a recovery code or ask a user manager for a reset." });
            case TwoFactorOutcome.Success when result.User != null:
                AuditLogin(result.User);
                var response = await BuildAuthResponseAsync(result.User, secondFactorPassed: true);
                response.RecoveryCodes = result.RecoveryCodes;
                response.RecoveryCodesLeft = result.RecoveryCodesLeft;
                return Ok(response);
            default:
                throw new InvalidOperationException("Unexpected two-factor result.");
        }
    }

    private void AuditLogin(ApplicationUser user) =>
        _audit.Log(new AuditEvent
        {
            Action = "auth.login",
            ResourceType = "User",
            ResourceId = user.Id.ToString(),
            Message = $"User {user.PhoneNumber} logged in",
            Status = AuditStatus.Success,
        });

    [HttpPost("refresh")]
    public async Task<IActionResult> Refresh(RefreshRequest request, CancellationToken ct = default)
    {
        var refreshToken = await _refreshTokenService.ValidateAsync(SentRefreshToken(request));
        if (refreshToken == null)
        {
            return Unauthorized(new { message = "Refresh token is invalid." });
        }

        var user = await _db.Users.FindAsync(refreshToken.UserId);
        if (user == null || !user.IsActive)
        {
            return Unauthorized(new { message = "User not found." });
        }

        if (refreshToken.SecurityStamp != user.SecurityStamp ||
            !await _twoFactor.AllowsSessionAsync(user.Id, user.Email, user.TwoFactorRequiredByAdmin,
                user.TotpSecret != null, refreshToken.SecondFactorPassed, ct))
            return Unauthorized(new { message = "Refresh token is invalid." });

        await _refreshTokenService.RevokeAsync(refreshToken);
        return Ok(await BuildAuthResponseAsync(user, refreshToken.SecondFactorPassed));
    }

    [HttpPost("logout")]
    public async Task<IActionResult> Logout(RefreshRequest request)
    {
        var refreshToken = await _refreshTokenService.ValidateAsync(SentRefreshToken(request));
        if (refreshToken != null)
        {
            await _refreshTokenService.RevokeAsync(refreshToken);
            _audit.Log(new AuditEvent
            {
                Action = "auth.logout",
                ResourceType = "User",
                ResourceId = refreshToken.UserId.ToString(),
                Message = "User logged out",
                Status = AuditStatus.Success,
            });
        }

        Response.Cookies.Delete(RefreshCookie, RefreshCookieOptions(expires: null));
        Response.Cookies.Delete(SessionCookie, SessionCookieOptions(expires: null));
        return Ok(new { message = "Logout successful." });
    }

    [HttpPost("forgot/start")]
    public async Task<IActionResult> ForgotPasswordStart(ForgotPasswordStartRequest request, CancellationToken ct = default)
    {
        var identifierError = ContactValidation.ValidateLoginIdentifier(request.Identifier);
        if (identifierError != null)
        {
            return BadRequest(new { message = identifierError });
        }

        var user = await AuthIdentifier.FindUserAsync(_db, request.Identifier, ct);
        if (user == null)
        {
            return BadRequest(new { message = "Account not found." });
        }

        if (!await IsResetOtpRequiredAsync())
        {
            return Ok(new
            {
                message = "You can reset your password directly.",
                phone = user.PhoneNumber,
                otpRequired = false
            });
        }

        try
        {
            await _otpService.GenerateOtp(user.PhoneNumber, user.FullName, user.Email);
        }
        catch (InvalidOperationException)
        {
            return BadRequest(new { message = "OTP request limit exceeded." });
        }

        return Ok(new
        {
            message = "OTP code sent to email.",
            phone = user.PhoneNumber,
            email = user.Email,
            otpRequired = true
        });
    }

    [HttpPost("forgot/reset-direct")]
    public async Task<IActionResult> ForgotPasswordResetDirect(ForgotPasswordCompleteRequest request, CancellationToken ct = default)
    {
        if (await IsResetOtpRequiredAsync())
        {
            return BadRequest(new { message = "OTP verification is required. Please use the standard forgot password flow." });
        }

        var identifierError = ContactValidation.ValidateLoginIdentifier(request.Identifier);
        if (identifierError != null)
        {
            return BadRequest(new { message = identifierError });
        }

        var user = await AuthIdentifier.FindUserAsync(_db, request.Identifier, ct);
        if (user == null)
        {
            return BadRequest(new { message = "Account not found." });
        }

        user.PasswordHash = _passwordService.Hash(user, request.NewPassword);
        await _db.SaveChangesAsync();
        await _refreshTokenService.RevokeAllForUserAsync(user.Id);
        return Ok(new { message = "Password reset completed." });
    }

    [HttpPost("forgot/verify-otp")]
    public async Task<IActionResult> ForgotPasswordVerifyOtp(VerifyOtpRequest request, CancellationToken ct = default)
    {
        var accountPhone = await ResolveExistingUserPhoneAsync(request.PhoneNumber, ct);
        var otpEntry = await _otpService.VerifyOtp(accountPhone, request.OtpCode);
        if (otpEntry == null)
        {
            return BadRequest(new { message = "Invalid OTP." });
        }

        return Ok(new { message = "OTP verified." });
    }

    [HttpPost("forgot/complete")]
    public async Task<IActionResult> ForgotPasswordComplete(ForgotPasswordCompleteRequest request, CancellationToken ct = default)
    {
        var identifierError = ContactValidation.ValidateLoginIdentifier(request.Identifier);
        if (identifierError != null)
        {
            return BadRequest(new { message = identifierError });
        }

        var user = await AuthIdentifier.FindUserAsync(_db, request.Identifier, ct);
        if (user == null)
        {
            return BadRequest(new { message = "Account not found." });
        }

        if (await IsResetOtpRequiredAsync())
        {
            var otpEntry = await _otpService.VerifyOtp(user.PhoneNumber, request.OtpCode ?? string.Empty);
            if (otpEntry == null)
            {
                return BadRequest(new { message = "Invalid OTP." });
            }

            await _otpService.MarkAsUsed(otpEntry);
        }

        user.PasswordHash = _passwordService.Hash(user, request.NewPassword);
        await _db.SaveChangesAsync();
        await _refreshTokenService.RevokeAllForUserAsync(user.Id);
        return Ok(new { message = "Password reset completed." });
    }

    [HttpPost("forgot/resend-otp")]
    public async Task<IActionResult> ResendForgotOtp(ResendOtpRequest request, CancellationToken ct = default)
    {
        if (!await IsResetOtpRequiredAsync())
        {
            return BadRequest(new { message = "OTP verification is disabled for forgot password." });
        }

        var user = await AuthIdentifier.FindUserAsync(_db, request.PhoneNumber, ct);
        if (user == null)
        {
            return BadRequest(new { message = "Account not found." });
        }

        string? otp;
        try
        {
            otp = await _otpService.ResendOtp(user.PhoneNumber);
        }
        catch (InvalidOperationException)
        {
            return BadRequest(new { message = "OTP request limit exceeded." });
        }

        if (otp == null)
        {
            return BadRequest(new { message = "Please wait before requesting a new OTP." });
        }

        return Ok(new { message = "OTP resent to email." });
    }

    /// <summary>The setting that turns the code off works only in Development, where no mail is sent.</summary>
    private async Task<bool> IsResetOtpRequiredAsync() =>
        !_env.IsDevelopment() ||
        (await _db.SiteSettings.AsNoTracking().FirstOrDefaultAsync() ?? new SiteSettings()).EnableOtpForForgotPassword;

    /// <summary>
    /// Password-reset OTP is stored against the account phone. If the client
    /// sent an email identifier, use the account phone; otherwise keep the
    /// submitted value.
    /// </summary>
    private async Task<string> ResolveExistingUserPhoneAsync(string? identifier, CancellationToken ct)
    {
        var user = await AuthIdentifier.FindUserAsync(_db, identifier, ct);
        return user?.PhoneNumber ?? (identifier ?? string.Empty).Trim();
    }

    // Set by the server because Safari caps script-written cookies to about 7 days. A refused
    // refresh leaves it alone: a parallel request may already have replaced it.
    private const string RefreshCookie = "nicon_refresh";

    // Readable marker with no secret: the client tries a silent refresh only when it is present,
    // so a visitor who never signed in causes no 401.
    private const string SessionCookie = "nicon_session";

    private CookieOptions SessionCookieOptions(DateTimeOffset? expires) => new()
    {
        Secure = Request.IsHttps,
        SameSite = SameSiteMode.Strict,
        Path = $"{Request.PathBase}/",
        Expires = expires,
    };

    private CookieOptions RefreshCookieOptions(DateTimeOffset? expires) => new()
    {
        HttpOnly = true,
        Secure = Request.IsHttps,
        SameSite = SameSiteMode.Strict,
        Path = $"{Request.PathBase}/api/auth",
        Expires = expires,
    };

    private string SentRefreshToken(RefreshRequest request) =>
        !string.IsNullOrEmpty(request.RefreshToken)
            ? request.RefreshToken
            : Request.Cookies[RefreshCookie] ?? string.Empty;

    private async Task<AuthResponse> BuildAuthResponseAsync(ApplicationUser user, bool secondFactorPassed)
    {
        var accessToken = _jwtService.GenerateAccessToken(user, secondFactorPassed);
        var refreshToken = await _refreshTokenService.IssueAsync(user, secondFactorPassed);
        var response = _mapper.Map<AuthResponse>(user);
        response.AccessToken = accessToken;
        response.RefreshToken = refreshToken.Token;
        response.RefreshTokenExpiresAt = refreshToken.ExpiresAt;
        var expires = new DateTimeOffset(DateTime.SpecifyKind(refreshToken.ExpiresAt, DateTimeKind.Utc));
        Response.Cookies.Append(RefreshCookie, refreshToken.Token, RefreshCookieOptions(expires));
        Response.Cookies.Append(SessionCookie, "1", SessionCookieOptions(expires));
        response.ExpiresAt = DateTime.UtcNow.AddMinutes(_jwtOptions.AccessTokenMinutes);

        // AuthController's various flows load the user without Include(RoleEntity),
        // so the AutoMapper fallback above would return the legacy enum string
        // (e.g. "USER" for a custom-role user whose mirror enum is USER). One
        // tiny lookup gets us the canonical RBAC code so the client can route /
        // gate correctly.
        if (user.RoleEntityId.HasValue && user.RoleEntity == null)
        {
            var code = await _db.Roles.AsNoTracking()
                .Where(r => r.Id == user.RoleEntityId.Value)
                .Select(r => r.Code)
                .FirstOrDefaultAsync();
            if (!string.IsNullOrEmpty(code))
            {
                response.Role = code;
            }
        }
        response.RoleId = user.RoleEntityId;
        return response;
    }
}
