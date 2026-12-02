using System.Reflection;
using Dapper;
using DbUp;
using Npgsql;

namespace QrPos.Api;

public static class DatabaseMigrator
{
    /// <summary>Applies embedded SQL scripts that have not run yet. DbUp records applied scripts in a journal table.</summary>
    public static void Migrate(string connectionString, ILogger logger)
    {
        var upgrader = DeployChanges.To
            .PostgresqlDatabase(connectionString)
            .WithScriptsEmbeddedInAssembly(
                Assembly.GetExecutingAssembly(),
                name => name.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
            .LogToNowhere()
            .Build();

        var result = upgrader.PerformUpgrade();
        if (!result.Successful)
        {
            throw new InvalidOperationException("Database migration failed.", result.Error);
        }

        logger.LogInformation("Database migration finished, {ScriptCount} script(s) applied", result.Scripts.Count());
    }

    /// <summary>
    /// The "migrate" command, which runs on Azure as a one-off job before each deployment.
    ///
    /// The job signs in as a separate identity that may change the schema. The API itself signs in as
    /// an identity that can only read and write rows: after the migration this command makes sure that
    /// identity exists as a database role (Database:AppRole, Database:AppRoleObjectId) and grants it
    /// exactly that. So the long-running, internet-facing process cannot drop or alter a table.
    /// </summary>
    public static async Task RunCommandAsync(PostgresAccess access, IConfiguration configuration, ILogger logger)
    {
        Migrate(await access.ConnectionStringWithPasswordAsync(), logger);

        var appRole = configuration["Database:AppRole"];
        if (string.IsNullOrEmpty(appRole))
        {
            return;
        }

        var objectId = configuration["Database:AppRoleObjectId"]
            ?? throw new InvalidOperationException("Database:AppRoleObjectId is required with Database:AppRole.");

        // Microsoft Entra roles are created through a function that exists only in the "postgres" database.
        await using (var admin = new NpgsqlConnection(await access.ConnectionStringWithPasswordAsync("postgres")))
        {
            var exists = await admin.ExecuteScalarAsync<bool>(
                "SELECT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = @appRole)", new { appRole });
            if (!exists)
            {
                await admin.ExecuteAsync(
                    "SELECT * FROM pgaadauth_create_principal_with_oid(@appRole, @objectId, 'service', false, false)",
                    new { appRole, objectId });
                logger.LogInformation("Created database role {Role} for a managed identity", appRole);
            }
        }

        await using var connection = new NpgsqlConnection(await access.ConnectionStringWithPasswordAsync());
        await connection.OpenAsync();
        var role = Quote(appRole);
        var database = Quote(connection.Database);
        // Rows only, on the tables that exist now and on any a later migration adds.
        // The migration journal stays out of reach.
        await connection.ExecuteAsync($"""
            GRANT CONNECT ON DATABASE {database} TO {role};
            GRANT USAGE ON SCHEMA public TO {role};
            GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA public TO {role};
            ALTER DEFAULT PRIVILEGES IN SCHEMA public GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO {role};
            REVOKE ALL ON TABLE public.schemaversions FROM {role};
            """);
        logger.LogInformation("Granted row access in {Database} to {Role}", connection.Database, appRole);
    }

    private static string Quote(string identifier) => "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
}
