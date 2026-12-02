using Azure.Core;
using Azure.Identity;
using Npgsql;

namespace QrPos.Api;

/// <summary>
/// How the API signs in to PostgreSQL.
///
/// Locally (and in the tests) the password is part of the connection string. On Azure the server has
/// no passwords at all: with Postgres:UseManagedIdentity the user name is the app's managed identity
/// and the password is a Microsoft Entra access token fetched at run time.
/// </summary>
public sealed class PostgresAccess
{
    // The audience is the same for every Azure Database for PostgreSQL server in the public cloud.
    private static readonly TokenRequestContext TokenContext = new(["https://ossrdbms-aad.database.windows.net/.default"]);

    private readonly TokenCredential? _credential;

    public PostgresAccess(IConfiguration configuration)
    {
        ConnectionString = configuration.GetConnectionString("Postgres")
            ?? throw new InvalidOperationException("ConnectionStrings:Postgres is not configured.");
        if (configuration.GetValue<bool>("Postgres:UseManagedIdentity"))
        {
            // AZURE_CLIENT_ID picks which user-assigned identity of the container signs in.
            _credential = new DefaultAzureCredential();
        }
    }

    public string ConnectionString { get; }

    public NpgsqlDataSource CreateDataSource()
    {
        var builder = new NpgsqlDataSourceBuilder(ConnectionString);
        if (_credential is not null)
        {
            // Tokens expire after about an hour, so the data source fetches a fresh one well before that.
            builder.UsePeriodicPasswordProvider(
                async (_, cancellationToken) => await TokenAsync(cancellationToken),
                successRefreshInterval: TimeSpan.FromMinutes(30),
                failureRefreshInterval: TimeSpan.FromSeconds(10));
        }

        return builder.Build();
    }

    /// <summary>
    /// A plain connection string for tools that take one (the migration library). With identity
    /// sign-in it carries one access token as the password, which outlives the few seconds they need.
    /// </summary>
    public async Task<string> ConnectionStringWithPasswordAsync(string? database = null, CancellationToken cancellationToken = default)
    {
        var builder = new NpgsqlConnectionStringBuilder(ConnectionString);
        if (database is not null)
        {
            builder.Database = database;
        }

        if (_credential is not null)
        {
            builder.Password = await TokenAsync(cancellationToken);
        }

        return builder.ConnectionString;
    }

    private async Task<string> TokenAsync(CancellationToken cancellationToken) =>
        (await _credential!.GetTokenAsync(TokenContext, cancellationToken)).Token;
}
