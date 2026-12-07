using System.Data.Common;
using System.Xml.Linq;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.Data.SqlClient;
using Npgsql;

namespace McpTasks.Sample.Server;

/// <summary>
/// The Data Protection key ring of all instances, in the task database. The keys are stored
/// unencrypted: protect them in production, for example with <c>ProtectKeysWithCertificate</c>.
/// The table is outside the library's schema and is created by the <c>migrate</c> command.
/// </summary>
/// <remarks>REF-010</remarks>
internal sealed class DatabaseKeyRing : IXmlRepository
{
    private const string PostgreSqlCreate = """
        CREATE SCHEMA IF NOT EXISTS mcp_server;
        CREATE TABLE IF NOT EXISTS mcp_server.data_protection_keys (
            id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
            name text NOT NULL,
            xml text NOT NULL);
        GRANT USAGE ON SCHEMA mcp_server TO mcptasks_app;
        GRANT SELECT, INSERT ON mcp_server.data_protection_keys TO mcptasks_app;
        """;

    // CREATE SCHEMA has to be alone in its batch, hence EXEC.
    private const string SqlServerCreate = """
        IF SCHEMA_ID(N'mcp_server') IS NULL
            EXEC (N'CREATE SCHEMA mcp_server');
        IF OBJECT_ID(N'mcp_server.data_protection_keys', N'U') IS NULL
            CREATE TABLE mcp_server.data_protection_keys (
                id bigint IDENTITY PRIMARY KEY,
                name nvarchar(max) NOT NULL,
                xml nvarchar(max) NOT NULL);
        GRANT SELECT, INSERT ON mcp_server.data_protection_keys TO mcptasks_app;
        """;

    private readonly Func<DbConnection> _connect;
    private readonly string _createSql;

    private DatabaseKeyRing(Func<DbConnection> connect, string createSql)
    {
        _connect = connect;
        _createSql = createSql;
    }

    // Keys are read rarely: no connection is held open, so the connection budget stays as it is.
    public static DatabaseKeyRing PostgreSql(string connectionString)
    {
        var unpooled = new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false }.ConnectionString;
        return new DatabaseKeyRing(() => new NpgsqlConnection(unpooled), PostgreSqlCreate);
    }

    public static DatabaseKeyRing SqlServer(string connectionString)
    {
        var unpooled = new SqlConnectionStringBuilder(connectionString) { Pooling = false }.ConnectionString;
        return new DatabaseKeyRing(() => new SqlConnection(unpooled), SqlServerCreate);
    }

    /// <summary>Creates the table and lets the application role use it. Safe to repeat.</summary>
    public async Task CreateTableAsync(CancellationToken cancellationToken)
    {
        await using var connection = _connect();
        await connection.OpenAsync(cancellationToken);
        await using var command = CreateCommand(connection, _createSql);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public IReadOnlyCollection<XElement> GetAllElements()
    {
        using var connection = _connect();
        connection.Open();
        using var command = CreateCommand(connection, "SELECT xml FROM mcp_server.data_protection_keys ORDER BY id");
        using var reader = command.ExecuteReader();
        var elements = new List<XElement>();
        while (reader.Read())
        {
            elements.Add(XElement.Parse(reader.GetString(0)));
        }

        return elements;
    }

    public void StoreElement(XElement element, string friendlyName)
    {
        using var connection = _connect();
        connection.Open();
        using var command = CreateCommand(
            connection, "INSERT INTO mcp_server.data_protection_keys (name, xml) VALUES (@name, @xml)");
        AddParameter(command, "name", friendlyName);
        AddParameter(command, "xml", element.ToString(SaveOptions.DisableFormatting));
        command.ExecuteNonQuery();
    }

    private static DbCommand CreateCommand(DbConnection connection, string sql)
    {
        var command = connection.CreateCommand();
#pragma warning disable CA2100 // Every statement is a constant of this class.
        command.CommandText = sql;
#pragma warning restore CA2100
        return command;
    }

    private static void AddParameter(DbCommand command, string name, string value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }
}
