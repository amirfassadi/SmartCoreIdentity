using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Npgsql;

namespace SmartCore.Identity;

public static class GrowthAttributionOutbox
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static async Task<bool> EnqueuePlatformReferralAcceptance(
        NpgsqlConnection connection,
        Guid registrationId,
        Guid personId,
        Guid platformId,
        byte[] tokenDigest,
        string token,
        Secrets secrets,
        DateTimeOffset acceptedAt)
    {
        if (registrationId == Guid.Empty || personId == Guid.Empty || platformId == Guid.Empty
            || tokenDigest.Length != 32 || !Input.PlatformReferralToken(token)
            || !Secrets.Equal(tokenDigest, SHA256.HashData(Encoding.UTF8.GetBytes(token))))
            throw new InvalidOperationException("Growth referral acceptance evidence is invalid.");

        var eventId = Guid.NewGuid();
        var inserted = await connection.One(
            """
            INSERT INTO identity_growth_referral_outbox
                (event_id, registration_id, person_id, platform_id, token_digest,
                 sealed_token, accepted_at)
            VALUES (@eventId,@registration,@person,@platform,@digest,@token,@acceptedAt)
            ON CONFLICT (person_id, token_digest) DO NOTHING
            RETURNING event_id
            """,
            ("eventId", eventId),
            ("registration", registrationId),
            ("person", personId),
            ("platform", platformId),
            ("digest", tokenDigest),
            ("token", secrets.Seal(token, "growth-platform-referral:" + eventId)),
            ("acceptedAt", acceptedAt));
        return inserted is not null;
    }

    public static async Task<bool> EnqueueAuthenticatedPlatformReferralAcceptance(
        Database db,
        Secrets secrets,
        TimeProvider clock,
        Guid platformId,
        Guid personId,
        string token)
    {
        if (platformId == Guid.Empty || personId == Guid.Empty || !Input.PlatformReferralToken(token))
            throw new ApiError(400, "VALIDATION_FAILED");

        await using var connection = await db.Source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var registration = await connection.One(
            "SELECT id,status FROM registrations WHERE person_id=@person FOR KEY SHARE",
            ("person", personId));
        if (registration is null || registration.Get<string>("status") != "Ready")
            throw new ApiError(409, "REFERRAL_ACCEPTANCE_UNAVAILABLE");
        var inserted = await EnqueuePlatformReferralAcceptance(
            connection,
            registration.Get<Guid>("id"),
            personId,
            platformId,
            SHA256.HashData(Encoding.UTF8.GetBytes(token)),
            token,
            secrets,
            Timestamps.Now(clock));
        await transaction.CommitAsync();
        return inserted;
    }

    public static async Task EnqueuePersonRegistered(
        NpgsqlConnection connection,
        Guid eventId,
        Guid platformId,
        Guid personId,
        DateTimeOffset occurredAt)
    {
        var sourceEventId = eventId.ToString("D");
        var payload = JsonSerializer.Serialize(new
        {
            schemaVersion = 2,
            sourceSystem = "IDENTITY",
            sourceEventId,
            eventType = "PERSON_REGISTERED",
            contextType = "PLATFORM_PERSON_ACQUISITION",
            subjectType = "PERSON",
            subjectId = personId,
            targetPlatformId = platformId,
            targetBusinessId = (Guid?)null,
            sourceInvitationId = (string?)null,
            sourceInvitationSystem = (string?)null,
            invitationPurpose = (string?)null,
            referrer = (object?)null,
            senderActorId = (Guid?)null,
            sponsorBusinessId = (Guid?)null,
            acquisitionMode = (string?)null,
            relationshipStatus = (string?)null,
            occurredAt,
            expiresAt = (DateTimeOffset?)null,
            evidence = new
            {
                source = "IDENTITY_REGISTRATION_EVENT",
                reference = $"registration:{sourceEventId}",
            },
            correction = (object?)null,
        }, JsonOptions);

        await connection.Execute(
            """
            INSERT INTO identity_growth_attribution_outbox(event_id, payload)
            VALUES(@eventId, CAST(@payload AS jsonb))
            """,
            ("eventId", eventId), ("payload", payload));
    }
}

public sealed class IdentityGrowthAttributionDelivery : IDisposable
{
    private const string EventPath = "/internal/v1/referral-events";
    private const string PlatformReferralPath = "/internal/v1/platform-referrals/accept";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly Database db;
    private readonly HttpClient http;
    private readonly Uri endpoint;
    private readonly byte[] key;
    private readonly Guid platformId;
    private readonly Secrets secrets;

    public IdentityGrowthAttributionDelivery(
        Database db,
        HttpClient http,
        Uri origin,
        byte[] key,
        Guid platformId,
        Secrets secrets)
    {
        if (key.Length != 32 || platformId == Guid.Empty
            || origin.UserInfo.Length != 0 || origin.Query.Length != 0 || origin.Fragment.Length != 0
            || origin.AbsolutePath != "/"
            || !(origin.Scheme == Uri.UriSchemeHttps
                || origin.Scheme == Uri.UriSchemeHttp && IsLoopback(origin.Host)))
        {
            throw new InvalidOperationException("Private Growth delivery configuration is invalid.");
        }
        this.db = db;
        this.http = http;
        this.endpoint = new Uri(origin, EventPath);
        this.key = key.ToArray();
        this.platformId = platformId;
        this.secrets = secrets;
    }

    public async Task<int> Tick(CancellationToken cancellationToken = default)
    {
        var delivered = await DeliverPlatformReferralAcceptances(cancellationToken);
        var claimed = await Claim(cancellationToken);
        foreach (var item in claimed)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var body = Encoding.UTF8.GetBytes(item.Payload);
            using (var document = JsonDocument.Parse(item.Payload))
            {
                if (document.RootElement.GetProperty("sourceSystem").GetString() != "IDENTITY"
                    || document.RootElement.GetProperty("targetPlatformId").GetGuid() != platformId)
                {
                    await MarkFailure(item.Id, retryable: false, statusCode: 400);
                    continue;
                }
            }
            HttpResponseMessage response;
            try
            {
                response = await SendSigned(EventPath, body, cancellationToken);
            }
            catch (Exception error) when (!cancellationToken.IsCancellationRequested
                && error is HttpRequestException or TaskCanceledException)
            {
                await MarkFailure(item.Id, retryable: true, statusCode: null);
                continue;
            }

            using (response)
            {
                var status = (int)response.StatusCode;
                if (status is >= 200 and < 300)
                {
                    await MarkDelivered(item.Id);
                    delivered++;
                }
                else
                {
                    var retryable = status is 408 or 425 or 429 || status >= 500;
                    await MarkFailure(item.Id, retryable, status);
                }
            }
        }
        return delivered;
    }

    private async Task<int> DeliverPlatformReferralAcceptances(CancellationToken cancellationToken)
    {
        var claimed = await ClaimPlatformReferrals(cancellationToken);
        var delivered = 0;
        foreach (var item in claimed)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var token = secrets.Open(item.SealedToken, "growth-platform-referral:" + item.Id);
                var digest = SHA256.HashData(Encoding.UTF8.GetBytes(token));
                if (!Input.PlatformReferralToken(token) || !Secrets.Equal(digest, item.TokenDigest))
                {
                    await MarkPlatformReferralFailure(item.Id, retryable: false, statusCode: 400);
                    continue;
                }
                var body = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    sourceSystem = "IDENTITY",
                    sourceEventId = item.Id,
                    targetPlatformId = item.PlatformId,
                    personId = item.PersonId,
                    acceptedAt = item.AcceptedAt,
                    token,
                }, JsonOptions);
                using var response = await SendSigned(PlatformReferralPath, body, cancellationToken);
                var status = (int)response.StatusCode;
                if (status is >= 200 and < 300)
                {
                    await MarkPlatformReferralDelivered(item.Id);
                    delivered++;
                }
                else
                {
                    await MarkPlatformReferralFailure(
                        item.Id, status is 408 or 425 or 429 || status >= 500, status);
                }
            }
            catch (Exception error) when (!cancellationToken.IsCancellationRequested
                && error is HttpRequestException or TaskCanceledException)
            {
                await MarkPlatformReferralFailure(item.Id, retryable: true, statusCode: null);
            }
            catch (System.Security.Cryptography.CryptographicException)
            {
                await MarkPlatformReferralFailure(item.Id, retryable: false, statusCode: 400);
            }
        }
        return delivered;
    }

    private async Task<HttpResponseMessage> SendSigned(
        string path,
        byte[] body,
        CancellationToken cancellationToken)
    {
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            .ToString(System.Globalization.CultureInfo.InvariantCulture);
        var nonce = Base64Url(RandomNumberGenerator.GetBytes(32));
        var digest = Convert.ToHexString(SHA256.HashData(body)).ToLowerInvariant();
        var canonical = string.Join('\n', "POST", path, "identity", timestamp, nonce, digest);
        var signature = Convert.ToHexString(
            HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(endpoint, path))
        {
            Content = new ByteArrayContent(body),
        };
        request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        request.Headers.Add("X-SmartCore-Source-Id", "identity");
        request.Headers.Add("X-SmartCore-Timestamp", timestamp);
        request.Headers.Add("X-SmartCore-Nonce", nonce);
        request.Headers.Add("X-SmartCore-Signature", signature);
        return await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
    }

    private async Task<List<(Guid Id, Guid PlatformId, Guid PersonId, DateTimeOffset AcceptedAt,
        byte[] TokenDigest, byte[] SealedToken)>> ClaimPlatformReferrals(CancellationToken cancellationToken)
    {
        await using var connection = await db.Source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var rows = await connection.Rows(
            """
            WITH picked AS (
                SELECT outbox.event_id
                FROM identity_growth_referral_outbox outbox
                JOIN registrations registration ON registration.id = outbox.registration_id
                WHERE outbox.delivered_at IS NULL AND NOT outbox.recovery_needed
                  AND outbox.sealed_token IS NOT NULL
                  AND registration.status = 'Ready'
                  AND outbox.next_attempt_at <= clock_timestamp()
                  AND (outbox.lease_until IS NULL OR outbox.lease_until <= clock_timestamp())
                ORDER BY outbox.next_attempt_at, outbox.event_id
                LIMIT 10
                FOR UPDATE OF outbox SKIP LOCKED
            )
            UPDATE identity_growth_referral_outbox outbox
            SET attempts = attempts + 1,
                lease_until = clock_timestamp() + interval '30 seconds'
            FROM picked
            WHERE outbox.event_id = picked.event_id
            RETURNING outbox.event_id, outbox.platform_id, outbox.person_id, outbox.accepted_at,
                outbox.token_digest, outbox.sealed_token
            """);
        await transaction.CommitAsync(cancellationToken);
        return rows.Select(row => (
            row.Get<Guid>("event_id"),
            row.Get<Guid>("platform_id"),
            row.Get<Guid>("person_id"),
            row.Time("accepted_at"),
            row.Get<byte[]>("token_digest"),
            row.Get<byte[]>("sealed_token"))).ToList();
    }

    private async Task MarkPlatformReferralDelivered(Guid eventId)
    {
        await using var connection = await db.Source.OpenConnectionAsync();
        await connection.Execute(
            """
            UPDATE identity_growth_referral_outbox
            SET delivered_at = clock_timestamp(), lease_until = NULL, last_error = NULL, sealed_token = NULL
            WHERE event_id = @eventId AND delivered_at IS NULL
            """,
            ("eventId", eventId));
    }

    private async Task MarkPlatformReferralFailure(Guid eventId, bool retryable, int? statusCode)
    {
        var error = statusCode switch
        {
            null => "NetworkError",
            408 => "Http408",
            425 => "Http425",
            429 => "Http429",
            >= 500 => "Http5xx",
            _ => "HttpPermanent",
        };
        await using var connection = await db.Source.OpenConnectionAsync();
        await connection.Execute(
            """
            UPDATE identity_growth_referral_outbox
            SET lease_until = NULL,
                recovery_needed = @recoveryNeeded,
                last_error = @error,
                next_attempt_at = CASE WHEN @recoveryNeeded THEN next_attempt_at
                    ELSE clock_timestamp() + LEAST(300, power(2, LEAST(attempts, 8))) * interval '1 second' END
            WHERE event_id = @eventId AND delivered_at IS NULL
            """,
            ("eventId", eventId), ("recoveryNeeded", !retryable), ("error", error));
    }

    private async Task<List<(Guid Id, string Payload)>> Claim(CancellationToken cancellationToken)
    {
        await using var connection = await db.Source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var rows = await connection.Rows(
            """
            WITH picked AS (
                SELECT event_id
                FROM identity_growth_attribution_outbox
                WHERE delivered_at IS NULL AND NOT recovery_needed
                  AND next_attempt_at <= clock_timestamp()
                  AND (lease_until IS NULL OR lease_until <= clock_timestamp())
                ORDER BY next_attempt_at, event_id
                LIMIT 10
                FOR UPDATE SKIP LOCKED
            )
            UPDATE identity_growth_attribution_outbox outbox
            SET attempts = attempts + 1,
                lease_until = clock_timestamp() + interval '30 seconds'
            FROM picked
            WHERE outbox.event_id = picked.event_id
            RETURNING outbox.event_id, outbox.payload::text AS payload
            """);
        await transaction.CommitAsync(cancellationToken);
        return rows.Select(row => (row.Get<Guid>("event_id"), row.Get<string>("payload"))).ToList();
    }

    private async Task MarkDelivered(Guid eventId)
    {
        await using var connection = await db.Source.OpenConnectionAsync();
        await connection.Execute(
            """
            UPDATE identity_growth_attribution_outbox
            SET delivered_at = clock_timestamp(), lease_until = NULL, last_error = NULL
            WHERE event_id = @eventId AND delivered_at IS NULL
            """,
            ("eventId", eventId));
    }

    private async Task MarkFailure(Guid eventId, bool retryable, int? statusCode)
    {
        var error = statusCode switch
        {
            null => "NetworkError",
            408 => "Http408",
            425 => "Http425",
            429 => "Http429",
            >= 500 => "Http5xx",
            _ => "HttpPermanent",
        };
        await using var connection = await db.Source.OpenConnectionAsync();
        await connection.Execute(
            """
            UPDATE identity_growth_attribution_outbox
            SET lease_until = NULL,
                recovery_needed = @recoveryNeeded,
                last_error = @error,
                next_attempt_at = CASE WHEN @recoveryNeeded THEN next_attempt_at
                    ELSE clock_timestamp() + LEAST(300, power(2, LEAST(attempts, 8))) * interval '1 second' END
            WHERE event_id = @eventId AND delivered_at IS NULL
            """,
            ("eventId", eventId), ("recoveryNeeded", !retryable), ("error", error));
    }

    private static bool IsLoopback(string host)
    {
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)) return true;
        return IPAddress.TryParse(host, out var address) && IPAddress.IsLoopback(address);
    }

    private static string Base64Url(byte[] value) =>
        Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public void Dispose()
    {
        http.Dispose();
        CryptographicOperations.ZeroMemory(key);
    }
}

public sealed class IdentityGrowthAttributionWorker(
    IdentityGrowthAttributionDelivery delivery,
    ILogger<IdentityGrowthAttributionWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await delivery.Tick(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception error) when (error is NpgsqlException or HttpRequestException or InvalidOperationException)
            {
                logger.LogWarning("Growth attribution delivery temporarily unavailable ({ErrorType})", error.GetType().Name);
            }
            await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
        }
    }
}
