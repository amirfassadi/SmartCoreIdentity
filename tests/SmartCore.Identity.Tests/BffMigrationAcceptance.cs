using Npgsql;
using SmartCore.Identity.Bff;

// Test-only acceptance for the BFF migration path (BffStore.Migrate) and runtime readiness
// (BffStore.EnsureRuntimeReady) on databases a caller has already provisioned.
// The caller supplies a migration login and a non-owner runtime login; nothing is reset here.
internal static class BffMigrationAcceptance
{
    internal static async Task Run()
    {
        var migrationConnection = Environment.GetEnvironmentVariable("SMARTCORE_BFF_MIGRATION_DB")
            ?? throw new Exception("Set SMARTCORE_BFF_MIGRATION_DB to the BFF migration login.");
        var runtimeConnection = Environment.GetEnvironmentVariable("SMARTCORE_BFF_RUNTIME_DB")
            ?? throw new Exception("Set SMARTCORE_BFF_RUNTIME_DB to the restricted BFF runtime login.");
        var label = Environment.GetEnvironmentVariable("SMARTCORE_BFF_ACCEPTANCE_LABEL") ?? "bff";

        int passed = 0;
        void Check(bool condition, string name)
        {
            if (!condition) throw new Exception("FAIL: " + name);
            Console.WriteLine($"PASS: [{label}] {name}");
            passed++;
        }

        // Runner idempotence: the same entry point the --migrate host command uses, twice.
        await using (var first = new BffStore(migrationConnection)) await first.Migrate();
        await using (var second = new BffStore(migrationConnection)) await second.Migrate();

        await using var admin = new BffStore(migrationConnection);
        await using (var connection = await admin.Source.OpenConnectionAsync())
        {
            var applied = (string)(await Read(connection, "SELECT array_agg(version ORDER BY version)::text AS applied FROM bff_schema_versions"))!["applied"]!;
            Console.WriteLine($"versions: [{label}] {applied}");
            Check(applied.Trim('{', '}').Split(',').Contains("10"), "version 10 is recorded");
            var tenth = (await Read(connection, "SELECT count(*)::text AS n FROM bff_schema_versions WHERE version=10"))!["n"]!;
            Check((string)tenth! == "1", "version 10 is recorded exactly once after a second migrate run");
        }

        // Runtime readiness uses the real host check: restricted, non-owner, schema complete.
        await using (var runtime = new BffStore(runtimeConnection)) await runtime.EnsureRuntimeReady();
        Console.WriteLine($"PASS: [{label}] EnsureRuntimeReady accepts the restricted runtime login");

        await using var runtimeStore = new BffStore(runtimeConnection);
        await using (var connection = await runtimeStore.Source.OpenConnectionAsync())
        {
            var state = (await Read(connection, """
                SELECT current_user AS role,
                       r.rolsuper, r.rolcreatedb, r.rolcreaterole, r.rolbypassrls,
                       pg_get_userbyid(c.relowner) AS table_owner,
                       has_schema_privilege(current_user,'public','CREATE') AS schema_create
                FROM pg_roles r
                JOIN pg_class c ON c.relname='bff_sessions'
                JOIN pg_namespace n ON n.oid=c.relnamespace AND n.nspname='public'
                WHERE r.rolname=current_user
                """))!;
            var role = (string)state["role"]!;
            Console.WriteLine($"runtime role: [{label}] {role}");
            Check(role == "smartcore_identity_runtime", "runtime login is the restricted Identity runtime role");
            Check((bool)state["rolsuper"]! == false, "runtime login is not a superuser");
            Check((bool)state["rolcreatedb"]! == false, "runtime login cannot create databases");
            Check((bool)state["rolcreaterole"]! == false, "runtime login cannot create roles");
            Check((bool)state["rolbypassrls"]! == false, "runtime login cannot bypass row level security");
            Check((bool)state["schema_create"]! == false, "runtime login cannot create schema objects");
            Check((string)state["table_owner"]! != role, "runtime login does not own the BFF tables");

            foreach (var table in new[] { "preview_reviewers", "preview_reviewer_audit", "schema_versions" })
            {
                var privileges = (await Read(connection, """
                    SELECT has_table_privilege(current_user,@table,'SELECT') AS can_select,
                           has_table_privilege(current_user,@table,'INSERT') AS can_insert,
                           has_table_privilege(current_user,@table,'UPDATE') AS can_update,
                           has_table_privilege(current_user,@table,'DELETE') AS can_delete,
                           has_table_privilege(current_user,@table,'TRUNCATE') AS can_truncate
                    """, ("table", table)))!;
                Check((bool)privileges["can_select"]!, $"{table}: SELECT is retained");
                Check((bool)privileges["can_insert"]! == false, $"{table}: INSERT is denied");
                Check((bool)privileges["can_update"]! == false, $"{table}: UPDATE is denied");
                Check((bool)privileges["can_delete"]! == false, $"{table}: DELETE is denied");
                Check((bool)privileges["can_truncate"]! == false, $"{table}: TRUNCATE is denied");

                await Denied(connection, $"DELETE FROM {table}", table + ": DELETE is refused by the server");
                await Denied(connection, $"TRUNCATE TABLE {table}", table + ": TRUNCATE is refused by the server");
                var firstColumn = (string)(await Read(connection, "SELECT column_name AS name FROM information_schema.columns WHERE table_schema='public' AND table_name=@table ORDER BY ordinal_position LIMIT 1", ("table", table)))!["name"]!;
                await Denied(connection, $"UPDATE {table} SET \"{firstColumn}\"=\"{firstColumn}\"", table + ": UPDATE is refused by the server");
                var read = await Read(connection, $"SELECT count(*)::text AS n FROM {table}");
                Check(read is not null, $"{table}: a real SELECT still succeeds");
            }
        }

        Console.WriteLine($"BFF migration acceptance passed: [{label}] {passed} checks");
    }

    private static async Task Denied(NpgsqlConnection connection, string statement, string name)
    {
        try { await using var command = new NpgsqlCommand(statement, connection); await command.ExecuteNonQueryAsync(); }
        catch (PostgresException failure) when (failure.SqlState == PostgresErrorCodes.InsufficientPrivilege)
        {
            Console.WriteLine($"PASS: {name} (42501)");
            return;
        }
        throw new Exception("FAIL: " + name);
    }

    private static async Task<Dictionary<string, object?>?> Read(NpgsqlConnection connection, string sql, params (string, object?)[] args)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (key, value) in args) command.Parameters.AddWithValue(key, value ?? DBNull.Value);
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync()) return null;
        var fields = new Dictionary<string, object?>();
        for (var i = 0; i < reader.FieldCount; i++) fields[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
        return fields;
    }
}
