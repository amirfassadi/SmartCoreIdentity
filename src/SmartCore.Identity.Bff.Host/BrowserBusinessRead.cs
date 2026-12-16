using System.Text.Json;
using SmartCore.Identity.Bff;

namespace SmartCore.Identity.Bff.Host;

public sealed class BrowserBusinessRead(BffRefresh core, BusinessReadHttp business)
{
    public Task Handle(HttpContext context, Guid businessId)
        => Execute(context, (access, cancellation) => business.Get(businessId, access.AccessToken, access.SessionId, cancellation));

    public Task List(HttpContext context)
        => Execute(context, (access, cancellation) => business.List(access.AccessToken, access.SessionId, cancellation));

    public Task ListCapabilityDefinitions(HttpContext context)
        => Execute(context, (access, cancellation) =>
            business.ListCapabilityDefinitions(access.AccessToken, access.SessionId, cancellation));

    public Task CreateBusiness(HttpContext context, JsonElement body, string idempotencyKey)
        => Execute(context, (access, cancellation) =>
            business.CreateBusiness(body, idempotencyKey, access.AccessToken, access.SessionId, cancellation),
            StatusCodes.Status201Created);

    public Task ConfigureCapabilities(HttpContext context, JsonElement body, Guid requestId)
        => Execute(context, (access, cancellation) =>
            business.ConfigureCapabilities(body, requestId, access.AccessToken, access.SessionId, cancellation));

    public Task AcceptInvitation(HttpContext context, string token)
        => Execute(context, (access, cancellation) =>
            business.AcceptInvitation(token, access.AccessToken, access.SessionId, cancellation));

    public Task IssueInvitation(HttpContext context, JsonElement body)
        => Execute(context, (access, cancellation) =>
            business.IssueInvitation(body, access.AccessToken, access.SessionId, cancellation), StatusCodes.Status201Created);

    public Task RevokeInvitation(HttpContext context, Guid businessId, Guid invitationId)
        => Execute(context, (access, cancellation) =>
            business.RevokeInvitation(businessId, invitationId, access.AccessToken, access.SessionId, cancellation));

    public Task SetCustomerInvitationPermission(HttpContext context, JsonElement body)
        => Execute(context, (access, cancellation) =>
            business.SetCustomerInvitationPermission(body, access.AccessToken, access.SessionId, cancellation));

    public Task ApproveCustomerIntroducer(HttpContext context, Guid businessId, Guid customerPersonId)
        => Execute(context, (access, cancellation) =>
            business.ApproveCustomerIntroducer(businessId, customerPersonId,
                access.AccessToken, access.SessionId, cancellation));

    public Task RejectCustomerIntroducer(HttpContext context, Guid businessId, Guid customerPersonId)
        => Execute(context, (access, cancellation) =>
            business.RejectCustomerIntroducer(businessId, customerPersonId,
                access.AccessToken, access.SessionId, cancellation));

    public Task ListIntroductions(HttpContext context, Guid businessId)
        => Execute(context, (access, cancellation) =>
            business.ListIntroductions(businessId, access.AccessToken, access.SessionId, cancellation));

    public Task ListCustomers(HttpContext context, Guid businessId)
        => Execute(context, (access, cancellation) =>
            business.ListCustomers(businessId, access.AccessToken, access.SessionId, cancellation));

    public Task GetCustomer(HttpContext context, Guid businessId, Guid customerPersonId)
        => Execute(context, (access, cancellation) =>
            business.GetCustomer(businessId, customerPersonId, access.AccessToken, access.SessionId, cancellation));

    public Task SetTradeAccess(HttpContext context, Guid businessId, Guid customerPersonId,
        JsonElement command, string requestId)
        => Execute(context, (access, cancellation) =>
            business.SetTradeAccess(businessId, customerPersonId, command, requestId,
                access.AccessToken, access.SessionId, cancellation));

    public Task GetMyCustomerRelationshipStatus(HttpContext context, Guid businessId)
        => Execute(context, (access, cancellation) =>
            business.GetMyCustomerRelationshipStatus(businessId, access.AccessToken, access.SessionId, cancellation));

    private async Task Execute<T>(HttpContext context, Func<BffAccess, CancellationToken, Task<T>> read,
        int successStatusCode = StatusCodes.Status200OK)
    {
        var cancellation = context.RequestAborted;
        var cookie = context.Request.Cookies[OpaqueSessionHandler.CookieName];
        if (cookie is null)
        {
            BrowserGuard.ClearCookies(context);
            await BrowserGuard.Error(context, 401, "REAUTHENTICATION_REQUIRED");
            return;
        }

        BffAccess access;
        try
        {
            access = await core.RefreshIfDue(cookie, BffActivity.UserAction, cancellation);
        }
        catch (BffError failure)
        {
            if (failure.Code == "REAUTHENTICATION_REQUIRED")
            {
                BrowserGuard.ClearCookies(context);
                await BrowserGuard.Error(context, 401, failure.Code);
            }
            else
            {
                await BrowserGuard.Error(context, 503,
                    failure.Code == "BFF_BUSY" ? "BFF_BUSY" : "BFF_UNAVAILABLE",
                    failure.RetryAfterSeconds ?? 60);
            }
            return;
        }

        try
        {
            var result = await read(access, cancellation);
            if (await core.ResolveBrowserSession(cookie, cancellation: cancellation) is null)
            {
                BrowserGuard.ClearCookies(context);
                await BrowserGuard.Error(context, 401, "REAUTHENTICATION_REQUIRED");
                return;
            }
            context.Response.StatusCode = successStatusCode;
            await context.Response.WriteAsJsonAsync(result, cancellation);
        }
        catch (BusinessReadRejection failure) when (failure.Status == 401)
        {
            await core.RejectAccess(cookie, access.SessionId, cancellation);
            BrowserGuard.ClearCookies(context);
            await BrowserGuard.Error(context, 401, "REAUTHENTICATION_REQUIRED");
        }
        catch (BusinessReadRejection failure)
        {
            var status = failure.Status switch { 400 => 400, 403 => 403, 404 => 404, 409 => 409, _ => 503 };
            var code = status switch {
                400 => failure.Code is "INVALID_INVITATION" ? "INVALID_INVITATION" : "INVALID_REQUEST",
                403 => failure.Code is "BUSINESS_CREATION_NOT_ALLOWED" or "FORBIDDEN"
                    ? failure.Code : "FORBIDDEN",
                404 => "NOT_FOUND", 409 => failure.Code, _ => "BFF_UNAVAILABLE"
            };
            await BrowserGuard.Error(context, status, code);
        }
    }
}
