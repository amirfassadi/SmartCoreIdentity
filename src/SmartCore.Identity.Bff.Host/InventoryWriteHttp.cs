using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SmartCore.Identity;

namespace SmartCore.Identity.Bff.Host;

public sealed record InventoryWriteResponse(int StatusCode, JsonElement Body);

public sealed class InventoryWriteHttp : IDisposable
{
    private readonly HttpClient? client;
    private readonly byte[]? serviceKey;
    private readonly IdentityAccountHttp identity;

    public InventoryWriteHttp(HostConfiguration configuration, IdentityAccountHttp identity)
    {
        this.identity = identity;
        if (!configuration.InventoryWriteEnabled) return;
        if (configuration.InventoryOrigin is null || configuration.InventoryServiceKey is null)
            throw new InvalidOperationException("Private Inventory write configuration is incomplete.");
        serviceKey = configuration.InventoryServiceKey;
        client = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(2)
        })
        {
            BaseAddress = configuration.InventoryOrigin,
            Timeout = TimeSpan.FromSeconds(20)
        };
    }

    public Task<InventoryWriteResponse> RegisterItem(Guid businessId, JsonElement item,
        string idempotencyKey, string accessToken, Guid identitySession, CancellationToken cancellation)
        => Send($"/v1/businesses/{businessId:D}/inventory/items", item, idempotencyKey,
            accessToken, identitySession, cancellation);

    public Task<InventoryWriteResponse> RecordEvent(Guid businessId, Guid itemId, JsonElement itemEvent,
        string idempotencyKey, string accessToken, Guid identitySession, CancellationToken cancellation)
        => Send($"/v1/businesses/{businessId:D}/inventory/items/{itemId:D}/events", itemEvent,
            idempotencyKey, accessToken, identitySession, cancellation);

    public Task<InventoryWriteResponse> RecordPurchaseReceipt(Guid businessId, Guid itemId, JsonElement input,
        string idempotencyKey, string accessToken, Guid identitySession, CancellationToken cancellation)
    {
        var body = JsonNode.Parse(input.GetRawText())?.AsObject()
            ?? throw new BusinessReadRejection(400, "INVALID_REQUEST");
        body.Remove("businessId");
        body.Remove("itemId");
        return Send($"/v1/businesses/{businessId:D}/inventory/items/{itemId:D}/purchase-receipts",
            JsonSerializer.SerializeToElement(body), idempotencyKey, accessToken, identitySession, cancellation);
    }

    private async Task<InventoryWriteResponse> Send(string path, JsonElement body, string idempotencyKey,
        string accessToken, Guid identitySession, CancellationToken cancellation)
    {
        if (client is null || serviceKey is null)
            throw new BusinessReadRejection(503, "INVENTORY_UNAVAILABLE");
        if (accessToken.Length is < 1 or > 4096 || identitySession == Guid.Empty
            || !System.Text.RegularExpressions.Regex.IsMatch(idempotencyKey ?? "",
                @"\A[A-Za-z0-9._~-]{16,128}\z"))
            throw new BusinessReadRejection(400, "INVALID_REQUEST");

        var bytes = JsonSerializer.SerializeToUtf8Bytes(body);
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        var nonce = Base64Url(RandomNumberGenerator.GetBytes(24));
        var subject = identity.AdmissionSubject(identitySession);
        var bodyDigest = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        var message = string.Join('\n', "POST", path, timestamp, nonce, accessToken, subject,
            idempotencyKey, bodyDigest);
        var signature = Base64Url(HMACSHA256.HashData(serviceKey, Encoding.UTF8.GetBytes(message)));
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new ByteArrayContent(bytes)
        };
        request.Content.Headers.ContentType = new("application/json");
        request.Headers.Add("X-SmartCore-Inventory-Timestamp", timestamp);
        request.Headers.Add("X-SmartCore-Inventory-Nonce", nonce);
        request.Headers.Add("X-SmartCore-Inventory-Signature", signature);
        request.Headers.Add("X-SmartCore-Access-Token", accessToken);
        request.Headers.Add("X-SmartCore-Admission-Subject", subject);
        request.Headers.Add("Idempotency-Key", idempotencyKey);

        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation);
        var responseBytes = await ReadBounded(response, cancellation);
        JsonElement result;
        try { result = JsonDocument.Parse(responseBytes).RootElement.Clone(); }
        catch (JsonException) { throw new BusinessReadRejection(503, "INVENTORY_UNAVAILABLE"); }
        if (response.Content.Headers.ContentType?.MediaType != "application/json")
            throw new BusinessReadRejection(503, "INVENTORY_UNAVAILABLE");
        if (response.StatusCode is HttpStatusCode.OK or HttpStatusCode.Created)
            return new InventoryWriteResponse((int)response.StatusCode, result);
        throw WriteFailure(response.StatusCode, result);
    }

    private static BusinessReadRejection WriteFailure(HttpStatusCode status, JsonElement body)
    {
        var code = body.TryGetProperty("error", out var envelope)
            && envelope.TryGetProperty("code", out var value)
            && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        if (status == HttpStatusCode.Unauthorized && code == "UNAUTHORIZED")
            return new BusinessReadRejection(401, "UNAUTHORIZED");
        if (status == HttpStatusCode.Forbidden)
            return new BusinessReadRejection(403, "FORBIDDEN");
        if (status == HttpStatusCode.NotFound)
            return new BusinessReadRejection(404, "NOT_FOUND");
        if (status == HttpStatusCode.BadRequest)
            return new BusinessReadRejection(400, "INVALID_REQUEST");
        if (status == HttpStatusCode.Conflict)
            return new BusinessReadRejection(409, code is "IDEMPOTENCY_CONFLICT"
                or "ITEM_REFERENCE_MISMATCH" or "CONFLICT" ? code : "CONFLICT");
        return new BusinessReadRejection(503, "INVENTORY_UNAVAILABLE");
    }

    private static async Task<byte[]> ReadBounded(HttpResponseMessage response, CancellationToken cancellation)
    {
        if (response.Content.Headers.ContentLength is > 65536)
            throw new BusinessReadRejection(503, "INVENTORY_UNAVAILABLE");
        await using var stream = await response.Content.ReadAsStreamAsync(cancellation);
        using var output = new MemoryStream();
        var buffer = new byte[4096];
        while (true)
        {
            var read = await stream.ReadAsync(buffer, cancellation);
            if (read == 0) return output.ToArray();
            if (output.Length + read > 65536)
                throw new BusinessReadRejection(503, "INVENTORY_UNAVAILABLE");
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
