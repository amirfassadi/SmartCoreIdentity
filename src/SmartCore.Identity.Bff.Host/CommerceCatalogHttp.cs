using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SmartCore.Identity;

namespace SmartCore.Identity.Bff.Host;

public sealed record CommerceCatalogResponse(int StatusCode, JsonElement Body);

public sealed class CommerceCatalogHttp : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly HttpClient? client;
    private readonly byte[]? serviceKey;
    private readonly IdentityAccountHttp identity;

    public CommerceCatalogHttp(HostConfiguration configuration, IdentityAccountHttp identity)
    {
        this.identity = identity;
        if (!configuration.CommerceCatalogEnabled) return;
        if (configuration.CommerceCatalogOrigin is null || configuration.CommerceCatalogServiceKey is null)
            throw new InvalidOperationException("Private Commerce catalog configuration is incomplete.");
        serviceKey = configuration.CommerceCatalogServiceKey;
        client = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(2)
        })
        {
            BaseAddress = configuration.CommerceCatalogOrigin,
            Timeout = TimeSpan.FromSeconds(20)
        };
    }

    public Task<CommerceCatalogResponse> Create(Guid businessId, JsonElement item, string idempotencyKey,
        string accessToken, Guid identitySession, CancellationToken cancellation)
    {
        var path = $"/v1/businesses/{businessId:D}/catalog-items";
        var body = JsonNode.Parse(item.GetRawText())?.AsObject()
            ?? throw new BusinessReadRejection(400, "INVALID_REQUEST");
        body["requestId"] = Guid.NewGuid().ToString("D");
        return Send(HttpMethod.Post, path, JsonSerializer.SerializeToUtf8Bytes(body, Json),
            idempotencyKey, accessToken, identitySession, cancellation);
    }

    public Task<CommerceCatalogResponse> Read(Guid businessId, Guid itemId,
        string accessToken, Guid identitySession, CancellationToken cancellation)
        => Send(HttpMethod.Get, $"/v1/businesses/{businessId:D}/catalog-items/{itemId:D}",
            Array.Empty<byte>(), null, accessToken, identitySession, cancellation);



    public Task<CommerceCatalogResponse> DefinePurchaseReference(Guid businessId, JsonElement input,
        string idempotencyKey, string accessToken, Guid identitySession, CancellationToken cancellation)
    {
        var body = JsonNode.Parse(input.GetRawText())?.AsObject()
            ?? throw new BusinessReadRejection(400, "INVALID_REQUEST");
        body.Remove("businessId");
        body["requestId"] = Guid.NewGuid().ToString("D");
        return Send(HttpMethod.Post, $"/v1/businesses/{businessId:D}/purchase-references",
            JsonSerializer.SerializeToUtf8Bytes(body, Json), idempotencyKey,
            accessToken, identitySession, cancellation);
    }

    public Task<CommerceCatalogResponse> ReadCustomerPiece(Guid businessId, string code,
        string accessToken, Guid identitySession, CancellationToken cancellation)
        => Send(HttpMethod.Get, $"/v1/businesses/{businessId:D}/customer-pieces/{Uri.EscapeDataString(code)}",
            Array.Empty<byte>(), null, accessToken, identitySession, cancellation);

    public async Task<CommerceCatalogResponse> ReadPublicPiece(Guid businessId, string code,
        CancellationToken cancellation)
    {
        if (client is null) throw new BusinessReadRejection(503, "COMMERCE_UNAVAILABLE");
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"/v1/public/businesses/{businessId:D}/customer-pieces/{Uri.EscapeDataString(code)}");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation);
        var responseBody = await ReadBounded(response, cancellation);
        if (response.Content.Headers.ContentType?.MediaType != "application/json")
            throw new BusinessReadRejection(503, "COMMERCE_UNAVAILABLE");
        JsonElement result;
        try { result = JsonDocument.Parse(responseBody).RootElement.Clone(); }
        catch { throw new BusinessReadRejection(503, "COMMERCE_UNAVAILABLE"); }
        return new CommerceCatalogResponse((int)response.StatusCode, result);
    }

    public Task<CommerceCatalogResponse> ReadPurchaseReference(Guid businessId, Guid referenceId,
        string accessToken, Guid identitySession, CancellationToken cancellation)
        => Send(HttpMethod.Get, $"/v1/businesses/{businessId:D}/purchase-references/{referenceId:D}",
            Array.Empty<byte>(), null, accessToken, identitySession, cancellation);

    public Task<CommerceCatalogResponse> ReadPurchaseReferenceHistory(Guid businessId, string itemCode,
        string accessToken, Guid identitySession, CancellationToken cancellation)
        => Send(HttpMethod.Post, $"/v1/businesses/{businessId:D}/purchase-references/history",
            JsonSerializer.SerializeToUtf8Bytes(new { itemCode }, Json), null,
            accessToken, identitySession, cancellation);

    public Task<CommerceCatalogResponse> PreviewManualRate(Guid businessId, JsonElement input,
        string accessToken, Guid identitySession, CancellationToken cancellation)
        => Send(HttpMethod.Post, $"/v1/businesses/{businessId:D}/manual-rates/preview",
            SerializeManualRateInput(input), null, accessToken, identitySession, cancellation);

    public Task<CommerceCatalogResponse> PublishManualRate(Guid businessId, JsonElement input, string idempotencyKey,
        string accessToken, Guid identitySession, CancellationToken cancellation)
        => Send(HttpMethod.Post, $"/v1/businesses/{businessId:D}/manual-rates/publish",
            SerializeManualRateInput(input), idempotencyKey, accessToken, identitySession, cancellation);

    public Task<CommerceCatalogResponse> ReadCurrentManualRate(Guid businessId, JsonElement input,
        string accessToken, Guid identitySession, CancellationToken cancellation)
        => Send(HttpMethod.Post, $"/v1/businesses/{businessId:D}/manual-rates/current",
            SerializeManualRateInput(input), null, accessToken, identitySession, cancellation);

    public Task<CommerceCatalogResponse> ReadManualRateHistory(Guid businessId, JsonElement input,
        string accessToken, Guid identitySession, CancellationToken cancellation)
        => Send(HttpMethod.Post, $"/v1/businesses/{businessId:D}/manual-rates/history",
            SerializeManualRateInput(input), null, accessToken, identitySession, cancellation);

    public Task<CommerceCatalogResponse> CreatePurchaseDocument(Guid businessId, JsonElement input,
        string idempotencyKey, string accessToken, Guid identitySession, CancellationToken cancellation)
    {
        var body = JsonNode.Parse(input.GetRawText())?.AsObject()
            ?? throw new BusinessReadRejection(400, "INVALID_REQUEST");
        body.Remove("businessId");
        body["requestId"] = Guid.NewGuid().ToString("D");
        return Send(HttpMethod.Post, $"/v1/businesses/{businessId:D}/purchase-documents",
            JsonSerializer.SerializeToUtf8Bytes(body, Json), idempotencyKey,
            accessToken, identitySession, cancellation);
    }

    public Task<CommerceCatalogResponse> ListPurchaseDocuments(Guid businessId, string accessToken,
        Guid identitySession, CancellationToken cancellation)
        => Send(HttpMethod.Get, $"/v1/businesses/{businessId:D}/purchase-documents",
            Array.Empty<byte>(), null, accessToken, identitySession, cancellation);

    public Task<CommerceCatalogResponse> ReadPurchaseDocument(Guid businessId, Guid documentId,
        string accessToken, Guid identitySession, CancellationToken cancellation)
        => Send(HttpMethod.Get, $"/v1/businesses/{businessId:D}/purchase-documents/{documentId:D}",
            Array.Empty<byte>(), null, accessToken, identitySession, cancellation);

    private static byte[] SerializeManualRateInput(JsonElement input)
    {
        var body = JsonNode.Parse(input.GetRawText())?.AsObject()
            ?? throw new BusinessReadRejection(400, "INVALID_REQUEST");
        body.Remove("businessId");
        return JsonSerializer.SerializeToUtf8Bytes(body, Json);
    }

    private async Task<CommerceCatalogResponse> Send(HttpMethod method, string path, byte[] body,
        string? idempotencyKey, string accessToken, Guid identitySession, CancellationToken cancellation)
    {
        if (client is null || serviceKey is null)
            throw new BusinessReadRejection(503, "COMMERCE_UNAVAILABLE");
        var requiresIdempotency = method == HttpMethod.Post && (
            path.EndsWith("/catalog-items", StringComparison.Ordinal)
            || path.EndsWith("/purchase-references", StringComparison.Ordinal)
            || path.EndsWith("/purchase-documents", StringComparison.Ordinal)
            || path.EndsWith("/manual-rates/publish", StringComparison.Ordinal));
        if (accessToken.Length is < 1 or > 4096 || identitySession == Guid.Empty
            || requiresIdempotency && !System.Text.RegularExpressions.Regex.IsMatch(
                idempotencyKey ?? "", @"\A[A-Za-z0-9._~-]{16,128}\z")
            || !requiresIdempotency && idempotencyKey is not null)
            throw new BusinessReadRejection(400, "INVALID_REQUEST");

        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        var nonce = Base64Url(RandomNumberGenerator.GetBytes(24));
        var subject = identity.AdmissionSubject(identitySession);
        var message = new List<string> { method.Method, path, timestamp, nonce, accessToken, subject };
        if (method == HttpMethod.Post)
        {
            if (idempotencyKey is not null) message.Add(idempotencyKey);
            message.Add(Convert.ToHexString(SHA256.HashData(body)).ToLowerInvariant());
        }
        var signature = Base64Url(HMACSHA256.HashData(serviceKey, Encoding.UTF8.GetBytes(string.Join('\n', message))));
        using var request = new HttpRequestMessage(method, path);
        if (method == HttpMethod.Post)
        {
            request.Content = new ByteArrayContent(body);
            request.Content.Headers.ContentType = new("application/json");
            if (idempotencyKey is not null) request.Headers.Add("Idempotency-Key", idempotencyKey);
        }
        request.Headers.Add("X-SmartCore-Catalog-Timestamp", timestamp);
        request.Headers.Add("X-SmartCore-Catalog-Nonce", nonce);
        request.Headers.Add("X-SmartCore-Catalog-Signature", signature);
        request.Headers.Add("X-SmartCore-Access-Token", accessToken);
        request.Headers.Add("X-SmartCore-Admission-Subject", subject);

        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation);
        var responseBody = await ReadBounded(response, cancellation);
        if (response.Content.Headers.ContentType?.MediaType != "application/json")
            throw new BusinessReadRejection(503, "COMMERCE_UNAVAILABLE");
        JsonElement result;
        try { result = JsonDocument.Parse(responseBody).RootElement.Clone(); }
        catch (JsonException) { throw new BusinessReadRejection(503, "COMMERCE_UNAVAILABLE"); }
        if (response.StatusCode is HttpStatusCode.OK or HttpStatusCode.Created)
            return new CommerceCatalogResponse((int)response.StatusCode, result);
        throw Failure(response.StatusCode, result);
    }

    private static BusinessReadRejection Failure(HttpStatusCode status, JsonElement body)
    {
        var code = body.TryGetProperty("error", out var envelope)
            && envelope.TryGetProperty("code", out var value)
            && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        if (status == HttpStatusCode.Unauthorized)
            return new BusinessReadRejection(401, "UNAUTHORIZED");
        if (status == HttpStatusCode.Forbidden)
            return new BusinessReadRejection(403, "FORBIDDEN");
        if (status == HttpStatusCode.NotFound)
            return new BusinessReadRejection(404, "NOT_FOUND");
        if (status == HttpStatusCode.BadRequest)
            return new BusinessReadRejection(400, SafeCode(code, "INVALID_REQUEST"));
        if (status == HttpStatusCode.Conflict)
            return new BusinessReadRejection(409, code is "IDEMPOTENCY_CONFLICT" or "ITEM_CODE_CONFLICT"
                or "REFERENCE_CODE_CONFLICT" or "REFERENCE_CONFLICT" or "REQUEST_REFERENCE_CONFLICT"
                ? code : "CONFLICT");
        return new BusinessReadRejection(503, "COMMERCE_UNAVAILABLE");
    }

    private static string SafeCode(string? code, string fallback)
        => code is not null && System.Text.RegularExpressions.Regex.IsMatch(code, @"\A[A-Z0-9_]{1,64}\z")
            ? code : fallback;

    private static async Task<byte[]> ReadBounded(HttpResponseMessage response, CancellationToken cancellation)
    {
        if (response.Content.Headers.ContentLength is > 65536)
            throw new BusinessReadRejection(503, "COMMERCE_UNAVAILABLE");
        await using var stream = await response.Content.ReadAsStreamAsync(cancellation);
        using var output = new MemoryStream();
        var buffer = new byte[4096];
        while (true)
        {
            var read = await stream.ReadAsync(buffer, cancellation);
            if (read == 0) return output.ToArray();
            if (output.Length + read > 65536)
                throw new BusinessReadRejection(503, "COMMERCE_UNAVAILABLE");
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
