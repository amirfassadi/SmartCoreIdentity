using System.Net;
using System.Net.Mail;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace SmartCore.Identity;

public interface IEmailSender
{
    bool IsRealDelivery { get; }
    Task SendAsync(string to, string subject, string body, CancellationToken cancellationToken);
}

public sealed class ConsoleEmailSender(ILogger<ConsoleEmailSender> logger) : IEmailSender
{
    public bool IsRealDelivery => false;
    public Task SendAsync(string to, string subject, string body, CancellationToken cancellationToken)
    {
        // Never log the OTP or any secret-bearing body content.
        logger.LogInformation("Email delivery queued to {Recipient} (subject={Subject})", to, subject);
        return Task.CompletedTask;
    }
}

public sealed class SmtpEmailSender(IConfiguration configuration) : IEmailSender
{
    public bool IsRealDelivery => true;
    public async Task SendAsync(string to, string subject, string body, CancellationToken cancellationToken)
    {
        var host = configuration["Email:Smtp:Host"] ?? throw new InvalidOperationException("Email:Smtp:Host is required.");
        var port = configuration.GetValue<int>("Email:Smtp:Port", 587);
        var useSsl = configuration.GetValue<bool>("Email:Smtp:UseSsl", true);
        var timeoutSeconds = configuration.GetValue<int>("Email:Smtp:TimeoutSeconds", 30);
        var username = configuration["Email:Smtp:Username"];
        var password = configuration["Email:Smtp:Password"];
        var fromAddress = configuration["Email:FromAddress"] ?? throw new InvalidOperationException("Email:FromAddress is required.");
        var fromName = configuration["Email:FromName"] ?? "SmartCore Identity";
        using var client = new SmtpClient(host, port)
        {
            EnableSsl = useSsl,
            DeliveryMethod = SmtpDeliveryMethod.Network,
            Timeout = checked(timeoutSeconds * 1000),
            UseDefaultCredentials = string.IsNullOrWhiteSpace(username)
        };
        if (!string.IsNullOrWhiteSpace(username))
            client.Credentials = new NetworkCredential(username, password);
        using var message = new MailMessage(new MailAddress(fromAddress, fromName), new MailAddress(to))
        {
            Subject = subject,
            Body = body,
            IsBodyHtml = false
        };
        await client.SendMailAsync(message, cancellationToken);
    }
}

public sealed class EmailDispatcher(
    Database db,
    Secrets secrets,
    TimeProvider clock,
    IEmailSender sender,
    ILogger<EmailDispatcher> logger) : BackgroundService
{
    private const int MaxAttempts = 5;
    private const int BatchLimit = 20;
    // Each message is claimed only just before its own send. The lease therefore covers exactly one
    // send (SendDeadline) plus margin, not a whole batch. A crashed sender delays that row's retry,
    // but a later batch entry can never be claimed while an earlier send is still running.
    private static readonly TimeSpan SendDeadline = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan ClaimLease = TimeSpan.FromSeconds(90);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await Tick(stoppingToken); }
            catch (Exception error) when (error is NpgsqlException or InvalidOperationException or OperationCanceledException)
            { logger.LogWarning("Email dispatcher temporarily unavailable ({ErrorType})", error.GetType().Name); }
            try { await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }

    public async Task Tick(CancellationToken cancellationToken = default)
    {
        // Console mode must never report or record a delivery it did not perform.
        if (!sender.IsRealDelivery) return;
        for (var i = 0; i < BatchLimit && !cancellationToken.IsCancellationRequested; i++)
        {
            var item = await ClaimRegistration(cancellationToken);
            if (item is null) break;
            await ProcessRegistration(item.Value, cancellationToken);
        }
        for (var i = 0; i < BatchLimit && !cancellationToken.IsCancellationRequested; i++)
        {
            var item = await ClaimSetup(cancellationToken);
            if (item is null) break;
            await ProcessSetup(item.Value, cancellationToken);
        }
        // Expire stale sealed codes (already handled by ProvisioningWorker, but keep local for safety).
        var now = Timestamps.Now(clock);
        await using var connection = await db.Source.OpenConnectionAsync(cancellationToken);
        await connection.Execute("UPDATE delivery_outbox SET sealed_code=NULL WHERE expires_at<=@now", ("now", now));
        await connection.Execute("UPDATE setup_delivery_outbox SET sealed_code=NULL WHERE expires_at<=@now", ("now", now));
    }

    private async Task<(Guid Id, string VerificationId, byte[] SealedCode, DateTimeOffset ExpiresAt, int Attempts)?> ClaimRegistration(CancellationToken ct)
    {
        var now = Timestamps.Now(clock);
        await using var connection = await db.Source.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        var row = await connection.One("""
            SELECT id, verification_id, sealed_code, expires_at, delivery_attempts
            FROM delivery_outbox
            WHERE sealed_code IS NOT NULL AND delivered_at IS NULL
              AND expires_at > @now
              AND delivery_attempts < @maxAttempts
              AND (next_delivery_attempt_at IS NULL OR next_delivery_attempt_at <= @now)
            ORDER BY created_at
            LIMIT 1
            FOR UPDATE SKIP LOCKED
            """, ("now", now), ("maxAttempts", MaxAttempts));
        if (row is null) { await tx.RollbackAsync(ct); return null; }
        var id = row.Get<Guid>("id");
        await connection.Execute("""
            UPDATE delivery_outbox
            SET delivery_attempts = delivery_attempts + 1,
                next_delivery_attempt_at = @next,
                delivery_error = NULL
            WHERE id = @id
            """, ("id", id), ("next", now.Add(ClaimLease)));
        await tx.CommitAsync(ct);
        return (id, row.Get<string>("verification_id"), row.Get<byte[]>("sealed_code"), row.Time("expires_at"), row.Get<int>("delivery_attempts"));
    }

    private async Task<(Guid Id, string SetupId, byte[] SealedCode, DateTimeOffset ExpiresAt, int Attempts)?> ClaimSetup(CancellationToken ct)
    {
        var now = Timestamps.Now(clock);
        await using var connection = await db.Source.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        var row = await connection.One("""
            SELECT id, setup_id, sealed_code, expires_at, delivery_attempts
            FROM setup_delivery_outbox
            WHERE sealed_code IS NOT NULL AND delivered_at IS NULL
              AND expires_at > @now
              AND delivery_attempts < @maxAttempts
              AND (next_delivery_attempt_at IS NULL OR next_delivery_attempt_at <= @now)
            ORDER BY created_at
            LIMIT 1
            FOR UPDATE SKIP LOCKED
            """, ("now", now), ("maxAttempts", MaxAttempts));
        if (row is null) { await tx.RollbackAsync(ct); return null; }
        var id = row.Get<Guid>("id");
        await connection.Execute("""
            UPDATE setup_delivery_outbox
            SET delivery_attempts = delivery_attempts + 1,
                next_delivery_attempt_at = @next,
                delivery_error = NULL
            WHERE id = @id
            """, ("id", id), ("next", now.Add(ClaimLease)));
        await tx.CommitAsync(ct);
        return (id, row.Get<string>("setup_id"), row.Get<byte[]>("sealed_code"), row.Time("expires_at"), row.Get<int>("delivery_attempts"));
    }

    private async Task ProcessRegistration((Guid Id, string VerificationId, byte[] SealedCode, DateTimeOffset ExpiresAt, int Attempts) item, CancellationToken ct)
    {
        string code;
        try { code = secrets.Open(item.SealedCode, "delivery:" + item.Id); }
        catch
        {
            await MarkFailed("delivery_outbox", item.Id, "UnsealFailed", item.Attempts + 1, nullify: true);
            return;
        }
        // Look up recipient email from verification_sessions.
        string? recipient = null;
        await using (var c = await db.Source.OpenConnectionAsync(ct))
        {
            var row = await c.One("SELECT contact, contact_kind FROM verification_sessions WHERE id=@id", ("id", item.VerificationId));
            if (row is not null && row.Get<string>("contact_kind") == "email")
                recipient = row.Get<string>("contact");
        }
        if (string.IsNullOrWhiteSpace(recipient))
        {
            await MarkFailed("delivery_outbox", item.Id, "NoRecipient", item.Attempts + 1, nullify: true);
            return;
        }
        // A row can expire while it waits behind a slow batch; never send an expired code.
        if (item.ExpiresAt <= Timestamps.Now(clock))
        {
            await MarkFailed("delivery_outbox", item.Id, "Expired", item.Attempts + 1, nullify: true);
            return;
        }
        try
        {
            // The provider call itself must have a hard deadline, independent of SmtpClient.Timeout.
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(SendDeadline);
            await sender.SendAsync(recipient, "SmartCore verification code", $"Your verification code is: {code}\nIt expires at {item.ExpiresAt:O}.", deadline.Token);
            await using var c = await db.Source.OpenConnectionAsync(ct);
            await c.Execute("UPDATE delivery_outbox SET delivered_at=@now WHERE id=@id AND delivery_attempts=@attempt",
                ("now", Timestamps.Now(clock)), ("id", item.Id), ("attempt", item.Attempts + 1));
        }
        catch (Exception error)
        {
            logger.LogWarning("Email delivery failed for {Recipient} ({ErrorType})", recipient, error.GetType().Name);
            if (item.Attempts + 1 >= MaxAttempts)
                await MarkFailed("delivery_outbox", item.Id, "DeliveryFailed", item.Attempts + 1, nullify: true);
            else
                await MarkError("delivery_outbox", item.Id, "DeliveryFailed", item.Attempts + 1);
        }
        // Avoid retaining the plaintext code in any local variable beyond this scope.
        code = string.Empty;
    }

    private async Task ProcessSetup((Guid Id, string SetupId, byte[] SealedCode, DateTimeOffset ExpiresAt, int Attempts) item, CancellationToken ct)
    {
        string code;
        try { code = secrets.Open(item.SealedCode, "setup-delivery:" + item.Id); }
        catch
        {
            await MarkFailed("setup_delivery_outbox", item.Id, "UnsealFailed", item.Attempts + 1, nullify: true);
            return;
        }
        string? recipient = null;
        string? verificationId = null;
        await using (var c = await db.Source.OpenConnectionAsync(ct))
        {
            var row = await c.One("SELECT verification_id FROM setup_challenges WHERE id=@id", ("id", item.SetupId));
            if (row is not null) verificationId = row.Get<string>("verification_id");
            if (verificationId is not null)
            {
                var vrow = await c.One("SELECT contact, contact_kind FROM verification_sessions WHERE id=@id", ("id", verificationId));
                if (vrow is not null && vrow.Get<string>("contact_kind") == "email")
                    recipient = vrow.Get<string>("contact");
            }
        }
        if (string.IsNullOrWhiteSpace(recipient))
        {
            await MarkFailed("setup_delivery_outbox", item.Id, "NoRecipient", item.Attempts + 1, nullify: true);
            return;
        }
        if (item.ExpiresAt <= Timestamps.Now(clock))
        {
            await MarkFailed("setup_delivery_outbox", item.Id, "Expired", item.Attempts + 1, nullify: true);
            return;
        }
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(SendDeadline);
            await sender.SendAsync(recipient, "SmartCore setup code", $"Your setup code is: {code}\nIt expires at {item.ExpiresAt:O}.", deadline.Token);
            await using var c = await db.Source.OpenConnectionAsync(ct);
            await c.Execute("UPDATE setup_delivery_outbox SET delivered_at=@now WHERE id=@id AND delivery_attempts=@attempt",
                ("now", Timestamps.Now(clock)), ("id", item.Id), ("attempt", item.Attempts + 1));
        }
        catch (Exception error)
        {
            logger.LogWarning("Email delivery failed for {Recipient} ({ErrorType})", recipient, error.GetType().Name);
            if (item.Attempts + 1 >= MaxAttempts)
                await MarkFailed("setup_delivery_outbox", item.Id, "DeliveryFailed", item.Attempts + 1, nullify: true);
            else
                await MarkError("setup_delivery_outbox", item.Id, "DeliveryFailed", item.Attempts + 1);
        }
        code = string.Empty;
    }

    // Every terminal update is guarded by the attempt number this worker claimed. A stale worker
    // whose lease expired cannot overwrite a newer attempt's state.
    private async Task MarkFailed(string table, Guid id, string error, int attempt, bool nullify)
    {
        await using var c = await db.Source.OpenConnectionAsync();
        if (nullify)
            await c.Execute($"UPDATE {table} SET sealed_code=NULL, delivery_error=@error WHERE id=@id AND delivery_attempts=@attempt",
                ("error", error), ("id", id), ("attempt", attempt));
        else
            await c.Execute($"UPDATE {table} SET delivery_error=@error WHERE id=@id AND delivery_attempts=@attempt",
                ("error", error), ("id", id), ("attempt", attempt));
    }

    private async Task MarkError(string table, Guid id, string error, int attempt)
    {
        await using var c = await db.Source.OpenConnectionAsync();
        await c.Execute($"UPDATE {table} SET delivery_error=@error, next_delivery_attempt_at=@next WHERE id=@id AND delivery_attempts=@attempt",
            ("error", error), ("id", id), ("attempt", attempt), ("next", Timestamps.Now(clock).AddSeconds(BackoffSeconds(attempt))));
    }

    private static int BackoffSeconds(int attempt) => attempt switch
    {
        <= 1 => 5,
        2 => 15,
        3 => 30,
        4 => 60,
        _ => 120
    };
}
