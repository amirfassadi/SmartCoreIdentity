using System;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using SmartCore.Identity;

internal sealed class FaultyEmailSender : IEmailSender
{
    public bool IsRealDelivery => true;
    private int _failuresRemaining;
    private readonly Exception _failure;
    public int Calls { get; private set; }
    public FaultyEmailSender(int failures = 0, Exception? failure = null)
    {
        _failuresRemaining = failures;
        _failure = failure ?? new InvalidOperationException("transient smtp failure");
    }
    public void Reset(int failures) { _failuresRemaining = failures; Calls = 0; }
    public Task SendAsync(string to, string subject, string body, CancellationToken cancellationToken)
    {
        Calls++;
        cancellationToken.ThrowIfCancellationRequested();
        if (_failuresRemaining > 0) { _failuresRemaining--; throw _failure; }
        return Task.CompletedTask;
    }
}

// Blocks the first send until the test releases it, so a second worker can run while a send is in flight.
internal sealed class SlowEmailSender : IEmailSender
{
    public bool IsRealDelivery => true;
    public int Calls { get; private set; }
    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public async Task SendAsync(string to, string subject, string body, CancellationToken cancellationToken)
    {
        Calls++;
        Started.TrySetResult();
        await Release.Task.WaitAsync(cancellationToken);
    }
}

internal static class EmailDeliveryChecks
{
    public static async Task<int> Run(Database db, Secrets secrets, TimeProvider clock, Action<TimeSpan> advance)
    {
        var count = 0;
        void Check(bool value, string label) { if (!value) throw new Exception("FAIL: " + label); Console.WriteLine("PASS: " + label); count++; }
        await using var sql = await db.Source.OpenConnectionAsync();

        // Helper: start a registration to create a delivery_outbox row.
        async Task<(string VerificationId, Guid DeliveryId)> StartDelivery()
        {
            var service = new RegistrationService(db, secrets, clock);
            var request = new StartRegistration(Guid.NewGuid() + "@example.test", null, "correct horse battery staple", "Amir", Secrets.Token(), null, "user" + Guid.NewGuid().ToString("N")[..8]);
            var started = await service.Start(request, Secrets.Token());
            var row = await sql.One("SELECT id FROM delivery_outbox WHERE verification_id=@id ORDER BY created_at DESC LIMIT 1", ("id", started.VerificationSessionId));
            return (started.VerificationSessionId, row!.Get<Guid>("id"));
        }

        // 1. Transient SMTP error + retry.
        await sql.Execute("TRUNCATE delivery_outbox, setup_delivery_outbox CASCADE");
        var (v1, d1) = await StartDelivery();
        var sender1 = new FaultyEmailSender(1);
        var dispatcher1 = new EmailDispatcher(db, secrets, clock, sender1, NullLogger<EmailDispatcher>.Instance);
        await dispatcher1.Tick();
        var row1 = (await sql.One("SELECT delivered_at, sealed_code, delivery_error, delivery_attempts, next_delivery_attempt_at FROM delivery_outbox WHERE id=@id", ("id", d1)))!;
        Check(!row1.Has("delivered_at"), "transient failure leaves row undelivered");
        Check(row1.Has("sealed_code"), "transient failure preserves sealed code");
        Check(row1.Get<int>("delivery_attempts") == 1, "transient failure increments attempt counter");
        advance(TimeSpan.FromSeconds(6));
        await dispatcher1.Tick();
        var row1b = (await sql.One("SELECT delivered_at, sealed_code FROM delivery_outbox WHERE id=@id", ("id", d1)))!;
        Check(row1b.Has("delivered_at"), "retry after transient failure marks delivered");
        Check(sender1.Calls == 2, "transient failure then success uses two send attempts");

        // 2. Max attempts -> sealed code nullified.
        await sql.Execute("TRUNCATE delivery_outbox, setup_delivery_outbox CASCADE");
        var (v2, d2) = await StartDelivery();
        var sender2 = new FaultyEmailSender(100); // always fail
        var dispatcher2 = new EmailDispatcher(db, secrets, clock, sender2, NullLogger<EmailDispatcher>.Instance);
        for (var i = 0; i < 6; i++)
        {
            await dispatcher2.Tick();
            advance(TimeSpan.FromSeconds(130));
        }
        var row2 = (await sql.One("SELECT sealed_code, delivery_error, delivery_attempts FROM delivery_outbox WHERE id=@id", ("id", d2)))!;
        Check(!row2.Has("sealed_code"), "max attempts nullifies sealed code");
        Check(row2.Get<string>("delivery_error") == "DeliveryFailed", "max attempts records DeliveryFailed");
        Check(sender2.Calls == 5, "max attempts stops after five send attempts");

        // 2b. A row already at the attempt cap (crash before cleanup) is never sent again.
        await sql.Execute("TRUNCATE delivery_outbox, setup_delivery_outbox CASCADE");
        var (v2b, d2b) = await StartDelivery();
        await sql.Execute("UPDATE delivery_outbox SET delivery_attempts=5 WHERE id=@id", ("id", d2b));
        var sender2b = new FaultyEmailSender(0);
        var dispatcher2b = new EmailDispatcher(db, secrets, clock, sender2b, NullLogger<EmailDispatcher>.Instance);
        await dispatcher2b.Tick();
        Check(sender2b.Calls == 0, "an exhausted row is not claimed or sent again");

        // 3. Expiry erases sealed code.
        await sql.Execute("TRUNCATE delivery_outbox, setup_delivery_outbox CASCADE");
        var (v3, d3) = await StartDelivery();
        // Advance clock beyond the 10-minute expiry.
        advance(TimeSpan.FromMinutes(11));
        var sender3 = new FaultyEmailSender(0);
        var dispatcher3 = new EmailDispatcher(db, secrets, clock, sender3, NullLogger<EmailDispatcher>.Instance);
        await dispatcher3.Tick();
        var row3 = (await sql.One("SELECT sealed_code FROM delivery_outbox WHERE id=@id", ("id", d3)))!;
        Check(!row3.Has("sealed_code"), "expired delivery code is erased");
        Check(sender3.Calls == 0, "expired row is not sent");

        // 4. Concurrent workers: one claim, one send.
        await sql.Execute("TRUNCATE delivery_outbox, setup_delivery_outbox CASCADE");
        var (v4, d4) = await StartDelivery();
        var sender4 = new FaultyEmailSender(0);
        var dispatcher4a = new EmailDispatcher(db, secrets, clock, sender4, NullLogger<EmailDispatcher>.Instance);
        var dispatcher4b = new EmailDispatcher(db, secrets, clock, sender4, NullLogger<EmailDispatcher>.Instance);
        await Task.WhenAll(dispatcher4a.Tick(), dispatcher4b.Tick());
        var row4 = (await sql.One("SELECT delivered_at FROM delivery_outbox WHERE id=@id", ("id", d4)))!;
        Check(row4.Has("delivered_at"), "concurrent ticks deliver the row");
        Check(sender4.Calls == 1, "concurrent ticks process each row once");

        // 5. A slow send must not be re-claimed by a second worker (per-message claim + lease).
        await sql.Execute("TRUNCATE delivery_outbox, setup_delivery_outbox CASCADE");
        var (v5, d5) = await StartDelivery();
        var slow = new SlowEmailSender();
        var dispatcher5a = new EmailDispatcher(db, secrets, clock, slow, NullLogger<EmailDispatcher>.Instance);
        var dispatcher5b = new EmailDispatcher(db, secrets, clock, slow, NullLogger<EmailDispatcher>.Instance);
        var firstTick = dispatcher5a.Tick();
        await slow.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var secondTick = dispatcher5b.Tick();
        await secondTick.WaitAsync(TimeSpan.FromSeconds(10));
        Check(slow.Calls == 1, "a second worker does not send while the first send is in flight");
        var row5 = (await sql.One("SELECT delivered_at FROM delivery_outbox WHERE id=@id", ("id", d5)))!;
        Check(!row5.Has("delivered_at"), "the in-flight row is not marked delivered early");
        slow.Release.TrySetResult();
        await firstTick.WaitAsync(TimeSpan.FromSeconds(10));
        var row5b = (await sql.One("SELECT delivered_at, delivery_attempts FROM delivery_outbox WHERE id=@id", ("id", d5)))!;
        Check(row5b.Has("delivered_at") && row5b.Get<int>("delivery_attempts") == 1, "the slow send completes once and marks its own attempt delivered");

        return count;
    }
}
