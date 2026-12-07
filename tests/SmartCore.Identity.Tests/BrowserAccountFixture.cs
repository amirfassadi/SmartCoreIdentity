using System.Security.Cryptography;
using System.Text.Json;
using SmartCore.Identity;
using SmartCore.Identity.Bff;

// Private disposable CLI seam. No diagnostic HTTP route, no raw tokens returned to the browser.
internal static class BrowserAccountFixture
{
    private sealed record Configuration(string Connection, string IdentityConnection, string MacKey, string MaterialKey, string Action, string? Cookie);
    public static async Task Run()
    {
        if (Environment.GetEnvironmentVariable("SMARTCORE_TEST_ALLOW_RESET") != "yes") throw new Exception("Disposable opt-in required.");
        var tehran=TimeZoneInfo.FindSystemTimeZoneById("Asia/Tehran");
        foreach(var instant in new[]{"2026-01-01T12:00:00Z","2026-07-01T12:00:00Z"}) {
            var local=TimeZoneInfo.ConvertTime(DateTimeOffset.Parse(instant,System.Globalization.CultureInfo.InvariantCulture),tehran);
            if(local.Hour!=15 || local.Minute!=30 || local.Offset!=TimeSpan.FromMinutes(210)) throw new Exception("Runtime Tehran timezone mismatch.");
        }
        var input = JsonSerializer.Deserialize<Configuration>((await Console.In.ReadLineAsync())!)!;
        await using var store = new BffStore(input.Connection);
        await using var db = new Database(input.IdentityConnection);
        var secrets = new Secrets(input.MacKey, input.MaterialKey);
        await using var sql = await store.Source.OpenConnectionAsync();
        var cookieMac = secrets.Mac("bff-cookie-v1", input.Cookie!);
        var row = await sql.One("SELECT id,identity_session_id,status,version FROM bff_sessions WHERE cookie_mac=@mac", ("mac", cookieMac));
        if (row is null) throw new Exception("Missing fixture session.");
        var id = row.Get<Guid>("id");
        if (input.Action == "CreateExpiredBffSession") {
            var expiredCookie = Secrets.Token();
            var now = DateTimeOffset.UtcNow;
            var expiredId = Guid.NewGuid();
            await sql.Execute("""
                INSERT INTO bff_sessions
                    (id,cookie_mac,identity_session_id,version,status,sealed_tokens,
                     access_issued_at,access_expires_at,expires_at,last_foreground_at)
                SELECT @id,@cookie,identity_session_id,0,'Active',@tokens,
                       @issued,@access,@expires,@foreground
                FROM bff_sessions WHERE id=@source
                """,
                ("id", expiredId),
                ("cookie", secrets.Mac("bff-cookie-v1", expiredCookie)),
                ("tokens", RandomNumberGenerator.GetBytes(32)),
                ("issued", now.AddHours(-2)),
                ("access", now.AddHours(-1)),
                ("expires", now.AddMinutes(-30)),
                ("foreground", now.AddHours(-1)),
                ("source", id));
            await sql.Execute("INSERT INTO bff_refresh_journal(session_id) VALUES(@id)", ("id", expiredId));
            Console.WriteLine(JsonSerializer.Serialize(new { Cookie = expiredCookie }));
            return;
        }
        if (input.Action == "DeleteSession") {
            await sql.Execute("DELETE FROM bff_refresh_journal WHERE session_id=(SELECT id FROM bff_sessions WHERE cookie_mac=@cookie)", ("cookie", cookieMac));
            await sql.Execute("DELETE FROM bff_sessions WHERE cookie_mac=@cookie", ("cookie", cookieMac));
            Console.WriteLine("{}");
            return;
        }
        if (input.Action == "Hold") {
            await using var transaction=await sql.BeginTransactionAsync();
            await sql.Execute("SELECT id FROM bff_sessions WHERE id=@id FOR UPDATE",("id",id));
            Console.WriteLine("Ready"); await Console.Out.FlushAsync();
            await Console.In.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(45));
            await transaction.RollbackAsync();return;
        }
        if (input.Action == "Due")
            await sql.Execute("UPDATE bff_sessions SET access_issued_at=@issued,access_expires_at=@end WHERE id=@id", ("issued", DateTimeOffset.UtcNow.AddMinutes(-15)), ("end", DateTimeOffset.UtcNow.AddMinutes(-1)), ("id", id));
        else if (input.Action == "Revoke") {
            await using var identity = await db.Source.OpenConnectionAsync();
            await identity.Execute("UPDATE auth_sessions SET status='Closed',closed_at=@now,close_reason='Logout' WHERE id=@id", ("now", DateTimeOffset.UtcNow), ("id", row.Get<Guid>("identity_session_id")));
        } else if (input.Action == "ExpireIdentity") {
            await using var identity = await db.Source.OpenConnectionAsync();
            await identity.Execute("UPDATE auth_sessions SET status='Expired',closed_at=@now,close_reason='AbsoluteDeadline' WHERE id=@id",
                ("now", DateTimeOffset.UtcNow), ("id", row.Get<Guid>("identity_session_id")));
        } else if (input.Action != "Inspect") throw new Exception("Unknown fixture action.");
        await using var c = await db.Source.OpenConnectionAsync();
        var family = await c.One("SELECT current_generation FROM auth_refresh_families WHERE session_id=@id", ("id", row.Get<Guid>("identity_session_id")));
        Console.WriteLine(JsonSerializer.Serialize(new {Status=row.Get<string>("status"), Version=row.Get<long>("version"), Generation=family!.Get<long>("current_generation")}));
    }
}
