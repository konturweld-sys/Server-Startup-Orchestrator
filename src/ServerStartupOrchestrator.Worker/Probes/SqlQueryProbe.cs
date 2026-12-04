using Microsoft.Data.SqlClient;
using ServerStartupOrchestrator.Core.Domain;
using ServerStartupOrchestrator.Core.Probes;

namespace ServerStartupOrchestrator.Worker.Probes;

public sealed class SqlQueryProbe(string connectionString, string? database, string probeId = "sql-query")
    : TimedReadinessProbe(probeId)
{
    protected override async Task<(ReadinessStatus, ProbeFailureKind, bool, string)> ExecuteCoreAsync(
        ProbeContext context, CancellationToken cancellationToken)
    {
        var builder = new SqlConnectionStringBuilder(connectionString)
        {
            ConnectTimeout = Math.Clamp((int)Math.Ceiling(context.Timeout.TotalSeconds), 1, 30),
            ApplicationName = "ServerStartupOrchestrator.ReadinessProbe"
        };
        if (!string.IsNullOrWhiteSpace(database))
            builder.InitialCatalog = database;

        await using var connection = new SqlConnection(builder.ConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var command = connection.CreateCommand();
        command.CommandText = string.IsNullOrWhiteSpace(database)
            ? "SELECT 1;"
            : "SELECT CASE WHEN state_desc = N'ONLINE' THEN 1 ELSE 0 END FROM sys.databases WHERE name = @database;";
        command.CommandTimeout = Math.Clamp((int)Math.Ceiling(context.Timeout.TotalSeconds), 1, 30);
        if (!string.IsNullOrWhiteSpace(database))
            command.Parameters.AddWithValue("@database", database);

        var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        if (value is null || value is DBNull || Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture) != 1)
            return (ReadinessStatus.NotReady, ProbeFailureKind.ApplicationUnhealthy, true,
                $"SQL database '{database}' is not ONLINE.");
        return (ReadinessStatus.Ready, ProbeFailureKind.None, false, "SQL SELECT readiness query succeeded.");
    }
}
