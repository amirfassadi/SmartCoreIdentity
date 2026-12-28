using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SmartCore.Identity;

namespace SmartCore.Identity.Bff.Host;

public sealed record FinanceResponse(int StatusCode, JsonElement Body);

public sealed class FinanceHttp : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly string[] ConflictCodes = {
        "IDEMPOTENCY_CONFLICT", "OBLIGATION_ALREADY_RECORDED", "OBLIGATION_OVER_CORRECTION",
        "OBLIGATION_ALREADY_SETTLED", "NON_WHOLE_TOMAN_AMOUNT", "PAYMENT_ALREADY_RECORDED",
        "PAYMENT_ALREADY_DECIDED", "ALLOCATION_EXCEEDS_PAYMENT", "ALLOCATION_EXCEEDS_OBLIGATION",
        "ALLOCATION_INVALID", "ALLOCATION_MISMATCH", "PURCHASE_PAYMENT_SOURCE_MISMATCH",
        "PURCHASE_PAYMENT_PARTY_MISMATCH"
    };
    private readonly HttpClient? client;
    private readonly byte[]? serviceKey;
    private readonly IdentityAccountHttp identity;

    public FinanceHttp(HostConfiguration configuration, IdentityAccountHttp identity)
    {
        this.identity = identity;
        if (!configuration.FinanceEnabled) return;
        if (configuration.FinanceOrigin is null || configuration.FinanceServiceKey is null)
            throw new InvalidOperationException("Private Finance configuration is incomplete.");
        serviceKey = configuration.FinanceServiceKey;
        client = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(2)
        })
        {
            BaseAddress = configuration.FinanceOrigin,
            Timeout = TimeSpan.FromSeconds(20)
        };
    }

    public Task<FinanceResponse> RecordObligation(Guid businessId, JsonElement input, string idempotencyKey,
        string accessToken, Guid identitySession, CancellationToken cancellation)
        => Post($"/v1/businesses/{businessId:D}/finance/obligations", StripBusinessId(input),
            idempotencyKey, accessToken, identitySession, cancellation);

    public Task<FinanceResponse> ListObligations(Guid businessId, string? partyType, string? partyId,
        string accessToken, Guid identitySession, CancellationToken cancellation)
        => Get($"/v1/businesses/{businessId:D}/finance/obligations{PartyQuery(partyType, partyId)}",
            accessToken, identitySession, cancellation);

    public Task<FinanceResponse> RecordPayment(Guid businessId, JsonElement input, string idempotencyKey,
        string accessToken, Guid identitySession, CancellationToken cancellation)
        => Post($"/v1/businesses/{businessId:D}/finance/payments", StripBusinessId(input),
            idempotencyKey, accessToken, identitySession, cancellation);

    public Task<FinanceResponse> ConfirmPayment(Guid businessId, Guid paymentId, JsonElement input,
        string idempotencyKey, string accessToken, Guid identitySession, CancellationToken cancellation)
        => Post($"/v1/businesses/{businessId:D}/finance/payments/{paymentId:D}/confirmations",
            DecisionBody(input), idempotencyKey, accessToken, identitySession, cancellation);

    public Task<FinanceResponse> RejectPayment(Guid businessId, Guid paymentId, JsonElement input,
        string idempotencyKey, string accessToken, Guid identitySession, CancellationToken cancellation)
        => Post($"/v1/businesses/{businessId:D}/finance/payments/{paymentId:D}/rejections",
            DecisionBody(input), idempotencyKey, accessToken, identitySession, cancellation);

    public Task<FinanceResponse> GetPayment(Guid businessId, Guid paymentId,
        string accessToken, Guid identitySession, CancellationToken cancellation)
        => Get($"/v1/businesses/{businessId:D}/finance/payments/{paymentId:D}",
            accessToken, identitySession, cancellation);

    public Task<FinanceResponse> ListPayments(Guid businessId, string? partyType, string? partyId,
        string accessToken, Guid identitySession, CancellationToken cancellation)
        => Get($"/v1/businesses/{businessId:D}/finance/payments{PartyQuery(partyType, partyId)}",
            accessToken, identitySession, cancellation);

    public Task<FinanceResponse> GetPartyBalance(Guid businessId, string partyType, Guid partyId,
        string currency, string accessToken, Guid identitySession, CancellationToken cancellation)
        => Get($"/v1/businesses/{businessId:D}/finance/parties/{partyType}/{partyId:D}/balance?currency={currency}",
            accessToken, identitySession, cancellation);

    public Task<FinanceResponse> ListPartyLedger(Guid businessId, string partyType, Guid partyId, int limit,
        string accessToken, Guid identitySession, CancellationToken cancellation)
        => Get($"/v1/businesses/{businessId:D}/finance/parties/{partyType}/{partyId:D}/ledger?limit={limit}",
            accessToken, identitySession, cancellation);

    private static string PartyQuery(string? partyType, string? partyId)
        => partyType is null && partyId is null ? "" : $"?partyType={partyType}&partyId={partyId}";

    private static JsonElement StripBusinessId(JsonElement input)
    {
        var body = JsonNode.Parse(input.GetRawText())?.AsObject()
            ?? throw new BusinessReadRejection(400, "INVALID_REQUEST");
        body.Remove("businessId");
        return JsonSerializer.SerializeToElement(body, Json);
    }

    private static JsonElement DecisionBody(JsonElement input)
    {
        var body = JsonNode.Parse(input.GetRawText())?.AsObject()
            ?? throw new BusinessReadRejection(400, "INVALID_REQUEST");
        body.Remove("businessId");
        body.Remove("paymentId");
        return JsonSerializer.SerializeToElement(body, Json);
    }

    private Task<FinanceResponse> Post(string path, JsonElement body, string idempotencyKey,
        string accessToken, Guid identitySession, CancellationToken cancellation)
        => Send(HttpMethod.Post, path, JsonSerializer.SerializeToUtf8Bytes(body, Json),
            idempotencyKey, accessToken, identitySession, cancellation);

    private Task<FinanceResponse> Get(string path, string accessToken, Guid identitySession,
        CancellationToken cancellation)
        => Send(HttpMethod.Get, path, Array.Empty<byte>(), null, accessToken, identitySession, cancellation);

    private async Task<FinanceResponse> Send(HttpMethod method, string path, byte[] body,
        string? idempotencyKey, string accessToken, Guid identitySession, CancellationToken cancellation)
    {
        if (client is null || serviceKey is null)
            throw new BusinessReadRejection(503, "FINANCE_UNAVAILABLE");
        var isPost = method == HttpMethod.Post;
        if (accessToken.Length is < 1 or > 4096 || identitySession == Guid.Empty
            || isPost && !System.Text.RegularExpressions.Regex.IsMatch(
                idempotencyKey ?? "", @"\A[A-Za-z0-9._~-]{16,128}\z")
            || !isPost && idempotencyKey is not null)
            throw new BusinessReadRejection(400, "INVALID_REQUEST");

        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        var nonce = Base64Url(RandomNumberGenerator.GetBytes(24));
        var subject = identity.AdmissionSubject(identitySession);
        var message = new List<string> { method.Method, path, timestamp, nonce, accessToken, subject };
        if (isPost)
        {
            message.Add(idempotencyKey!);
            message.Add(Convert.ToHexString(SHA256.HashData(body)).ToLowerInvariant());
        }
        var signature = Base64Url(HMACSHA256.HashData(serviceKey, Encoding.UTF8.GetBytes(string.Join('\n', message))));
        using var request = new HttpRequestMessage(method, path);
        if (isPost)
        {
            request.Content = new ByteArrayContent(body);
            request.Content.Headers.ContentType = new("application/json");
            request.Headers.Add("Idempotency-Key", idempotencyKey!);
        }
        request.Headers.Add("X-SmartCore-Finance-Timestamp", timestamp);
        request.Headers.Add("X-SmartCore-Finance-Nonce", nonce);
        request.Headers.Add("X-SmartCore-Finance-Signature", signature);
        request.Headers.Add("X-SmartCore-Access-Token", accessToken);
        request.Headers.Add("X-SmartCore-Admission-Subject", subject);

        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation);
        var responseBody = await ReadBounded(response, cancellation);
        if (response.Content.Headers.ContentType?.MediaType != "application/json")
            throw new BusinessReadRejection(503, "FINANCE_UNAVAILABLE");
        JsonElement result;
        try { result = JsonDocument.Parse(responseBody).RootElement.Clone(); }
        catch (JsonException) { throw new BusinessReadRejection(503, "FINANCE_UNAVAILABLE"); }
        if (response.StatusCode is HttpStatusCode.OK or HttpStatusCode.Created)
            return new FinanceResponse((int)response.StatusCode, result);
        throw Failure(response.StatusCode, result);
    }

    private static BusinessReadRejection Failure(HttpStatusCode status, JsonElement body)
    {
        var code = body.TryGetProperty("error", out var envelope)
            && envelope.TryGetProperty("code", out var value)
            && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        var messageCode = body.TryGetProperty("error", out var inner)
            && inner.TryGetProperty("fieldViolations", out var violations)
            && violations.ValueKind == JsonValueKind.Array && violations.GetArrayLength() > 0
            && violations[0].TryGetProperty("code", out var violationCode)
            && violationCode.ValueKind == JsonValueKind.String ? violationCode.GetString() : null;
        if (status == HttpStatusCode.Unauthorized)
            return new BusinessReadRejection(401, "UNAUTHORIZED");
        if (status == HttpStatusCode.Forbidden)
            return new BusinessReadRejection(403, "FORBIDDEN");
        if (status == HttpStatusCode.NotFound)
            return new BusinessReadRejection(404, "NOT_FOUND");
        if (status == HttpStatusCode.BadRequest)
            return new BusinessReadRejection(400, SafeCode(messageCode ?? code, "INVALID_REQUEST"));
        if (status == HttpStatusCode.Conflict)
            return new BusinessReadRejection(409, code is not null && ConflictCodes.Contains(code) ? code : "CONFLICT");
        return new BusinessReadRejection(503, "FINANCE_UNAVAILABLE");
    }

    private static string SafeCode(string? code, string fallback)
        => code is not null && System.Text.RegularExpressions.Regex.IsMatch(code, @"\A[A-Z0-9_]{1,64}\z")
            ? code : fallback;

    private static async Task<byte[]> ReadBounded(HttpResponseMessage response, CancellationToken cancellation)
    {
        if (response.Content.Headers.ContentLength is > 65536)
            throw new BusinessReadRejection(503, "FINANCE_UNAVAILABLE");
        await using var stream = await response.Content.ReadAsStreamAsync(cancellation);
        using var output = new MemoryStream();
        var buffer = new byte[4096];
        while (true)
        {
            var read = await stream.ReadAsync(buffer, cancellation);
            if (read == 0) return output.ToArray();
            if (output.Length + read > 65536)
                throw new BusinessReadRejection(503, "FINANCE_UNAVAILABLE");
            output.Write(buffer, 0, read);
        }
    }

    private static string Base64Url(byte[] value)
        => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public void Dispose()
    {
        client?.Dispose();
        if (serviceKey is not null) CryptographicOperations.ZeroMemory(serviceKey);
    }
}
