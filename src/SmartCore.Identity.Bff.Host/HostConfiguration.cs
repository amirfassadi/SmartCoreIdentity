using System.Security.Cryptography.X509Certificates;
using SmartCore.Identity;

namespace SmartCore.Identity.Bff.Host;

public sealed record HostConfiguration(string Database, Uri IdentityOrigin, string ClientKey, string ReceiptKey,
    Secrets SessionSecrets, string KeyRing, X509Certificate2 WrappingCertificate, Uri ExternalOrigin,
    bool BusinessReadEnabled, bool BusinessCreationEnabled, bool BusinessCapabilityConfigurationEnabled,
    bool BusinessInvitationAcceptanceEnabled,
    bool BusinessInvitationIssuanceEnabled,
    bool BusinessCustomerIntroductionsEnabled,
    bool BusinessCustomerIntroducerApprovalEnabled,
    Uri? BusinessOrigin, byte[]? BusinessServiceKey, string? ArazWebRoot,
    bool InventoryWriteEnabled, Uri? InventoryOrigin, byte[]? InventoryServiceKey,
    bool CommerceCatalogEnabled, Uri? CommerceCatalogOrigin, byte[]? CommerceCatalogServiceKey,
    bool TradingManualRatesEnabled,
    bool FinanceEnabled, Uri? FinanceOrigin, byte[]? FinanceServiceKey,
    bool PlatformReferralEnabled, Uri? GrowthOrigin, byte[]? GrowthBffSourceKey, Guid? PlatformId)
{
    public static HostConfiguration Load(IConfiguration configuration, IHostEnvironment environment)
    {
        if (!environment.IsDevelopment() && !environment.IsEnvironment("Testing"))
            throw new InvalidOperationException("Browser BFF deployment is disabled until the B1 acceptance and release gates pass.");
        string Required(string key) => configuration[key] is { Length: > 0 } value ? value : throw new InvalidOperationException($"Missing configuration: {key}.");
        var external = new Uri(Required("Bff:ExternalOrigin"), UriKind.Absolute);
        if (external.Scheme != "https" || !external.IsLoopback || external.AbsolutePath != "/" || external.UserInfo.Length != 0 || external.Query.Length != 0 || external.Fragment.Length != 0)
            throw new InvalidOperationException("A fixed development HTTPS loopback external origin is required.");
        var origin = new Uri(Required("Bff:IdentityOrigin"), UriKind.Absolute);
        if (!origin.IsLoopback || origin.UserInfo.Length != 0 || origin.Query.Length != 0 || origin.Fragment.Length != 0
            || origin.AbsolutePath != "/" || origin.Scheme is not ("http" or "https"))
            throw new InvalidOperationException("This B1 scaffold requires a private loopback Identity origin.");
        var businessReadEnabled = configuration.GetValue("Bff:BusinessReadEnabled", false);
        var businessCreationEnabled = configuration.GetValue("Bff:BusinessCreationEnabled", false);
        var businessCapabilityConfigurationEnabled =
            configuration.GetValue("Bff:BusinessCapabilityConfigurationEnabled", false);
        var businessInvitationAcceptanceEnabled = configuration.GetValue("Bff:BusinessInvitationAcceptanceEnabled", false);
        var businessInvitationIssuanceEnabled = configuration.GetValue("Bff:BusinessInvitationIssuanceEnabled", false);
        var businessCustomerIntroductionsEnabled =
            configuration.GetValue("Bff:BusinessCustomerIntroductionsEnabled", false);
        var businessCustomerIntroducerApprovalEnabled =
            configuration.GetValue("Bff:BusinessCustomerIntroducerApprovalEnabled", false);
        if ((businessCreationEnabled || businessCapabilityConfigurationEnabled || businessInvitationAcceptanceEnabled || businessInvitationIssuanceEnabled
            || businessCustomerIntroductionsEnabled || businessCustomerIntroducerApprovalEnabled) && !businessReadEnabled)
            throw new InvalidOperationException("Business operations require the private Business service connection.");
        var client = Required("Bff:ClientKey");
        var receipt = Required("Bff:ReceiptKey");
        if (client.Length < 32 || receipt.Length < 32 || client == receipt)
            throw new InvalidOperationException("Separate BFF client and refresh receipt keys are required.");
        Uri? businessOrigin = null;
        byte[]? businessServiceKey = null;
        if (businessReadEnabled)
        {
            businessOrigin = new Uri(Required("Bff:BusinessOrigin"), UriKind.Absolute);
            if (businessOrigin.Scheme != "http" || businessOrigin.Host != "127.0.0.1"
                || businessOrigin.UserInfo.Length != 0 || businessOrigin.Query.Length != 0
                || businessOrigin.Fragment.Length != 0 || businessOrigin.AbsolutePath != "/")
                throw new InvalidOperationException("Business read requires a private IPv4 loopback HTTP origin.");
            var encodedKey = Required("Bff:BusinessServiceKey");
            if (!System.Text.RegularExpressions.Regex.IsMatch(encodedKey, @"\A[A-Za-z0-9_-]{43}\z"))
                throw new InvalidOperationException("Business service authentication key must be 32-byte base64url.");
            businessServiceKey = Convert.FromBase64String(encodedKey.Replace('-', '+').Replace('_', '/') + "=");
            if (businessServiceKey.Length != 32 || Convert.ToBase64String(businessServiceKey).TrimEnd('=').Replace('+', '-').Replace('/', '_') != encodedKey)
                throw new InvalidOperationException("Business service authentication key is malformed.");
        }
        var inventoryWriteEnabled = configuration.GetValue("Bff:InventoryWriteEnabled", false);
        Uri? inventoryOrigin = null;
        byte[]? inventoryServiceKey = null;
        if (inventoryWriteEnabled)
        {
            inventoryOrigin = new Uri(Required("Bff:InventoryOrigin"), UriKind.Absolute);
            if (inventoryOrigin.Scheme != "http" || inventoryOrigin.Host != "127.0.0.1"
                || inventoryOrigin.UserInfo.Length != 0 || inventoryOrigin.Query.Length != 0
                || inventoryOrigin.Fragment.Length != 0 || inventoryOrigin.AbsolutePath != "/")
                throw new InvalidOperationException("Inventory write requires a private IPv4 loopback HTTP origin.");
            var encodedKey = Required("Bff:InventoryServiceKey");
            if (!System.Text.RegularExpressions.Regex.IsMatch(encodedKey, @"\A[A-Za-z0-9_-]{43}\z"))
                throw new InvalidOperationException("Inventory service authentication key must be 32-byte base64url.");
            inventoryServiceKey = Convert.FromBase64String(encodedKey.Replace('-', '+').Replace('_', '/') + "=");
            if (inventoryServiceKey.Length != 32
                || Convert.ToBase64String(inventoryServiceKey).TrimEnd('=').Replace('+', '-').Replace('/', '_') != encodedKey
                || encodedKey == client || encodedKey == receipt
                || businessServiceKey is not null && inventoryServiceKey.SequenceEqual(businessServiceKey))
                throw new InvalidOperationException("Inventory service authentication key must be valid and distinct.");
        }
        var commerceCatalogEnabled = configuration.GetValue("Bff:CommerceCatalogEnabled", false);
        var tradingManualRatesEnabled = configuration.GetValue("Bff:TradingManualRatesEnabled", false);
        if (tradingManualRatesEnabled && !commerceCatalogEnabled) {
            throw new InvalidOperationException("Manual rates require the private Commerce catalog and Business authorization.");
        }
        Uri? commerceCatalogOrigin = null;
        byte[]? commerceCatalogServiceKey = null;
        if (commerceCatalogEnabled)
        {
            if (!businessReadEnabled)
                throw new InvalidOperationException("Commerce catalog requires Business authorization.");
            commerceCatalogOrigin = new Uri(Required("Bff:CommerceCatalogOrigin"), UriKind.Absolute);
            if (commerceCatalogOrigin.Scheme != "http" || commerceCatalogOrigin.Host != "127.0.0.1"
                || commerceCatalogOrigin.UserInfo.Length != 0 || commerceCatalogOrigin.Query.Length != 0
                || commerceCatalogOrigin.Fragment.Length != 0 || commerceCatalogOrigin.AbsolutePath != "/")
                throw new InvalidOperationException("Commerce catalog requires a private IPv4 loopback HTTP origin.");
            var encodedKey = Required("Bff:CommerceCatalogServiceKey");
            if (!System.Text.RegularExpressions.Regex.IsMatch(encodedKey, @"\A[A-Za-z0-9_-]{43}\z"))
                throw new InvalidOperationException("Commerce catalog service authentication key must be 32-byte base64url.");
            commerceCatalogServiceKey = Convert.FromBase64String(encodedKey.Replace('-', '+').Replace('_', '/') + "=");
            if (commerceCatalogServiceKey.Length != 32
                || Convert.ToBase64String(commerceCatalogServiceKey).TrimEnd('=').Replace('+', '-').Replace('/', '_') != encodedKey
                || encodedKey == client || encodedKey == receipt
                || businessServiceKey is not null && commerceCatalogServiceKey.SequenceEqual(businessServiceKey)
                || inventoryServiceKey is not null && commerceCatalogServiceKey.SequenceEqual(inventoryServiceKey))
                throw new InvalidOperationException("Commerce catalog service key must be valid and distinct.");
        }
        var financeEnabled = configuration.GetValue("Bff:FinanceEnabled", false);
        Uri? financeOrigin = null;
        byte[]? financeServiceKey = null;
        if (financeEnabled)
        {
            if (!businessReadEnabled)
                throw new InvalidOperationException("Finance flows require Business authorization.");
            financeOrigin = new Uri(Required("Bff:FinanceOrigin"), UriKind.Absolute);
            if (financeOrigin.Scheme != "http" || financeOrigin.Host != "127.0.0.1"
                || financeOrigin.UserInfo.Length != 0 || financeOrigin.Query.Length != 0
                || financeOrigin.Fragment.Length != 0 || financeOrigin.AbsolutePath != "/")
                throw new InvalidOperationException("Finance requires a private IPv4 loopback HTTP origin.");
            var encodedKey = Required("Bff:FinanceServiceKey");
            if (!System.Text.RegularExpressions.Regex.IsMatch(encodedKey, @"\A[A-Za-z0-9_-]{43}\z"))
                throw new InvalidOperationException("Finance service authentication key must be 32-byte base64url.");
            financeServiceKey = Convert.FromBase64String(encodedKey.Replace('-', '+').Replace('_', '/') + "=");
            if (financeServiceKey.Length != 32
                || Convert.ToBase64String(financeServiceKey).TrimEnd('=').Replace('+', '-').Replace('/', '_') != encodedKey
                || encodedKey == client || encodedKey == receipt
                || businessServiceKey is not null && financeServiceKey.SequenceEqual(businessServiceKey)
                || inventoryServiceKey is not null && financeServiceKey.SequenceEqual(inventoryServiceKey)
                || commerceCatalogServiceKey is not null && financeServiceKey.SequenceEqual(commerceCatalogServiceKey))
                throw new InvalidOperationException("Finance service key must be valid and distinct.");
        }
        var platformReferralEnabled = configuration.GetValue("Bff:PlatformReferralEnabled", false);
        Uri? growthOrigin = null;
        byte[]? growthBffSourceKey = null;
        Guid? platformId = null;
        if (platformReferralEnabled)
        {
            growthOrigin = new Uri(Required("Bff:GrowthOrigin"), UriKind.Absolute);
            if (!growthOrigin.IsLoopback || growthOrigin.UserInfo.Length != 0
                || growthOrigin.Query.Length != 0 || growthOrigin.Fragment.Length != 0
                || growthOrigin.AbsolutePath != "/" || growthOrigin.Scheme is not ("http" or "https")
                || !Guid.TryParse(Required("Bff:PlatformId"), out var parsedPlatformId)
                || parsedPlatformId == Guid.Empty)
                throw new InvalidOperationException("Platform referral requires a private Growth origin and platform scope.");
            platformId = parsedPlatformId;
            var encodedKey = Required("Bff:GrowthSourceKey");
            if (!System.Text.RegularExpressions.Regex.IsMatch(encodedKey, @"\A[A-Za-z0-9_-]{43}\z"))
                throw new InvalidOperationException("Growth source authentication key must be 32-byte base64url.");
            growthBffSourceKey = Convert.FromBase64String(encodedKey.Replace('-', '+').Replace('_', '/') + "=");
            if (growthBffSourceKey.Length != 32
                || Convert.ToBase64String(growthBffSourceKey).TrimEnd('=').Replace('+', '-').Replace('/', '_') != encodedKey)
                throw new InvalidOperationException("Growth source authentication key is malformed.");
            var existingKeys = new[] {
                client, receipt, Required("Bff:SessionMacKey"), Required("Bff:SessionMaterialKey"),
                configuration["Identity:MacKey"], configuration["Identity:MaterialKey"],
                configuration["Identity:AccessSigningKey"], configuration["Identity:RefreshReceiptKey"]
            };
            foreach (var existing in existingKeys.Where(value => value is not null))
            {
                byte[]? decoded = null;
                try
                {
                    var trimmed = existing!.TrimEnd('=');
                    if (System.Text.RegularExpressions.Regex.IsMatch(trimmed, @"\A[A-Za-z0-9_-]{43}\z")
                        || System.Text.RegularExpressions.Regex.IsMatch(trimmed, @"\A[A-Za-z0-9+/]{43}\z"))
                        decoded = Convert.FromBase64String(trimmed.Replace('-', '+').Replace('_', '/') + "=");
                }
                catch (FormatException) { }
                if (existing == encodedKey || decoded is not null && decoded.SequenceEqual(growthBffSourceKey))
                    throw new InvalidOperationException("Growth source key must be distinct from all BFF and Identity secrets.");
            }
        }
        var urls = Required("urls").Split(';', StringSplitOptions.RemoveEmptyEntries);
        if (urls.Length == 0 || urls.Any(value => !Uri.TryCreate(value, UriKind.Absolute, out var url)
            || !url.IsLoopback || url.Scheme is not ("http" or "https") || url.AbsolutePath != "/"))
            throw new InvalidOperationException("This B1 scaffold may listen only on loopback URLs.");
        var session = new Secrets(Required("Bff:SessionMacKey"), Required("Bff:SessionMaterialKey"));
        var ring = Required("Bff:DataProtection:KeyRing");
        var certificatePath = Required("Bff:DataProtection:CertificatePath");
        if (!Path.IsPathFullyQualified(ring) || !Directory.Exists(ring)
            || !Path.IsPathFullyQualified(certificatePath) || !File.Exists(certificatePath))
            throw new InvalidOperationException("Provision an absolute shared key ring and a separate wrapping certificate before startup.");
        var canonicalRing = Path.GetFullPath(ring).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (Path.GetFullPath(certificatePath).StartsWith(canonicalRing, StringComparison.Ordinal))
            throw new InvalidOperationException("Wrapping certificate must be outside the key ring.");
        var certificate = X509CertificateLoader.LoadPkcs12FromFile(certificatePath,
            Required("Bff:DataProtection:CertificatePassword"), X509KeyStorageFlags.EphemeralKeySet);
        using var rsa = certificate.GetRSAPrivateKey();
        var now = DateTime.UtcNow;
        if (!certificate.HasPrivateKey || rsa is null || certificate.NotBefore.ToUniversalTime() > now || certificate.NotAfter.ToUniversalTime() <= now)
        {certificate.Dispose(); throw new InvalidOperationException("A currently valid RSA certificate with a private key is required.");}
        string? arazWebRoot = null;
        if (configuration["Bff:ArazWebRoot"] is { Length: > 0 } configuredWebRoot)
        {
            if (!environment.IsDevelopment() && !environment.IsEnvironment("Testing"))
            {certificate.Dispose(); throw new InvalidOperationException("Araz static hosting is limited to Development/Testing.");}
            if (!Path.IsPathFullyQualified(configuredWebRoot) || !Directory.Exists(configuredWebRoot)
                || !File.Exists(Path.Combine(configuredWebRoot, "index.html")))
            {certificate.Dispose(); throw new InvalidOperationException("Araz web root must be an absolute directory containing index.html.");}
            arazWebRoot = Path.GetFullPath(configuredWebRoot);
        }
        return new(Required("ConnectionStrings:Bff"), origin, client, receipt, session, ring, certificate, external,
            businessReadEnabled, businessCreationEnabled, businessCapabilityConfigurationEnabled,
            businessInvitationAcceptanceEnabled, businessInvitationIssuanceEnabled,
            businessCustomerIntroductionsEnabled, businessCustomerIntroducerApprovalEnabled,
            businessOrigin, businessServiceKey, arazWebRoot, inventoryWriteEnabled, inventoryOrigin,
            inventoryServiceKey, commerceCatalogEnabled, commerceCatalogOrigin, commerceCatalogServiceKey,
            tradingManualRatesEnabled,
            financeEnabled, financeOrigin, financeServiceKey,
            platformReferralEnabled, growthOrigin,
            growthBffSourceKey, platformId);
    }
}
