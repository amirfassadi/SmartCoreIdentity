using System.Text.Json;
using SmartCore.Identity.Bff;

namespace SmartCore.Identity.Bff.Host;

public sealed class BrowserFinance(BffRefresh core, FinanceHttp finance)
{
    public Task RecordObligation(HttpContext context, Guid businessId, JsonElement input, string key)
        => Execute(context, async (access, cancellation) =>
        {
            var result = await finance.RecordObligation(businessId, input, key,
                access.AccessToken, access.SessionId, cancellation);
            return (result.StatusCode, Project(result.Body));
        });

    public Task ListObligations(HttpContext context, Guid businessId, string? partyType, string? partyId)
        => Execute(context, async (access, cancellation) =>
        {
            var result = await finance.ListObligations(businessId, partyType, partyId,
                access.AccessToken, access.SessionId, cancellation);
            return (result.StatusCode, Project(result.Body));
        });

    public Task RecordPayment(HttpContext context, Guid businessId, JsonElement input, string key)
        => Execute(context, async (access, cancellation) =>
        {
            var result = await finance.RecordPayment(businessId, input, key,
                access.AccessToken, access.SessionId, cancellation);
            return (result.StatusCode, Project(result.Body));
        });

    public Task ConfirmPayment(HttpContext context, Guid businessId, Guid paymentId, JsonElement input, string key)
        => Execute(context, async (access, cancellation) =>
        {
            var result = await finance.ConfirmPayment(businessId, paymentId, input, key,
                access.AccessToken, access.SessionId, cancellation);
            return (result.StatusCode, Project(result.Body));
        });

    public Task RejectPayment(HttpContext context, Guid businessId, Guid paymentId, JsonElement input, string key)
        => Execute(context, async (access, cancellation) =>
        {
            var result = await finance.RejectPayment(businessId, paymentId, input, key,
                access.AccessToken, access.SessionId, cancellation);
            return (result.StatusCode, Project(result.Body));
        });

    public Task GetPayment(HttpContext context, Guid businessId, Guid paymentId)
        => Execute(context, async (access, cancellation) =>
        {
            var result = await finance.GetPayment(businessId, paymentId,
                access.AccessToken, access.SessionId, cancellation);
            return (result.StatusCode, Project(result.Body));
        });

    public Task ListPayments(HttpContext context, Guid businessId, string? partyType, string? partyId)
        => Execute(context, async (access, cancellation) =>
        {
            var result = await finance.ListPayments(businessId, partyType, partyId,
                access.AccessToken, access.SessionId, cancellation);
            return (result.StatusCode, Project(result.Body));
        });

    public Task GetPartyBalance(HttpContext context, Guid businessId, string partyType, Guid partyId, string currency)
        => Execute(context, async (access, cancellation) =>
        {
            var result = await finance.GetPartyBalance(businessId, partyType, partyId, currency,
                access.AccessToken, access.SessionId, cancellation);
            return (result.StatusCode, Project(result.Body));
        });

    public Task ListPartyLedger(HttpContext context, Guid businessId, string partyType, Guid partyId, int limit)
        => Execute(context, async (access, cancellation) =>
        {
            var result = await finance.ListPartyLedger(businessId, partyType, partyId, limit,
                access.AccessToken, access.SessionId, cancellation);
            return (result.StatusCode, Project(result.Body));
        });

    private static object Project(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("result", out var result))
            throw new BusinessReadRejection(503, "FINANCE_UNAVAILABLE");
        return new { result = result.Clone() };
    }

    private async Task Execute(HttpContext context,
        Func<BffAccess, CancellationToken, Task<(int StatusCode, object Body)>> operation)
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
        try { access = await core.RefreshIfDue(cookie, BffActivity.UserAction, cancellation); }
        catch (BffError failure)
        {
            if (failure.Code == "REAUTHENTICATION_REQUIRED")
            {
                BrowserGuard.ClearCookies(context);
                await BrowserGuard.Error(context, 401, failure.Code);
            }
            else
                await BrowserGuard.Error(context, 503,
                    failure.Code == "BFF_BUSY" ? "BFF_BUSY" : "BFF_UNAVAILABLE",
                    failure.RetryAfterSeconds ?? 60);
            return;
        }

        try
        {
            var result = await operation(access, cancellation);
            if (await core.ResolveBrowserSession(cookie, cancellation: cancellation) is null)
            {
                BrowserGuard.ClearCookies(context);
                await BrowserGuard.Error(context, 401, "REAUTHENTICATION_REQUIRED");
                return;
            }
            context.Response.StatusCode = result.StatusCode;
            await context.Response.WriteAsJsonAsync(result.Body, cancellation);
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
            var code = status switch
            {
                400 => failure.Code,
                403 => "FORBIDDEN",
                404 => "NOT_FOUND",
                409 => failure.Code,
                _ => "BFF_UNAVAILABLE"
            };
            await BrowserGuard.Error(context, status, code);
        }
    }
}
