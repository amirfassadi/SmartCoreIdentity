using Npgsql;
using SmartCore.Identity;

namespace SmartCore.Identity.Bff;

public sealed class BffStore(string connectionString):IAsyncDisposable
{
    public NpgsqlDataSource Source {get;}=NpgsqlDataSource.Create(connectionString);
    public async Task Migrate(CancellationToken cancellation=default)
    {
        await using var c=await Source.OpenConnectionAsync(cancellation);
        RequireServerVersion(c.PostgreSqlVersion);
        await c.Execute("SELECT pg_advisory_lock(640902)");
        try
        {
            var present=(await c.One("SELECT to_regclass('bff_schema_versions') IS NOT NULL AS present"))!.Get<bool>("present");
            if(!present) await c.Execute(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory,"bff-database","001_bff_sessions.sql"),cancellation));
            var updated=(await c.One("SELECT EXISTS(SELECT 1 FROM bff_schema_versions WHERE version=2) AS present"))!.Get<bool>("present");
            if(!updated)await c.Execute(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory,"bff-database","002_refresh_admission.sql"),cancellation));
            var circuit=(await c.One("SELECT EXISTS(SELECT 1 FROM bff_schema_versions WHERE version=3) AS present"))!.Get<bool>("present");
            if(!circuit)await c.Execute(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory,"bff-database","003_refresh_circuit.sql"),cancellation));
            var recovery=(await c.One("SELECT EXISTS(SELECT 1 FROM bff_schema_versions WHERE version=4) AS present"))!.Get<bool>("present");
            if(!recovery)await c.Execute(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory,"bff-database","004_circuit_recovery_logout.sql"),cancellation));
            var logout=(await c.One("SELECT EXISTS(SELECT 1 FROM bff_schema_versions WHERE version=5) AS present"))!.Get<bool>("present");
            if(!logout)await c.Execute(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory,"bff-database","005_logout_completion.sql"),cancellation));
            var permissions=(await c.One("SELECT EXISTS(SELECT 1 FROM bff_schema_versions WHERE version=6) AS present"))!.Get<bool>("present");
            if(!permissions)await c.Execute(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory,"bff-database","006_runtime_privileges.sql"),cancellation));
            var protectedPermissions=(await c.One("SELECT EXISTS(SELECT 1 FROM bff_schema_versions WHERE version=7) AS present"))!.Get<bool>("present");
            if(!protectedPermissions)await c.Execute(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory,"bff-database","007_protected_runtime_privileges.sql"),cancellation));
            var protectedRuntimeEnforced=(await c.One("SELECT EXISTS(SELECT 1 FROM bff_schema_versions WHERE version=10) AS present"))!.Get<bool>("present");
            if(!protectedRuntimeEnforced)await c.Execute(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory,"bff-database","010_protected_runtime_privileges_enforcement.sql"),cancellation));
        }
        finally {await c.Execute("SELECT pg_advisory_unlock(640902)");}
    }

    public async Task EnsureRuntimeReady(CancellationToken cancellation=default)
    {
        await using var c=await Source.OpenConnectionAsync(cancellation);
        RequireServerVersion(c.PostgreSqlVersion);
        var standard=await One(c,"""
            SELECT has_database_privilege(current_user,current_database(),'CREATE') AS database_create,
                   has_schema_privilege(current_user,'public','CREATE') AS schema_create,
                   EXISTS(SELECT 1 FROM bff_schema_versions WHERE version=10) AS schema_ready
            """,cancellation);
        if(standard is null || standard.Get<bool>("database_create") || standard.Get<bool>("schema_create")
            || !standard.Get<bool>("schema_ready"))
            throw new InvalidOperationException("BFF runtime database role is not restricted or migrations are incomplete.");
    }

    public static void RequireServerVersion(Version version)
    {if(version.Major<17)throw new InvalidOperationException("BFF requires PostgreSQL 17 or later for transaction_timeout; run startup migration before accepting requests.");}
    internal static async Task<Row?> One(NpgsqlConnection c,string query,CancellationToken cancellation,params (string,object?)[] args)
    {
        await using var command=new NpgsqlCommand(query,c);
        foreach(var (key,value) in args) command.Parameters.AddWithValue(key,value??DBNull.Value);
        await using var reader=await command.ExecuteReaderAsync(cancellation);
        if(!await reader.ReadAsync(cancellation))return null;
        var fields=new Dictionary<string,object?>();
        for(var i=0;i<reader.FieldCount;i++)fields[reader.GetName(i)]=reader.IsDBNull(i)?null:reader.GetValue(i);
        return new(fields);
    }
    internal static async Task<int> Execute(NpgsqlConnection c,string query,CancellationToken cancellation,params (string,object?)[] args)
    {
        await using var command=new NpgsqlCommand(query,c);
        foreach(var (key,value) in args)command.Parameters.AddWithValue(key,value??DBNull.Value);
        return await command.ExecuteNonQueryAsync(cancellation);
    }
    // Counts distinct BFF session rows, not attempts; aggregate before any future purge.
    public async Task<(long Dispatched,long Uncertain)> UncertaintySummary(DateTimeOffset since,CancellationToken cancellation=default)
    {
        await using var c=await Source.OpenConnectionAsync(cancellation);
        var r=(await One(c,"""
            SELECT count(*) AS dispatched,count(*) FILTER(WHERE s.uncertain_at>=@since) AS uncertain
            FROM bff_sessions s JOIN bff_refresh_journal j ON j.session_id=s.id WHERE j.last_dispatched_at>=@since
            """,cancellation,("since",since)))!;
        return(r.Get<long>("dispatched"),r.Get<long>("uncertain"));
    }
    public async Task<long> ProbeLossCount(CancellationToken cancellation=default)
    {
        await using var c=await Source.OpenConnectionAsync(cancellation);
        return (await One(c,"SELECT count(*) AS n FROM bff_refresh_journal WHERE probe_loss_recorded",cancellation))!.Get<long>("n");
    }
    public ValueTask DisposeAsync()=>Source.DisposeAsync();
}
