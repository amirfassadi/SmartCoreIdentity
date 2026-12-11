using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.HttpOverrides;
using System.Net;
using SmartCore.Identity;
using SmartCore.Identity.Bff;
using SmartCore.Identity.Bff.Host;

var builder = WebApplication.CreateBuilder(args);
var protectedPreview = builder.Environment.IsEnvironment(ProtectedPreviewConfiguration.EnvironmentName);
ProtectedPreviewConfiguration.LoadSecrets(builder.Configuration, builder.Environment,
    "Bff:ProtectedPreview:Enabled", "Bff:ProtectedPreview:SecretsFile",
    "Bff:ProtectedPreview:DatabaseName", "ConnectionStrings:Bff",
    "Bff:ExternalOrigin", "Bff:IdentityOrigin", "Bff:ClientKey", "Bff:ReceiptKey",
    "Bff:SessionMacKey", "Bff:SessionMaterialKey", "Bff:DataProtection:KeyRing",
    "Bff:DataProtection:CertificatePath", "Bff:DataProtection:CertificatePassword", "Bff:ArazWebRoot",
    "Bff:BusinessReadEnabled", "Bff:BusinessInvitationAcceptanceEnabled",
    "Bff:BusinessInvitationIssuanceEnabled", "Bff:BusinessCustomerIntroductionsEnabled",
    "Bff:BusinessCustomerIntroducerApprovalEnabled",
    "Bff:InventoryWriteEnabled", "Bff:CommerceCatalogEnabled", "Bff:TradingManualRatesEnabled",
    "Bff:CommerceCatalogOrigin", "Bff:CommerceCatalogServiceKey", "Bff:PlatformReferralEnabled",
    "Bff:RegistrationEnabled", "Bff:RecoveryEnabled", "urls");
var previewOperatorCommand = args.Contains("--migrate");
if (protectedPreview && previewOperatorCommand)
    ProtectedPreviewConfiguration.LoadOperatorSecrets(builder.Configuration, builder.Environment,
        "Bff:ProtectedPreview:Enabled", "Bff:ProtectedPreview:OperatorSecretsFile",
        "ConnectionStrings:BffMigration");
if (protectedPreview && !previewOperatorCommand
    && (builder.Configuration.GetConnectionString("BffMigration") is not null
        || builder.Configuration["Bff:ProtectedPreview:OperatorSecretsFile"] is not null))
    throw new InvalidOperationException("Protected-preview BFF runtime must not receive migration credentials or operator-secret paths.");
if (args.Contains("--migrate"))
{
    var runtimeConnection = builder.Configuration.GetConnectionString("Bff")
        ?? throw new InvalidOperationException("ConnectionStrings__Bff is required.");
    var migrationConnection = builder.Configuration.GetConnectionString("BffMigration")
        ?? throw new InvalidOperationException("ConnectionStrings__BffMigration is required for migrations.");
    if (protectedPreview)
    {
        var databaseName=builder.Configuration["Bff:ProtectedPreview:DatabaseName"] ?? "";
        if(databaseName!="araz_preview_bff")
            throw new InvalidOperationException("Protected BFF preview must use its dedicated database.");
        ProtectedPreviewConfiguration.RequirePreviewMigrationDatabase(runtimeConnection,migrationConnection,
            databaseName,"smartcore_identity_bff_runtime","smartcore_identity_bff_migrator");
    }
    else if (!builder.Environment.IsDevelopment())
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
    await app.Services.GetRequiredService<BffStore>().EnsureRuntimeReady(protectedPreview);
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
    reviewerAccountsOnly = configuration.ProtectedPreview,
    registrationEnabled = !configuration.ProtectedPreview && builder.Configuration.GetValue("Bff:RegistrationEnabled", false),
    recoveryEnabled = !configuration.ProtectedPreview && builder.Configuration.GetValue("Bff:RecoveryEnabled", false),
    businessReadEnabled = configuration.BusinessReadEnabled,
    businessCreationEnabled = configuration.BusinessCreationEnabled && !configuration.ProtectedPreview,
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
if (configuration.ArazWebRoot is { } arazWebRoot)
{
    // Araz is served only from an explicitly configured local web root in Development, Testing, or ProtectedPreview.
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
