using Azure.Core;
using Azure.Identity;
using Microsoft.Data.SqlClient;

namespace SPO2SQL.SqlServer;

/// <summary>
/// Single place that creates SQL connections for the sync pipeline, so the
/// optional Entra ID (passwordless) authentication path cannot drift between
/// the sync connection, the health-check probe and history recording.
/// </summary>
internal static class SqlConnectionFactory
{
    private static readonly string[] s_databaseScopes = ["https://database.windows.net/.default"];

    private static readonly Lazy<TokenCredential> s_credential =
        new(() => new DefaultAzureCredential());

    /// <summary>Creates an unopened connection; Entra token acquisition is wired before Open when requested.</summary>
    public static SqlConnection CreateConnection(string connectionString, bool useAzureIdentity)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        var connection = new SqlConnection(connectionString);
        if (!useAzureIdentity)
        {
            return connection;
        }

        // Entra tokens replace any SQL-auth credentials in the string
        // (startup validation already rejects those; belt-and-braces here
        // for direct library use).
        var builder = new SqlConnectionStringBuilder(connectionString);
        builder.Remove("User ID");
        builder.Remove("User Id");
        builder.Remove("UID");
        builder.Remove("Password");
        builder.Remove("Pwd");
        connection.ConnectionString = builder.ConnectionString;

        TokenCredential credential = s_credential.Value;
        connection.AccessTokenCallback = async (_, token) =>
        {
            TokenRequestContext request = new(s_databaseScopes);
            AccessToken result = await credential
                .GetTokenAsync(request, token)
                .ConfigureAwait(false);
            return new SqlAuthenticationToken(result.Token, result.ExpiresOn);
        };

        return connection;
    }

    /// <summary>Creates and opens a connection.</summary>
    public static async Task<SqlConnection> CreateOpenConnectionAsync(
        string connectionString, bool useAzureIdentity, CancellationToken cancellationToken)
    {
        SqlConnection connection = CreateConnection(connectionString, useAzureIdentity);
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }
}
