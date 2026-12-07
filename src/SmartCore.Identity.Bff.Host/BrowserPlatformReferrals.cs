using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SmartCore.Identity;
using SmartCore.Identity.Bff;

namespace SmartCore.Identity.Bff.Host;

public sealed class GrowthPlatformReferralHttp(
    HostConfiguration configuration,
    ILogger<GrowthPlatformReferralHttp> logger) : IDisposable
{
    private const string SourceId = "identity-bff";
    private const string IssuePath = "/internal/v1/platform-referrals/issue";
    private const string ResolvePath = "/internal/v1/platform-referrals/resolve";
    private const string RevokePath = "/internal/v1/platform-referrals/revoke";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };
    private readonly HttpClient client = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
    })
    {
        BaseAddress = configuration.GrowthOrigin,
        Timeout = TimeSpan.FromSeconds(5),
    };

    public async Task<PlatformReferralIssued> Issue(Guid referrerPersonId, CancellationToken cancellation)
    {
        var result = await Send<PlatformReferralIssued>(IssuePath, new
        {
            sourceSystem = "GROWTH_REFERRAL",
            targetPlatformId = configuration.PlatformId,
            referrerPersonId,
            lifetimeSeconds = 30 * 24 * 60 * 60,
        }, [HttpStatusCode.Created], cancellation);
        if (result.Status != "issued" || !ValidInvitationId(result.InvitationId)
            || !Input.PlatformReferralToken(result.Token)
            || result.ExpiresAt <= DateTimeOffset.UtcNow
            || result.ExpiresAt > DateTimeOffset.UtcNow.AddDays(91))
            throw new InvalidOperationException("Growth issued an invalid platform referral.");
        return result;
    }

    public async Task<PlatformReferralResolution> Resolve(string token, CancellationToken cancellation)
    {
        var result = await Send<PlatformReferralResolution>(ResolvePath, new
        {
            sourceSystem = "GROWTH_REFERRAL",
            targetPlatformId = configuration.PlatformId,
            token,
        }, [HttpStatusCode.OK], cancellation);
        if (result.Valid && result.ExpiresAt is null
            || result.ExpiresAt is not null && result.ExpiresAt <= DateTimeOffset.UtcNow)
            return new(false, null);
        return result;
    }

    public async Task Revoke(string invitationId, Guid actorPersonId, CancellationToken cancellation)
    {
        await Send<PlatformReferralRevoked>(RevokePath, new
        {
            sourceSystem = "GROWTH_REFERRAL",
            targetPlatformId = configuration.PlatformId,
            invitationId,
            actorPersonId,
        }, [HttpStatusCode.Accepted, HttpStatusCode.OK], cancellation);
    }

    private async Task<T> Send<T>(string path, object payload, HttpStatusCode[] success, CancellationToken cancellation)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(payload, Json);
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            .ToString(System.Globalization.CultureInfo.InvariantCulture);
        var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var digest = Convert.ToHexString(SHA256.HashData(body)).ToLowerInvariant();
        var canonical = string.Join('\n', "POST", path, SourceId, timestamp, nonce, digest);
        var signature = Convert.ToHexString(HMACSHA256.HashData(
            configuration.GrowthBffSourceKey!, Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new ByteArrayContent(body),
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        request.Headers.Add("X-SmartCore-Source-Id", SourceId);
        request.Headers.Add("X-SmartCore-Timestamp", timestamp);
        request.Headers.Add("X-SmartCore-Nonce", nonce);
        request.Headers.Add("X-SmartCore-Signature", signature);
        HttpResponseMessage response;
        try
        {
            response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation);
        }
        catch (HttpRequestException failure)
        {
            logger.LogWarning("Growth platform referral upstream request failed for {Operation} ({FailureType}).",
                path, failure.GetType().Name);
            throw;
        }
        using (response)
        {
            if (!success.Contains(response.StatusCode))
            {
                logger.LogWarning("Growth platform referral upstream rejected {Operation} with HTTP {StatusCode}.",
                    path, (int)response.StatusCode);
                throw new InvalidOperationException("Private Growth referral operation unavailable.");
            }
            await using var stream = await response.Content.ReadAsStreamAsync(cancellation);
            var bytes = new byte[8193];
            var used = 0;
            while (used < bytes.Length)
            {
                var size = await stream.ReadAsync(bytes.AsMemory(used), cancellation);
                if (size == 0) break;
                used += size;
            }
            if (used > 8192) throw new InvalidOperationException("Oversized private Growth response.");
            return JsonSerializer.Deserialize<T>(bytes.AsSpan(0, used), Json)
                ?? throw new InvalidOperationException("Missing private Growth response.");
        }
    }

    private static bool ValidInvitationId(string value) =>
        value.StartsWith("growth-", StringComparison.Ordinal)
        && Guid.TryParseExact(value[7..], "D", out var id)
        && id != Guid.Empty;

    public void Dispose() => client.Dispose();
}

public sealed class BrowserPlatformReferrals(
    BffRefresh sessions,
    IdentityAccountHttp identity,
    IdentityRegistrationHttp registration,
    GrowthPlatformReferralHttp growth)
{
    public async Task Handle(HttpContext context, string path, JsonElement body)
    {
        try
        {
            if (path == "/bff/platform-referrals/resolve")
            {
                var token = body.GetProperty("token").GetString()!;
                if (!Input.PlatformReferralToken(token))
                    throw new AccountRejection(400, "VALIDATION_FAILED");
                var result = await growth.Resolve(token, context.RequestAborted);
                await context.Response.WriteAsJsonAsync(new
                {
                    valid = result.Valid,
                    expiresAt = result.Valid ? result.ExpiresAt : null,
                }, context.RequestAborted);
                return;
            }

            var cookie = context.Request.Cookies[OpaqueSessionHandler.CookieName]
                ?? throw new BffError("REAUTHENTICATION_REQUIRED");
            var access = await sessions.RefreshIfDue(cookie, BffActivity.UserAction, context.RequestAborted);
            var person = await identity.Me(access.AccessToken, access.SessionId, context.RequestAborted);
            if (await sessions.ResolveBrowserSession(cookie, cancellation: context.RequestAborted) is null)
                throw new BffError("REAUTHENTICATION_REQUIRED");

            if (path == "/bff/platform-referrals/issue")
            {
                var result = await growth.Issue(person.PersonId, context.RequestAborted);
                await context.Response.WriteAsJsonAsync(result, context.RequestAborted);
                return;
            }
            if (path == "/bff/platform-referrals/accept")
            {
                var status = await registration.AcceptPlatformReferral(
                    access.AccessToken, access.SessionId, body.GetProperty("token").GetString()!,
                    identity, context.RequestAborted);
                await context.Response.WriteAsJsonAsync(new { status }, context.RequestAborted);
                return;
            }
            if (path == "/bff/platform-referrals/revoke")
            {
                await growth.Revoke(body.GetProperty("invitationId").GetString()!,
                    person.PersonId, context.RequestAborted);
                context.Response.StatusCode = StatusCodes.Status204NoContent;
            }
        }
        catch (BffError error)
        {
            if (error.Code == "REAUTHENTICATION_REQUIRED")
            {
                BrowserGuard.ClearCookies(context);
                await BrowserGuard.Error(context, 401, error.Code);
            }
            else await BrowserGuard.Error(context, 503, "BFF_UNAVAILABLE", error.RetryAfterSeconds ?? 60);
        }
        catch (AccountRejection error)
        {
            await BrowserGuard.Error(context, error.Status, error.Code, error.Retry ?? 60);
        }
    }
}

public sealed record PlatformReferralIssued(
    string Status, string InvitationId, string Token, DateTimeOffset ExpiresAt);
public sealed record PlatformReferralResolution(bool Valid, DateTimeOffset? ExpiresAt);
public sealed record PlatformReferralRevoked(string Status);
