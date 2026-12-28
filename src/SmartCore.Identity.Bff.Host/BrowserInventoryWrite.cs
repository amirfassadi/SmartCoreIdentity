using System.Text.Json;
using SmartCore.Identity.Bff;

namespace SmartCore.Identity.Bff.Host;

public sealed class BrowserInventoryWrite(BffRefresh core, InventoryWriteHttp inventory)
{
    public Task RegisterItem(HttpContext context, Guid businessId, JsonElement item, string key)
        => Execute(context, (access, cancellation) => inventory.RegisterItem(
            businessId, item, key, access.AccessToken, access.SessionId, cancellation));

    public Task RecordEvent(HttpContext context, Guid businessId, Guid itemId, JsonElement itemEvent, string key)
        => Execute(context, (access, cancellation) => inventory.RecordEvent(
            businessId, itemId, itemEvent, key, access.AccessToken, access.SessionId, cancellation));

    public Task RecordPurchaseReceipt(HttpContext context, Guid businessId, Guid itemId, JsonElement input, string key)
        => Execute(context, (access, cancellation) => inventory.RecordPurchaseReceipt(
            businessId, itemId, input, key, access.AccessToken, access.SessionId, cancellation));

    private async Task Execute(HttpContext context,
        Func<BffAccess, CancellationToken, Task<InventoryWriteResponse>> write)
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
            var result = await write(access, cancellation);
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
                400 => "INVALID_REQUEST",
                403 => "FORBIDDEN",
                404 => "NOT_FOUND",
                409 => failure.Code is "IDEMPOTENCY_CONFLICT" or "ITEM_REFERENCE_MISMATCH"
                    ? failure.Code : "CONFLICT",
                _ => "BFF_UNAVAILABLE"
            };
            await BrowserGuard.Error(context, status, code);
        }
    }
}
