using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SmartCore.Identity.Bff.Host;

public sealed record BusinessMembership(Guid PersonId);
public sealed record BusinessReadView(Guid Id, string Status, string DefaultLocale,
    string[] SupportedLocales, string DisplayName, BusinessMembership Membership,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? OrganizationId,
    string[] Capabilities);
public sealed record BusinessReadResponse(BusinessReadView Business);
public sealed record BusinessListResponse(BusinessReadView[] Businesses);
public sealed record BusinessCapabilityDefinition(string Key, string[] Dependencies);
public sealed record BusinessCapabilityCatalog(BusinessCapabilityDefinition[] Capabilities);
public sealed record BusinessCapabilityConfigurationResult(Guid BusinessId, string[] Capabilities);
public sealed record BusinessCreationResult(Guid BusinessId, bool Replayed);
public sealed record BusinessInvitationAccepted(string Status, bool Idempotent, Guid BusinessId);
public sealed record BusinessInvitationIssued(Guid InvitationId, string Token, DateTimeOffset ExpiresAt);
public sealed record BusinessInvitationRevoked(string Status, Guid InvitationId);
public sealed record BusinessCustomerInvitationPermission(string Status, bool Idempotent);
public sealed record BusinessCustomerIntroducerApproved(string Status, bool Idempotent);
public sealed record BusinessCustomerIntroducerRejected(string Status, bool Idempotent);
public sealed record BusinessIntroducedCustomer(
    Guid PersonId, string DisplayName, string? VerifiedMobile, string RelationshipStatus,
    bool? InvitationPermissionEnabled);
public sealed record BusinessCustomerIntroductions(
    Guid[] CustomerPersonIds, BusinessIntroducedCustomer[] Customers,
    bool? CanManageInvitationPermissions);
public sealed record BusinessCustomerRelationshipStatus(string Status);

public sealed class BusinessReadRejection(int status, string code) : Exception(code)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
}

public sealed class BusinessReadHttp : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 8
    };

    private readonly HttpClient? client;
    private readonly byte[]? serviceKey;
    private readonly IdentityAccountHttp identity;

    public BusinessReadHttp(HostConfiguration configuration, IdentityAccountHttp identity)
    {
        this.identity = identity;
        if (!configuration.BusinessReadEnabled) return;
        if (configuration.BusinessOrigin is null || configuration.BusinessServiceKey is null)
            throw new InvalidOperationException("Private Business read configuration is incomplete.");
        serviceKey = configuration.BusinessServiceKey;
        client = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(2)
        })
        {
            BaseAddress = configuration.BusinessOrigin,
            Timeout = TimeSpan.FromSeconds(20)
        };
    }

    public async Task<BusinessReadResponse> Get(Guid businessId, string accessToken, Guid identitySession,
        CancellationToken cancellation)
    {
        if (client is null || serviceKey is null)
            throw new BusinessReadRejection(503, "BUSINESS_UNAVAILABLE");
        if (businessId == Guid.Empty || accessToken.Length is < 1 or > 4096)
            throw new BusinessReadRejection(400, "INVALID_REQUEST");

        var path = $"/v1/businesses/{businessId:D}";
        using var response = await Send(path, accessToken, identitySession, cancellation);
        var bytes = await ReadBounded(response, cancellation);
        if (response.StatusCode != HttpStatusCode.OK)
            throw ReadFailure(response, bytes);
        if (response.Content.Headers.ContentType?.MediaType != "application/json")
            throw new BusinessReadRejection(503, "BUSINESS_UNAVAILABLE");

        BusinessReadResponse? result;
        try { result = JsonSerializer.Deserialize<BusinessReadResponse>(bytes, Json); }
        catch (JsonException) { throw new BusinessReadRejection(503, "BUSINESS_UNAVAILABLE"); }
        if (result?.Business is not { Status: "Active" } business || business.Id != businessId
            || !Valid(business))
            throw new BusinessReadRejection(503, "BUSINESS_UNAVAILABLE");
        return result;
    }

    public async Task<BusinessListResponse> List(string accessToken, Guid identitySession, CancellationToken cancellation)
    {
        if (client is null || serviceKey is null)
            throw new BusinessReadRejection(503, "BUSINESS_UNAVAILABLE");
        if (accessToken.Length is < 1 or > 4096)
            throw new BusinessReadRejection(400, "INVALID_REQUEST");

        using var response = await Send("/v1/businesses", accessToken, identitySession, cancellation);
        var bytes = await ReadBounded(response, cancellation);
        if (response.StatusCode != HttpStatusCode.OK)
            throw ReadFailure(response, bytes);
        if (response.Content.Headers.ContentType?.MediaType != "application/json")
            throw new BusinessReadRejection(503, "BUSINESS_UNAVAILABLE");

        BusinessListResponse? result;
        try { result = JsonSerializer.Deserialize<BusinessListResponse>(bytes, Json); }
        catch (JsonException) { throw new BusinessReadRejection(503, "BUSINESS_UNAVAILABLE"); }
        if (result?.Businesses is not { Length: <= 500 } businesses
            || businesses.Any(business => business.Status != "Active" || !Valid(business))
            || businesses.Select(business => business.Id).Distinct().Count() != businesses.Length)
            throw new BusinessReadRejection(503, "BUSINESS_UNAVAILABLE");
        return result;
    }

    public async Task<BusinessCapabilityConfigurationResult> ConfigureCapabilities(JsonElement requestBody,
        Guid requestId, string accessToken, Guid identitySession, CancellationToken cancellation)
    {
        if (client is null || serviceKey is null)
            throw new BusinessReadRejection(503, "BUSINESS_UNAVAILABLE");
        if (accessToken.Length is < 1 or > 4096 || requestId == Guid.Empty
            || requestBody.ValueKind != JsonValueKind.Object
            || requestBody.EnumerateObject().Count() != 2
            || !requestBody.TryGetProperty("businessId", out var businessIdValue)
            || businessIdValue.ValueKind != JsonValueKind.String
            || !Guid.TryParseExact(businessIdValue.GetString(), "D", out var businessId)
            || businessId == Guid.Empty
            || !requestBody.TryGetProperty("capabilities", out var capabilitiesValue)
            || !ValidCapabilityKeys(capabilitiesValue))
            throw new BusinessReadRejection(400, "INVALID_REQUEST");

        var body = JsonSerializer.SerializeToUtf8Bytes(new
        {
            capabilities = capabilitiesValue,
        }, Json);
        using var response = await SendBusinessPost(
            $"/v1/businesses/{businessId:D}/capabilities", body, accessToken, identitySession, cancellation,
            requestId.ToString("D"));
        var bytes = await ReadBounded(response, cancellation);
        if (response.StatusCode != HttpStatusCode.OK)
            throw ReadFailure(response, bytes);
        if (response.Content.Headers.ContentType?.MediaType != "application/json")
            throw new BusinessReadRejection(503, "BUSINESS_UNAVAILABLE");
        BusinessCapabilityConfigurationResult? result;
        try { result = JsonSerializer.Deserialize<BusinessCapabilityConfigurationResult>(bytes, Json); }
        catch (JsonException) { throw new BusinessReadRejection(503, "BUSINESS_UNAVAILABLE"); }
        if (result?.BusinessId != businessId || !ValidCapabilityKeys(result.Capabilities))
            throw new BusinessReadRejection(503, "BUSINESS_UNAVAILABLE");
        return result;
    }

    public async Task<BusinessCapabilityCatalog> ListCapabilityDefinitions(string accessToken,
        Guid identitySession, CancellationToken cancellation)
    {
        if (client is null || serviceKey is null)
            throw new BusinessReadRejection(503, "BUSINESS_UNAVAILABLE");
        if (accessToken.Length is < 1 or > 4096)
            throw new BusinessReadRejection(400, "INVALID_REQUEST");

        using var response = await Send("/v1/business-capabilities", accessToken, identitySession, cancellation);
        var bytes = await ReadBounded(response, cancellation);
        if (response.StatusCode != HttpStatusCode.OK)
            throw ReadFailure(response, bytes);
        if (response.Content.Headers.ContentType?.MediaType != "application/json")
            throw new BusinessReadRejection(503, "BUSINESS_UNAVAILABLE");
        BusinessCapabilityCatalog? result;
        try { result = JsonSerializer.Deserialize<BusinessCapabilityCatalog>(bytes, Json); }
        catch (JsonException) { throw new BusinessReadRejection(503, "BUSINESS_UNAVAILABLE"); }
        if (result?.Capabilities is not { Length: > 0 and <= 32 } capabilities
            || capabilities.Any(capability => capability is null
                || !System.Text.RegularExpressions.Regex.IsMatch(capability.Key ?? "", @"\A[A-Z][A-Z0-9_]{0,63}\z")
                || capability.Dependencies is not { Length: <= 32 }
                || capability.Dependencies.Any(dependency => !System.Text.RegularExpressions.Regex.IsMatch(
                    dependency ?? "", @"\A[A-Z][A-Z0-9_]{0,63}\z"))
                || capability.Dependencies.Distinct(StringComparer.Ordinal).Count() != capability.Dependencies.Length)
            || capabilities.Select(capability => capability.Key).Distinct(StringComparer.Ordinal).Count() != capabilities.Length)
            throw new BusinessReadRejection(503, "BUSINESS_UNAVAILABLE");
        return result;
    }

    public async Task<BusinessCreationResult> CreateBusiness(JsonElement requestBody, string idempotencyKey,
        string accessToken, Guid identitySession, CancellationToken cancellation)
    {
        if (client is null || serviceKey is null)
            throw new BusinessReadRejection(503, "BUSINESS_UNAVAILABLE");
        if (accessToken.Length is < 1 or > 4096 || !Guid.TryParseExact(idempotencyKey, "D", out var requestId)
            || requestId == Guid.Empty || requestBody.ValueKind != JsonValueKind.Object
            || requestBody.EnumerateObject().Count() != 2
            || !requestBody.TryGetProperty("displayName", out var displayName)
            || displayName.ValueKind != JsonValueKind.String
            || displayName.GetString() is not { Length: > 0 and <= 100 }
            || !requestBody.TryGetProperty("capabilities", out var capabilities)
            || !ValidCapabilityKeys(capabilities) || capabilities.GetArrayLength() == 0)
            throw new BusinessReadRejection(400, "INVALID_REQUEST");

        var body = JsonSerializer.SerializeToUtf8Bytes(new
        {
            displayName = displayName.GetString(),
            capabilities,
        }, Json);
        using var response = await SendBusinessPost("/v1/businesses", body, accessToken,
            identitySession, cancellation, requestId.ToString("D"));
        var bytes = await ReadBounded(response, cancellation);
        if (response.StatusCode != HttpStatusCode.Created)
            throw ReadFailure(response, bytes);
        if (response.Content.Headers.ContentType?.MediaType != "application/json")
            throw new BusinessReadRejection(503, "BUSINESS_UNAVAILABLE");
        BusinessCreationResult? result;
        try { result = JsonSerializer.Deserialize<BusinessCreationResult>(bytes, Json); }
        catch (JsonException) { throw new BusinessReadRejection(503, "BUSINESS_UNAVAILABLE"); }
        if (result is null || result.BusinessId == Guid.Empty)
            throw new BusinessReadRejection(503, "BUSINESS_UNAVAILABLE");
        return result;
    }

    public async Task<BusinessInvitationAccepted> AcceptInvitation(string token, string accessToken,
        Guid identitySession, CancellationToken cancellation)
    {
        if (client is null || serviceKey is null)
            throw new BusinessReadRejection(503, "BUSINESS_UNAVAILABLE");
        if (!System.Text.RegularExpressions.Regex.IsMatch(token ?? "", @"\A[A-Za-z0-9_-]{43}\z")
            || accessToken.Length is < 1 or > 4096)
            throw new BusinessReadRejection(400, "INVALID_INVITATION");

        var body = JsonSerializer.SerializeToUtf8Bytes(new { token }, Json);
        using var response = await SendBusinessPost("/v1/business/invitations/accept", body,
            accessToken, identitySession, cancellation);
        var bytes = await ReadBounded(response, cancellation);
        if (response.StatusCode != HttpStatusCode.OK)
            throw ReadFailure(response, bytes);
        if (response.Content.Headers.ContentType?.MediaType != "application/json")
            throw new BusinessReadRejection(503, "BUSINESS_UNAVAILABLE");
        BusinessInvitationAccepted? result;
        try { result = JsonSerializer.Deserialize<BusinessInvitationAccepted>(bytes, Json); }
        catch (JsonException) { throw new BusinessReadRejection(503, "BUSINESS_UNAVAILABLE"); }
        if (result?.Status != "accepted" || result.BusinessId == Guid.Empty)
            throw new BusinessReadRejection(503, "BUSINESS_UNAVAILABLE");
        return result;
    }

    public async Task<BusinessInvitationIssued> IssueInvitation(JsonElement requestBody, string accessToken,
        Guid identitySession, CancellationToken cancellation)
    {
        if (client is null || serviceKey is null)
            throw new BusinessReadRejection(503, "BUSINESS_UNAVAILABLE");
        if (accessToken.Length is < 1 or > 4096 || !ValidInvitationIssueBody(requestBody))
            throw new BusinessReadRejection(400, "INVALID_INVITATION");

        var body = JsonSerializer.SerializeToUtf8Bytes(requestBody, Json);
        using var response = await SendBusinessPost("/v1/business/invitations", body,
            accessToken, identitySession, cancellation);
        var bytes = await ReadBounded(response, cancellation);
        if (response.StatusCode != HttpStatusCode.Created)
            throw ReadFailure(response, bytes);
        if (response.Content.Headers.ContentType?.MediaType != "application/json")
            throw new BusinessReadRejection(503, "BUSINESS_UNAVAILABLE");
        BusinessInvitationIssued? result;
        try { result = JsonSerializer.Deserialize<BusinessInvitationIssued>(bytes, Json); }
        catch (JsonException) { throw new BusinessReadRejection(503, "BUSINESS_UNAVAILABLE"); }
        if (result is null || result.InvitationId == Guid.Empty
            || !System.Text.RegularExpressions.Regex.IsMatch(result.Token ?? "", @"\A[A-Za-z0-9_-]{43}\z")
            || result.ExpiresAt <= DateTimeOffset.UtcNow)
            throw new BusinessReadRejection(503, "BUSINESS_UNAVAILABLE");
        return result;
    }

    public async Task<BusinessInvitationRevoked> RevokeInvitation(Guid businessId, Guid invitationId,
        string accessToken, Guid identitySession, CancellationToken cancellation)
    {
        if (client is null || serviceKey is null)
            throw new BusinessReadRejection(503, "BUSINESS_UNAVAILABLE");
        if (businessId == Guid.Empty || invitationId == Guid.Empty || accessToken.Length is < 1 or > 4096)
            throw new BusinessReadRejection(400, "INVALID_INVITATION");

        var body = JsonSerializer.SerializeToUtf8Bytes(new {
            businessId = businessId.ToString("D"),
            invitationId = invitationId.ToString("D")
        }, Json);
        using var response = await SendBusinessPost("/v1/business/invitations/revoke",
            body, accessToken, identitySession, cancellation);
        var bytes = await ReadBounded(response, cancellation);
        if (response.StatusCode != HttpStatusCode.OK)
            throw ReadFailure(response, bytes);
        if (response.Content.Headers.ContentType?.MediaType != "application/json")
            throw new BusinessReadRejection(503, "BUSINESS_UNAVAILABLE");
        BusinessInvitationRevoked? result;
        try { result = JsonSerializer.Deserialize<BusinessInvitationRevoked>(bytes, Json); }
        catch (JsonException) { throw new BusinessReadRejection(503, "BUSINESS_UNAVAILABLE"); }
        if (result?.Status != "revoked" || result.InvitationId != invitationId)
            throw new BusinessReadRejection(503, "BUSINESS_UNAVAILABLE");
        return result;
    }

    public async Task<BusinessCustomerInvitationPermission> SetCustomerInvitationPermission(JsonElement requestBody,
        string accessToken, Guid identitySession, CancellationToken cancellation)
    {
        if (client is null || serviceKey is null)
            throw new BusinessReadRejection(503, "BUSINESS_UNAVAILABLE");
        if (accessToken.Length is < 1 or > 4096 || !ValidCustomerInvitationPermissionBody(requestBody))
            throw new BusinessReadRejection(400, "INVALID_REQUEST");

        var body = JsonSerializer.SerializeToUtf8Bytes(requestBody, Json);
        using var response = await SendBusinessPost("/v1/business/customers/invitation-permission",
            body, accessToken, identitySession, cancellation);
        var bytes = await ReadBounded(response, cancellation);
        if (response.StatusCode != HttpStatusCode.OK)
            throw ReadFailure(response, bytes);
        if (response.Content.Headers.ContentType?.MediaType != "application/json")
            throw new BusinessReadRejection(503, "BUSINESS_UNAVAILABLE");
        BusinessCustomerInvitationPermission? result;
        try { result = JsonSerializer.Deserialize<BusinessCustomerInvitationPermission>(bytes, Json); }
        catch (JsonException) { throw new BusinessReadRejection(503, "BUSINESS_UNAVAILABLE"); }
        if (result?.Status is not ("granted" or "revoked"))
            throw new BusinessReadRejection(503, "BUSINESS_UNAVAILABLE");
        return result;
    }

    public async Task<BusinessCustomerIntroducerApproved> ApproveCustomerIntroducer(Guid businessId,
        Guid customerPersonId, string accessToken, Guid identitySession, CancellationToken cancellation)
    {
        if (client is null || serviceKey is null)
            throw new BusinessReadRejection(503, "BUSINESS_UNAVAILABLE");
        if (businessId == Guid.Empty || customerPersonId == Guid.Empty || accessToken.Length is < 1 or > 4096)
            throw new BusinessReadRejection(400, "INVALID_REQUEST");

        var body = JsonSerializer.SerializeToUtf8Bytes(new {
            businessId = businessId.ToString("D"),
            customerPersonId = customerPersonId.ToString("D")
        }, Json);
        using var response = await SendBusinessPost("/v1/business/customers/introducer-approval",
            body, accessToken, identitySession, cancellation);
        var bytes = await ReadBounded(response, cancellation);
        if (response.StatusCode != HttpStatusCode.OK)
            throw ReadFailure(response, bytes);
        if (response.Content.Headers.ContentType?.MediaType != "application/json")
            throw new BusinessReadRejection(503, "BUSINESS_UNAVAILABLE");
        BusinessCustomerIntroducerApproved? result;
        try { result = JsonSerializer.Deserialize<BusinessCustomerIntroducerApproved>(bytes, Json); }
        catch (JsonException) { throw new BusinessReadRejection(503, "BUSINESS_UNAVAILABLE"); }
        if (result?.Status != "approved")
            throw new BusinessReadRejection(503, "BUSINESS_UNAVAILABLE");
        return result;
    }

    public async Task<BusinessCustomerIntroducerRejected> RejectCustomerIntroducer(Guid businessId,
        Guid customerPersonId, string accessToken, Guid identitySession, CancellationToken cancellation)
    {
        if (client is null || serviceKey is null)
            throw new BusinessReadRejection(503, "BUSINESS_UNAVAILABLE");
        if (businessId == Guid.Empty || customerPersonId == Guid.Empty || accessToken.Length is < 1 or > 4096)
            throw new BusinessReadRejection(400, "INVALID_REQUEST");

        var body = JsonSerializer.SerializeToUtf8Bytes(new {
            businessId = businessId.ToString("D"),
            customerPersonId = customerPersonId.ToString("D")
        }, Json);
        using var response = await SendBusinessPost("/v1/business/customers/introducer-rejection",
            body, accessToken, identitySession, cancellation);
        var bytes = await ReadBounded(response, cancellation);
        if (response.StatusCode != HttpStatusCode.OK)
            throw ReadFailure(response, bytes);
        if (response.Content.Headers.ContentType?.MediaType != "application/json")
            throw new BusinessReadRejection(503, "BUSINESS_UNAVAILABLE");
        BusinessCustomerIntroducerRejected? result;
        try { result = JsonSerializer.Deserialize<BusinessCustomerIntroducerRejected>(bytes, Json); }
        catch (JsonException) { throw new BusinessReadRejection(503, "BUSINESS_UNAVAILABLE"); }
        if (result?.Status != "rejected")
            throw new BusinessReadRejection(503, "BUSINESS_UNAVAILABLE");
        return result;
    }

    public async Task<BusinessCustomerIntroductions> ListIntroductions(Guid businessId,
        string accessToken, Guid identitySession, CancellationToken cancellation)
    {
        if (client is null || serviceKey is null)
            throw new BusinessReadRejection(503, "BUSINESS_UNAVAILABLE");
        if (businessId == Guid.Empty || accessToken.Length is < 1 or > 4096)
            throw new BusinessReadRejection(400, "INVALID_REQUEST");

        var path = $"/v1/businesses/{businessId:D}/customer-introductions";
        using var response = await Send(path, accessToken, identitySession, cancellation);
        var bytes = await ReadBounded(response, cancellation);
        if (response.StatusCode != HttpStatusCode.OK)
            throw ReadFailure(response, bytes);
        if (response.Content.Headers.ContentType?.MediaType != "application/json")
            throw new BusinessReadRejection(503, "BUSINESS_UNAVAILABLE");
        BusinessCustomerIntroductions? result;
        try { result = JsonSerializer.Deserialize<BusinessCustomerIntroductions>(bytes, Json); }
        catch (JsonException) { throw new BusinessReadRejection(503, "BUSINESS_UNAVAILABLE"); }
        if (result?.CustomerPersonIds is not { Length: <= 100 } people
            || result.Customers is not { Length: <= 100 } customers
            || result.CanManageInvitationPermissions is null
            || people.Any(person => person == Guid.Empty)
            || people.Distinct().Count() != people.Length
            || customers.Length != people.Length
            || customers.Any(customer => customer.PersonId == Guid.Empty
                || string.IsNullOrWhiteSpace(customer.DisplayName) || customer.DisplayName.Length > 120
                || customer.RelationshipStatus is not ("PendingApproval" or "Active")
                || customer.InvitationPermissionEnabled is null
                || customer.RelationshipStatus == "PendingApproval" && customer.InvitationPermissionEnabled.Value
                || customer.VerifiedMobile is not null
                    && !System.Text.RegularExpressions.Regex.IsMatch(customer.VerifiedMobile, @"\A\+989[0-9]{9}\z"))
            || customers.Select(customer => customer.PersonId).Distinct().Count() != customers.Length
            || !people.Order().SequenceEqual(customers.Select(customer => customer.PersonId).Order()))
            throw new BusinessReadRejection(503, "BUSINESS_UNAVAILABLE");
        return result;
    }

    public async Task<BusinessCustomerRelationshipStatus> GetMyCustomerRelationshipStatus(Guid businessId,
        string accessToken, Guid identitySession, CancellationToken cancellation)
    {
        if (client is null || serviceKey is null)
            throw new BusinessReadRejection(503, "BUSINESS_UNAVAILABLE");
        if (businessId == Guid.Empty || accessToken.Length is < 1 or > 4096)
            throw new BusinessReadRejection(400, "INVALID_REQUEST");

        var path = $"/v1/businesses/{businessId:D}/customer-relationship";
        using var response = await Send(path, accessToken, identitySession, cancellation);
        var bytes = await ReadBounded(response, cancellation);
        if (response.StatusCode != HttpStatusCode.OK)
            throw ReadFailure(response, bytes);
        if (response.Content.Headers.ContentType?.MediaType != "application/json")
            throw new BusinessReadRejection(503, "BUSINESS_UNAVAILABLE");
        BusinessCustomerRelationshipStatus? result;
        try { result = JsonSerializer.Deserialize<BusinessCustomerRelationshipStatus>(bytes, Json); }
        catch (JsonException) { throw new BusinessReadRejection(503, "BUSINESS_UNAVAILABLE"); }
        if (result?.Status is not ("PendingApproval" or "Active" or "Rejected" or "Suspended"))
            throw new BusinessReadRejection(503, "BUSINESS_UNAVAILABLE");
        return result;
    }

    public async Task<JsonElement> ListCustomers(Guid businessId, string accessToken, Guid identitySession,
        CancellationToken cancellation)
    {
        if (client is null || serviceKey is null)
            throw new BusinessReadRejection(503, "BUSINESS_UNAVAILABLE");
        if (businessId == Guid.Empty || accessToken.Length is < 1 or > 4096)
            throw new BusinessReadRejection(400, "INVALID_REQUEST");
        using var response = await Send($"/v1/businesses/{businessId:D}/customers",
            accessToken, identitySession, cancellation);
        var bytes = await ReadBounded(response, cancellation);
        if (response.StatusCode != HttpStatusCode.OK) throw ReadFailure(response, bytes);
        if (response.Content.Headers.ContentType?.MediaType != "application/json")
            throw new BusinessReadRejection(503, "BUSINESS_UNAVAILABLE");
        JsonElement result;
        try { result = JsonDocument.Parse(bytes).RootElement.Clone(); }
        catch (JsonException) { throw new BusinessReadRejection(503, "BUSINESS_UNAVAILABLE"); }
        if (!result.TryGetProperty("customers", out var customers) || customers.ValueKind != JsonValueKind.Array
            || customers.GetArrayLength() > 200 || !CustomersValid(customers))
            throw new BusinessReadRejection(503, "BUSINESS_UNAVAILABLE");
        return result;
    }

    public async Task<JsonElement> GetCustomer(Guid businessId, Guid customerPersonId, string accessToken,
        Guid identitySession, CancellationToken cancellation)
    {
        if (client is null || serviceKey is null)
            throw new BusinessReadRejection(503, "BUSINESS_UNAVAILABLE");
        if (businessId == Guid.Empty || customerPersonId == Guid.Empty || accessToken.Length is < 1 or > 4096)
            throw new BusinessReadRejection(400, "INVALID_REQUEST");
        using var response = await Send($"/v1/businesses/{businessId:D}/customers/{customerPersonId:D}",
            accessToken, identitySession, cancellation);
        var bytes = await ReadBounded(response, cancellation);
        if (response.StatusCode != HttpStatusCode.OK) throw ReadFailure(response, bytes);
        if (response.Content.Headers.ContentType?.MediaType != "application/json")
            throw new BusinessReadRejection(503, "BUSINESS_UNAVAILABLE");
        JsonElement result;
        try { result = JsonDocument.Parse(bytes).RootElement.Clone(); }
        catch (JsonException) { throw new BusinessReadRejection(503, "BUSINESS_UNAVAILABLE"); }
        if (!result.TryGetProperty("customer", out var customer)
            || !customer.TryGetProperty("personId", out var personId) || personId.ValueKind != JsonValueKind.String
            || !Guid.TryParseExact(personId.GetString(), "D", out var parsedPerson) || parsedPerson != customerPersonId
            || !customer.TryGetProperty("tradeAccess", out var tradeAccess) || !TradeAccessValid(tradeAccess)
            || !result.TryGetProperty("introducerHistory", out var introducerHistory)
            || introducerHistory.ValueKind != JsonValueKind.Array || introducerHistory.GetArrayLength() > 200
            || !result.TryGetProperty("tradeAccessHistory", out var history)
            || history.ValueKind != JsonValueKind.Array || history.GetArrayLength() > 200)
            throw new BusinessReadRejection(503, "BUSINESS_UNAVAILABLE");
        return result;
    }

    public async Task<JsonElement> SetTradeAccess(Guid businessId, Guid customerPersonId, JsonElement command,
        string requestId, string accessToken, Guid identitySession, CancellationToken cancellation)
    {
        if (client is null || serviceKey is null)
            throw new BusinessReadRejection(503, "BUSINESS_UNAVAILABLE");
        if (businessId == Guid.Empty || customerPersonId == Guid.Empty || accessToken.Length is < 1 or > 4096
            || !Guid.TryParseExact(requestId, "D", out var parsedRequest) || parsedRequest == Guid.Empty
            || command.ValueKind != JsonValueKind.Object)
            throw new BusinessReadRejection(400, "INVALID_REQUEST");
        var body = JsonSerializer.SerializeToUtf8Bytes(new
        {
            action = command.GetProperty("action").GetString(),
            reasonCode = command.GetProperty("reasonCode").GetString(),
            reasonText = command.GetProperty("reasonText").GetString(),
            requestId = parsedRequest.ToString("D")
        }, Json);
        using var response = await SendBusinessPost(
            $"/v1/businesses/{businessId:D}/customers/{customerPersonId:D}/trade-access",
            body, accessToken, identitySession, cancellation);
        var bytes = await ReadBounded(response, cancellation);
        if (response.StatusCode != HttpStatusCode.OK) throw ReadFailure(response, bytes);
        if (response.Content.Headers.ContentType?.MediaType != "application/json")
            throw new BusinessReadRejection(503, "BUSINESS_UNAVAILABLE");
        JsonElement result;
        try { result = JsonDocument.Parse(bytes).RootElement.Clone(); }
        catch (JsonException) { throw new BusinessReadRejection(503, "BUSINESS_UNAVAILABLE"); }
        if (!result.TryGetProperty("customer", out var customer)
            || !customer.TryGetProperty("personId", out var personId) || personId.ValueKind != JsonValueKind.String
            || !Guid.TryParseExact(personId.GetString(), "D", out var parsedPerson) || parsedPerson != customerPersonId
            || !customer.TryGetProperty("tradeAccess", out var tradeAccess) || !TradeAccessValid(tradeAccess)
            || !result.TryGetProperty("changed", out var changed)
            || changed.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            || !result.TryGetProperty("replayed", out var replayed)
            || replayed.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new BusinessReadRejection(503, "BUSINESS_UNAVAILABLE");
        return result;
    }

    private static bool CustomersValid(JsonElement customers)
    {
        foreach (var customer in customers.EnumerateArray())
        {
            if (customer.ValueKind != JsonValueKind.Object
                || !customer.TryGetProperty("personId", out var personId) || personId.ValueKind != JsonValueKind.String
                || !Guid.TryParseExact(personId.GetString(), "D", out var parsed) || parsed == Guid.Empty
                || !customer.TryGetProperty("relationshipStatus", out var status)
                || status.GetString() is not ("PendingApproval" or "Active" or "Rejected" or "Suspended")
                || !customer.TryGetProperty("tradeAccess", out var tradeAccess) || !TradeAccessValid(tradeAccess))
                return false;
        }
        return true;
    }

    private static bool TradeAccessValid(JsonElement tradeAccess)
        => tradeAccess.ValueKind == JsonValueKind.Object
            && tradeAccess.TryGetProperty("state", out var state)
            && state.GetString() is "ACTIVE" or "SUSPENDED";

    private async Task<HttpResponseMessage> Send(string path, string accessToken, Guid identitySession,
        CancellationToken cancellation)
    {
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        var nonce = Base64Url(RandomNumberGenerator.GetBytes(24));
        var subject = identity.AdmissionSubject(identitySession);
        var signature = Sign(path, timestamp, nonce, accessToken, subject);
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("X-SmartCore-Service-Timestamp", timestamp);
        request.Headers.Add("X-SmartCore-Service-Nonce", nonce);
        request.Headers.Add("X-SmartCore-Service-Signature", signature);
        request.Headers.Add("X-SmartCore-Access-Token", accessToken);
        request.Headers.Add("X-SmartCore-Admission-Subject", subject);
        return await client!.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation);
    }

    private async Task<HttpResponseMessage> SendBusinessPost(string path, byte[] body, string accessToken,
        Guid identitySession, CancellationToken cancellation, string? idempotencyKey = null)
    {
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        var nonce = Base64Url(RandomNumberGenerator.GetBytes(24));
        var subject = identity.AdmissionSubject(identitySession);
        var bodyDigest = Convert.ToHexString(SHA256.HashData(body)).ToLowerInvariant();
        var message = string.Join('\n', "POST", path, timestamp, nonce, accessToken, subject, bodyDigest);
        var signature = Base64Url(HMACSHA256.HashData(serviceKey!, Encoding.UTF8.GetBytes(message)));
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new ByteArrayContent(body)
        };
        request.Content.Headers.ContentType = new("application/json");
        request.Headers.Add("X-SmartCore-Service-Timestamp", timestamp);
        request.Headers.Add("X-SmartCore-Service-Nonce", nonce);
        request.Headers.Add("X-SmartCore-Service-Signature", signature);
        request.Headers.Add("X-SmartCore-Access-Token", accessToken);
        request.Headers.Add("X-SmartCore-Admission-Subject", subject);
        if (idempotencyKey is not null)
            request.Headers.Add("Idempotency-Key", idempotencyKey);
        return await client!.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation);
    }

    private static bool Valid(BusinessReadView? business)
        => business is not null && business.Id != Guid.Empty && business.Membership is not null
            && business.Membership.PersonId != Guid.Empty
            && !string.IsNullOrWhiteSpace(business.DisplayName) && business.DisplayName.Length <= 200
            && business.SupportedLocales is { Length: > 0 and <= 32 }
            && ValidCapabilityKeys(business.Capabilities);

    private static bool ValidCapabilityKeys(JsonElement capabilities)
        => capabilities.ValueKind == JsonValueKind.Array
            && capabilities.GetArrayLength() <= 32
            && capabilities.EnumerateArray().All(value => value.ValueKind == JsonValueKind.String
                && System.Text.RegularExpressions.Regex.IsMatch(value.GetString() ?? "", @"\A[A-Z][A-Z0-9_]{0,63}\z"))
            && capabilities.EnumerateArray().Select(value => value.GetString()).Distinct(StringComparer.Ordinal).Count()
                == capabilities.GetArrayLength();

    private static bool ValidCapabilityKeys(string[]? capabilities)
        => capabilities is { Length: <= 32 }
            && capabilities.All(value => value is not null
                && System.Text.RegularExpressions.Regex.IsMatch(value, @"\A[A-Z][A-Z0-9_]{0,63}\z"))
            && capabilities.Distinct(StringComparer.Ordinal).Count() == capabilities.Length;

    private static BusinessReadRejection ReadFailure(HttpResponseMessage response, byte[] bytes)
    {
        if (response.StatusCode == HttpStatusCode.Unauthorized && bytes.Length == 0)
            return new BusinessReadRejection(503, "BUSINESS_UNAVAILABLE");
        string? code = null;
        if (response.Content.Headers.ContentType?.MediaType == "application/json")
        {
            try
            {
                using var document = JsonDocument.Parse(bytes);
                if (document.RootElement.TryGetProperty("error", out var error)
                    && error.TryGetProperty("code", out var value) && value.ValueKind == JsonValueKind.String)
                    code = value.GetString();
            }
            catch (JsonException) { }
        }
        if (response.StatusCode == HttpStatusCode.Unauthorized && code == "UNAUTHORIZED")
            return new BusinessReadRejection(401, "UNAUTHORIZED");
        if (response.StatusCode == HttpStatusCode.Unauthorized && code == "INVITATION_PROOF_REJECTED")
            return new BusinessReadRejection(400, "INVALID_INVITATION");
        if (response.StatusCode == HttpStatusCode.BadRequest && code is "INVALID_REQUEST" or "INVALID_INVITATION")
            return new BusinessReadRejection(400, code);
        if (response.StatusCode == HttpStatusCode.Forbidden
            && code is "BUSINESS_CREATION_NOT_ALLOWED" or "FORBIDDEN")
            return new BusinessReadRejection(403, code);
        if (response.StatusCode == HttpStatusCode.Conflict
            && code is "RELATIONSHIP_NOT_APPROVABLE" or "RELATIONSHIP_NOT_REJECTABLE" or "IDEMPOTENCY_CONFLICT")
            return new BusinessReadRejection(409, code);
        if (response.StatusCode == HttpStatusCode.NotFound && code is "NOT_FOUND" or "INVALID_INVITATION")
            return new BusinessReadRejection(404, code);
        return new BusinessReadRejection(503, "BUSINESS_UNAVAILABLE");
    }

    private static bool ValidInvitationIssueBody(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object
            || !body.TryGetProperty("businessId", out var businessIdValue)
            || businessIdValue.ValueKind != JsonValueKind.String
            || !Guid.TryParseExact(businessIdValue.GetString(), "D", out var businessId)
            || businessId == Guid.Empty
            || !body.TryGetProperty("purpose", out var purposeValue)
            || purposeValue.ValueKind != JsonValueKind.String
            || purposeValue.GetString() is not ("CUSTOMER" or "STAFF")
            || !body.TryGetProperty("expiresAt", out var expiryValue)
            || expiryValue.ValueKind != JsonValueKind.String
            || !System.Text.RegularExpressions.Regex.IsMatch(expiryValue.GetString() ?? "",
                @"\A\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d{1,3})?(?:Z|[+-]\d{2}:\d{2})\z")
            || !DateTimeOffset.TryParse(expiryValue.GetString(), CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var expiresAt)
            || expiresAt <= DateTimeOffset.UtcNow)
            return false;

        var properties = body.EnumerateObject().ToArray();
        if (body.TryGetProperty("recipientPersonId", out var personIdValue))
        {
            return properties.Length == 4
                && properties.All(property => property.Name is "businessId" or "purpose" or "expiresAt" or "recipientPersonId")
                && personIdValue.ValueKind == JsonValueKind.String
                && Guid.TryParseExact(personIdValue.GetString(), "D", out var personId)
                && personId != Guid.Empty;
        }

        return properties.Length == 5
            && properties.All(property => property.Name is "businessId" or "purpose" or "expiresAt"
                or "recipientProofMethod" or "recipientContact")
            && body.TryGetProperty("recipientProofMethod", out var methodValue)
            && methodValue.ValueKind == JsonValueKind.String
            && methodValue.GetString() is "VerifiedMobile" or "VerifiedEmail"
            && body.TryGetProperty("recipientContact", out var contactValue)
            && contactValue.ValueKind == JsonValueKind.String
            && contactValue.GetString() is { Length: > 0 and <= 254 };
    }

    private static bool ValidCustomerInvitationPermissionBody(JsonElement body)
        => body.ValueKind == JsonValueKind.Object
            && body.EnumerateObject().Count() == 3
            && body.TryGetProperty("businessId", out var businessId)
            && businessId.ValueKind == JsonValueKind.String
            && Guid.TryParseExact(businessId.GetString(), "D", out var business)
            && business != Guid.Empty
            && body.TryGetProperty("customerPersonId", out var customerPersonId)
            && customerPersonId.ValueKind == JsonValueKind.String
            && Guid.TryParseExact(customerPersonId.GetString(), "D", out var customer)
            && customer != Guid.Empty
            && body.TryGetProperty("enabled", out var enabled)
            && enabled.ValueKind is JsonValueKind.True or JsonValueKind.False;

    private static async Task<byte[]> ReadBounded(HttpResponseMessage response, CancellationToken cancellation)
    {
        if (response.Content.Headers.ContentLength is > 32768)
            throw new BusinessReadRejection(503, "BUSINESS_UNAVAILABLE");
        await using var stream = await response.Content.ReadAsStreamAsync(cancellation);
        using var output = new MemoryStream();
        var buffer = new byte[4096];
        while (true)
        {
            var read = await stream.ReadAsync(buffer, cancellation);
            if (read == 0) return output.ToArray();
            if (output.Length + read > 32768)
                throw new BusinessReadRejection(503, "BUSINESS_UNAVAILABLE");
            output.Write(buffer, 0, read);
        }
    }

    private string Sign(string path, string timestamp, string nonce, string accessToken, string subject)
    {
        var message = string.Join('\n', "GET", path, timestamp, nonce, accessToken, subject);
        return Base64Url(HMACSHA256.HashData(serviceKey!, Encoding.UTF8.GetBytes(message)));
    }

    private static string Base64Url(byte[] value)
        => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public void Dispose()
    {
        client?.Dispose();
        if (serviceKey is not null) CryptographicOperations.ZeroMemory(serviceKey);
    }
}
