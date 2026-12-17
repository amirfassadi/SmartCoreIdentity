using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.HttpOverrides;
using System.Net;
using System.Text.Json;
using SmartCore.Identity;
using SmartCore.Identity.Bff;
using SmartCore.Identity.Bff.Host;

var builder = WebApplication.CreateBuilder(args);
if (args.Contains("--migrate"))
{
    var runtimeConnection = builder.Configuration.GetConnectionString("Bff")
        ?? throw new InvalidOperationException("ConnectionStrings__Bff is required.");
    var migrationConnection = builder.Configuration.GetConnectionString("BffMigration")
        ?? throw new InvalidOperationException("ConnectionStrings__BffMigration is required for migrations.");
    if (!builder.Environment.IsDevelopment())
        Database.RequireSeparateMigrationPrincipal(runtimeConnection, migrationConnection);
    await using var migrationStore = new BffStore(migrationConnection);
    await migrationStore.Migrate();
    return;
}
// Configuration failures report a safe category, never connection strings or cryptographic material.
HostConfiguration configuration;
try { configuration = HostConfiguration.Load(builder.Configuration, builder.Environment); }
catch (Exception failure) { Console.Error.WriteLine($"BFF startup configuration rejected ({failure.GetType().Name})."); Environment.ExitCode = 1; return; }
using var certificate = configuration.WrappingCertificate;
builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 16384);
builder.Services.AddSingleton(configuration);
builder.Services.AddSingleton(configuration.SessionSecrets);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(new BffStore(configuration.Database));
builder.Services.AddSingleton(_ => new IdentityRefreshHttp(configuration.IdentityOrigin, configuration.ClientKey, configuration.ReceiptKey, developmentLoopback: true));
builder.Services.AddSingleton<IIdentityRefresh>(services => services.GetRequiredService<IdentityRefreshHttp>());
builder.Services.AddSingleton<IIdentityLogout>(services => services.GetRequiredService<IdentityRefreshHttp>());
builder.Services.AddSingleton<BffRefresh>();
builder.Services.AddSingleton<BffCircuit>();
builder.Services.AddHostedService<BffMaintenance>();
builder.Services.AddDataProtection().SetApplicationName("SmartCore.Identity.Browser.B1")
    .PersistKeysToFileSystem(new DirectoryInfo(configuration.KeyRing)).ProtectKeysWithCertificate(certificate);
builder.Services.AddAntiforgery(options => {
    options.HeaderName = "X-CSRF-Token";
    options.Cookie.Name = "__Host-smartcore-antiforgery";
    options.Cookie.Path = "/"; options.Cookie.HttpOnly = true;
    options.Cookie.SecurePolicy = CookieSecurePolicy.Always; options.Cookie.SameSite = SameSiteMode.Lax;
});
builder.Services.Configure<ForwardedHeadersOptions>(options => {
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost;
    options.ForwardLimit = 1; options.RequireHeaderSymmetry = true;
    options.KnownIPNetworks.Clear(); options.KnownProxies.Clear();
    options.KnownProxies.Add(IPAddress.Loopback); options.KnownProxies.Add(IPAddress.IPv6Loopback);
    options.KnownProxies.Add(IPAddress.Loopback.MapToIPv6());
    options.AllowedHosts.Add(configuration.ExternalOrigin.Host);
});
// Minimal apps auto-add authentication middleware. Suppress the single-scheme default
// so that middleware cannot resolve a cookie before the explicitly ordered guard.
AppContext.SetSwitch("Microsoft.AspNetCore.Authentication.SuppressAutoDefaultScheme", true);
builder.Services.AddAuthentication().AddScheme<AuthenticationSchemeOptions, OpaqueSessionHandler>(OpaqueSessionHandler.SchemeName, _ => { });
builder.Services.AddSingleton<IdentityAccountHttp>();
builder.Services.AddScoped<BrowserAccounts>();
builder.Services.AddSingleton<BusinessReadHttp>();
builder.Services.AddScoped<BrowserBusinessRead>();
builder.Services.AddSingleton<InventoryWriteHttp>();
builder.Services.AddScoped<BrowserInventoryWrite>();
builder.Services.AddSingleton<CommerceCatalogHttp>();
builder.Services.AddScoped<BrowserCommerceCatalog>();
builder.Services.AddSingleton<IdentityRegistrationHttp>();
builder.Services.AddScoped<BrowserRegistration>();
builder.Services.AddSingleton<GrowthPlatformReferralHttp>();
builder.Services.AddScoped<BrowserPlatformReferrals>();
builder.Services.AddSingleton<IdentityRecoveryHttp>();
builder.Services.AddScoped<BrowserRecovery>();
builder.Services.AddScoped<BrowserGuard>();
var app = builder.Build();
if (await app.Services.GetRequiredService<IAuthenticationSchemeProvider>().GetDefaultAuthenticateSchemeAsync() is not null)
    throw new InvalidOperationException("Browser authentication must be explicitly invoked after transport guards.");
if (args.Contains("--validate-config"))
{
    Console.WriteLine("BFF scaffold configuration validated.");
    Console.WriteLine(configuration.ArazWebRoot is null ? "Araz static hosting disabled." : "Araz static hosting enabled.");
    return;
}
// Test-only same-purpose proof across two separate host processes, not an HTTP endpoint.
if (args.Contains("--keyring-proof")) {
    var protector = app.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector("B1.shared-ring-proof.v1");
    var prior = await Console.In.ReadLineAsync();
    if (string.IsNullOrEmpty(prior)) Console.WriteLine(protector.Protect("shared-ring-proof"));
    else { if (protector.Unprotect(prior) != "shared-ring-proof") throw new InvalidOperationException("Key ring proof rejected."); Console.WriteLine("Shared encrypted key ring proof accepted."); }
    return;
}
if (builder.Environment.IsDevelopment())
    await app.Services.GetRequiredService<BffStore>().Migrate();
else
    await app.Services.GetRequiredService<BffStore>().EnsureRuntimeReady();
app.UseForwardedHeaders();
app.Use(async (context, next) => {
    context.Response.Headers.CacheControl = "no-store";
    context.Response.Headers.XContentTypeOptions = "nosniff";
    context.Response.Headers.XFrameOptions = "DENY";
    context.Response.Headers["Referrer-Policy"] = "no-referrer";
    context.Response.Headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
    await next();
});
app.MapGet("/bff/preview-capabilities", () => Results.Ok(new
{
    reviewerAccountsOnly = false,
    registrationEnabled = builder.Configuration.GetValue("Bff:RegistrationEnabled", false),
    recoveryEnabled = builder.Configuration.GetValue("Bff:RecoveryEnabled", false),
    businessReadEnabled = configuration.BusinessReadEnabled,
    businessCreationEnabled = configuration.BusinessCreationEnabled,
    invitationAcceptanceEnabled = configuration.BusinessInvitationAcceptanceEnabled,
    invitationIssuanceEnabled = configuration.BusinessInvitationIssuanceEnabled,
    introductionsEnabled = configuration.BusinessCustomerIntroductionsEnabled,
    introducerReviewEnabled = configuration.BusinessCustomerIntroducerApprovalEnabled,
    businessCapabilityConfigurationEnabled = configuration.BusinessCapabilityConfigurationEnabled,
    inventoryWriteEnabled = configuration.InventoryWriteEnabled,
    commerceCatalogEnabled = configuration.CommerceCatalogEnabled,
    tradingEnabled = configuration.TradingManualRatesEnabled,
    businessCustomerAdminEnabled = configuration.BusinessReadEnabled,
    purchaseDocumentsEnabled = configuration.CommerceCatalogEnabled
}));
app.MapGet("/bff/public/pieces/{businessId}/{code}", async (
    HttpContext context,
    string businessId,
    string code,
    CommerceCatalogHttp commerce,
    CancellationToken cancellation) =>
{
    if (!Guid.TryParse(businessId, out var parsedBusinessId)
        || code.Length is < 1 or > 64
        || !System.Text.RegularExpressions.Regex.IsMatch(code, @"\A[A-Za-z0-9][A-Za-z0-9._-]{0,63}\z"))
        return Results.Json(new { error = new { code = "NOT_FOUND" } }, statusCode: 404);
    var result = await commerce.ReadPublicPiece(parsedBusinessId, code, cancellation);
    if (result.StatusCode != 200)
        return Results.Json(new { error = new { code = result.StatusCode == 404 ? "NOT_FOUND" : "COMMERCE_UNAVAILABLE" } },
            statusCode: result.StatusCode == 404 ? 404 : 503);
    var body = result.Body;
    if (!body.TryGetProperty("piece", out var piece) || piece.ValueKind != JsonValueKind.Object
        || !body.TryGetProperty("price", out var price))
        return Results.Json(new { error = new { code = "COMMERCE_UNAVAILABLE" } }, statusCode: 503);
    if (!piece.TryGetProperty("code", out var pieceCode) || pieceCode.ValueKind != JsonValueKind.String
        || !piece.TryGetProperty("title", out var pieceTitle) || pieceTitle.ValueKind != JsonValueKind.String
        || !piece.TryGetProperty("weightGrams", out var weightGrams) || weightGrams.ValueKind != JsonValueKind.String
        || !piece.TryGetProperty("karatLabel", out var karatLabel) || karatLabel.ValueKind != JsonValueKind.String
        || !piece.TryGetProperty("purityPpm", out var purityPpm) || purityPpm.ValueKind != JsonValueKind.Number)
        return Results.Json(new { error = new { code = "COMMERCE_UNAVAILABLE" } }, statusCode: 503);

    object? projectedPrice = null;
    if (price.ValueKind == JsonValueKind.Object)
    {
        if (!price.TryGetProperty("amountIrr", out var amountIrr) || amountIrr.ValueKind != JsonValueKind.String
            || !price.TryGetProperty("amountToman", out var amountToman) || amountToman.ValueKind != JsonValueKind.String
            || !price.TryGetProperty("currency", out var currency) || currency.GetString() != "IRR"
            || !price.TryGetProperty("perUnit", out var perUnit) || perUnit.GetString() != "g"
            || !price.TryGetProperty("status", out var priceStatus) || priceStatus.GetString() != "VALID"
            || !price.TryGetProperty("updatedAt", out var updatedAt) || updatedAt.ValueKind != JsonValueKind.String
            || !price.TryGetProperty("validUntil", out var validUntil) || validUntil.ValueKind != JsonValueKind.String
            || !DateTimeOffset.TryParse(updatedAt.GetString(), out _) || !DateTimeOffset.TryParse(validUntil.GetString(), out _))
            return Results.Json(new { error = new { code = "COMMERCE_UNAVAILABLE" } }, statusCode: 503);
        projectedPrice = new
        {
            amountIrr = amountIrr.GetString(),
            amountToman = amountToman.GetString(),
            currency = "IRR",
            perUnit = "g",
            status = "VALID",
            reason = (string?)null,
            updatedAt = updatedAt.GetString(),
            validUntil = validUntil.GetString()
        };
    }
    else if (price.ValueKind != JsonValueKind.Null)
    {
        return Results.Json(new { error = new { code = "COMMERCE_UNAVAILABLE" } }, statusCode: 503);
    }

    var reason = projectedPrice is null && body.TryGetProperty("reason", out var unavailableReason)
        && unavailableReason.ValueKind == JsonValueKind.String
        ? unavailableReason.GetString() : null;
    if (projectedPrice is null && reason is not ("PIECE_NOT_PRICEABLE" or "PIECE_INACTIVE" or "RATE_UNAVAILABLE"
        or "RATE_MISMATCH" or "UNIT_MISMATCH" or "PURITY_MISMATCH" or "RATE_EXPIRED" or "RATE_STALE"
        or "AMOUNT_BELOW_MINIMUM"))
        return Results.Json(new { error = new { code = "COMMERCE_UNAVAILABLE" } }, statusCode: 503);
    var projected = new
    {
        piece = new
        {
            code = pieceCode.GetString(),
            title = pieceTitle.GetString(),
            weightGrams = weightGrams.GetString(),
            karatLabel = karatLabel.GetString(),
            purityPpm = purityPpm.GetInt32()
        },
        price = projectedPrice,
        status = projectedPrice is null ? "UNAVAILABLE" : "VALID",
        reason
    };
    return Results.Json(projected, statusCode: 200);
});
if (configuration.ArazWebRoot is { } arazWebRoot)
{
    // Araz is served only from an explicitly configured local web root in Development or Testing.
    app.MapGet("/", () => Results.File(Path.Combine(arazWebRoot, "index.html"), "text/html"));
    app.MapGet("/index.html", () => Results.File(Path.Combine(arazWebRoot, "index.html"), "text/html"));
    app.MapGet("/app.js", () => Results.File(Path.Combine(arazWebRoot, "app.js"), "text/javascript"));
    app.MapGet("/favicon.svg", () => Results.File(Path.Combine(arazWebRoot, "favicon.svg"), "image/svg+xml"));
    app.MapGet("/smartcore.css", () => Results.File(Path.Combine(arazWebRoot, "smartcore.css"), "text/css"));
    app.MapGet("/styles.css", () => Results.File(Path.Combine(arazWebRoot, "styles.css"), "text/css"));
    app.MapGet("/fonts/vazirmatn-arabic.woff2", () =>
        Results.File(Path.Combine(arazWebRoot, "fonts", "vazirmatn-arabic.woff2"), "font/woff2"));
    app.MapGet("/fonts/vazirmatn-latin.woff2", () =>
        Results.File(Path.Combine(arazWebRoot, "fonts", "vazirmatn-latin.woff2"), "font/woff2"));
}
app.MapGet("/health/ready", () => Results.NoContent());
// Authentication is invoked by the guard after size/type/origin, never globally before it.
// Explicit RequestDelegate keeps routing/validation inside the ordered guard without body-binding inference.
app.MapFallback("/{**path}", (RequestDelegate)(context => context.RequestServices.GetRequiredService<BrowserGuard>().Handle(context)));
await app.RunAsync();
