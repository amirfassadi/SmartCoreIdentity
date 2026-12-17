using System.Text.Json;
using System.Text.RegularExpressions;
using SmartCore.Identity.Bff;

namespace SmartCore.Identity.Bff.Host;

public sealed class BrowserCommerceCatalog(BffRefresh core, CommerceCatalogHttp commerce)
{
    public Task Create(HttpContext context, Guid businessId, JsonElement item, string idempotencyKey)
        => Execute(context, async (access, cancellation) =>
        {
            var result = await commerce.Create(businessId, item, idempotencyKey,
                access.AccessToken, access.SessionId, cancellation);
            return (result.StatusCode, ProjectCreate(result.Body));
        });



    public Task ReadCustomerPiece(HttpContext context, Guid businessId, string code)
        => Execute(context, async (access, cancellation) =>
        {
            var result = await commerce.ReadCustomerPiece(businessId, code,
                access.AccessToken, access.SessionId, cancellation);
            var body = result.Body;
            if (body.ValueKind != JsonValueKind.Object
                || !body.TryGetProperty("piece", out var piece) || piece.ValueKind != JsonValueKind.Object
                || !piece.TryGetProperty("code", out var pieceCode) || pieceCode.ValueKind != JsonValueKind.String
                || !piece.TryGetProperty("weightGrams", out var weight) || weight.ValueKind != JsonValueKind.String
                || !piece.TryGetProperty("karatLabel", out var karat) || karat.ValueKind is not (JsonValueKind.String or JsonValueKind.Null)
                || !piece.TryGetProperty("purityPpm", out var purity) || purity.ValueKind != JsonValueKind.Number
                || !body.TryGetProperty("price", out var price) || price.ValueKind is not (JsonValueKind.Object or JsonValueKind.Null))
                throw new BusinessReadRejection(503, "COMMERCE_UNAVAILABLE");
            object? projectedPrice = null;
            if (price.ValueKind == JsonValueKind.Object)
            {
                if (!price.TryGetProperty("amountIrr", out var amount) || amount.ValueKind != JsonValueKind.String
                    || !price.TryGetProperty("currency", out var currency) || currency.GetString() != "IRR"
                    || !price.TryGetProperty("amountToman", out var toman) || toman.ValueKind != JsonValueKind.String
                    || !price.TryGetProperty("validUntil", out var validUntil) || validUntil.ValueKind != JsonValueKind.String)
                    throw new BusinessReadRejection(503, "COMMERCE_UNAVAILABLE");
                projectedPrice = new { amountIrr = amount.GetString(), amountToman = toman.GetString(), currency = "IRR", validUntil = validUntil.GetString() };
            }
            return (result.StatusCode, (object)new
            {
                piece = new { code = pieceCode.GetString(), weightGrams = weight.GetString(),
                    karatLabel = karat.ValueKind == JsonValueKind.String ? karat.GetString() : null,
                    purityPpm = purity.GetInt32() },
                price = projectedPrice
            });
        });

    public Task Read(HttpContext context, Guid businessId, Guid itemId)
        => Execute(context, async (access, cancellation) =>
        {
            var result = await commerce.Read(businessId, itemId,
                access.AccessToken, access.SessionId, cancellation);
            return (result.StatusCode, (object)new { item = ProjectItem(result.Body.GetProperty("item")) });
        });

    public Task DefinePurchaseReference(HttpContext context, Guid businessId, JsonElement input,
        string idempotencyKey)
        => Execute(context, async (access, cancellation) =>
        {
            var result = await commerce.DefinePurchaseReference(businessId, input, idempotencyKey,
                access.AccessToken, access.SessionId, cancellation);
            return (result.StatusCode, ProjectPurchaseReference(result.Body, true));
        });

    public Task ReadPurchaseReference(HttpContext context, Guid businessId, Guid referenceId)
        => Execute(context, async (access, cancellation) =>
        {
            var result = await commerce.ReadPurchaseReference(businessId, referenceId,
                access.AccessToken, access.SessionId, cancellation);
            return (result.StatusCode,
                ProjectPurchaseReference(result.Body.GetProperty("reference"), false));
        });

    public Task ReadPurchaseReferenceHistory(HttpContext context, Guid businessId, string itemCode)
        => Execute(context, async (access, cancellation) =>
        {
            var result = await commerce.ReadPurchaseReferenceHistory(businessId, itemCode,
                access.AccessToken, access.SessionId, cancellation);
            return (result.StatusCode, (object)new
            {
                references = result.Body.GetProperty("references").EnumerateArray()
                    .Select(reference => ProjectPurchaseReference(reference, false)).ToArray()
            });
        });

    public Task PreviewManualRate(HttpContext context, Guid businessId, JsonElement input)
        => Execute(context, async (access, cancellation) =>
        {
            var result = await commerce.PreviewManualRate(businessId, input,
                access.AccessToken, access.SessionId, cancellation);
            return (result.StatusCode, (object)new { preview = ProjectRate(result.Body.GetProperty("preview"), false) });
        });

    public Task PublishManualRate(HttpContext context, Guid businessId, JsonElement input, string idempotencyKey)
        => Execute(context, async (access, cancellation) =>
        {
            var result = await commerce.PublishManualRate(businessId, input, idempotencyKey,
                access.AccessToken, access.SessionId, cancellation);
            return (result.StatusCode, ProjectPublishedRate(result.Body));
        });

    public Task ReadCurrentManualRate(HttpContext context, Guid businessId, JsonElement input)
        => Execute(context, async (access, cancellation) =>
        {
            var result = await commerce.ReadCurrentManualRate(businessId, input,
                access.AccessToken, access.SessionId, cancellation);
            return (result.StatusCode, (object)new
            {
                item = ProjectItem(result.Body.GetProperty("item")),
                rate = result.Body.GetProperty("rate").ValueKind == JsonValueKind.Null
                    ? null : ProjectRate(result.Body.GetProperty("rate"), true)
            });
        });

    public Task ReadManualRateHistory(HttpContext context, Guid businessId, JsonElement input)
        => Execute(context, async (access, cancellation) =>
        {
            var result = await commerce.ReadManualRateHistory(businessId, input,
                access.AccessToken, access.SessionId, cancellation);
            return (result.StatusCode, (object)new
            {
                item = ProjectItem(result.Body.GetProperty("item")),
                rates = result.Body.GetProperty("rates").EnumerateArray()
                    .Select(rate => ProjectRate(rate, true)).ToArray()
            });
        });

    public Task CreatePurchaseDocument(HttpContext context, Guid businessId, JsonElement input,
        string idempotencyKey)
        => Execute(context, async (access, cancellation) =>
        {
            var result = await commerce.CreatePurchaseDocument(businessId, input, idempotencyKey,
                access.AccessToken, access.SessionId, cancellation);
            return (result.StatusCode, (object)ProjectPurchaseDocumentBody(result.Body));
        });

    public Task ListPurchaseDocuments(HttpContext context, Guid businessId)
        => Execute(context, async (access, cancellation) =>
        {
            var result = await commerce.ListPurchaseDocuments(businessId,
                access.AccessToken, access.SessionId, cancellation);
            return (result.StatusCode, (object)ProjectPurchaseDocumentBody(result.Body));
        });

    public Task ReadPurchaseDocument(HttpContext context, Guid businessId, Guid documentId)
        => Execute(context, async (access, cancellation) =>
        {
            var result = await commerce.ReadPurchaseDocument(businessId, documentId,
                access.AccessToken, access.SessionId, cancellation);
            return (result.StatusCode, (object)ProjectPurchaseDocumentBody(result.Body));
        });

    private static object ProjectPurchaseDocumentBody(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object)
            throw new BusinessReadRejection(503, "COMMERCE_UNAVAILABLE");
        if (body.TryGetProperty("document", out var document))
        {
            var projected = ProjectPurchaseDocument(document);
            if (!body.TryGetProperty("replayed", out var replayed))
                return new { document = projected };
            if (replayed.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new BusinessReadRejection(503, "COMMERCE_UNAVAILABLE");
            return new { document = projected, replayed = replayed.GetBoolean() };
        }
        if (body.TryGetProperty("documents", out var documents))
        {
            if (documents.ValueKind != JsonValueKind.Array || documents.GetArrayLength() > 100)
                throw new BusinessReadRejection(503, "COMMERCE_UNAVAILABLE");
            return new { documents = documents.EnumerateArray().Select(ProjectPurchaseDocument).ToArray() };
        }
        throw new BusinessReadRejection(503, "COMMERCE_UNAVAILABLE");
    }

    private static Dictionary<string, JsonElement> ProjectPurchaseDocument(JsonElement document)
    {
        if (document.ValueKind != JsonValueKind.Object
            || !document.TryGetProperty("documentId", out var documentId) || documentId.ValueKind != JsonValueKind.String
            || !Guid.TryParseExact(documentId.GetString(), "D", out var parsedDocument) || parsedDocument == Guid.Empty
            || !document.TryGetProperty("businessId", out var businessId) || businessId.ValueKind != JsonValueKind.String
            || !Guid.TryParseExact(businessId.GetString(), "D", out var parsedBusiness) || parsedBusiness == Guid.Empty
            || !document.TryGetProperty("documentReference", out var reference)
            || reference.ValueKind != JsonValueKind.String
            || !document.TryGetProperty("quantity", out var quantity) || quantity.ValueKind != JsonValueKind.Object
            || !quantity.TryGetProperty("value", out var value) || value.ValueKind != JsonValueKind.String
            || !document.TryGetProperty("cost", out var cost) || cost.ValueKind != JsonValueKind.Object
            || !cost.TryGetProperty("totalAmountIrr", out var total) || total.ValueKind != JsonValueKind.String
            || total.GetString() is not { Length: > 0 and <= 18 }
            || !cost.TryGetProperty("unitPrice", out var unitPrice) || unitPrice.ValueKind != JsonValueKind.Object
            || !unitPrice.TryGetProperty("numeratorIrr", out var numerator)
            || numerator.ValueKind != JsonValueKind.String
            || !unitPrice.TryGetProperty("denominatorIrr", out var denominator)
            || denominator.ValueKind != JsonValueKind.String)
            throw new BusinessReadRejection(503, "COMMERCE_UNAVAILABLE");

        var projection = new Dictionary<string, JsonElement>
        {
            ["totalAmountIrr"] = total.Clone(),
            ["unitPriceNumeratorIrr"] = numerator.Clone(),
            ["unitPriceDenominatorIrr"] = denominator.Clone(),
        };
        foreach (var field in new[] { "documentId", "businessId", "documentType", "documentReference",
                     "purchaseDate", "item", "reference", "quantity", "createdAt", "sourceOrigin",
                     "owner", "purityPpm", "karatLabel", "costDisclosure" })
        {
            if (document.TryGetProperty(field, out var fieldValue))
                projection.Add(field, fieldValue.Clone());
        }
        return projection;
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

    private static object ProjectCreate(JsonElement body)
        => new
        {
            item = ProjectItem(body.GetProperty("item")),
            replayed = body.GetProperty("replayed").GetBoolean()
        };

    private static object ProjectItem(JsonElement item)
    {
        var itemType = item.GetProperty("itemType").GetString();
        object? details = null;
        if (itemType is "GOLD" or "SILVER")
        {
            var detail = item.GetProperty("details");
            var ppm = detail.GetProperty("purityPpm").GetInt32();
            if (ppm is < 1 or > 1_000_000)
                throw new BusinessReadRejection(503, "COMMERCE_UNAVAILABLE");
            var karatLabel = detail.TryGetProperty("karatLabel", out var label)
                && label.ValueKind == JsonValueKind.String ? label.GetString() : null;
            details = new
            {
                karatLabel,
                finenessPerThousand = FormatFineness(ppm)
            };
        }
        else if (itemType == "FOREIGN_BANKNOTE")
        {
            var detail = item.GetProperty("details");
            details = new
            {
                currency = detail.GetProperty("currency").GetString(),
                denomination = detail.GetProperty("denomination").GetString()
            };
        }

        var supersedes = item.TryGetProperty("supersedes", out var relation)
            && relation.ValueKind == JsonValueKind.Object
            ? new
            {
                itemId = relation.GetProperty("itemId").GetString(),
                code = relation.GetProperty("code").GetString()
            }
            : item.TryGetProperty("supersedesItemId", out var previousId)
                && previousId.ValueKind == JsonValueKind.String
                ? new
                {
                    itemId = previousId.GetString(),
                    code = item.GetProperty("supersedesItemCode").GetString()
                }
                : null;
        return new
        {
            id = item.GetProperty("id").GetString(),
            businessId = item.GetProperty("businessId").GetString(),
            code = item.GetProperty("code").GetString(),
            itemType,
            unit = item.GetProperty("unit").GetString(),
            quantityStep = item.GetProperty("quantityStep").GetString(),
            status = item.GetProperty("status").GetString(),
            createdAt = item.TryGetProperty("createdAt", out var createdAt)
                ? createdAt.GetDateTimeOffset() : (DateTimeOffset?)null,
            details,
            supersedes
        };
    }

    private static object ProjectPublishedRate(JsonElement body)
        => new
        {
            rate = ProjectRate(body.GetProperty("rate"), true),
            replayed = body.GetProperty("replayed").GetBoolean()
        };

    private static object ProjectPurchaseReference(JsonElement body, bool includeReplay)
    {
        var reference = body.GetProperty("reference");
        var quantity = reference.GetProperty("quantity");
        return new
        {
            reference = new
            {
                id = reference.GetProperty("id").GetString(),
                businessId = reference.GetProperty("businessId").GetString(),
                referenceType = reference.GetProperty("referenceType").GetString(),
                code = reference.GetProperty("code").GetString(),
                canonicalItemId = reference.GetProperty("canonicalItemId").GetString(),
                quantity = new
                {
                    value = quantity.GetProperty("value").GetString(),
                    unit = quantity.GetProperty("unit").GetString(),
                    quantityStep = quantity.GetProperty("quantityStep").GetString()
                },
                status = reference.GetProperty("status").GetString(),
                createdAt = reference.GetProperty("createdAt").GetDateTimeOffset()
            },
            item = ProjectItem(body.GetProperty("item")),
            purchaseSnapshot = body.GetProperty("purchaseSnapshot").Clone(),
            actorPersonId = body.GetProperty("actorPersonId").GetString(),
            requestReference = body.GetProperty("requestReference").GetString(),
            recordedAt = body.GetProperty("recordedAt").GetDateTimeOffset(),
            replayed = includeReplay && body.GetProperty("replayed").GetBoolean()
        };
    }

    private static object ProjectRate(JsonElement rate, bool published)
    {
        var calculation = rate.GetProperty("calculationSnapshot");
        return new
        {
            item = ProjectItem(rate.GetProperty("item")),
            itemId = rate.TryGetProperty("itemId", out var itemId)
                ? itemId.GetString() : rate.GetProperty("item").GetProperty("id").GetString(),
            side = rate.GetProperty("side").GetString(),
            version = published ? rate.GetProperty("version").GetInt32() : (int?)null,
            amountIrr = rate.GetProperty("amountIrr").GetString(),
            currency = rate.GetProperty("currency").GetString(),
            perUnit = rate.GetProperty("perUnit").GetString(),
            source = rate.GetProperty("source").GetString(),
            validUntil = rate.GetProperty("validUntil").GetDateTimeOffset(),
            publishedAt = published && rate.TryGetProperty("publishedAt", out var publishedAt)
                ? publishedAt.GetDateTimeOffset() : (DateTimeOffset?)null,
            isCurrent = published && rate.TryGetProperty("isCurrent", out var isCurrent)
                && isCurrent.GetBoolean(),
            isValid = published && rate.TryGetProperty("isValid", out var isValid)
                && isValid.GetBoolean(),
            calculationSnapshot = calculation.Clone()
        };
    }

    private static string FormatFineness(int purityPpm)
    {
        var whole = purityPpm / 1000;
        var fraction = purityPpm % 1000;
        if (fraction == 0) return whole.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return $"{whole}.{fraction.ToString("D3", System.Globalization.CultureInfo.InvariantCulture).TrimEnd('0')}";
    }
}
