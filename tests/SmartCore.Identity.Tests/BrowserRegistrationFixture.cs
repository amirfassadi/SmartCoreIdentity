using System.Text.Json;
using SmartCore.Identity;

// Explicit disposable CLI only. Proof/IDs are carried over private pipes, never HTTP diagnostics.
internal static class BrowserRegistrationFixture
{
    private sealed record Configuration(string Connection, string MacKey, string MaterialKey, string Action, string Contact);
    public static async Task Run()
    {
        if (Environment.GetEnvironmentVariable("SMARTCORE_TEST_ALLOW_RESET") != "yes") throw new Exception("Disposable opt-in required.");
        var input = JsonSerializer.Deserialize<Configuration>((await Console.In.ReadLineAsync())!)!;
        await using var db = new Database(input.Connection);
        var secrets = new Secrets(input.MacKey,input.MaterialKey);
        await using var sql = await db.Source.OpenConnectionAsync();
        if (input.Action == "GrowthDelivery") {
            var person = await sql.One("SELECT id FROM persons WHERE contact=@contact",("contact",input.Contact));
            if (person is null) throw new Exception("Missing registration fixture.");
            var delivery = await sql.One("""
                SELECT
                    (SELECT count(*) FROM identity_growth_attribution_outbox
                     WHERE payload->>'subjectId'=@person) AS attribution_count,
                    (SELECT count(*) FROM identity_growth_attribution_outbox
                     WHERE payload->>'subjectId'=@person
                       AND (delivered_at IS NOT NULL OR recovery_needed OR last_error='HttpPermanent'))
                       AS attribution_settled,
                    (SELECT count(*) FROM identity_growth_referral_outbox
                     WHERE person_id=@person::uuid) AS referral_count,
                    (SELECT count(*) FROM identity_growth_referral_outbox
                     WHERE person_id=@person::uuid
                       AND (delivered_at IS NOT NULL OR recovery_needed OR last_error='HttpPermanent'))
                       AS referral_settled,
                    (SELECT count(*) FROM identity_growth_attribution_outbox
                     WHERE payload->>'subjectId'=@person AND attempts>0) AS attribution_attempted,
                    (SELECT count(*) FROM identity_growth_referral_outbox
                     WHERE person_id=@person::uuid AND attempts>0) AS referral_attempted,
                    (SELECT count(*) FROM identity_growth_attribution_outbox
                     WHERE payload->>'subjectId'=@person AND last_error IS NOT NULL)
                       AS attribution_failed,
                    (SELECT count(*) FROM identity_growth_referral_outbox
                     WHERE person_id=@person::uuid AND last_error IS NOT NULL)
                       AS referral_failed,
                    (SELECT accepted_at FROM identity_growth_referral_outbox
                     WHERE person_id=@person::uuid ORDER BY accepted_at DESC LIMIT 1)
                       AS referral_accepted_at,
                    (SELECT delivered_at FROM identity_growth_referral_outbox
                     WHERE person_id=@person::uuid ORDER BY accepted_at DESC LIMIT 1)
                       AS referral_delivered_at,
                    (SELECT recovery_needed FROM identity_growth_referral_outbox
                     WHERE person_id=@person::uuid ORDER BY accepted_at DESC LIMIT 1)
                       AS referral_recovery_needed,
                    (SELECT last_error FROM identity_growth_referral_outbox
                     WHERE person_id=@person::uuid ORDER BY accepted_at DESC LIMIT 1)
                       AS referral_last_error
                """,("person",person.Get<Guid>("id").ToString("D")));
            Console.WriteLine(JsonSerializer.Serialize(new {
                PersonId=person.Get<Guid>("id"),
                AttributionCount=delivery!.Get<long>("attribution_count"),
                AttributionSettled=delivery.Get<long>("attribution_settled"),
                ReferralCount=delivery.Get<long>("referral_count"),
                ReferralSettled=delivery.Get<long>("referral_settled"),
                AttributionAttempted=delivery.Get<long>("attribution_attempted"),
                ReferralAttempted=delivery.Get<long>("referral_attempted"),
                AttributionFailed=delivery.Get<long>("attribution_failed"),
                ReferralFailed=delivery.Get<long>("referral_failed"),
                ReferralAcceptedAt=delivery.Has("referral_accepted_at")
                    ? delivery.Time("referral_accepted_at") : (DateTimeOffset?)null,
                ReferralDeliveredAt=delivery.Has("referral_delivered_at")
                    ? delivery.Time("referral_delivered_at") : (DateTimeOffset?)null,
                ReferralRecoveryNeeded=delivery.Has("referral_recovery_needed")
                    && delivery.Get<bool>("referral_recovery_needed"),
                ReferralLastError=delivery.Has("referral_last_error")
                    ? delivery.Optional<string>("referral_last_error") : null,
            }));
            return;
        }
        if (input.Action == "SeedPending") {
            var service = new RegistrationService(db,secrets,TimeProvider.System);
            var binding = Secrets.Token();
            var start = await service.Start(new(input.Contact,null,"private abandoned registration password","Pending fixture",binding),Secrets.Token());
            var delivery = await sql.One("SELECT id,sealed_code FROM delivery_outbox WHERE verification_id=@id",("id",start.VerificationSessionId));
            var code = secrets.Open(delivery!.Get<byte[]>("sealed_code"),"delivery:"+delivery.Get<Guid>("id"));
            await service.Verify(new(start.VerificationSessionId,code,binding));
            // Expire original material so a distinct setup candidate can recover the unfinished registration.
            await sql.Execute("UPDATE registrations SET material_expires_at=@past WHERE person_id IN (SELECT id FROM persons WHERE contact=@contact)",("past",DateTimeOffset.UtcNow.AddMinutes(-1)),("contact",input.Contact));
            Console.WriteLine("{}");return;
        }
        if (input.Action is "Provision" or "ProvisionOriginal") {
            if (input.Action == "ProvisionOriginal") await sql.Execute("UPDATE registrations SET material_expires_at=@future WHERE person_id IN (SELECT id FROM persons WHERE contact=@contact)",("future",DateTimeOffset.UtcNow.AddMinutes(5)),("contact",input.Contact));
            var registration = await sql.One("SELECT r.id FROM registrations r JOIN persons p ON p.id=r.person_id WHERE p.contact=@contact",("contact",input.Contact));
            var worker = new Provisioning(db,secrets,TimeProvider.System);
            await worker.EnsureCredential(registration!.Get<Guid>("id"));
            await worker.MarkReady(registration.Get<Guid>("id"));
            await worker.Acknowledge(registration.Get<Guid>("id"));
            Console.WriteLine("{}");return;
        }
        var row = await sql.One("SELECT id,attempts FROM verification_sessions WHERE contact=@contact ORDER BY created_at DESC LIMIT 1",("contact",input.Contact));
        if (row is null) throw new Exception("Missing verification fixture.");
        var id = row.Get<string>("id");
        if (input.Action == "AllowResend") await sql.Execute("UPDATE verification_sessions SET last_sent_at=@past WHERE id=@id",("past",DateTimeOffset.UtcNow.AddMinutes(-2)),("id",id));
        else if (input.Action == "Expire") await sql.Execute("UPDATE verification_sessions SET expires_at=@past WHERE id=@id",("past",DateTimeOffset.UtcNow.AddMinutes(-1)),("id",id));
        else if (input.Action != "Inspect") throw new Exception("Unknown fixture action.");
        var setup = await sql.One("SELECT id FROM setup_challenges WHERE verification_id=@id",("id",id));
        var count = await sql.One("SELECT count(*) AS n FROM delivery_outbox WHERE verification_id=@id",("id",id));
        var registeredPerson = await sql.One("SELECT id FROM persons WHERE contact=@contact",("contact",input.Contact));
        Console.WriteLine(JsonSerializer.Serialize(new {
            Verification=id,Attempts=row.Get<int>("attempts"),Deliveries=count!.Get<long>("n"),
            Setup=setup?.Get<string>("id"),PersonId=registeredPerson?.Get<Guid>("id")
        }));
    }
}
