using FluentAssertions;
using Microsoft.Data.SqlClient;
using SPO2SQL.SqlServer;
using Xunit;

namespace SPO2SQL.Core.Tests;

public class SqlConnectionFactoryTests
{
    private const string PasswordConnectionString =
        "Server=sql01;Database=SPO2SQL;User Id=spo2sql;Password=TopSecret123;Encrypt=true;TrustServerCertificate=false;";

    [Fact]
    public void CreateConnection_WithoutAzureIdentity_KeepsStringAndNoTokenCallback()
    {
        using var connection = SqlConnectionFactory.CreateConnection(PasswordConnectionString, useAzureIdentity: false);

        connection.AccessTokenCallback.Should().BeNull();
        connection.ConnectionString.Should().Contain("TopSecret123");
    }

    [Fact]
    public void CreateConnection_WithAzureIdentity_StripsCredentialsAndSetsTokenCallback()
    {
        using var connection = SqlConnectionFactory.CreateConnection(PasswordConnectionString, useAzureIdentity: true);

        connection.AccessTokenCallback.Should().NotBeNull();
        connection.ConnectionString.Should().NotContain("TopSecret123");

        var builder = new SqlConnectionStringBuilder(connection.ConnectionString);
        builder.UserID.Should().BeEmpty();
        builder.Password.Should().BeEmpty();
    }

    [Theory]
    [InlineData("[nvarchar](MAX)", "nvarchar")]
    [InlineData("[nvarchar](100)", "nvarchar")]
    [InlineData("[decimal](18,2)", "decimal")]
    [InlineData("numeric", "decimal")]
    [InlineData("[datetime2]", "datetime2")]
    [InlineData("[datetime]", "datetime")]
    [InlineData("INT", "int")]
    [InlineData("[sql_variant]", "sql_variant")]
    [InlineData("[uniqueidentifier]", "uniqueidentifier")]
    public void NormalizeBaseSqlType_StripsBracketsParamsAndAliases(string sqlType, string expected)
    {
        SqlSyncStore.NormalizeBaseSqlType(sqlType).Should().Be(expected);
    }
}
