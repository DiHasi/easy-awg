using System.Security.Cryptography;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.WebUtilities;
using Fido2NetLib;

namespace AwgEasy.Control;

internal sealed class PasskeyAttempts(TimeProvider clock) : IDisposable
{
    private const string BrowserCookie = "__Host-awg_passkey";
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);
    private const int Capacity = 4096;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, PasskeyAttempt> _pending = new(StringComparer.Ordinal);
    private readonly TokenBucketRateLimiter _requests = new(new TokenBucketRateLimiterOptions
    {
        TokenLimit = 120,
        TokensPerPeriod = 120,
        ReplenishmentPeriod = TimeSpan.FromMinutes(1),
        AutoReplenishment = true,
        QueueLimit = 0
    });

    public string? Start(HttpContext context, Func<string, DateTimeOffset, PasskeyAttempt> create)
    {
        var now = clock.GetUtcNow();
        lock (_gate)
        {
            foreach (var id in _pending.Where(pair => pair.Value.ExpiresAt <= now).Select(pair => pair.Key).ToArray())
            {
                _pending.Remove(id);
            }

            if (_pending.Count >= Capacity)
            {
                return null;
            }

            var browser = context.Request.Cookies[BrowserCookie];
            if (browser?.Length != 43)
            {
                browser = NewToken();
            }

            context.Response.Cookies.Append(BrowserCookie, browser, new CookieOptions
            {
                Secure = true, HttpOnly = true, SameSite = SameSiteMode.Strict, Path = "/", MaxAge = Lifetime
            });

            var attemptId = NewToken();
            _pending.Add(attemptId, create(browser, now + Lifetime));
            return attemptId;
        }
    }

    public TAttempt? Take<TAttempt>(HttpContext context, string? id) where TAttempt : PasskeyAttempt
    {
        if (id?.Length != 43)
        {
            return null;
        }

        lock (_gate)
        {
            if (!_pending.TryGetValue(id, out var pending)
                || !string.Equals(pending.Browser, context.Request.Cookies[BrowserCookie], StringComparison.Ordinal))
            {
                return null;
            }

            _pending.Remove(id);
            return pending.ExpiresAt > clock.GetUtcNow() ? pending as TAttempt : null;
        }
    }

    public bool AllowRequest()
    {
        using var lease = _requests.AttemptAcquire();
        return lease.IsAcquired;
    }

    public void Dispose() => _requests.Dispose();

    private static string NewToken() => WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
}

internal abstract record PasskeyAttempt(string Browser, DateTimeOffset ExpiresAt);

internal sealed record PasskeyAssertionAttempt(string Browser, DateTimeOffset ExpiresAt, AssertionOptions Options)
    : PasskeyAttempt(Browser, ExpiresAt);

internal sealed record PasskeyRegistrationAttempt(
    string Browser, DateTimeOffset ExpiresAt, CredentialCreateOptions Options, PasskeyOwner Owner, string Name)
    : PasskeyAttempt(Browser, ExpiresAt);
