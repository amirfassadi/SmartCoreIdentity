using System;
using Npgsql;
using SmartCore.Identity;

internal static class UsernameChecks
{
    public static async Task<int> Run(Database db, Secrets secrets, TimeProvider clock)
    {
        var count = 0;
        void Check(bool value, string label) { if (!value) throw new Exception("FAIL: " + label); Console.WriteLine("PASS: " + label); count++; }
        await using var sql = await db.Source.OpenConnectionAsync();
        var service = new RegistrationService(db, secrets, clock);

        // Normalization: trim, lowercase, and reject invalid or out-of-range values.
        Check(Input.NormalizeUsername("  Mixed.Name-1 ") == "mixed.name-1", "username is trimmed and stored lowercase");
        foreach (var invalid in new[] { "ab", "has space", "semi;colon", new string('a', 33) })
        {
            var rejected = false;
            try { Input.NormalizeUsername(invalid); }
            catch (ApiError error) when (error.Code == "VALIDATION_FAILED") { rejected = true; }
            Check(rejected, "invalid username is rejected: " + (invalid.Length > 12 ? invalid[..12] + "..." : invalid));
        }

        // Legacy users keep a nullable username, and the partial unique index allows many NULLs.
        var legacyA = Guid.NewGuid(); var legacyB = Guid.NewGuid();
        await sql.Execute("INSERT INTO persons(id,contact_kind,contact,display_name,status,created_at) VALUES(@a,'email',@ca,'Legacy A','Active',now()),(@b,'email',@cb,'Legacy B','Active',now())",
            ("a", legacyA), ("ca", Guid.NewGuid() + "@example.test"), ("b", legacyB), ("cb", Guid.NewGuid() + "@example.test"));
        Check((await sql.One("SELECT count(*) AS n FROM persons WHERE username IS NULL AND id IN (@a,@b)", ("a", legacyA), ("b", legacyB)))!.Get<long>("n") == 2, "legacy persons keep a nullable username");

        // The database itself enforces case-insensitive uniqueness.
        await sql.Execute("INSERT INTO persons(id,contact_kind,contact,display_name,username,status,created_at) VALUES(@id,'email',@c,'Unique One','unique.one','Active',now())",
            ("id", Guid.NewGuid()), ("c", Guid.NewGuid() + "@example.test"));
        var duplicateRejected = false;
        try
        {
            await sql.Execute("INSERT INTO persons(id,contact_kind,contact,display_name,username,status,created_at) VALUES(@id,'email',@c,'Unique Two','UNIQUE.ONE','Active',now())",
                ("id", Guid.NewGuid()), ("c", Guid.NewGuid() + "@example.test"));
        }
        catch (PostgresException error) when (error.SqlState == "23505") { duplicateRejected = true; }
        Check(duplicateRejected, "database unique index rejects a case-insensitive duplicate username");

        // Concurrent proof of the same username creates exactly one person and returns one typed conflict.
        async Task<(string Session, string Code, string Binding)> Start(string username)
        {
            var binding = Secrets.Token();
            var started = await service.Start(new StartRegistration(Guid.NewGuid() + "@example.test", null,
                "correct horse battery staple", "Amir", binding, null, username), Secrets.Token());
            var row = (await sql.One("SELECT id, sealed_code FROM delivery_outbox WHERE verification_id=@id AND sealed_code IS NOT NULL ORDER BY created_at DESC LIMIT 1",
                ("id", started.VerificationSessionId)))!;
            return (started.VerificationSessionId, secrets.Open(row.Get<byte[]>("sealed_code"), "delivery:" + row.Get<Guid>("id")), binding);
        }
        var first = await Start("raced.username");
        var second = await Start("Raced.Username");
        var results = await Task.WhenAll(
            Capture(() => service.Verify(new VerifyRegistration(first.Session, first.Code, first.Binding))),
            Capture(() => service.Verify(new VerifyRegistration(second.Session, second.Code, second.Binding))));
        Check(results[0] != results[1], "concurrent verified signups with one username return different outcomes");
        Check(results.Count(x => x == "Created") == 1 && results.Count(x => x == "Conflict") == 1,
            "concurrent verified signups with one username accept exactly one and reject one");
        Check((await sql.One("SELECT count(*) AS n FROM persons WHERE lower(username)='raced.username'"))!.Get<long>("n") == 1,
            "one person owns the raced username");

        return count;

        static async Task<string> Capture(Func<Task<(RegistrationResult Result, bool Created)>> action)
        {
            try
            {
                var (_, created) = await action();
                return created ? "Created" : "Replay";
            }
            catch (ApiError error) when (error.Code == "USERNAME_UNAVAILABLE") { return "Conflict"; }
        }
    }
}
