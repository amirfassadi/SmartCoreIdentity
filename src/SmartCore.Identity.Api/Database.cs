using Npgsql;

namespace SmartCore.Identity;

public sealed class Database(string connectionString) : IAsyncDisposable
{
    public NpgsqlDataSource Source { get; } = NpgsqlDataSource.Create(connectionString);
    public static void RequireSeparateMigrationPrincipal(string runtimeConnection, string migrationConnection)
    {
        var runtimeUser = new NpgsqlConnectionStringBuilder(runtimeConnection).Username;
        var migrationUser = new NpgsqlConnectionStringBuilder(migrationConnection).Username;
        if (string.IsNullOrWhiteSpace(runtimeUser) || string.IsNullOrWhiteSpace(migrationUser)
            || string.Equals(runtimeUser, migrationUser, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Database migrations require a separate migration role.");
    }

    public async Task Migrate()
    {
        await using var connection = await Source.OpenConnectionAsync();
        // Advisory lock serializes migration runners; script owns its transaction.
        await connection.Execute("SELECT pg_advisory_lock(640901)");
        try
        {
            foreach(var file in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory,"database"),"*.sql").Order())
            {
                var version=int.Parse(Path.GetFileName(file).Split('_')[0]);
                var table=await connection.One("SELECT to_regclass('schema_versions') IS NOT NULL AS present");
                if(table!.Get<bool>("present") && await connection.One("SELECT version FROM schema_versions WHERE version=@version",("version",version)) is not null) continue;
                await connection.Execute(await File.ReadAllTextAsync(file));
            }
        }
        finally { await connection.Execute("SELECT pg_advisory_unlock(640901)"); }
    }

    public async Task EnsureRuntimeReady(CancellationToken cancellation = default)
    {
        await using var connection = await Source.OpenConnectionAsync(cancellation);
        var state = await connection.One("""
            SELECT current_user='smartcore_identity_runtime' AS runtime_role,
                   r.rolsuper,r.rolcreatedb,r.rolcreaterole,
                   has_database_privilege(current_user,current_database(),'CREATE') AS database_create,
                   has_schema_privilege(current_user,'public','CREATE') AS schema_create,
                   EXISTS(SELECT 1 FROM schema_versions WHERE version=14) AS restricted_runtime_ready,
                   CASE WHEN EXISTS(SELECT 1 FROM pg_roles WHERE rolname='smartcore_identity_migrator')
                        THEN pg_has_role(current_user,'smartcore_identity_migrator','MEMBER') ELSE true END AS migration_member
            FROM pg_roles r WHERE r.rolname=current_user
            """);
        if (state is null || !state.Get<bool>("runtime_role") || state.Get<bool>("rolsuper")
            || state.Get<bool>("rolcreatedb") || state.Get<bool>("rolcreaterole")
            || state.Get<bool>("database_create") || state.Get<bool>("schema_create")
            || !state.Get<bool>("restricted_runtime_ready") || state.Get<bool>("migration_member"))
            throw new InvalidOperationException("Identity runtime database role is not restricted or migrations are incomplete.");
    }

    public ValueTask DisposeAsync() => Source.DisposeAsync();
}

public sealed class Row(Dictionary<string, object?> fields)
{
    public T Get<T>(string name) => (T)fields[name]!;
    public T? Optional<T>(string name) => fields[name] is null ? default : (T)fields[name]!;
    public DateTimeOffset Time(string name) => new(Get<DateTime>(name));
    public bool Has(string name) => fields[name] is not null;
}

public static class Sql
{
    private static NpgsqlCommand Command(NpgsqlConnection connection, string sql, (string, object?)[] args)
    {
        var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in args) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }
    public static async Task<int> Execute(this NpgsqlConnection connection, string sql, params (string, object?)[] args)
    {
        await using var command = Command(connection, sql, args);
        return await command.ExecuteNonQueryAsync();
    }
    public static async Task<List<Row>> Rows(this NpgsqlConnection connection, string sql, params (string, object?)[] args)
    {
        await using var command = Command(connection, sql, args);
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<Row>();
        while (await reader.ReadAsync())
        {
            var values = new Dictionary<string, object?>();
            for (var i=0; i<reader.FieldCount; i++) values[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            rows.Add(new Row(values));
        }
        return rows;
    }
    public static async Task<Row?> One(this NpgsqlConnection connection, string sql, params (string, object?)[] args)
        => (await connection.Rows(sql,args)).SingleOrDefault();
}
