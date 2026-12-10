using System.Data.Common;
using System.Data.Odbc;
using System.Diagnostics;
using WebReportViewer;
using WebReportViewer.Native;
using WebReportViewer.RptFormat;

/// <summary>
/// The workbench's Database panel: which ADO.NET provider and connection string the native
/// renderer uses when a report runs its SQL commands. Held in memory for the life of the
/// process, never written to disk; the password is never sent back to the browser.
/// </summary>
/// <remarks>
/// A connection string may contain <c>$Database</c>, <c>$UserId</c> and <c>$Password</c>: they
/// take the report's database and user (or <c>RPT_DB_*</c>) and the panel's password. They are
/// set through the provider's connection string builder, so a value cannot add keys of its own.
/// </remarks>
internal sealed class DemoDatabase
{
    public sealed record Provider(string Id, string Name, DbProviderFactory Factory, string Example);

    public static readonly IReadOnlyList<Provider> Providers =
    [
        new("odbc", "ODBC", OdbcFactory.Instance, "DSN=$Database;UID=$UserId;PWD=$Password"),
        new("db2", "IBM Db2", IBM.Data.Db2.DB2Factory.Instance, "Server=db2host:50000;Database=$Database;UID=$UserId;PWD=$Password"),
        new("postgres", "PostgreSQL", Npgsql.NpgsqlFactory.Instance, "Host=localhost;Port=5432;Database=$Database;Username=$UserId;Password=$Password"),
        new("sqlserver", "SQL Server", Microsoft.Data.SqlClient.SqlClientFactory.Instance, "Server=localhost,1433;Database=$Database;User ID=$UserId;Password=$Password;TrustServerCertificate=True"),
        new("mysql", "MySQL / MariaDB", MySqlConnector.MySqlConnectorFactory.Instance, "Server=localhost;Port=3306;Database=$Database;User ID=$UserId;Password=$Password"),
        new("oracle", "Oracle", Oracle.ManagedDataAccess.Client.OracleClientFactory.Instance, "Data Source=localhost:1521/FREEPDB1;User Id=$UserId;Password=$Password"),
        new("sqlite", "SQLite", Microsoft.Data.Sqlite.SqliteFactory.Instance, "Data Source=:memory:"),
    ];

    private readonly Lock _lock = new();
    private Settings? _active;

    /// <param name="ProviderId">One of <see cref="Providers"/>.</param>
    /// <param name="ConnectionString">The connection string, with optional placeholders.</param>
    /// <param name="Password">Replaces <c>$Password</c>.</param>
    public sealed record Settings(string ProviderId, string ConnectionString, string? Password);

    /// <summary>The settings in use, or null for the library's default (ODBC, the report's DSN).</summary>
    public Settings? Active
    {
        get { lock (_lock) { return _active; } }
        set { lock (_lock) { _active = value; } }
    }

    public static Provider? Find(string? id) => Providers.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>The engine's connection factory: the panel's settings, else the library default.</summary>
    public DbConnection Connect(RptDatabaseLogon logon) =>
        Active is { } settings ? Open(settings, logon.Database, logon.UserId, logon.Password) : NativeRptEngineOptions.DefaultConnection(logon);

    /// <summary>Creates (does not open) a connection with the placeholders filled in.</summary>
    public static DbConnection Open(Settings settings, string? database, string? userId, string? fallbackPassword)
    {
        Provider provider = Find(settings.ProviderId) ?? throw new ArgumentException($"Unknown provider '{settings.ProviderId}'.");
        DbConnectionStringBuilder builder = provider.Factory.CreateConnectionStringBuilder() ?? new DbConnectionStringBuilder();
        builder.ConnectionString = settings.ConnectionString;
        var values = new Dictionary<string, string?>
        {
            ["$Database"] = database,
            ["$UserId"] = userId,
            ["$Password"] = string.IsNullOrEmpty(settings.Password) ? fallbackPassword : settings.Password,
        };
        foreach (string key in builder.Keys.Cast<string>().ToList())
        {
            if (builder[key] is string text && values.TryGetValue(text.Trim(), out string? value))
            {
                // Without this the key would be dropped and the server would get a logon with no
                // password, which Db2 reports as SQL30082N reason 17, "UNSUPPORTED FUNCTION".
                if (value is null && text.Trim() == "$Password")
                {
                    throw new RptEngineException(
                        RptErrorCodes.LogonFailed,
                        $"The connection string asks for $Password, but no password is set. Type it in the Database panel's Password box (the page never keeps passwords, so after a reload or a demo restart it is empty), or set RPT_DB_PASSWORD.");
                }

                if (value is null)
                {
                    builder.Remove(key);
                }
                else
                {
                    builder[key] = value;
                }
            }
        }

        DbConnection connection = provider.Factory.CreateConnection() ?? throw new InvalidOperationException($"{provider.Name} cannot create connections.");
        connection.ConnectionString = builder.ConnectionString;
        return connection;
    }

    /// <summary>The server a connection string names (Server, Host, Hostname, Address or Data Source), if any.</summary>
    private static string? HostOf(string connectionString)
    {
        try
        {
            var builder = new DbConnectionStringBuilder { ConnectionString = connectionString };
            foreach (string key in new[] { "Server", "Host", "Hostname", "Address", "Data Source" })
            {
                if (builder.TryGetValue(key, out object? value) && value is string { Length: > 0 } host)
                {
                    return host;
                }
            }
        }
        catch (ArgumentException)
        {
            // Not parseable here; the driver's own name for the server is used.
        }

        return null;
    }

    /// <summary>
    /// Opens a connection with the given settings and reports the server version, using the
    /// database and user of <paramref name="reportPath"/> for the placeholders when given.
    /// </summary>
    public static async Task<object> TestAsync(Settings settings, string? reportPath, RptConnection? logon, CancellationToken cancellationToken)
    {
        RptDatabase? database = null;
        if (reportPath is not null)
        {
            try
            {
                database = RptDatabase.Read(reportPath);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException)
            {
                // Test without the report's values.
            }
        }

        // The same rule as the engine: the app's Database or Server, else the report's own.
        string? databaseName = logon?.Database ?? logon?.Server ?? database?.Database;
        string? userId = logon?.UserId ?? database?.UserId;

        // What the open report stores is only used where the connection string asks for it.
        var report = database is null ? null : new
        {
            database.Driver,
            database.DriverName,
            Database = databaseName,
            UserId = userId,
            UsesDatabase = settings.ConnectionString.Contains("$Database", StringComparison.OrdinalIgnoreCase),
            UsesUserId = settings.ConnectionString.Contains("$UserId", StringComparison.OrdinalIgnoreCase),
        };
        var watch = Stopwatch.StartNew();
        try
        {
            DbConnection connection = Open(settings, databaseName, userId, logon?.Password);

            // Some drivers (IBM Db2, ODBC) open synchronously and ignore the token, waiting on
            // the network for minutes when nothing answers: open on a pool thread and stop waiting.
            Task open = Task.Run(() => connection.OpenAsync(cancellationToken), CancellationToken.None);
            try
            {
                await open.WaitAsync(TimeSpan.FromSeconds(20), cancellationToken);
            }
            catch (TimeoutException) when (!open.IsCompleted)
            {
                _ = open.ContinueWith(t => { _ = t.Exception; connection.Dispose(); }, TaskScheduler.Default);
                throw new TimeoutException($"No answer from the server within 20 seconds. Check the host and port, and that this machine can reach it (firewall, VPN).");
            }
            catch
            {
                await connection.DisposeAsync();
                throw;
            }

            await using var opened = connection;
            return new
            {
                Ok = true,
                Provider = Find(settings.ProviderId)!.Name,
                // The host the connection string names: DataSource is the database for some drivers (Db2).
                Server = HostOf(settings.ConnectionString) ?? connection.DataSource,
                Version = connection.ServerVersion,
                Database = connection.Database,
                Report = report,
                Milliseconds = watch.ElapsedMilliseconds,
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // Everything a driver can throw ends up here: bad keys, missing native libraries, timeouts.
            Exception root = ex is TypeInitializationException { InnerException: { } inner } ? inner : ex;
            return new
            {
                Ok = false,
                Provider = Find(settings.ProviderId)?.Name ?? settings.ProviderId,
                Error = root.Message,
                Kind = root is RptEngineException engineError ? engineError.Code : root.GetType().Name,
                Report = report,
                Milliseconds = watch.ElapsedMilliseconds,
            };
        }
    }
}
