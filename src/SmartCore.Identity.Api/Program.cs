using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using Npgsql;
using SmartCore.Identity;

static byte[] DecodeGrowthSourceKey(string value)
{
    var bytes=Convert.FromBase64String(value.Replace('-','+').Replace('_','/')+"=");
    if(bytes.Length!=32) throw new InvalidOperationException("Growth attribution source key must be 32 bytes.");
    return bytes;
}

static byte[]? TryDecodeSecret(string? value)
{
    if(string.IsNullOrEmpty(value)) return null;
    try
    {
        var normalized=value.Replace('-','+').Replace('_','/');
        normalized=normalized.TrimEnd('=');
        normalized+=new string('=',(4-normalized.Length%4)%4);
        return Convert.FromBase64String(normalized);
    }
    catch(FormatException) { return null; }
}

var builder=WebApplication.CreateBuilder(args);
var connection=builder.Configuration.GetConnectionString("Identity") ?? throw new InvalidOperationException("ConnectionStrings__Identity is required.");
if(args.Contains("--migrate"))
{
    var migrationConnection=builder.Configuration.GetConnectionString("IdentityMigration")
        ?? throw new InvalidOperationException("ConnectionStrings__IdentityMigration is required for migrations.");
    if(!builder.Environment.IsDevelopment())
        Database.RequireSeparateMigrationPrincipal(connection,migrationConnection);
    await using var migrationDb=new Database(migrationConnection);
    await migrationDb.Migrate();
    return;
}
builder.Services.AddSingleton(new Database(connection));
var authenticationEnabled=builder.Configuration.GetValue("Identity:AuthenticationEnabled",false);
if(!builder.Environment.IsDevelopment() && !builder.Environment.IsEnvironment("Testing"))
    throw new InvalidOperationException("Public deployment is disabled until delivery, recovery, session and release gates are implemented.");
builder.WebHost.ConfigureKestrel(options=>options.Limits.MaxRequestBodySize=16384);
builder.Services.AddSingleton(new Secrets(builder.Configuration["Identity:MacKey"] ?? "",builder.Configuration["Identity:MaterialKey"] ?? ""));
builder.Services.AddSingleton(TimeProvider.System);
var growthDeliveryEnabled=builder.Configuration.GetValue("Identity:GrowthAttributionDeliveryEnabled",false);
Guid? growthPlatformId=null;
byte[]? growthSourceKey=null;
Uri? growthEventsOrigin=null;
if(growthDeliveryEnabled)
{
    if(!Guid.TryParse(builder.Configuration["Identity:GrowthPlatformId"],out var parsedPlatformId)
        || parsedPlatformId==Guid.Empty
        || !Uri.TryCreate(builder.Configuration["Identity:GrowthEventsOrigin"],UriKind.Absolute,out growthEventsOrigin)
        || !System.Text.RegularExpressions.Regex.IsMatch(builder.Configuration["Identity:GrowthSourceKey"] ?? "",@"\A[A-Za-z0-9_-]{43}\z"))
        throw new InvalidOperationException("Growth attribution delivery requires a platform id, private origin and dedicated source key.");
    growthPlatformId=parsedPlatformId;
    growthSourceKey=DecodeGrowthSourceKey(builder.Configuration["Identity:GrowthSourceKey"]!);
    var protectedKeys=new[]
    {
        builder.Configuration["Identity:MacKey"],
        builder.Configuration["Identity:MaterialKey"],
        builder.Configuration["Identity:AccessSigningKey"],
        builder.Configuration["Identity:RefreshReceiptKey"],
        builder.Configuration["Identity:InvitationProofServiceKey"],
        builder.Configuration["Identity:OwnerProvisioningKey"],
    };
    if(protectedKeys.Where(value=>value is not null).Select(TryDecodeSecret).Any(value=>value is not null&&value.SequenceEqual(growthSourceKey!))
        || Encoding.UTF8.GetBytes(builder.Configuration["Identity:BffClientKey"] ?? "").SequenceEqual(growthSourceKey!))
        throw new InvalidOperationException("Growth attribution source key must be distinct from Identity secrets.");
    builder.Services.AddHttpClient("GrowthEvents",client=>client.Timeout=TimeSpan.FromSeconds(5))
        .ConfigurePrimaryHttpMessageHandler(()=>new SocketsHttpHandler { AllowAutoRedirect=false });
    builder.Services.AddSingleton(sp=>new IdentityGrowthAttributionDelivery(
        sp.GetRequiredService<Database>(),
        sp.GetRequiredService<IHttpClientFactory>().CreateClient("GrowthEvents"),
        growthEventsOrigin!,
        growthSourceKey!,
        growthPlatformId.Value,
        sp.GetRequiredService<Secrets>()));
    if(builder.Configuration.GetValue("Identity:GrowthAttributionWorkerEnabled",true))
        builder.Services.AddHostedService<IdentityGrowthAttributionWorker>();
}
builder.Services.AddSingleton(sp=>new RegistrationService(
    sp.GetRequiredService<Database>(),
    sp.GetRequiredService<Secrets>(),
    sp.GetRequiredService<TimeProvider>(),
    growthPlatformId));
builder.Services.AddSingleton(sp=>new Provisioning(
    sp.GetRequiredService<Database>(),
    sp.GetRequiredService<Secrets>(),
    sp.GetRequiredService<TimeProvider>(),
    growthPlatformId));
builder.Services.AddSingleton<RegistrationSetupService>();
var invitationProofEnabled=builder.Configuration.GetValue("Identity:InvitationContactProofEnabled",false);
var invitationProofServiceKey=builder.Configuration["Identity:InvitationProofServiceKey"];
if(invitationProofEnabled)
{
    if((!builder.Environment.IsDevelopment() && !builder.Environment.IsEnvironment("Testing"))
        || !authenticationEnabled || invitationProofServiceKey is null
        || !System.Text.RegularExpressions.Regex.IsMatch(invitationProofServiceKey,@"\A[A-Za-z0-9_-]{43}\z"))
        throw new InvalidOperationException("Invitation contact proof requires authenticated Development/Testing configuration.");
    var proofKeyBytes=InvitationContactProofs.DecodeServiceKey(invitationProofServiceKey);
    if(invitationProofServiceKey==builder.Configuration["Identity:BffClientKey"]
        || proofKeyBytes.SequenceEqual(Convert.FromBase64String(builder.Configuration["Identity:AccessSigningKey"] ?? ""))
        || proofKeyBytes.SequenceEqual(Convert.FromBase64String(builder.Configuration["Identity:MacKey"] ?? ""))
        || proofKeyBytes.SequenceEqual(Convert.FromBase64String(builder.Configuration["Identity:MaterialKey"] ?? "")))
        throw new InvalidOperationException("Invitation proof service key must be distinct from all Identity keys.");
}
var ownerProvisioningEnabled=builder.Configuration.GetValue("Identity:OwnerProvisioningEnabled",false);
var ownerProvisioningKey=builder.Configuration["Identity:OwnerProvisioningKey"];
if(ownerProvisioningEnabled)
{
    if((!builder.Environment.IsDevelopment() && !builder.Environment.IsEnvironment("Testing"))
        || !authenticationEnabled || ownerProvisioningKey is not {Length:>=32})
        throw new InvalidOperationException("Private owner-readiness configuration is required in Development/Testing.");
    builder.Services.AddSingleton<OwnerProvisioningReadiness>();
}
var passwordChangeEnabled=builder.Configuration.GetValue("Identity:PasswordChangeEnabled",false);
var recoveryEnrollmentEnabled=builder.Configuration.GetValue("Identity:RecoveryEnrollmentEnabled",false);
if(recoveryEnrollmentEnabled && !passwordChangeEnabled) throw new InvalidOperationException("Recovery enrollment requires password-change recovery.");
if(passwordChangeEnabled && !authenticationEnabled) throw new InvalidOperationException("Password change requires authentication.");
string? bffKey=null;
var bffClient="development-bff";
if(authenticationEnabled)
{
    bffKey=builder.Configuration["Identity:BffClientKey"];
    if(bffKey is not {Length:>=32}) throw new InvalidOperationException("An authenticated development BFF client key is required.");
    var receiptKey=builder.Configuration["Identity:RefreshReceiptKey"];
    if(receiptKey is not {Length:>=32} || receiptKey==bffKey)throw new InvalidOperationException("A distinct refresh receipt key is required.");
    var signingKey=builder.Configuration["Identity:AccessSigningKey"] ?? "";
    var bytes=Convert.FromBase64String(signingKey);
    if(bytes.SequenceEqual(Convert.FromBase64String(builder.Configuration["Identity:MacKey"] ?? ""))
        || bytes.SequenceEqual(Convert.FromBase64String(builder.Configuration["Identity:MaterialKey"] ?? "")))
        throw new InvalidOperationException("Access signing key must be distinct from MAC/material keys.");
    builder.Services.AddSingleton<IAuthenticationIssuanceGate,PostgresAuthenticationIssuanceGate>();
    builder.Services.AddSingleton(c=>new AccessTokens(signingKey,c.GetRequiredService<TimeProvider>()));
    builder.Services.AddSingleton(c=>new AuthenticationService(
        c.GetRequiredService<Database>(),c.GetRequiredService<Secrets>(),c.GetRequiredService<TimeProvider>(),
        c.GetRequiredService<IAuthenticationIssuanceGate>(),c.GetRequiredService<AccessTokens>()));
    builder.Services.AddSingleton<AuthenticationAdmission>();
    if(invitationProofEnabled) builder.Services.AddSingleton<InvitationContactProofs>();
    if(passwordChangeEnabled)
    {
        if(!builder.Environment.IsDevelopment()) throw new InvalidOperationException("Password recovery adapter is Development-only.");
        var operatorKey=builder.Configuration["Identity:AuthOperatorKey"];
        if(operatorKey is not {Length:>=32} || operatorKey==bffKey) throw new InvalidOperationException("A separate development operator key is required.");
        builder.Services.AddSingleton<CredentialChanges>();
        builder.Services.AddSingleton<PasswordChanges>();
        if(recoveryEnrollmentEnabled) {builder.Services.AddSingleton<RecoveryEnrollment>();builder.Services.AddSingleton<PasswordResetInitiation>();builder.Services.AddSingleton<PasswordResetCompletion>();}
        builder.Services.AddSingleton<IPasswordChangeRunner>(c=>c.GetRequiredService<PasswordChanges>());
        var socket=builder.Configuration["Identity:AuthOperatorSocket"];
        var applicationPort=builder.Configuration.GetValue<int>("Identity:ApplicationPort");
        if(!OperatingSystem.IsLinux() || socket is null || !Path.IsPathFullyQualified(socket)
            || applicationPort is <1024 or >65535) throw new InvalidOperationException("A private Linux operator socket and application port are required.");
        var directory=Path.GetDirectoryName(socket)!;
        Directory.CreateDirectory(directory,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
        if(new DirectoryInfo(directory).LinkTarget is not null || (File.GetUnixFileMode(directory)&(UnixFileMode.GroupRead|UnixFileMode.GroupWrite|UnixFileMode.GroupExecute|UnixFileMode.OtherRead|UnixFileMode.OtherWrite|UnixFileMode.OtherExecute))!=0)
            throw new InvalidOperationException("Operator socket directory must be private to the service account.");
        builder.WebHost.ConfigureKestrel(o=>{o.Listen(System.Net.IPAddress.Loopback,applicationPort);o.ListenUnixSocket(socket);});
        if(builder.Configuration.GetValue("Identity:PasswordChangeWorkerEnabled",true)) builder.Services.AddHostedService<PasswordChangeWorker>();
    }
}
if(builder.Configuration.GetValue("Identity:WorkerEnabled",true)) builder.Services.AddHostedService<ProvisioningWorker>();
var emailProvider=builder.Configuration["Email:Provider"] ?? "console";
if(string.Equals(emailProvider,"smtp",StringComparison.OrdinalIgnoreCase)) builder.Services.AddSingleton<IEmailSender,SmtpEmailSender>();
else builder.Services.AddSingleton<IEmailSender,ConsoleEmailSender>();
if(builder.Configuration.GetValue("Identity:EmailDispatcherEnabled",true)) builder.Services.AddHostedService<EmailDispatcher>();
builder.Services.ConfigureHttpJsonOptions(o=>o.SerializerOptions.DefaultIgnoreCondition=JsonIgnoreCondition.WhenWritingNull);
builder.Services.AddRateLimiter(options=>
{
    options.RejectionStatusCode=429;
    options.OnRejected=async(context,_)=>await WriteError(context.HttpContext,429,"RATE_LIMITED");
    options.AddPolicy("registration",context=>RateLimitPartition.GetFixedWindowLimiter(context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _=>new FixedWindowRateLimiterOptions {PermitLimit=30,Window=TimeSpan.FromMinutes(1),QueueLimit=0}));
    options.AddPolicy("authentication-transport",context=>RateLimitPartition.GetFixedWindowLimiter(context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _=>new FixedWindowRateLimiterOptions {PermitLimit=12000,Window=TimeSpan.FromMinutes(1),QueueLimit=0}));
});
var app=builder.Build();
if(builder.Environment.IsEnvironment("Testing"))
    await app.Services.GetRequiredService<Database>().EnsureRuntimeReady();
app.Use(async(context,next)=>
{
    var diagnosticStarted=System.Diagnostics.Stopwatch.GetTimestamp();
    var diagnosticKey=builder.Configuration["Identity:DevInboxKey"];
    var diagnosticAllowed=builder.Environment.IsDevelopment() && builder.Configuration.GetValue("Identity:ResetTimingDiagnostics",false)
        && context.Connection.RemoteIpAddress is not null && System.Net.IPAddress.IsLoopback(context.Connection.RemoteIpAddress)
        && diagnosticKey is {Length:>=32}
        && Secrets.Equal(context.RequestServices.GetRequiredService<Secrets>().Mac("reset-timing-diagnostic",diagnosticKey),
            context.RequestServices.GetRequiredService<Secrets>().Mac("reset-timing-diagnostic",context.Request.Headers["X-Reset-Timing-Key"].ToString()));
    using var diagnosticScope=diagnosticAllowed?ResetResponseTiming.Diagnostics(sample=>context.Items["reset-timing-sample"]=sample):null;
    if(diagnosticAllowed)context.Response.OnStarting(()=>
    {
        if(context.Items["reset-timing-sample"] is ResetTimingSample sample)
            context.Response.Headers["Server-Timing"]=FormattableString.Invariant($"reset-work;dur={sample.WorkMilliseconds:F3}, reset-total;dur={sample.TotalMilliseconds:F3}, reset-deadline;dur={sample.DeadlineMilliseconds:F3}, pipeline;dur={System.Diagnostics.Stopwatch.GetElapsedTime(diagnosticStarted).TotalMilliseconds:F3}");
        return Task.CompletedTask;
    });
    context.Response.Headers.CacheControl="no-store";
    context.Response.Headers["X-Content-Type-Options"]="nosniff";
    try { await next(); }
    catch(ApiError error) { await WriteError(context,error.Status,error.Code,error.NextAction,error.RetryAfterSeconds); }
    catch(Exception error) when(error is JsonException or BadHttpRequestException)
    { await WriteError(context,400,"VALIDATION_FAILED"); }
    catch(NpgsqlException)
    { await WriteError(context,503,"TEMPORARILY_UNAVAILABLE"); }
});
app.UseRateLimiter();
app.Use(async(context,next)=>
{
    var path=context.Request.Path.Value;
    var privateConnection=context.Connection.LocalPort==0 && context.Connection.LocalIpAddress is null && context.Connection.RemoteIpAddress is null;
    if(path?.StartsWith("/dev/auth/recovery/",StringComparison.Ordinal)==true)
    {
        if(!privateConnection) throw new ApiError(404,"NOT_FOUND");
    }
    else if(privateConnection && passwordChangeEnabled) throw new ApiError(404,"NOT_FOUND");
    var category=path switch {"/auth/login"=>"login","/auth/password/change" or "/auth/recovery/enroll" or "/auth/password/reset" or "/auth/password/reset/complete"=>"change","/auth/refresh" or "/auth/logout" or "/me"=>"session",_=>null};
    if(authenticationEnabled && category is not null)
    {
        var secrets=context.RequestServices.GetRequiredService<Secrets>();
        if(!Secrets.Equal(secrets.Mac("bff-client",bffKey!),secrets.Mac("bff-client",context.Request.Headers["X-Bff-Client-Key"].ToString()))) throw new ApiError(403,"BFF_CREDENTIALS_REJECTED");
        if(!Input.Id(context.Request.Headers["X-Bff-Subject"].ToString()))throw new ApiError(403,"BFF_CREDENTIALS_REJECTED");
        await context.RequestServices.GetRequiredService<AuthenticationAdmission>().Admit(bffClient,context.Request.Headers["X-Bff-Subject"].ToString(),category);
    }
    await next();
});
app.MapGet("/health/live",()=>Results.Ok(new {status="live"}));
app.MapGet("/health/ready",async(Database db)=>
{
    await using var c=await db.Source.OpenConnectionAsync();
    // Registration itself now needs 17/18 (username, delivery attempts), so every enabled mode requires 18.
    var requiredVersion=18;
    var row=await c.One("SELECT version FROM schema_versions WHERE version=@version",("version",requiredVersion));
    return row is null ? Results.StatusCode(503) : Results.Ok(new {status="ready",scope=authenticationEnabled?"internal-authentication":"internal-registration"});
});
if(ownerProvisioningEnabled)
{
    app.MapGet("/internal/owner-provisioning/eligibility/{personId:guid}",
        async(Guid personId,HttpContext context,Secrets secrets,OwnerProvisioningReadiness readiness)=>
        {
            var remote=context.Connection.RemoteIpAddress;
            var supplied=context.Request.Headers["X-Owner-Provisioning-Key"];
            if(remote is null || !System.Net.IPAddress.IsLoopback(remote) || supplied.Count!=1
                || !Secrets.Equal(secrets.Mac("owner-provisioning",ownerProvisioningKey!),
                    secrets.Mac("owner-provisioning",supplied.ToString())))
                return Results.NotFound();
            var result=await readiness.Get(personId);
            return result is null ? Results.NotFound() : Results.Ok(result);
        });
}
    app.MapPost("/auth/register",async(HttpRequest http,RegistrationService service)=>
    {
        var body=await Read<StartRegistration>(http);
        var result=await service.Start(body,http.Headers["Idempotency-Key"].ToString());
        return Results.Json(result,statusCode:202);
    }).RequireRateLimiting("registration");
    app.MapPost("/auth/register/setup",async(HttpRequest http,RegistrationSetupService service)=>
        Results.Json(await service.Request(await Read<VerifyRegistration>(http)),statusCode:202)).RequireRateLimiting("registration");
    app.MapPost("/auth/register/complete",async(HttpRequest http,RegistrationSetupService service)=>
    {
        var result=await service.Complete(await Read<CompleteRegistration>(http),http.Headers["Idempotency-Key"].ToString());
        return Results.Json(result,statusCode:result.Status=="Ready"?200:202);
    }).RequireRateLimiting("registration");
    app.MapPost("/auth/register/verify",async(HttpRequest http,RegistrationService service)=>
    {
        var result=await service.Verify(await Read<VerifyRegistration>(http));
        return Results.Json(result.Result,statusCode:result.Created?201:200);
    }).RequireRateLimiting("registration");
    app.MapPost("/auth/register/resend",async(HttpRequest http,RegistrationService service)=>
    {
        await service.Resend(await Read<ResendVerification>(http));
        return Results.Json(new {status="Accepted"},statusCode:202);
    }).RequireRateLimiting("registration");
if(authenticationEnabled)
{
    void Bff(HttpRequest request,Secrets secrets)
    {
        if(!Secrets.Equal(secrets.Mac("bff-client",bffKey!),secrets.Mac("bff-client",request.Headers["X-Bff-Client-Key"].ToString())))
            throw new ApiError(403,"BFF_CREDENTIALS_REJECTED");
    }
    void InvitationProofService(HttpContext context,Secrets secrets)
    {
        var remote=context.Connection.RemoteIpAddress;
        if(!invitationProofEnabled || remote is null || !System.Net.IPAddress.IsLoopback(remote))
            throw new ApiError(404,"NOT_FOUND");
        if(!Secrets.Equal(secrets.Mac("invitation-proof-service",invitationProofServiceKey!),
            secrets.Mac("invitation-proof-service",context.Request.Headers["X-Invitation-Proof-Service-Key"].ToString())))
            throw new ApiError(403,"INVITATION_PROOF_SERVICE_REJECTED");
    }
    AccessProof Proof(HttpRequest request,Secrets secrets,AccessTokens access)
    {
        Bff(request,secrets);
        var header=request.Headers.Authorization.ToString();
        if(!header.StartsWith("Bearer ",StringComparison.Ordinal) || header.Length>4103) throw new ApiError(401,"UNAUTHORIZED");
        return access.Read(header[7..],bffClient);
    }
    app.MapPost("/auth/login",async(HttpRequest request,Secrets secrets,AuthenticationService service)=>
    {
        Bff(request,secrets);
        return Results.Ok(await service.Login(await Read<LoginRequest>(request),bffClient));
    }).RequireRateLimiting("authentication-transport");
    app.MapPost("/auth/refresh",async(HttpRequest request,Secrets secrets,AuthenticationService service)=>
    {
        Bff(request,secrets);
        var body=await Read<RefreshRequest>(request);
        request.HttpContext.Items["refresh-invoked"]=true;
        return Results.Ok(await service.Refresh(body,bffClient));
    }).RequireRateLimiting("authentication-transport");
    app.MapGet("/me",async(HttpRequest request,Secrets secrets,AccessTokens access,AuthenticationService service)=>
        Results.Ok(await service.Self(Proof(request,secrets,access)))).RequireRateLimiting("authentication-transport");
    if(growthDeliveryEnabled)
    {
        app.MapPost("/auth/platform-referral/accept",async(
            HttpRequest request,
            Secrets secrets,
            AccessTokens access,
            AuthenticationService authentication,
            Database database,
            TimeProvider clock)=>
        {
            var proof=Proof(request,secrets,access);
            var person=await authentication.Self(proof);
            var body=await Read<PlatformReferralAcceptRequest>(request);
            Input.Require(Input.PlatformReferralToken(body.Token));
            var inserted=await GrowthAttributionOutbox.EnqueueAuthenticatedPlatformReferralAcceptance(
                database,secrets,clock,growthPlatformId!.Value,person.PersonId,body.Token);
            return Results.Json(new {status=inserted?"accepted":"already-accepted"},statusCode:inserted?202:200);
        }).RequireRateLimiting("authentication-transport");
    }
    if(invitationProofEnabled)
    {
        app.MapPost("/internal/invitation-contact-proofs/commitment",
            async(HttpContext context,Secrets secrets,InvitationContactProofs proofs)=>
            {
                InvitationProofService(context,secrets);
                return Results.Ok(proofs.Commitment(await Read<InvitationContactCommitmentRequest>(context.Request)));
            }).RequireRateLimiting("authentication-transport");
        app.MapPost("/internal/invitation-contact-proofs/issue",
            async(HttpContext context,Secrets secrets,InvitationContactProofs proofs)=>
            {
                InvitationProofService(context,secrets);
                var header=context.Request.Headers.Authorization.ToString();
                if(!header.StartsWith("Bearer ",StringComparison.Ordinal) || header.Length>4103)
                    throw new ApiError(401,"UNAUTHORIZED");
                return Results.Ok(await proofs.Issue(header[7..],await Read<InvitationContactProofRequest>(context.Request)));
            }).RequireRateLimiting("authentication-transport");
        app.MapPost("/internal/invitation-contact-proofs/verify",
            async(HttpContext context,Secrets secrets,InvitationContactProofs proofs)=>
            {
                InvitationProofService(context,secrets);
                var header=context.Request.Headers.Authorization.ToString();
                if(!header.StartsWith("Bearer ",StringComparison.Ordinal) || header.Length>4103)
                    throw new ApiError(401,"UNAUTHORIZED");
                return Results.Ok(await proofs.Verify(header[7..],await Read<VerifyInvitationContactProofRequest>(context.Request)));
            }).RequireRateLimiting("authentication-transport");
        app.MapPost("/internal/invitation-contact-proofs/person-summary",
            async(HttpContext context,Secrets secrets,InvitationContactProofs proofs)=>
            {
                InvitationProofService(context,secrets);
                var request=await Read<InvitationPersonSummaryRequest>(context.Request);
                return Results.Ok(await proofs.Summary(request.PersonId));
            }).RequireRateLimiting("authentication-transport");
    }
    app.MapPost("/auth/logout",async(HttpRequest request,Secrets secrets,AccessTokens access,AuthenticationService service)=>
    {
        var proof=Proof(request,secrets,access);
        var body=await Read<LogoutRequest>(request);
        Input.Require(body.SessionId==proof.SessionId);
        await service.Logout(proof);
        return Results.NoContent();
    }).RequireRateLimiting("authentication-transport");
    if(passwordChangeEnabled)
    {
        app.MapPost("/auth/password/change",async(HttpRequest request,Secrets secrets,AccessTokens access,PasswordChanges changes)=>
        {
            _=Proof(request,secrets,access);
            return Results.Json(await changes.Accept(request.Headers.Authorization.ToString()[7..],bffClient,
                await Read<ChangePasswordRequest>(request)),statusCode:202);
        }).RequireRateLimiting("authentication-transport");
        if(recoveryEnrollmentEnabled)
        {
            app.MapPost("/auth/password/reset",async(HttpRequest request,Secrets secrets,PasswordResetInitiation initiation)=>
            {
                Bff(request,secrets);
                return Results.Json(await initiation.Start(bffClient,await Read<StartPasswordReset>(request)),statusCode:202);
            }).RequireRateLimiting("authentication-transport");
            app.MapPost("/auth/password/reset/complete",async(HttpRequest request,Secrets secrets,PasswordResetCompletion completion)=>
            {
                Bff(request,secrets);
                return Results.Accepted(value:await completion.Accept(bffClient,await Read<CompletePasswordReset>(request)));
            }).RequireRateLimiting("authentication-transport");
            app.MapPost("/auth/recovery/enroll",async(HttpRequest request,Secrets secrets,AccessTokens access,RecoveryEnrollment enrollment)=>
            {
                _=Proof(request,secrets,access);
                return Results.Ok(await enrollment.Enroll(request.Headers.Authorization.ToString()[7..],bffClient,
                    await Read<EnrollRecoveryCodeRequest>(request)));
            }).RequireRateLimiting("authentication-transport");
        }
        void Operator(HttpContext context,Secrets secrets)
        {
            if(context.Connection.LocalPort!=0 || context.Connection.LocalIpAddress is not null || context.Connection.RemoteIpAddress is not null
                || !Secrets.Equal(secrets.Mac("auth-operator",builder.Configuration["Identity:AuthOperatorKey"]!),
                    secrets.Mac("auth-operator",context.Request.Headers["X-Auth-Operator-Key"].ToString()))) throw new ApiError(404,"NOT_FOUND");
        }
        app.MapGet("/dev/auth/recovery/{id:guid}",async(Guid id,HttpContext context,Secrets secrets,PasswordChanges changes)=>
        {
            Operator(context,secrets); return Results.Ok(await changes.Status(id));
        }).RequireRateLimiting("registration");
        app.MapPost("/dev/auth/recovery/{id:guid}",async(Guid id,HttpContext context,Secrets secrets,PasswordChanges changes)=>
        {
            Operator(context,secrets); var request=await Read<RecoveryRequest>(context.Request);
            try {return Results.Ok(await changes.Recover(id,request.Action));}
            catch(InvalidOperationException) {throw new ApiError(409,"RECOVERY_CONFLICT");}
        }).RequireRateLimiting("registration");
    }
}
// Fake inbox is opt-in, loopback-only, authenticated and unavailable outside Development.
if(builder.Environment.IsDevelopment() && builder.Configuration["Identity:DevInboxKey"] is {Length: >= 32} inboxKey)
{
    app.MapGet("/dev/inbox/{id}",async(string id,HttpContext context,Database db,Secrets secrets)=>
    {
        var remote=context.Connection.RemoteIpAddress;
        if(remote is null || !System.Net.IPAddress.IsLoopback(remote)
            || !Secrets.Equal(secrets.Mac("dev",inboxKey),secrets.Mac("dev",context.Request.Headers["X-Dev-Inbox-Key"].ToString()))) return Results.NotFound();
        await using var c=await db.Source.OpenConnectionAsync();
        var row=await c.One("SELECT * FROM delivery_outbox WHERE verification_id=@id AND sealed_code IS NOT NULL AND expires_at>now() ORDER BY created_at DESC LIMIT 1",("id",id));
        return row is null ? Results.NotFound() : Results.Ok(new {code=secrets.Open(row.Get<byte[]>("sealed_code"),"delivery:"+row.Get<Guid>("id"))});
    });
    if(recoveryEnrollmentEnabled)
    {
        app.MapGet("/dev/reset-inbox/{id}",async(string id,HttpContext context,Database db,Secrets secrets)=>
        {
            var remote=context.Connection.RemoteIpAddress;
            if(remote is null || !System.Net.IPAddress.IsLoopback(remote)
                || !Secrets.Equal(secrets.Mac("dev",inboxKey),secrets.Mac("dev",context.Request.Headers["X-Dev-Inbox-Key"].ToString()))) return Results.NotFound();
            await using var c=await db.Source.OpenConnectionAsync();
            var row=await c.One("SELECT * FROM auth_reset_delivery WHERE challenge_id=@id AND sealed_code IS NOT NULL AND expires_at>now()",("id",id));
            return row is null ? Results.NotFound() : Results.Ok(new {code=secrets.Open(row.Get<byte[]>("sealed_code"),"reset-delivery:"+row.Get<Guid>("id"))});
        });
    }
    app.MapGet("/dev/setup-inbox/{id}",async(string id,HttpContext context,Database db,Secrets secrets)=>
    {
        var remote=context.Connection.RemoteIpAddress;
        if(remote is null || !System.Net.IPAddress.IsLoopback(remote)
            || !Secrets.Equal(secrets.Mac("dev",inboxKey),secrets.Mac("dev",context.Request.Headers["X-Dev-Inbox-Key"].ToString()))) return Results.NotFound();
        await using var c=await db.Source.OpenConnectionAsync();
        var row=await c.One("SELECT * FROM setup_delivery_outbox WHERE setup_id=@id AND sealed_code IS NOT NULL AND expires_at>now()",("id",id));
        return row is null ? Results.NotFound() : Results.Ok(new {code=secrets.Open(row.Get<byte[]>("sealed_code"),"setup-delivery:"+row.Get<Guid>("id"))});
    });
}
app.Run();

static Task WriteError(HttpContext context,int status,string code,string? nextAction=null,int? retryAfterSeconds=null)
{
    context.Response.StatusCode=status;
    var key=context.RequestServices.GetRequiredService<IConfiguration>()["Identity:RefreshReceiptKey"];
    if(context.Request.Path=="/auth/refresh" && !context.Items.ContainsKey("refresh-invoked")
        && RefreshRejection.Allowed(status,code) && key is {Length:>=32}
        && Guid.TryParseExact(context.Request.Headers["X-Refresh-Request"].ToString(),"D",out var reference) && reference!=Guid.Empty)
    {
        var retry=status==429?60:2;
        context.Response.Headers.RetryAfter=retry.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return context.Response.WriteAsJsonAsync(RefreshRejection.Create(key,status,code,reference,retry));
    }
    if(status==429 && context.Request.Path.StartsWithSegments("/auth/register"))
        context.Response.Headers.RetryAfter=(retryAfterSeconds ?? 60).ToString(System.Globalization.CultureInfo.InvariantCulture);
    return context.Response.WriteAsJsonAsync(new {error=new {code,message="Request could not be completed.",nextAction},traceId=context.TraceIdentifier});
}

static async Task<T> Read<T>(HttpRequest request)
{
    Input.Require(request.HasJsonContentType());
    using var document=await JsonDocument.ParseAsync(request.Body);
    Input.Require(document.RootElement.ValueKind==JsonValueKind.Object);
    var seen=new HashSet<string>();
    foreach(var property in document.RootElement.EnumerateObject())
        Input.Require(property.Value.ValueKind!=JsonValueKind.Null && seen.Add(property.Name));
    return document.RootElement.Deserialize<T>(new JsonSerializerOptions(JsonSerializerDefaults.Web)
    {PropertyNameCaseInsensitive=false,UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow}) ?? throw new ApiError(400,"VALIDATION_FAILED");
}

public partial class Program { }
public sealed record LogoutRequest(Guid SessionId);
