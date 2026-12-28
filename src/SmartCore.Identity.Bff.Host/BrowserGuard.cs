using System.Net.Mail;
using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using MediaTypeHeaderValue = Microsoft.Net.Http.Headers.MediaTypeHeaderValue;
using SmartCore.Identity;

namespace SmartCore.Identity.Bff.Host;

public sealed class BrowserGuard(HostConfiguration configuration, IAntiforgery antiforgery, BrowserAccounts accounts,
    BrowserBusinessRead businessRead, BrowserInventoryWrite inventoryWrite, BrowserCommerceCatalog commerceCatalog,
    BrowserFinance finance,
    BrowserRegistration registration, BrowserRecovery recovery,
    BrowserPlatformReferrals platformReferrals, IConfiguration settings)
{
    private static readonly Dictionary<string, string> Routes = new(StringComparer.Ordinal) {
        ["/bff/csrf"] = "GET", ["/bff/login"] = "POST", ["/bff/me"] = "POST",
        ["/bff/me/action"] = "POST", ["/bff/logout"] = "POST",
        ["/bff/business/read"] = "POST", ["/bff/business/list"] = "POST",
        ["/bff/business/create"] = "POST", ["/bff/business/capability-options"] = "POST",
        ["/bff/business/capabilities"] = "POST",
        ["/bff/business/invitations/accept"] = "POST",
        ["/bff/business/invitations/issue"] = "POST",
        ["/bff/business/invitations/revoke"] = "POST",
        ["/bff/business/customer-invitation-permission"] = "POST",
        ["/bff/business/customers/introducer-approval"] = "POST",
        ["/bff/business/customers/introducer-rejection"] = "POST",
        ["/bff/business/customers/introductions"] = "POST",
        ["/bff/business/customers/relationship-status"] = "POST",
        ["/bff/business/customers/list"] = "POST",
        ["/bff/business/customers/detail"] = "POST",
        ["/bff/business/customers/trade-access"] = "POST",
        ["/bff/business/purchase-documents/create"] = "POST",
        ["/bff/business/purchase-documents/list"] = "POST",
        ["/bff/business/purchase-documents/read"] = "POST",
        ["/bff/business/catalog-items/create"] = "POST",
        ["/bff/business/catalog-items/read"] = "POST",
        ["/bff/business/purchase-references/create"] = "POST",
        ["/bff/business/purchase-references/read"] = "POST",
        ["/bff/business/purchase-references/history"] = "POST",
        ["/bff/business/manual-rates/preview"] = "POST",
        ["/bff/business/manual-rates/publish"] = "POST",
        ["/bff/business/manual-rates/current"] = "POST",
        ["/bff/business/manual-rates/history"] = "POST",
        ["/bff/inventory/items/register"] = "POST",
        ["/bff/inventory/events/record"] = "POST",
        ["/bff/inventory/purchase-receipts/create"] = "POST",
        ["/bff/finance/obligations/create"] = "POST",
        ["/bff/finance/obligations/list"] = "POST",
        ["/bff/finance/payments/create"] = "POST",
        ["/bff/finance/payments/confirm"] = "POST",
        ["/bff/finance/payments/reject"] = "POST",
        ["/bff/finance/payments/list"] = "POST",
        ["/bff/finance/payments/read"] = "POST",
        ["/bff/finance/balances/read"] = "POST",
        ["/bff/finance/ledger/list"] = "POST",
        ["/bff/platform-referrals/resolve"] = "POST",
        ["/bff/platform-referrals/issue"] = "POST",
        ["/bff/platform-referrals/accept"] = "POST",
        ["/bff/platform-referrals/revoke"] = "POST"
    };
    public async Task Handle(HttpContext context)
    {
        var path = context.Request.Path.Value ?? "";
        var isRegistration = path is "/bff/register" or "/bff/register/verify" or "/bff/register/resend" or "/bff/register/setup" or "/bff/register/complete";
        var isPlatformReferral = path.StartsWith("/bff/platform-referrals/", StringComparison.Ordinal);
        var anonymousPlatformReferralResolve = path == "/bff/platform-referrals/resolve";
        var isRecovery = path is "/bff/recovery/enroll" or "/bff/password/change" or "/bff/password/reset" or "/bff/password/reset/complete";
        var anonymousRecovery = path is "/bff/password/reset" or "/bff/password/reset/complete";
        var method = isRecovery && settings.GetValue("Bff:RecoveryEnabled", false) ? "POST" : isRegistration && settings.GetValue("Bff:RegistrationEnabled", false) ? "POST" : Routes.GetValueOrDefault(path);
        if (method is null) { await Error(context, 404, "NOT_FOUND"); return; }
        if (isPlatformReferral && !configuration.PlatformReferralEnabled) { await Error(context, 404, "NOT_FOUND"); return; }
        if (context.Request.Method != method) { context.Response.Headers.Allow = method; await Error(context, 405, "METHOD_NOT_ALLOWED"); return; }
        try {
            if (method == "GET") {
                if (!TrustedTransport(context)) { await Error(context, 503, "BFF_UNAVAILABLE"); return; }
                await Principal(context);
                var tokens = antiforgery.GetAndStoreTokens(context);
                context.Response.Headers.CacheControl = "no-store";
                context.Response.Headers.XFrameOptions = "DENY";
                await context.Response.WriteAsJsonAsync(new {requestToken = tokens.RequestToken}, context.RequestAborted);
                return;
            }
            // Raw bounded body BEFORE type/origin/authentication, never parse JSON here.
            using var body = new MemoryStream(); var buffer = new byte[4096];
            try {
                int read;
                while ((read = await context.Request.Body.ReadAsync(buffer, context.RequestAborted)) > 0) {
                    if (body.Length + read > 16384) { await Error(context, 413, "REQUEST_TOO_LARGE"); return; }
                    body.Write(buffer, 0, read);
                }
            } catch (BadHttpRequestException failure) when (failure.StatusCode == 413) { await Error(context, 413, "REQUEST_TOO_LARGE"); return; }
            if (!MediaTypeHeaderValue.TryParse(context.Request.ContentType, out var contentType)
                || !contentType.MediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase)
                || contentType.Charset.HasValue && !contentType.Charset.Equals("utf-8", StringComparison.OrdinalIgnoreCase)) {
                await Error(context, 415, "UNSUPPORTED_MEDIA_TYPE"); return;
            }
            var origin = context.Request.Headers.Origin;
            var fetch = context.Request.Headers["Sec-Fetch-Site"];
            if (!TrustedTransport(context) || origin.Count != 1 || origin[0] != configuration.ExternalOrigin.GetLeftPart(UriPartial.Authority)
                || fetch.Count > 1 || fetch.Count == 1 && fetch[0] is not ("same-origin" or "none")) {
                await Error(context, 403, "ORIGIN_REJECTED"); return;
            }
            await Principal(context);
            // Force a single header token. Never permit form fallback or duplicate token ambiguity.
            if (context.Request.Headers["X-CSRF-Token"].Count != 1) { await Error(context, 403, "CSRF_REJECTED"); return; }
            try { await antiforgery.ValidateRequestAsync(context); }
            catch (AntiforgeryValidationException) { await Error(context, 403, "CSRF_REJECTED"); return; }
            try {
                using var json = JsonDocument.Parse(body.ToArray(), new JsonDocumentOptions {MaxDepth = 16});
                if (!(isRegistration ? ValidRegistration(path, json.RootElement) : isRecovery ? ValidRecovery(path, json.RootElement)
                    : path == "/bff/business/read" ? ValidBusinessReadBody(json.RootElement)
                    : path == "/bff/business/create" ? ValidBusinessCreationBody(json.RootElement)
                    : path == "/bff/business/capabilities" ? ValidBusinessCapabilityConfigurationBody(json.RootElement)
                    : path == "/bff/business/invitations/accept" ? ValidBusinessInvitationAcceptBody(json.RootElement)
                    : path == "/bff/business/invitations/issue" ? ValidBusinessInvitationIssueBody(json.RootElement)
                    : path == "/bff/business/invitations/revoke" ? ValidBusinessInvitationRevokeBody(json.RootElement)
                    : path == "/bff/business/customer-invitation-permission"
                        ? ValidBusinessCustomerInvitationPermissionBody(json.RootElement)
                    : path is "/bff/business/customers/introducer-approval"
                        or "/bff/business/customers/introducer-rejection"
                        ? ValidBusinessCustomerIntroducerApprovalBody(json.RootElement)
                    : path == "/bff/business/customers/introductions"
                        ? ValidBusinessReadBody(json.RootElement)
                    : path == "/bff/business/customers/relationship-status"
                        ? ValidBusinessReadBody(json.RootElement)
                    : path == "/bff/business/customers/list"
                        ? ValidBusinessReadBody(json.RootElement)
                    : path == "/bff/business/customers/detail"
                        ? ValidBusinessCustomerDetailBody(json.RootElement)
                    : path == "/bff/business/customers/trade-access"
                        ? ValidBusinessCustomerTradeAccessBody(json.RootElement)
                    : path == "/bff/business/purchase-documents/create"
                        ? ValidPurchaseDocumentCreateBody(json.RootElement)
                    : path == "/bff/business/purchase-documents/list"
                        ? ValidBusinessReadBody(json.RootElement)
                    : path == "/bff/business/purchase-documents/read"
                        ? ValidBusinessDocumentReadBody(json.RootElement)
                    : path == "/bff/business/catalog-items/create"
                        ? ValidCommerceCatalogCreateBody(json.RootElement)
                    : path == "/bff/business/catalog-items/read"
                        ? ValidCommerceCatalogReadBody(json.RootElement)
                    : path == "/bff/business/purchase-references/create"
                        ? ValidPurchaseReferenceCreateBody(json.RootElement)
                    : path == "/bff/business/purchase-references/read"
                        ? ValidPurchaseReferenceReadBody(json.RootElement)
                    : path == "/bff/business/purchase-references/history"
                        ? ValidPurchaseReferenceHistoryBody(json.RootElement)
                    : path.StartsWith("/bff/business/manual-rates/", StringComparison.Ordinal)
                        ? ValidManualRateBody(path, json.RootElement)
                    : path == "/bff/inventory/items/register" ? ValidInventoryRegisterBody(json.RootElement)
                    : path == "/bff/inventory/events/record" ? ValidInventoryEventBody(json.RootElement)
                    : path == "/bff/inventory/purchase-receipts/create" ? ValidPurchaseReceiptCreateBody(json.RootElement)
                    : path.StartsWith("/bff/finance/", StringComparison.Ordinal) ? ValidFinanceBody(path, json.RootElement)
                    : isPlatformReferral ? ValidPlatformReferralBody(path, json.RootElement)
                    : ValidBody(path, json.RootElement))) { await Error(context, 400, "VALIDATION_FAILED"); return; }
                if (isRecovery) context.Items["browser-recovery"] = json.RootElement.Clone();
                if (isRegistration) context.Items["browser-registration"] = json.RootElement.Clone();
                if (isPlatformReferral) context.Items["platform-referral-body"] = json.RootElement.Clone();
                if (path == "/bff/business/read")
                    context.Items["business-id"] = Guid.Parse(json.RootElement.GetProperty("businessId").GetString()!);
                if (path == "/bff/business/capabilities") {
                    context.Items["business-capabilities"] = json.RootElement.Clone();
                    try {
                        context.Items["business-capabilities-request-id"] = BusinessCapabilityIdempotencyKey(context);
                    } catch (JsonException) {
                        await Error(context, 400, "VALIDATION_FAILED");
                        return;
                    }
                }
                if (path == "/bff/business/create") {
                    context.Items["business-create-body"] = json.RootElement.Clone();
                    context.Items["business-create-request-id"] = BusinessCreationIdempotencyKey(context);
                }
                if (path == "/bff/business/invitations/accept")
                    context.Items["business-invitation-token"] = json.RootElement.GetProperty("token").GetString()!;
                if (path == "/bff/business/invitations/issue")
                    context.Items["business-invitation-issue"] = json.RootElement.Clone();
                if (path == "/bff/business/invitations/revoke") {
                    context.Items["business-id"] = Guid.Parse(json.RootElement.GetProperty("businessId").GetString()!);
                    context.Items["business-invitation-id"] = Guid.Parse(json.RootElement.GetProperty("invitationId").GetString()!);
                }
                if (path == "/bff/business/customer-invitation-permission")
                    context.Items["business-invitation-permission"] = json.RootElement.Clone();
                if (path is "/bff/business/customers/introducer-approval"
                    or "/bff/business/customers/introducer-rejection") {
                    context.Items["business-id"] = Guid.Parse(json.RootElement.GetProperty("businessId").GetString()!);
                    context.Items["business-customer-person-id"] = Guid.Parse(
                        json.RootElement.GetProperty("customerPersonId").GetString()!);
                }
                if (path == "/bff/business/customers/introductions")
                    context.Items["business-id"] = Guid.Parse(json.RootElement.GetProperty("businessId").GetString()!);
                if (path == "/bff/business/customers/relationship-status")
                    context.Items["business-id"] = Guid.Parse(json.RootElement.GetProperty("businessId").GetString()!);
                if (path is "/bff/business/customers/list")
                    context.Items["business-id"] = Guid.Parse(json.RootElement.GetProperty("businessId").GetString()!);
                if (path is "/bff/business/customers/detail" or "/bff/business/customers/trade-access") {
                    context.Items["business-id"] = Guid.Parse(json.RootElement.GetProperty("businessId").GetString()!);
                    context.Items["business-customer-person-id"] =
                        Guid.Parse(json.RootElement.GetProperty("personId").GetString()!);
                }
                if (path == "/bff/business/customers/trade-access") {
                    context.Items["trade-access-command"] = json.RootElement.Clone();
                    context.Items["trade-access-request-id"] = json.RootElement.GetProperty("requestId").GetString()!;
                }
                if (path == "/bff/business/purchase-documents/create") {
                    context.Items["catalog-business-id"] =
                        Guid.Parse(json.RootElement.GetProperty("businessId").GetString()!);
                    context.Items["purchase-document-input"] = json.RootElement.Clone();
                    try {
                        context.Items["purchase-document-idempotency-key"] = InventoryIdempotencyKey(context);
                    } catch (JsonException) {
                        await Error(context, 400, "VALIDATION_FAILED");
                        return;
                    }
                }
                if (path == "/bff/business/purchase-documents/list")
                    context.Items["catalog-business-id"] =
                        Guid.Parse(json.RootElement.GetProperty("businessId").GetString()!);
                if (path == "/bff/business/purchase-documents/read") {
                    context.Items["catalog-business-id"] =
                        Guid.Parse(json.RootElement.GetProperty("businessId").GetString()!);
                    context.Items["purchase-document-id"] =
                        Guid.Parse(json.RootElement.GetProperty("documentId").GetString()!);
                }
                if (path == "/bff/business/catalog-items/create") {
                    context.Items["catalog-business-id"] = Guid.Parse(json.RootElement.GetProperty("businessId").GetString()!);
                    context.Items["catalog-item"] = json.RootElement.GetProperty("item").Clone();
                    context.Items["catalog-idempotency-key"] = InventoryIdempotencyKey(context);
                }
                if (path == "/bff/business/catalog-items/read") {
                    context.Items["catalog-business-id"] = Guid.Parse(json.RootElement.GetProperty("businessId").GetString()!);
                    context.Items["catalog-item-id"] = Guid.Parse(json.RootElement.GetProperty("itemId").GetString()!);
                }
                if (path == "/bff/business/purchase-references/create") {
                    context.Items["catalog-business-id"] =
                        Guid.Parse(json.RootElement.GetProperty("businessId").GetString()!);
                    context.Items["purchase-reference-input"] = json.RootElement.Clone();
                    context.Items["purchase-reference-idempotency-key"] = InventoryIdempotencyKey(context);
                }
                if (path == "/bff/business/purchase-references/read") {
                    context.Items["catalog-business-id"] =
                        Guid.Parse(json.RootElement.GetProperty("businessId").GetString()!);
                    context.Items["purchase-reference-id"] =
                        Guid.Parse(json.RootElement.GetProperty("referenceId").GetString()!);
                }
                if (path == "/bff/business/purchase-references/history") {
                    context.Items["catalog-business-id"] =
                        Guid.Parse(json.RootElement.GetProperty("businessId").GetString()!);
                    context.Items["purchase-reference-history-item-code"] =
                        json.RootElement.GetProperty("itemCode").GetString()!;
                }
                if (path.StartsWith("/bff/business/manual-rates/", StringComparison.Ordinal)) {
                    context.Items["manual-rate-business-id"] =
                        Guid.Parse(json.RootElement.GetProperty("businessId").GetString()!);
                    context.Items["manual-rate-input"] = json.RootElement.Clone();
                    if (path == "/bff/business/manual-rates/publish") {
                        try {
                            context.Items["manual-rate-idempotency-key"] = InventoryIdempotencyKey(context);
                        } catch (JsonException) {
                            await Error(context, 400, "VALIDATION_FAILED");
                            return;
                        }
                    }
                }
                if (path is "/bff/inventory/items/register" or "/bff/inventory/events/record"
                    or "/bff/inventory/purchase-receipts/create") {
                    context.Items["inventory-business-id"] = Guid.Parse(json.RootElement.GetProperty("businessId").GetString()!);
                    context.Items["inventory-idempotency-key"] = InventoryIdempotencyKey(context);
                    if (path == "/bff/inventory/items/register")
                        context.Items["inventory-item"] = json.RootElement.GetProperty("item").Clone();
                    else if (path == "/bff/inventory/events/record") {
                        context.Items["inventory-item-id"] = Guid.Parse(json.RootElement.GetProperty("itemId").GetString()!);
                        context.Items["inventory-event"] = json.RootElement.GetProperty("event").Clone();
                    } else {
                        context.Items["inventory-item-id"] = Guid.Parse(json.RootElement.GetProperty("itemId").GetString()!);
                        context.Items["purchase-receipt-input"] = json.RootElement.Clone();
                    }
                }
                if (path.StartsWith("/bff/finance/", StringComparison.Ordinal)) {
                    context.Items["finance-business-id"] = Guid.Parse(json.RootElement.GetProperty("businessId").GetString()!);
                    if (path is "/bff/finance/obligations/create" or "/bff/finance/payments/create"
                        or "/bff/finance/payments/confirm" or "/bff/finance/payments/reject") {
                        context.Items["finance-idempotency-key"] = InventoryIdempotencyKey(context);
                    }
                    if (path is "/bff/finance/payments/confirm" or "/bff/finance/payments/reject"
                        or "/bff/finance/payments/read")
                        context.Items["finance-payment-id"] = Guid.Parse(json.RootElement.GetProperty("paymentId").GetString()!);
                    if (json.RootElement.TryGetProperty("partyType", out var financePartyType))
                        context.Items["finance-party-type"] = financePartyType.GetString();
                    if (json.RootElement.TryGetProperty("partyId", out var financePartyId))
                        context.Items["finance-party-id"] = Guid.Parse(financePartyId.GetString()!);
                    context.Items["finance-input"] = json.RootElement.Clone();
                }
                if (path == "/bff/login") context.Items["browser-login"] = new LoginRequest(
                    json.RootElement.TryGetProperty("email", out var e) ? e.GetString()!.ToLowerInvariant() : null,
                    json.RootElement.TryGetProperty("mobile", out var m) ? NormalizeMobile(m.GetString()!) : null,
                    json.RootElement.GetProperty("password").GetString()!);
            } catch (JsonException) { await Error(context, 400, "VALIDATION_FAILED"); return; }
            if (!isRegistration && !anonymousRecovery && !anonymousPlatformReferralResolve
                && path != "/bff/login" && context.User.Identity?.IsAuthenticated != true) {
                ClearCookies(context); await Error(context, 401, "REAUTHENTICATION_REQUIRED"); return;
            }
            if ((isRegistration || anonymousRecovery || path == "/bff/login") && context.User.Identity?.IsAuthenticated == true) {
                await Error(context, 409, "SESSION_ALREADY_ACTIVE"); return;
            }
            if (isRegistration && path == "/bff/register"
                && ((JsonElement)context.Items["browser-registration"]!).TryGetProperty("platformReferralToken", out _)
                && !configuration.PlatformReferralEnabled)
            { await Error(context, 404, "NOT_FOUND"); return; }
            // Explicit opt-in for private account acceptance; public deployment remains rejected at startup.
            if (!settings.GetValue("Bff:AccountsEnabled", false)) { await Error(context, 503, "BFF_UNAVAILABLE"); return; }
            if (isRegistration) await registration.Handle(context, path, (JsonElement)context.Items["browser-registration"]!);
            else if (isRecovery) await recovery.Handle(context, path, (JsonElement)context.Items["browser-recovery"]!);
            else if (isPlatformReferral) await platformReferrals.Handle(
                context, path, (JsonElement)context.Items["platform-referral-body"]!);
            else if (path is "/bff/business/read" or "/bff/business/list"
                or "/bff/business/create" or "/bff/business/capability-options"
                or "/bff/business/capabilities"
                or "/bff/business/invitations/accept" or "/bff/business/invitations/issue"
                or "/bff/business/invitations/revoke"
                or "/bff/business/customer-invitation-permission"
                or "/bff/business/customers/introducer-approval"
                or "/bff/business/customers/introducer-rejection"
                or "/bff/business/customers/introductions"
                or "/bff/business/customers/relationship-status"
                or "/bff/business/customers/list" or "/bff/business/customers/detail"
                or "/bff/business/customers/trade-access"
                or "/bff/business/purchase-documents/create" or "/bff/business/purchase-documents/list"
                or "/bff/business/purchase-documents/read"
                or "/bff/business/catalog-items/create" or "/bff/business/catalog-items/read"
                or "/bff/business/purchase-references/create" or "/bff/business/purchase-references/read"
                or "/bff/business/purchase-references/history"
                or "/bff/business/manual-rates/preview" or "/bff/business/manual-rates/publish"
                or "/bff/business/manual-rates/current" or "/bff/business/manual-rates/history") {
                if (!configuration.BusinessReadEnabled) { await Error(context, 503, "BFF_UNAVAILABLE"); return; }
                if (path is "/bff/business/catalog-items/create" or "/bff/business/catalog-items/read"
                    or "/bff/business/purchase-references/create" or "/bff/business/purchase-references/read"
                    or "/bff/business/purchase-references/history") {
                    if (!configuration.CommerceCatalogEnabled) { await Error(context, 503, "BFF_UNAVAILABLE"); return; }
                    var businessId = (Guid)context.Items["catalog-business-id"]!;
                    if (path == "/bff/business/catalog-items/create")
                        await commerceCatalog.Create(context, businessId,
                            (JsonElement)context.Items["catalog-item"]!,
                            (string)context.Items["catalog-idempotency-key"]!);
                    else if (path == "/bff/business/catalog-items/read")
                        await commerceCatalog.Read(context, businessId, (Guid)context.Items["catalog-item-id"]!);
                    else if (path == "/bff/business/purchase-references/create")
                        await commerceCatalog.DefinePurchaseReference(context, businessId,
                            (JsonElement)context.Items["purchase-reference-input"]!,
                            (string)context.Items["purchase-reference-idempotency-key"]!);
                    else if (path == "/bff/business/purchase-references/read")
                        await commerceCatalog.ReadPurchaseReference(context, businessId,
                            (Guid)context.Items["purchase-reference-id"]!);
                    else
                        await commerceCatalog.ReadPurchaseReferenceHistory(context, businessId,
                            (string)context.Items["purchase-reference-history-item-code"]!);
                    return;
                }
                if (path.StartsWith("/bff/business/manual-rates/", StringComparison.Ordinal)) {
                    if (!configuration.TradingManualRatesEnabled) {
                        await Error(context, 503, "BFF_UNAVAILABLE");
                        return;
                    }
                    var businessId = (Guid)context.Items["manual-rate-business-id"]!;
                    var input = (JsonElement)context.Items["manual-rate-input"]!;
                    if (path == "/bff/business/manual-rates/preview")
                        await commerceCatalog.PreviewManualRate(context, businessId, input);
                    else if (path == "/bff/business/manual-rates/publish")
                        await commerceCatalog.PublishManualRate(context, businessId, input,
                            (string)context.Items["manual-rate-idempotency-key"]!);
                    else if (path == "/bff/business/manual-rates/current")
                        await commerceCatalog.ReadCurrentManualRate(context, businessId, input);
                    else
                        await commerceCatalog.ReadManualRateHistory(context, businessId, input);
                    return;
                }
                if (path is "/bff/business/customers/list" or "/bff/business/customers/detail"
                    or "/bff/business/customers/trade-access") {
                    if (!configuration.BusinessReadEnabled) { await Error(context, 503, "BFF_UNAVAILABLE"); return; }
                    var customerBusinessId = (Guid)context.Items["business-id"]!;
                    if (path == "/bff/business/customers/list")
                        await businessRead.ListCustomers(context, customerBusinessId);
                    else if (path == "/bff/business/customers/detail")
                        await businessRead.GetCustomer(context, customerBusinessId,
                            (Guid)context.Items["business-customer-person-id"]!);
                    else
                        await businessRead.SetTradeAccess(context, customerBusinessId,
                            (Guid)context.Items["business-customer-person-id"]!,
                            (JsonElement)context.Items["trade-access-command"]!,
                            (string)context.Items["trade-access-request-id"]!);
                    return;
                }
                if (path.StartsWith("/bff/business/purchase-documents/", StringComparison.Ordinal)) {
                    if (!configuration.CommerceCatalogEnabled) { await Error(context, 503, "BFF_UNAVAILABLE"); return; }
                    var documentBusinessId = (Guid)context.Items["catalog-business-id"]!;
                    if (path == "/bff/business/purchase-documents/create")
                        await commerceCatalog.CreatePurchaseDocument(context, documentBusinessId,
                            (JsonElement)context.Items["purchase-document-input"]!,
                            (string)context.Items["purchase-document-idempotency-key"]!);
                    else if (path == "/bff/business/purchase-documents/read")
                        await commerceCatalog.ReadPurchaseDocument(context, documentBusinessId,
                            (Guid)context.Items["purchase-document-id"]!);
                    else
                        await commerceCatalog.ListPurchaseDocuments(context, documentBusinessId);
                    return;
                }
                if (path == "/bff/business/list") await businessRead.List(context);
                else if (path == "/bff/business/capability-options")
                    await businessRead.ListCapabilityDefinitions(context);
                else if (path == "/bff/business/create") {
                    if (!configuration.BusinessCreationEnabled) { await Error(context, 503, "BFF_UNAVAILABLE"); return; }
                    await businessRead.CreateBusiness(context,
                        (JsonElement)context.Items["business-create-body"]!,
                        (string)context.Items["business-create-request-id"]!);
                }
                else if (path == "/bff/business/capabilities") {
                    if (!configuration.BusinessCapabilityConfigurationEnabled) { await Error(context, 503, "BFF_UNAVAILABLE"); return; }
                    await businessRead.ConfigureCapabilities(context,
                        (JsonElement)context.Items["business-capabilities"]!,
                        (Guid)context.Items["business-capabilities-request-id"]!);
                }
                else if (path == "/bff/business/invitations/accept") {
                    if (!configuration.BusinessInvitationAcceptanceEnabled) { await Error(context, 503, "BFF_UNAVAILABLE"); return; }
                    await businessRead.AcceptInvitation(context, (string)context.Items["business-invitation-token"]!);
                } else if (path == "/bff/business/invitations/issue") {
                    if (!configuration.BusinessInvitationIssuanceEnabled) { await Error(context, 503, "BFF_UNAVAILABLE"); return; }
                    await businessRead.IssueInvitation(context, (JsonElement)context.Items["business-invitation-issue"]!);
                } else if (path == "/bff/business/invitations/revoke") {
                    if (!configuration.BusinessInvitationIssuanceEnabled) { await Error(context, 503, "BFF_UNAVAILABLE"); return; }
                    await businessRead.RevokeInvitation(context, (Guid)context.Items["business-id"]!,
                        (Guid)context.Items["business-invitation-id"]!);
                } else if (path == "/bff/business/customer-invitation-permission") {
                    if (!configuration.BusinessInvitationIssuanceEnabled) { await Error(context, 503, "BFF_UNAVAILABLE"); return; }
                    await businessRead.SetCustomerInvitationPermission(
                        context, (JsonElement)context.Items["business-invitation-permission"]!);
                } else if (path == "/bff/business/customers/introducer-approval") {
                    if (!configuration.BusinessCustomerIntroducerApprovalEnabled) { await Error(context, 503, "BFF_UNAVAILABLE"); return; }
                    await businessRead.ApproveCustomerIntroducer(context, (Guid)context.Items["business-id"]!,
                        (Guid)context.Items["business-customer-person-id"]!);
                } else if (path == "/bff/business/customers/introducer-rejection") {
                    if (!configuration.BusinessCustomerIntroducerApprovalEnabled) { await Error(context, 503, "BFF_UNAVAILABLE"); return; }
                    await businessRead.RejectCustomerIntroducer(context, (Guid)context.Items["business-id"]!,
                        (Guid)context.Items["business-customer-person-id"]!);
                } else if (path == "/bff/business/customers/introductions") {
                    if (!configuration.BusinessCustomerIntroductionsEnabled) { await Error(context, 503, "BFF_UNAVAILABLE"); return; }
                    await businessRead.ListIntroductions(context, (Guid)context.Items["business-id"]!);
                } else if (path == "/bff/business/customers/relationship-status") {
                    if (!configuration.BusinessInvitationAcceptanceEnabled) { await Error(context, 503, "BFF_UNAVAILABLE"); return; }
                    await businessRead.GetMyCustomerRelationshipStatus(context, (Guid)context.Items["business-id"]!);
                } else await businessRead.Handle(context, (Guid)context.Items["business-id"]!);
            }
            else if (path is "/bff/inventory/items/register" or "/bff/inventory/events/record"
                or "/bff/inventory/purchase-receipts/create") {
                if (!configuration.InventoryWriteEnabled) { await Error(context, 503, "BFF_UNAVAILABLE"); return; }
                var businessId = (Guid)context.Items["inventory-business-id"]!;
                if (path == "/bff/inventory/purchase-receipts/create")
                    await inventoryWrite.RecordPurchaseReceipt(context, businessId,
                        (Guid)context.Items["inventory-item-id"]!, (JsonElement)context.Items["purchase-receipt-input"]!,
                        (string)context.Items["inventory-idempotency-key"]!);
                else {
                    var key = (string)context.Items["inventory-idempotency-key"]!;
                    if (path == "/bff/inventory/items/register")
                        await inventoryWrite.RegisterItem(context, businessId,
                            (JsonElement)context.Items["inventory-item"]!, key);
                    else
                        await inventoryWrite.RecordEvent(context, businessId,
                            (Guid)context.Items["inventory-item-id"]!,
                            (JsonElement)context.Items["inventory-event"]!, key);
                }
            }
            else if (path.StartsWith("/bff/finance/", StringComparison.Ordinal)) {
                if (!configuration.FinanceEnabled) { await Error(context, 503, "BFF_UNAVAILABLE"); return; }
                var financeBusinessId = (Guid)context.Items["finance-business-id"]!;
                var financeInput = (JsonElement)context.Items["finance-input"]!;
                if (path == "/bff/finance/obligations/create")
                    await finance.RecordObligation(context, financeBusinessId, financeInput,
                        (string)context.Items["finance-idempotency-key"]!);
                else if (path == "/bff/finance/obligations/list")
                    await finance.ListObligations(context, financeBusinessId, PartyTypeItem(context), PartyIdItem(context));
                else if (path == "/bff/finance/payments/create")
                    await finance.RecordPayment(context, financeBusinessId, financeInput,
                        (string)context.Items["finance-idempotency-key"]!);
                else if (path == "/bff/finance/payments/confirm")
                    await finance.ConfirmPayment(context, financeBusinessId,
                        (Guid)context.Items["finance-payment-id"]!, financeInput,
                        (string)context.Items["finance-idempotency-key"]!);
                else if (path == "/bff/finance/payments/reject")
                    await finance.RejectPayment(context, financeBusinessId,
                        (Guid)context.Items["finance-payment-id"]!, financeInput,
                        (string)context.Items["finance-idempotency-key"]!);
                else if (path == "/bff/finance/payments/read")
                    await finance.GetPayment(context, financeBusinessId, (Guid)context.Items["finance-payment-id"]!);
                else if (path == "/bff/finance/payments/list")
                    await finance.ListPayments(context, financeBusinessId, PartyTypeItem(context), PartyIdItem(context));
                else if (path == "/bff/finance/balances/read")
                    await finance.GetPartyBalance(context, financeBusinessId,
                        (string)context.Items["finance-party-type"]!, (Guid)context.Items["finance-party-id"]!,
                        financeInput.GetProperty("currency").GetString()!);
                else
                    await finance.ListPartyLedger(context, financeBusinessId,
                        (string)context.Items["finance-party-type"]!, (Guid)context.Items["finance-party-id"]!,
                        financeInput.TryGetProperty("limit", out var limit) ? limit.GetInt32() : 100);
            }
            else await accounts.Handle(context, path);
        } catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { }
        catch (Exception) { if (!context.Response.HasStarted) await Error(context, 503, "BFF_UNAVAILABLE"); else context.Abort(); }
    }
    private bool TrustedTransport(HttpContext context) => context.Request.IsHttps
        && context.Request.Host.Value == configuration.ExternalOrigin.Authority;
    private static async Task Principal(HttpContext context)
    {
        var result = await context.AuthenticateAsync(OpaqueSessionHandler.SchemeName);
        if (result.Failure is not null) throw new InvalidOperationException("Session resolution unavailable.");
        context.User = result.Principal ?? new ClaimsPrincipal(new ClaimsIdentity());
    }
    private static bool ValidBody(string path, JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object) return false;
        var names = body.EnumerateObject().Select(property => property.Name).ToArray();
        if (names.Distinct(StringComparer.Ordinal).Count() != names.Length) return false;
        if (path != "/bff/login") return names.Length == 0;
        if (names.Any(name => name is not ("email" or "mobile" or "password")) || names.Length != 2
            || !body.TryGetProperty("password", out var password) || password.ValueKind != JsonValueKind.String
            || password.GetString() is not {Length: >= 1 and <= 128}) return false;
        if (body.TryGetProperty("email", out var email)) {
            var value = email.ValueKind == JsonValueKind.String ? email.GetString() : null;
            return value is {Length: >= 3 and <= 254} && value.Contains('@') && !value.Any(char.IsWhiteSpace)
                && MailAddress.TryCreate(value, out var parsed) && parsed.Address == value;
        }
        var mobile = body.GetProperty("mobile");
        if (mobile.ValueKind != JsonValueKind.String || mobile.GetString() is not {Length: >= 7 and <= 32} number
            || !Regex.IsMatch(number, @"\A[+0-9۰-۹٠-٩ ()-]+\z")) return false;
        var canonical = NormalizeMobile(number);
        return Regex.IsMatch(canonical, @"\A\+989[0-9]{9}\z");
    }
    private static bool ValidBusinessReadBody(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object) return false;
        var properties = body.EnumerateObject().ToArray();
        return properties.Length == 1 && properties[0].NameEquals("businessId")
            && properties[0].Value.ValueKind == JsonValueKind.String
            && Guid.TryParseExact(properties[0].Value.GetString(), "D", out var id)
            && id != Guid.Empty;
    }
    private static bool ValidBusinessCreationBody(JsonElement body)
    {
        if (!ExactProperties(body, "displayName", "capabilities")
            || body.GetProperty("displayName").ValueKind != JsonValueKind.String
            || body.GetProperty("displayName").GetString() is not { Length: > 0 and <= 100 }) return false;
        var capabilities = body.GetProperty("capabilities");
        return capabilities.ValueKind == JsonValueKind.Array
            && capabilities.GetArrayLength() is > 0 and <= 32
            && capabilities.EnumerateArray().All(value => value.ValueKind == JsonValueKind.String
                && Regex.IsMatch(value.GetString() ?? "", @"\A[A-Z][A-Z0-9_]{0,63}\z"))
            && capabilities.EnumerateArray().Select(value => value.GetString())
                .Distinct(StringComparer.Ordinal).Count() == capabilities.GetArrayLength();
    }
    private static bool ValidBusinessCapabilityConfigurationBody(JsonElement body)
    {
        if (!ExactProperties(body, "businessId", "capabilities")
            || !ValidUuid(body.GetProperty("businessId"))) return false;
        var capabilities = body.GetProperty("capabilities");
        if (capabilities.ValueKind != JsonValueKind.Array || capabilities.GetArrayLength() > 32) return false;
        var keys = new List<string>();
        foreach (var capability in capabilities.EnumerateArray()) {
            if (capability.ValueKind != JsonValueKind.String
                || !Regex.IsMatch(capability.GetString() ?? "", @"\A[A-Z][A-Z0-9_]{0,63}\z")) return false;
            keys.Add(capability.GetString()!);
        }
        return keys.Distinct(StringComparer.Ordinal).Count() == keys.Count;
    }
    private static bool ValidBusinessInvitationAcceptBody(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object) return false;
        var properties = body.EnumerateObject().ToArray();
        return properties.Length == 1 && properties[0].NameEquals("token")
            && properties[0].Value.ValueKind == JsonValueKind.String
            && Regex.IsMatch(properties[0].Value.GetString() ?? "", @"\A[A-Za-z0-9_-]{43}\z");
    }
    private static bool ValidBusinessCustomerIntroducerApprovalBody(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object) return false;
        var properties = body.EnumerateObject().ToArray();
        return properties.Length == 2
            && properties.Any(property => property.NameEquals("businessId"))
            && properties.Any(property => property.NameEquals("customerPersonId"))
            && body.GetProperty("businessId").ValueKind == JsonValueKind.String
            && Guid.TryParseExact(body.GetProperty("businessId").GetString(), "D", out var businessId)
            && businessId != Guid.Empty
            && body.GetProperty("customerPersonId").ValueKind == JsonValueKind.String
            && Guid.TryParseExact(body.GetProperty("customerPersonId").GetString(), "D", out var customerPersonId)
            && customerPersonId != Guid.Empty;
    }
    private static bool ValidBusinessInvitationIssueBody(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object
            || !body.TryGetProperty("businessId", out var businessIdValue)
            || businessIdValue.ValueKind != JsonValueKind.String
            || !Guid.TryParseExact(businessIdValue.GetString(), "D", out var businessId)
            || businessId == Guid.Empty
            || !body.TryGetProperty("purpose", out var purposeValue)
            || purposeValue.ValueKind != JsonValueKind.String
            || purposeValue.GetString() is not ("CUSTOMER" or "STAFF")
            || !body.TryGetProperty("expiresAt", out var expiresAtValue)
            || expiresAtValue.ValueKind != JsonValueKind.String
            || !Regex.IsMatch(expiresAtValue.GetString() ?? "",
                @"\A\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d{1,3})?(?:Z|[+-]\d{2}:\d{2})\z")
            || !DateTimeOffset.TryParse(expiresAtValue.GetString(), CultureInfo.InvariantCulture,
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

    private static bool ValidBusinessInvitationRevokeBody(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object) return false;
        var properties = body.EnumerateObject().ToArray();
        return properties.Length == 2
            && properties.All(property => property.Name is "businessId" or "invitationId")
            && body.TryGetProperty("businessId", out var businessIdValue)
            && businessIdValue.ValueKind == JsonValueKind.String
            && Guid.TryParseExact(businessIdValue.GetString(), "D", out var businessId)
            && businessId != Guid.Empty
            && body.TryGetProperty("invitationId", out var invitationIdValue)
            && invitationIdValue.ValueKind == JsonValueKind.String
            && Guid.TryParseExact(invitationIdValue.GetString(), "D", out var invitationId)
            && invitationId != Guid.Empty;
    }

    private static bool ValidBusinessCustomerInvitationPermissionBody(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object) return false;
        var properties = body.EnumerateObject().ToArray();
        return properties.Length == 3
            && properties.All(property => property.Name is "businessId" or "customerPersonId" or "enabled")
            && body.TryGetProperty("businessId", out var businessIdValue)
            && businessIdValue.ValueKind == JsonValueKind.String
            && Guid.TryParseExact(businessIdValue.GetString(), "D", out var businessId)
            && businessId != Guid.Empty
            && body.TryGetProperty("customerPersonId", out var customerPersonIdValue)
            && customerPersonIdValue.ValueKind == JsonValueKind.String
            && Guid.TryParseExact(customerPersonIdValue.GetString(), "D", out var customerPersonId)
            && customerPersonId != Guid.Empty
            && body.TryGetProperty("enabled", out var enabledValue)
            && enabledValue.ValueKind is JsonValueKind.True or JsonValueKind.False;
    }
    private static bool ValidBusinessCustomerDetailBody(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object) return false;
        var properties = body.EnumerateObject().ToArray();
        return properties.Length == 2
            && properties.All(property => property.Name is "businessId" or "personId")
            && ValidUuid(body.GetProperty("businessId"))
            && ValidUuid(body.GetProperty("personId"));
    }
    private static bool ValidBusinessCustomerTradeAccessBody(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object) return false;
        var names = body.EnumerateObject().Select(property => property.Name).ToArray();
        if (names.Length != 6 || names.Distinct(StringComparer.Ordinal).Count() != 6
            || names.Any(name => name is not ("businessId" or "personId" or "requestId"
                or "action" or "reasonCode" or "reasonText"))) return false;
        if (!ValidUuid(body.GetProperty("businessId")) || !ValidUuid(body.GetProperty("personId"))
            || !ValidUuid(body.GetProperty("requestId"))) return false;
        var action = body.GetProperty("action");
        var reasonCode = body.GetProperty("reasonCode");
        var reasonText = body.GetProperty("reasonText");
        return action.ValueKind == JsonValueKind.String && action.GetString() is "SUSPEND" or "RESUME"
            && reasonCode.ValueKind == JsonValueKind.String
            && reasonCode.GetString() is "OWNER_DECISION" or "CUSTOMER_REQUEST" or "COMPLIANCE" or "CORRECTION"
            && reasonText.ValueKind == JsonValueKind.String
            && reasonText.GetString() is { Length: >= 8 and <= 500 } text && !text.Any(char.IsControl);
    }
    private static bool ValidBusinessDocumentReadBody(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object) return false;
        var properties = body.EnumerateObject().ToArray();
        return properties.Length == 2
            && properties.All(property => property.Name is "businessId" or "documentId")
            && ValidUuid(body.GetProperty("businessId"))
            && ValidUuid(body.GetProperty("documentId"));
    }
    private static bool ValidPurchaseDocumentCreateBody(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object) return false;
        var names = body.EnumerateObject().Select(property => property.Name).ToArray();
        if (names.Length != 14 || names.Distinct(StringComparer.Ordinal).Count() != 14
            || names.Any(name => name is not ("businessId" or "documentType" or "documentReference"
                or "sourceOrigin" or "purchaseDate" or "itemCode" or "referenceType" or "referenceCode"
                or "quantity" or "basis" or "currency" or "owner" or "seller" or "actualWeight"))) return false;
        if (!ValidUuid(body.GetProperty("businessId"))) return false;
        var seller = body.GetProperty("seller");
        if (seller.ValueKind == JsonValueKind.Object) {
            if (!ExactProperties(seller, "type", "id", "displayName")
                || seller.GetProperty("type").ValueKind != JsonValueKind.String
                || seller.GetProperty("type").GetString() is not ("PERSON" or "COMPANY")
                || !ValidUuid(seller.GetProperty("id"))
                || seller.GetProperty("displayName").ValueKind != JsonValueKind.String
                || seller.GetProperty("displayName").GetString() is not { } sellerName
                || sellerName.Normalize(System.Text.NormalizationForm.FormC).Trim() is not { Length: >= 2 and <= 200 } normalized
                || normalized.Any(char.IsControl)) return false;
        } else if (seller.ValueKind != JsonValueKind.Null) return false;
        var actualWeight = body.GetProperty("actualWeight");
        if (actualWeight.ValueKind == JsonValueKind.String) {
            if (!Regex.IsMatch(actualWeight.GetString() ?? "", @"\A[1-9][0-9]*(?:\.[0-9]{1,6})?\z")
                && !Regex.IsMatch(actualWeight.GetString() ?? "", @"\A0\.[0-9]{0,5}[1-9][0-9]{0,4}\z")) return false;
        } else if (actualWeight.ValueKind != JsonValueKind.Null) return false;
        bool Text(string name, int min, int max) => body.GetProperty(name).ValueKind == JsonValueKind.String
            && body.GetProperty(name).GetString() is { } value
            && value.Length >= min && value.Length <= max && !value.Any(char.IsControl);
        if (!(body.GetProperty("documentType").GetString() is "OPENING" or "PURCHASE")
            || !Text("documentReference", 3, 64) || !Text("sourceOrigin", 2, 200)
            || !Text("itemCode", 1, 64) || !Text("quantity", 1, 32)
            || !(body.GetProperty("currency").GetString() is "IRR" or "TOMAN")) return false;
        var purchaseDate = body.GetProperty("purchaseDate");
        if (purchaseDate.ValueKind != JsonValueKind.String
            || !Regex.IsMatch(purchaseDate.GetString() ?? "", @"\A\d{4}-\d{2}-\d{2}\z")) return false;
        var basis = body.GetProperty("basis");
        if (basis.ValueKind != JsonValueKind.Object) return false;
        var basisNames = basis.EnumerateObject().Select(property => property.Name).ToArray();
        if (basisNames.Length != 2 || basisNames.Any(name => name is not ("type" or "amount"))) return false;
        if (!(basis.GetProperty("type").GetString() is "TOTAL_AMOUNT" or "UNIT_PRICE")
            || basis.GetProperty("amount").ValueKind != JsonValueKind.String
            || !Regex.IsMatch(basis.GetProperty("amount").GetString() ?? "", @"\A[1-9][0-9]{0,17}\z")) return false;
        var owner = body.GetProperty("owner");
        if (owner.ValueKind != JsonValueKind.Object) return false;
        var ownerNames = owner.EnumerateObject().Select(property => property.Name).ToArray();
        if (ownerNames.Length != 2 || ownerNames.Any(name => name is not ("type" or "id"))) return false;
        if (owner.GetProperty("type").GetString() != "BUSINESS" || !ValidUuid(owner.GetProperty("id"))) return false;
        if (owner.GetProperty("id").GetString()!.ToLowerInvariant()
            != body.GetProperty("businessId").GetString()!.ToLowerInvariant()) return false;
        var referenceType = body.GetProperty("referenceType");
        var referenceCode = body.GetProperty("referenceCode");
        var hasType = referenceType.ValueKind != JsonValueKind.Null;
        var hasCode = referenceCode.ValueKind != JsonValueKind.Null;
        if (hasType != hasCode) return false;
        return !hasType || referenceType.GetString() is "LOT" or "UNIQUE_PIECE"
            && referenceCode.ValueKind == JsonValueKind.String
            && Regex.IsMatch(referenceCode.GetString() ?? "", @"\A[A-Za-z0-9][A-Za-z0-9._-]{0,63}\z");
    }
    private static string? PartyTypeItem(HttpContext context)
        => context.Items.TryGetValue("finance-party-type", out var value) ? value as string : null;
    private static string? PartyIdItem(HttpContext context)
        => context.Items.TryGetValue("finance-party-id", out var value) ? ((Guid)value!).ToString("D") : null;
    private static bool ValidPurchaseReceiptCreateBody(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object) return false;
        var names = body.EnumerateObject().Select(property => property.Name).ToArray();
        if (names.Distinct(StringComparer.Ordinal).Count() != names.Length
            || names.Any(name => name is not ("businessId" or "itemId" or "purchaseDocument"
                or "quantity" or "reason" or "owner"))) return false;
        if (!ValidUuid(body.GetProperty("businessId")) || !ValidUuid(body.GetProperty("itemId"))) return false;
        if (body.GetProperty("quantity").ValueKind != JsonValueKind.String
            || !Regex.IsMatch(body.GetProperty("quantity").GetString() ?? "", @"\A[0-9]+(?:\.[0-9]{1,6})?\z")) return false;
        if (body.GetProperty("reason").ValueKind != JsonValueKind.String
            || body.GetProperty("reason").GetString() is not { Length: > 0 and <= 500 } reason
            || string.IsNullOrWhiteSpace(reason) || reason.Any(char.IsControl)) return false;
        var document = body.GetProperty("purchaseDocument");
        if (!ExactProperties(document, "documentId", "documentType", "seller", "quantity", "actualWeight")) return false;
        if (!ValidUuid(document.GetProperty("documentId"))
            || document.GetProperty("documentType").ValueKind != JsonValueKind.String
            || document.GetProperty("documentType").GetString() is not ("OPENING" or "PURCHASE")) return false;
        if (document.GetProperty("quantity").ValueKind != JsonValueKind.String
            || !Regex.IsMatch(document.GetProperty("quantity").GetString() ?? "", @"\A[0-9]+(?:\.[0-9]{1,6})?\z")) return false;
        var actualWeight = document.GetProperty("actualWeight");
        if (actualWeight.ValueKind == JsonValueKind.String) {
            if (!Regex.IsMatch(actualWeight.GetString() ?? "", @"\A[0-9]+(?:\.[0-9]{1,6})?\z")) return false;
        } else if (actualWeight.ValueKind != JsonValueKind.Null) return false;
        var seller = document.GetProperty("seller");
        if (seller.ValueKind == JsonValueKind.Object) {
            if (!ExactProperties(seller, "type", "id", "displayName")
                || seller.GetProperty("type").ValueKind != JsonValueKind.String
                || seller.GetProperty("type").GetString() is not ("PERSON" or "COMPANY")
                || !ValidUuid(seller.GetProperty("id"))
                || seller.GetProperty("displayName").ValueKind != JsonValueKind.String
                || seller.GetProperty("displayName").GetString() is not { } sellerName
                || sellerName.Normalize(System.Text.NormalizationForm.FormC).Trim() is not { Length: >= 2 and <= 200 }
                || sellerName.Any(char.IsControl)) return false;
        } else if (seller.ValueKind != JsonValueKind.Null) return false;
        if (body.TryGetProperty("owner", out var owner)
            && (!ExactProperties(owner, "type", "id")
                || owner.GetProperty("type").ValueKind != JsonValueKind.String
                || owner.GetProperty("type").GetString() is not ("BUSINESS" or "PERSON")
                || !ValidUuid(owner.GetProperty("id")))) return false;
        return true;
    }
    private static bool ValidFinanceBody(string path, JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object) return false;
        var names = body.EnumerateObject().Select(property => property.Name).ToArray();
        if (names.Distinct(StringComparer.Ordinal).Count() != names.Length
            || !body.TryGetProperty("businessId", out var financeBusinessId) || !ValidUuid(financeBusinessId)) return false;
        bool Present(string name) => body.TryGetProperty(name, out _);
        bool Text(string name, int min, int max) => Present(name)
            && body.GetProperty(name).ValueKind == JsonValueKind.String
            && body.GetProperty(name).GetString() is { } value && value.Length >= min && value.Length <= max;
        bool Party(string name = "party") => Present(name) && body.GetProperty(name).ValueKind == JsonValueKind.Object
            && ExactProperties(body.GetProperty(name), "type", "id", "displayName")
            && body.GetProperty(name).GetProperty("type").ValueKind == JsonValueKind.String
            && body.GetProperty(name).GetProperty("type").GetString() is "PERSON" or "COMPANY"
            && ValidUuid(body.GetProperty(name).GetProperty("id"))
            && body.GetProperty(name).GetProperty("displayName").ValueKind == JsonValueKind.String
            && body.GetProperty(name).GetProperty("displayName").GetString() is { Length: >= 1 and <= 200 };
        bool Source() => Present("source") && body.GetProperty("source").ValueKind == JsonValueKind.Object
            && ExactProperties(body.GetProperty("source"), "type", "id")
            && body.GetProperty("source").GetProperty("type").ValueKind == JsonValueKind.String
            && Regex.IsMatch(body.GetProperty("source").GetProperty("type").GetString() ?? "", @"\A[A-Z][A-Z0-9_]{0,63}\z")
            && body.GetProperty("source").GetProperty("id").ValueKind == JsonValueKind.String
            && body.GetProperty("source").GetProperty("id").GetString() is { Length: >= 1 and <= 128 };
        bool PositiveAmount(string name = "amount") => Present(name) && body.GetProperty(name).ValueKind == JsonValueKind.String
            && Regex.IsMatch(body.GetProperty(name).GetString() ?? "", @"\A[1-9][0-9]{0,18}\z");
        bool Currency(string name = "currency") => Present(name) && body.GetProperty(name).ValueKind == JsonValueKind.String
            && body.GetProperty(name).GetString() is "IRR" or "TOMAN";
        var allowed = path switch {
            "/bff/finance/obligations/create" => new[] { "businessId", "source", "obligationKind", "party",
                "currency", "amount", "direction", "issuedOn", "reason" },
            "/bff/finance/obligations/list" => new[] { "businessId", "partyType", "partyId" },
            "/bff/finance/payments/create" => new[] { "businessId", "source", "direction", "purchaseDocumentId",
                "party", "currency", "amount", "allocations", "receiptReference", "reason" },
            "/bff/finance/payments/confirm" => new[] { "businessId", "paymentId", "reason" },
            "/bff/finance/payments/reject" => new[] { "businessId", "paymentId", "reason" },
            "/bff/finance/payments/list" => new[] { "businessId", "partyType", "partyId" },
            "/bff/finance/payments/read" => new[] { "businessId", "paymentId" },
            "/bff/finance/balances/read" => new[] { "businessId", "partyType", "partyId", "currency" },
            "/bff/finance/ledger/list" => new[] { "businessId", "partyType", "partyId", "limit" },
            _ => Array.Empty<string>()
        };
        if (allowed.Length == 0 || names.Any(name => !allowed.Contains(name))) return false;
        bool PartyFields() => Present("partyType") && Present("partyId")
            && body.GetProperty("partyType").ValueKind == JsonValueKind.String
            && body.GetProperty("partyType").GetString() is "PERSON" or "COMPANY"
            && ValidUuid(body.GetProperty("partyId"));
        if (path == "/bff/finance/obligations/create") {
            if (!Source() || !Party() || !Currency() || !PositiveAmount() || !Text("reason", 1, 500)) return false;
            if (!Present("obligationKind") || body.GetProperty("obligationKind").ValueKind != JsonValueKind.String
                || body.GetProperty("obligationKind").GetString() is not ("PURCHASE" or "SALE" or "COURIER_FEE" or "OPENING")) return false;
            if (Present("direction") && (body.GetProperty("direction").ValueKind != JsonValueKind.String
                || body.GetProperty("direction").GetString() is not ("PAYABLE" or "RECEIVABLE"))) return false;
            if (Present("issuedOn") && (body.GetProperty("issuedOn").ValueKind != JsonValueKind.String
                || !Regex.IsMatch(body.GetProperty("issuedOn").GetString() ?? "", @"\A\d{4}-\d{2}-\d{2}\z"))) return false;
            return names.All(name => body.GetProperty(name).ValueKind != JsonValueKind.Undefined);
        }
        if (path is "/bff/finance/obligations/list" or "/bff/finance/payments/list") {
            return names.Length == 1 || PartyFields() && names.Length == 3;
        }
        if (path == "/bff/finance/payments/create") {
            if (!Source() || !Party() || !Currency() || !PositiveAmount() || !Text("reason", 1, 500)) return false;
            if (!Present("direction") || body.GetProperty("direction").ValueKind != JsonValueKind.String
                || body.GetProperty("direction").GetString() is not ("OUTGOING" or "INCOMING")) return false;
            if (!Present("allocations") || body.GetProperty("allocations").ValueKind != JsonValueKind.Array
                || body.GetProperty("allocations").GetArrayLength() > 20) return false;
            foreach (var allocation in body.GetProperty("allocations").EnumerateArray()) {
                if (allocation.ValueKind != JsonValueKind.Object
                    || !ExactProperties(allocation, "obligationId", "amount")
                    || !ValidUuid(allocation.GetProperty("obligationId"))
                    || allocation.GetProperty("amount").ValueKind != JsonValueKind.String
                    || !Regex.IsMatch(allocation.GetProperty("amount").GetString() ?? "", @"\A[1-9][0-9]{0,18}\z")) return false;
            }
            if (body.GetProperty("direction").GetString() == "OUTGOING") {
                if (!Present("purchaseDocumentId") || !ValidUuid(body.GetProperty("purchaseDocumentId"))
                    || body.GetProperty("allocations").GetArrayLength() == 0) return false;
            } else if (Present("purchaseDocumentId") && body.GetProperty("purchaseDocumentId").ValueKind != JsonValueKind.Null) return false;
            if (Present("receiptReference") && body.GetProperty("receiptReference").ValueKind != JsonValueKind.Null
                && !Text("receiptReference", 1, 200)) return false;
            return true;
        }
        if (path is "/bff/finance/payments/confirm" or "/bff/finance/payments/reject" or "/bff/finance/payments/read") {
            if (!Present("paymentId") || !ValidUuid(body.GetProperty("paymentId"))) return false;
            if (path == "/bff/finance/payments/read") return names.Length == 2;
            if (path == "/bff/finance/payments/reject") return Present("reason") && Text("reason", 1, 500);
            return !Present("reason") || Text("reason", 1, 500);
        }
        if (path == "/bff/finance/balances/read") return PartyFields() && Currency();
        if (path == "/bff/finance/ledger/list") {
            return PartyFields() && (!Present("limit") || body.GetProperty("limit").ValueKind == JsonValueKind.Number
                && body.GetProperty("limit").TryGetInt32(out var limit) && limit is >= 1 and <= 500);
        }
        return false;
    }
    private static string InventoryIdempotencyKey(HttpContext context)
    {
        var values = context.Request.Headers["Idempotency-Key"];
        return values.Count == 1 && Regex.IsMatch(values[0] ?? "", @"\A[A-Za-z0-9._~-]{16,128}\z")
            ? values[0]!
            : throw new JsonException("Invalid idempotency key");
    }
    private static string BusinessCreationIdempotencyKey(HttpContext context)
    {
        var values = context.Request.Headers["Idempotency-Key"];
        return values.Count == 1 && Guid.TryParseExact(values[0], "D", out var id) && id != Guid.Empty
            ? id.ToString("D")
            : throw new JsonException("Invalid Business creation idempotency key");
    }
    private static Guid BusinessCapabilityIdempotencyKey(HttpContext context)
    {
        var values = context.Request.Headers["Idempotency-Key"];
        return values.Count == 1 && Guid.TryParseExact(values[0], "D", out var id) && id != Guid.Empty
            ? id
            : throw new JsonException("Invalid Business capability idempotency key");
    }
    private static bool ValidInventoryRegisterBody(JsonElement body)
    {
        if (!ExactProperties(body, "businessId", "item")
            || !ValidUuid(body.GetProperty("businessId"))) return false;
        var item = body.GetProperty("item");
        return ExactProperties(item, "externalItemType", "externalItemId", "unit", "quantityStep")
            && item.GetProperty("externalItemType").ValueKind == JsonValueKind.String
            && item.GetProperty("externalItemType").GetString() is "PRODUCT" or "LOT" or "UNIQUE_PIECE"
            && ValidUuid(item.GetProperty("externalItemId"))
            && item.GetProperty("unit").ValueKind == JsonValueKind.String
            && item.GetProperty("unit").GetString() is "g" or "piece" or "banknote"
            && item.GetProperty("quantityStep").ValueKind == JsonValueKind.String
            && Regex.IsMatch(item.GetProperty("quantityStep").GetString()!, @"\A(?:[1-9][0-9]*|0)(?:\.[0-9]{1,6})?\z");
    }
    private static bool ValidCommerceCatalogCreateBody(JsonElement body)
    {
        if (!ExactProperties(body, "businessId", "item") || !ValidUuid(body.GetProperty("businessId")))
            return false;
        var item = body.GetProperty("item");
        if (item.ValueKind != JsonValueKind.Object
            || !item.TryGetProperty("itemType", out var typeValue) || typeValue.ValueKind != JsonValueKind.String
            || !item.TryGetProperty("code", out var codeValue) || codeValue.ValueKind != JsonValueKind.String
            || codeValue.GetString() is not { Length: > 0 and <= 64 } code
            || !Regex.IsMatch(code.Trim(), @"\A[A-Za-z0-9][A-Za-z0-9._-]{0,63}\z")
            || !item.TryGetProperty("unit", out var unitValue) || unitValue.ValueKind != JsonValueKind.String
            || !item.TryGetProperty("quantityStep", out var stepValue) || stepValue.ValueKind != JsonValueKind.String
            || !Regex.IsMatch(stepValue.GetString() ?? "", @"\A(?:[1-9][0-9]*|0)(?:\.[0-9]{1,6})?\z"))
            return false;

        var type = typeValue.GetString();
        var unit = unitValue.GetString();
        var step = stepValue.GetString();
        var supersedes = item.TryGetProperty("supersedesItemCode", out var previousCode);
        if (supersedes && (previousCode.ValueKind != JsonValueKind.String
            || !Regex.IsMatch(previousCode.GetString() ?? "", @"\A[A-Za-z0-9][A-Za-z0-9._-]{0,63}\z")))
            return false;
        bool ItemProperties(params string[] fields)
            => ExactProperties(item, supersedes ? fields.Append("supersedesItemCode").ToArray() : fields);
        if (type == "GENERAL")
            return ItemProperties("itemType", "code", "unit", "quantityStep")
                && unit is "g" or "piece" or "banknote"
                && (unit == "g" || step == "1");
        if (type == "GOLD")
            return ItemProperties("itemType", "code", "unit", "quantityStep", "karatLabel", "finenessPerThousand")
                && unit == "g" && item.GetProperty("karatLabel").ValueKind == JsonValueKind.String
                && item.GetProperty("karatLabel").GetString() is "18" or "24"
                && ValidFineness(item.GetProperty("finenessPerThousand"));
        if (type == "SILVER")
            return ItemProperties("itemType", "code", "unit", "quantityStep", "finenessPerThousand")
                && unit == "g" && ValidFineness(item.GetProperty("finenessPerThousand"));
        return type == "FOREIGN_BANKNOTE"
            && ItemProperties("itemType", "code", "unit", "quantityStep", "currency", "denomination")
            && unit == "banknote" && step == "1"
            && item.GetProperty("currency").ValueKind == JsonValueKind.String
            && item.GetProperty("currency").GetString() is "USD" or "EUR" or "AED"
            && item.GetProperty("denomination").ValueKind == JsonValueKind.String
            && Regex.IsMatch(item.GetProperty("denomination").GetString() ?? "", @"\A[1-9][0-9]{0,19}\z");
    }
    private static bool ValidFineness(JsonElement value)
        => value.ValueKind == JsonValueKind.String
            && Regex.IsMatch(value.GetString() ?? "", @"\A(?:0|[1-9][0-9]{0,3})(?:\.[0-9]{1,3})?\z");
    private static bool ValidCommerceCatalogReadBody(JsonElement body)
        => ExactProperties(body, "businessId", "itemId")
            && ValidUuid(body.GetProperty("businessId"))
            && ValidUuid(body.GetProperty("itemId"));
    private static bool ValidPurchaseReferenceCreateBody(JsonElement body)
    {
        if (!ExactProperties(body, "businessId", "referenceType", "code", "itemCode", "quantity", "purchaseBasis")
            || !ValidUuid(body.GetProperty("businessId"))
            || body.GetProperty("referenceType").ValueKind != JsonValueKind.String
            || body.GetProperty("referenceType").GetString() is not ("LOT" or "UNIQUE_PIECE")
            || body.GetProperty("code").ValueKind != JsonValueKind.String
            || !Regex.IsMatch(body.GetProperty("code").GetString() ?? "", @"\A[A-Za-z0-9][A-Za-z0-9._-]{0,63}\z")
            || body.GetProperty("itemCode").ValueKind != JsonValueKind.String
            || !Regex.IsMatch(body.GetProperty("itemCode").GetString() ?? "", @"\A[A-Za-z0-9][A-Za-z0-9._-]{0,63}\z")
            || body.GetProperty("quantity").ValueKind != JsonValueKind.String
            || !Regex.IsMatch(body.GetProperty("quantity").GetString() ?? "", @"\A(?:0|[1-9][0-9]*)(?:\.[0-9]{1,6})?\z"))
            return false;

        var basis = body.GetProperty("purchaseBasis");
        if (basis.ValueKind != JsonValueKind.Object
            || !basis.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String
            || !basis.TryGetProperty("currency", out var currency) || currency.ValueKind != JsonValueKind.String
            || currency.GetString() != "IRR"
            || !basis.TryGetProperty("amountIrr", out var amount) || amount.ValueKind != JsonValueKind.String
            || !Regex.IsMatch(amount.GetString() ?? "", @"\A[1-9][0-9]*\z"))
            return false;
        if (type.GetString() == "TOTAL_AMOUNT")
            return ExactProperties(basis, "type", "currency", "amountIrr");
        return type.GetString() == "UNIT_PRICE"
            && ExactProperties(basis, "type", "currency", "amountIrr", "perUnit")
            && basis.GetProperty("perUnit").ValueKind == JsonValueKind.String
            && basis.GetProperty("perUnit").GetString() is "g" or "piece" or "banknote";
    }
    private static bool ValidPurchaseReferenceReadBody(JsonElement body)
        => ExactProperties(body, "businessId", "referenceId")
            && ValidUuid(body.GetProperty("businessId"))
            && ValidUuid(body.GetProperty("referenceId"));
    private static bool ValidPurchaseReferenceHistoryBody(JsonElement body)
        => ExactProperties(body, "businessId", "itemCode")
            && ValidUuid(body.GetProperty("businessId"))
            && body.GetProperty("itemCode").ValueKind == JsonValueKind.String
            && Regex.IsMatch(body.GetProperty("itemCode").GetString() ?? "",
                @"\A[A-Za-z0-9][A-Za-z0-9._-]{0,63}\z");
    private static bool ValidManualRateBody(string path, JsonElement body)
    {
        var action = path.Substring(path.LastIndexOf('/') + 1);
        var properties = action switch
        {
            "preview" or "publish" => new[] { "businessId", "itemCode", "side", "amountIrr", "validUntil" },
            "current" => new[] { "businessId", "itemCode", "side" },
            "history" => new[] { "businessId", "itemCode" },
            _ => Array.Empty<string>()
        };
        if (properties.Length == 0 || !ExactProperties(body, properties)
            || !ValidUuid(body.GetProperty("businessId"))
            || body.GetProperty("itemCode").ValueKind != JsonValueKind.String
            || !Regex.IsMatch(body.GetProperty("itemCode").GetString() ?? "", @"\A[A-Za-z0-9][A-Za-z0-9._-]{0,63}\z"))
            return false;
        if (action is "preview" or "publish" or "current") {
            if (body.GetProperty("side").ValueKind != JsonValueKind.String
                || body.GetProperty("side").GetString() is not ("BUY" or "SELL")) return false;
        }
        return action is not ("preview" or "publish")
            || body.GetProperty("amountIrr").ValueKind == JsonValueKind.String
                && Regex.IsMatch(body.GetProperty("amountIrr").GetString() ?? "", @"\A[1-9][0-9]*\z")
                && body.GetProperty("validUntil").ValueKind == JsonValueKind.String
                && Regex.IsMatch(body.GetProperty("validUntil").GetString() ?? "",
                    @"\A\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d{1,3})?(?:Z|[+-]\d{2}:\d{2})\z");
    }
    private static bool ValidInventoryEventBody(JsonElement body)
    {
        if (!ExactProperties(body, "businessId", "itemId", "event")
            || !ValidUuid(body.GetProperty("businessId")) || !ValidUuid(body.GetProperty("itemId"))) return false;
        var itemEvent = body.GetProperty("event");
        if (itemEvent.ValueKind != JsonValueKind.Object
            || itemEvent.EnumerateObject().Select(property => property.Name).Distinct(StringComparer.Ordinal).Count()
                != itemEvent.EnumerateObject().Count()
            || itemEvent.EnumerateObject().Any(property => property.Name is not (
                "kind" or "quantity" or "reason" or "reference" or "owner" or "fromOwner" or "toOwner" or "relatedEventId"))
            || !itemEvent.TryGetProperty("kind", out var kind) || kind.ValueKind != JsonValueKind.String
            || kind.GetString() is not ("PHYSICAL_RECEIPT" or "PHYSICAL_ISSUE" or "PHYSICAL_ADJUSTMENT_IN"
                or "PHYSICAL_ADJUSTMENT_OUT" or "OWNER_ASSIGNMENT" or "OWNER_TRANSFER"
                or "OWNER_ADJUSTMENT_IN" or "OWNER_ADJUSTMENT_OUT")
            || !itemEvent.TryGetProperty("quantity", out var quantity) || quantity.ValueKind != JsonValueKind.String
            || !itemEvent.TryGetProperty("reason", out var reason) || reason.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(reason.GetString()) || reason.GetString()!.Length > 500
            || !itemEvent.TryGetProperty("reference", out var reference)
            || !ExactProperties(reference, "type", "id")
            || reference.GetProperty("type").ValueKind != JsonValueKind.String
            || reference.GetProperty("id").ValueKind != JsonValueKind.String
            || reference.GetProperty("id").GetString()!.Length is < 1 or > 128) return false;
        foreach (var name in new[] { "owner", "fromOwner", "toOwner" })
            if (itemEvent.TryGetProperty(name, out var owner)
                && (!ExactProperties(owner, "type", "id")
                    || owner.GetProperty("type").ValueKind != JsonValueKind.String
                    || owner.GetProperty("type").GetString() is not ("BUSINESS" or "PERSON")
                    || !ValidUuid(owner.GetProperty("id")))) return false;
        return !itemEvent.TryGetProperty("relatedEventId", out var related) || ValidUuid(related);
    }
    private static bool ExactProperties(JsonElement element, params string[] expected)
    {
        if (element.ValueKind != JsonValueKind.Object) return false;
        var properties = element.EnumerateObject().ToArray();
        return properties.Length == expected.Length
            && properties.Select(property => property.Name).Distinct(StringComparer.Ordinal).Count() == properties.Length
            && expected.All(name => element.TryGetProperty(name, out _));
    }
    private static bool ValidUuid(JsonElement value)
        => value.ValueKind == JsonValueKind.String
            && Guid.TryParseExact(value.GetString(), "D", out var id) && id != Guid.Empty;
    private static bool ValidPlatformReferralBody(string path, JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object) return false;
        var properties = body.EnumerateObject().ToArray();
        if (properties.Select(property => property.Name).Distinct(StringComparer.Ordinal).Count() != properties.Length)
            return false;
        if (path == "/bff/platform-referrals/issue")
            return properties.Length == 0;
        if (path is "/bff/platform-referrals/resolve" or "/bff/platform-referrals/accept")
            return properties.Length == 1 && properties[0].NameEquals("token")
                && properties[0].Value.ValueKind == JsonValueKind.String
                && Input.PlatformReferralToken(properties[0].Value.GetString());
        return path == "/bff/platform-referrals/revoke"
            && properties.Length == 1 && properties[0].NameEquals("invitationId")
            && properties[0].Value.ValueKind == JsonValueKind.String
            && properties[0].Value.GetString() is { } invitationId
            && invitationId.StartsWith("growth-", StringComparison.Ordinal)
            && Guid.TryParseExact(invitationId[7..], "D", out var id)
            && id != Guid.Empty;
    }
    private static bool ValidRecovery(string path, JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object) return false;
        var names=body.EnumerateObject().Select(p=>p.Name).ToArray();
        if(names.Distinct(StringComparer.Ordinal).Count()!=names.Length || !body.TryGetProperty("flowId",out var flow)
            || flow.ValueKind!=JsonValueKind.String || !Input.Secret(flow.GetString()))return false;
        bool Password(string field,int minimum)=>body.TryGetProperty(field,out var value) && value.ValueKind==JsonValueKind.String
            && value.GetString() is {Length: <=128} text && text.Length>=minimum;
        if(path=="/bff/recovery/enroll")return names.Length==3 && Password("currentPassword",1)
            && body.TryGetProperty("acceptLossRisk",out var accept) && accept.ValueKind==JsonValueKind.True;
        if(path=="/bff/password/change")return names.Length==3 && Password("currentPassword",1) && Password("newPassword",15);
        if(path=="/bff/password/reset/complete")return names.Length==4 && Password("newPassword",15)
            && body.TryGetProperty("code",out var code) && code.ValueKind==JsonValueKind.String && Regex.IsMatch(code.GetString()!,@"\A(?:[0-9]{6}|[0-9]{8})\z")
            && body.TryGetProperty("recoveryCode",out var recovery) && recovery.ValueKind==JsonValueKind.String && recovery.GetString() is {Length:<=64} value
            && Regex.IsMatch(value.Trim(),@"\A[0-9A-Fa-f]{32}\z");
        if(names.Length!=2 || names.Any(n=>n is not ("flowId" or "email" or "mobile")))return false;
        var fields=body.EnumerateObject().Where(p=>p.Name is "email" or "mobile").ToDictionary(p=>p.Name,p=>(object)p.Value);
        fields["password"]="contact validation only";
        using var contact=JsonDocument.Parse(JsonSerializer.Serialize(fields));return ValidBody("/bff/login",contact.RootElement);
    }
    private static bool ValidRegistration(string path, JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object) return false;
        var names = body.EnumerateObject().Select(p => p.Name).ToArray();
        if (names.Distinct(StringComparer.Ordinal).Count() != names.Length
            || !body.TryGetProperty("flowId", out var flow) || flow.ValueKind != JsonValueKind.String || !Input.Secret(flow.GetString())) return false;
        if (path == "/bff/register") {
            // Username is mandatory for every new browser signup; legacy trusted-API users may omit it.
            if (names.Length is not (5 or 6)
                || names.Any(n => n is not ("flowId" or "email" or "mobile" or "password" or "displayName" or "username" or "platformReferralToken"))
                || !body.TryGetProperty("displayName", out var name) || name.ValueKind != JsonValueKind.String
                || name.GetString() is not {Length: >=1 and <=100} display || string.IsNullOrWhiteSpace(display)
                || !body.TryGetProperty("password", out var password) || password.ValueKind != JsonValueKind.String
                || password.GetString() is not {Length: >=15 and <=128}) return false;
            if (!body.TryGetProperty("username", out var usernameProperty)
                || usernameProperty.ValueKind != JsonValueKind.String
                || usernameProperty.GetString() is not {Length: >=3 and <=32}) return false;
            if (body.TryGetProperty("platformReferralToken", out var referral)
                && (referral.ValueKind != JsonValueKind.String
                    || !Input.PlatformReferralToken(referral.GetString()))) return false;
            // Reuse the exact B1 contact policy after removing B2-only fields.
            using var contact = JsonDocument.Parse(JsonSerializer.Serialize(body.EnumerateObject().Where(p => p.Name is "email" or "mobile" or "password").ToDictionary(p => p.Name,p => p.Value)));
            return ValidBody("/bff/login",contact.RootElement);
        }
        if (path == "/bff/register/resend") return names.Length == 1;
        if (!body.TryGetProperty("code", out var code) || code.ValueKind != JsonValueKind.String
            || !Regex.IsMatch(code.GetString()!, @"\A[0-9]{6}\z")) return false;
        if (path != "/bff/register/complete") return names.Length == 2;
        return names.Length == 3 && body.TryGetProperty("newPassword", out var next) && next.ValueKind == JsonValueKind.String
            && next.GetString() is {Length: >=15 and <=128};
    }
    internal static string NormalizeMobile(string number)
    {
        var canonical = string.Concat(number.Select(character => character is >= '۰' and <= '۹' ? (char)('0' + character - '۰') : character is >= '٠' and <= '٩' ? (char)('0' + character - '٠') : character).Where(character => character is not (' ' or '(' or ')' or '-')));
        if (canonical.StartsWith("0098", StringComparison.Ordinal)) canonical = "+98" + canonical[4..];
        else if (canonical.StartsWith("09", StringComparison.Ordinal)) canonical = "+98" + canonical[1..];
        return canonical;
    }
    internal static void ClearCookies(HttpContext context)
    {
        foreach (var name in new[] {OpaqueSessionHandler.CookieName, "__Host-smartcore-antiforgery"})
            context.Response.Cookies.Append(name, "", new CookieOptions {Secure = true, HttpOnly = true, SameSite = SameSiteMode.Lax, Path = "/", MaxAge = TimeSpan.Zero, Expires = DateTimeOffset.UnixEpoch});
    }
    internal static async Task Error(HttpContext context, int status, string code, int retry = 60)
    {
        context.Response.StatusCode = status;
        if (status is 503 or 429) { context.Response.Headers.RetryAfter = retry.ToString(System.Globalization.CultureInfo.InvariantCulture); await context.Response.WriteAsJsonAsync(new {code, retryAfterSeconds = retry}, context.RequestAborted); }
        else await context.Response.WriteAsJsonAsync(new {code}, context.RequestAborted);
    }
}
