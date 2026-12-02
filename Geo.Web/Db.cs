using Microsoft.Data.SqlClient;

namespace TransLog.Geo;

/// <summary>Opens connections to the Geo database (ConnectionStrings:Default).</summary>
public sealed class Db(IConfiguration config)
{
    private string? _connectionString;

    /// <summary>
    /// The connection string, with one connection kept open in the pool on the live site (the worker is on):
    /// after a quiet spell the first lookup then does not pay for a new login. Tests keep the string as it is,
    /// so a test database can still be dropped.
    /// </summary>
    public string ConnectionString => _connectionString ??= Build();

    private string Build()
    {
        var cs = config.GetConnectionString("Default") is { Length: > 0 } s
            ? s
            : throw new InvalidOperationException("ConnectionStrings:Default is not set.");
        if (!config.GetValue("Geo:WorkerEnabled", true)) return cs;
        var b = new SqlConnectionStringBuilder(cs);
        if (b.MinPoolSize == 0) b.MinPoolSize = 1;
        return b.ConnectionString;
    }

    public async Task<SqlConnection> OpenAsync(CancellationToken ct = default)
    {
        var conn = new SqlConnection(ConnectionString);
        await conn.OpenAsync(ct);
        return conn;
    }

    public async Task ExecAsync(string sql, CancellationToken ct = default, int timeoutSeconds = 120, params (string Name, object? Value)[] args)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = Command(conn, null, sql, timeoutSeconds, args);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public static SqlCommand Command(SqlConnection conn, SqlTransaction? tx, string sql, int timeoutSeconds = 120, params (string Name, object? Value)[] args)
    {
        var cmd = new SqlCommand(sql, conn, tx) { CommandTimeout = timeoutSeconds };
        foreach (var (name, value) in args)
            cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd;
    }
}

/// <summary>Creates the state and job tables once (no migrations: the data tables are made by each import).</summary>
public sealed class Schema(Db db)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _done;

    public const string Sql = """
        IF OBJECT_ID(N'dbo.GeoState') IS NULL
        CREATE TABLE dbo.GeoState(
            Id int NOT NULL PRIMARY KEY CHECK (Id = 1),
            DataDate datetime2 NULL,
            Region nvarchar(100) NULL,
            Roads int NOT NULL DEFAULT 0,
            Places int NOT NULL DEFAULT 0,
            Areas int NOT NULL DEFAULT 0,
            ImportedAt datetime2 NULL,
            LastCheckAt datetime2 NULL,
            LastCheckNote nvarchar(400) NULL,
            LastDispatchAt datetime2 NULL);
        IF NOT EXISTS (SELECT 1 FROM dbo.GeoState) INSERT dbo.GeoState(Id) VALUES (1);
        IF OBJECT_ID(N'dbo.ImportJob') IS NULL
        CREATE TABLE dbo.ImportJob(
            Id int IDENTITY NOT NULL PRIMARY KEY,
            Status varchar(20) NOT NULL,
            Stage varchar(20) NOT NULL,
            RowsDone int NOT NULL DEFAULT 0,
            Skipped int NOT NULL DEFAULT 0,
            Attempts int NOT NULL DEFAULT 0,
            DataDate datetime2 NULL,
            Region nvarchar(100) NULL,
            RoadsTotal int NULL,
            PlacesTotal int NULL,
            AreasTotal int NULL,
            Reason nvarchar(100) NOT NULL,
            CreatedAt datetime2 NOT NULL,
            UpdatedAt datetime2 NOT NULL,
            FinishedAt datetime2 NULL,
            Error nvarchar(2000) NULL);
        IF COL_LENGTH(N'dbo.GeoState', N'Pois') IS NULL ALTER TABLE dbo.GeoState ADD Pois int NOT NULL CONSTRAINT DF_GeoState_Pois DEFAULT 0;
        IF COL_LENGTH(N'dbo.ImportJob', N'PoisTotal') IS NULL ALTER TABLE dbo.ImportJob ADD PoisTotal int NULL;
        """;

    public async Task EnsureAsync(CancellationToken ct = default)
    {
        if (_done) return;
        await _gate.WaitAsync(ct);
        try
        {
            if (_done) return;
            await db.ExecAsync(Sql, ct);
            _done = true;
        }
        finally { _gate.Release(); }
    }
}
