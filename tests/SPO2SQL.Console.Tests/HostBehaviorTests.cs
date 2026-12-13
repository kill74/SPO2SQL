using FluentAssertions;
using Microsoft.Data.SqlClient;
using SPO2SQL.Configuration;
using SPO2SQL.XmlConfig;
using Xunit;

namespace SPO2SQL.Console.Tests;

public class ProgramSwitchTests
{
    [Theory]
    [InlineData(new[] { "--list" }, new[] { "--Application:ListFilter=" })]
    [InlineData(new[] { "--list=" }, new[] { "--Application:ListFilter=" })]
    [InlineData(new[] { "--list", "Invoices" }, new[] { "--Application:ListFilter=Invoices" })]
    [InlineData(new[] { "--list=Invoices" }, new[] { "--Application:ListFilter=Invoices" })]
    [InlineData(new[] { "--validate-only" }, new[] { "--Application:ValidateOnly=true" })]
    [InlineData(new[] { "--Application:DailyMode=false" }, new[] { "--Application:DailyMode=false" })]
    public void NormalizeArgs_MapsSwitches(string[] args, string[] expected)
    {
        Program.NormalizeArgs(args).Should().Equal(expected);
    }

    [Fact]
    public void NormalizeArgs_ListFollowedByAnotherFlag_EmitsEmptyFilterAndValidateOnly()
    {
        Program.NormalizeArgs(["--list", "--validate-only"])
            .Should().Equal("--Application:ListFilter=", "--Application:ValidateOnly=true");
    }
}

public class ListFilterTests
{
    private static ListConfiguration List() => new()
    {
        Name = "Invoices",
        SharepointList = "Lists/Invoices",
        Ignore = false
    };

    [Theory]
    [InlineData(null, true)]
    [InlineData("Invoices", true)]
    [InlineData("invoices", true)]
    [InlineData("Lists/Invoices", true)]
    [InlineData("/lists/invoices/", true)]
    [InlineData("Tasks", false)]
    public void MatchesListFilter_NamePathAndNull(string? filter, bool expected)
    {
        Application.MatchesListFilter(List(), filter).Should().Be(expected);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("Invoices", true)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    public void ValidateListFilter_EmptyIsErrorUnsetAndValueAreOk(string? filter, bool valid)
    {
        string? error = Application.ValidateListFilter(filter);
        (error == null).Should().Be(valid);
        if (!valid)
        {
            error.Should().Contain("ListFilter");
        }
    }
}

public class CheckMappedFieldsTests
{
    private static Dictionary<string, ColumnMapping> Mappings(params string[] sourcesIgnored) =>
        sourcesIgnored.ToDictionary(
            s => s.TrimEnd('!'),
            s => new ColumnMapping
            {
                Source = s.TrimEnd('!'),
                Destination = s.TrimEnd('!'),
                Ignore = s.EndsWith('!')
            },
            StringComparer.OrdinalIgnoreCase);

    [Fact]
    public void AllFieldsPresentAndWritable_HasNoErrors()
    {
        var types = new Dictionary<string, string> { ["Title"] = "Text", ["Amount"] = "Currency" };

        Application.CheckMappedFields(Mappings("Title", "Amount"), types).Should().BeEmpty();
    }

    [Fact]
    public void MissingField_IsReported()
    {
        var types = new Dictionary<string, string> { ["Title"] = "Text" };

        Application.CheckMappedFields(Mappings("Title", "Ghost"), types)
            .Should().ContainSingle().Which.Should().Contain("'Ghost'").And.Contain("does not exist");
    }

    [Fact]
    public void ComputedField_IsReported()
    {
        var types = new Dictionary<string, string> { ["Calc"] = "Computed" };

        Application.CheckMappedFields(Mappings("Calc"), types)
            .Should().ContainSingle().Which.Should().Contain("Computed");
    }

    [Fact]
    public void IgnoredMissingField_IsSkipped()
    {
        Application.CheckMappedFields(Mappings("Ghost!"), new Dictionary<string, string>())
            .Should().BeEmpty();
    }

    [Fact]
    public void NullMappings_HasNoErrors()
    {
        Application.CheckMappedFields(null, new Dictionary<string, string>()).Should().BeEmpty();
    }
}

public class ConnectionStringPolicyTests
{
    private const string ValidSecure =
        "Server=sql01;Database=SPO2SQL;Encrypt=true;TrustServerCertificate=false;Integrated Security=true;";

    // Mirrors the instance parse in Application.ValidateSqlEncryption, then
    // exercises the pure evaluator.
    private static string? PolicyFor(string connectionString, bool enforceEncryption, bool useAzureIdentity)
    {
        SqlConnectionStringBuilder builder;
        try
        {
            builder = new SqlConnectionStringBuilder(connectionString);
        }
        catch (ArgumentException ex)
        {
            return $"SQL connection string is invalid: {ex.Message}";
        }

        return Application.EvaluateConnectionStringPolicy(
            builder.Encrypt,
            builder.TrustServerCertificate,
            builder.IntegratedSecurity,
            builder.UserID,
            builder.Password,
            enforceEncryption,
            useAzureIdentity);
    }

    [Fact]
    public void ValidSecureString_Passes()
    {
        PolicyFor(ValidSecure, enforceEncryption: true, useAzureIdentity: false)
            .Should().BeNull();
    }

    [Fact]
    public void EncryptDisabled_WhenEnforced_IsError()
    {
        PolicyFor(
                "Server=sql01;Database=SPO2SQL;Encrypt=false;TrustServerCertificate=false;",
                enforceEncryption: true, useAzureIdentity: false)
            .Should().Contain("Encrypt=true");
    }

    [Fact]
    public void TrustServerCertificate_WhenEnforced_IsError()
    {
        PolicyFor(
                "Server=sql01;Database=SPO2SQL;Encrypt=true;TrustServerCertificate=true;",
                enforceEncryption: true, useAzureIdentity: false)
            .Should().Contain("Encrypt=true");
    }

    [Fact]
    public void EncryptDisabled_WhenNotEnforced_Passes()
    {
        PolicyFor(
                "Server=sql01;Database=SPO2SQL;Encrypt=false;",
                enforceEncryption: false, useAzureIdentity: false)
            .Should().BeNull();
    }

    [Fact]
    public void AzureIdentity_WithPassword_IsError()
    {
        PolicyFor(
                ValidSecure + "User Id=spo2sql;Password=secret;",
                enforceEncryption: true, useAzureIdentity: true)
            .Should().Contain("passwordless");
    }

    [Fact]
    public void AzureIdentity_WithoutCredentials_Passes()
    {
        PolicyFor(
                "Server=sql01;Database=SPO2SQL;Encrypt=true;TrustServerCertificate=false;",
                enforceEncryption: true, useAzureIdentity: true)
            .Should().BeNull();
    }

    [Fact]
    public void AzureIdentity_WithIntegratedSecurity_IsError()
    {
        PolicyFor(ValidSecure, enforceEncryption: true, useAzureIdentity: true)
            .Should().Contain("Integrated Security");
    }

    [Fact]
    public void InvalidKeyword_IsError()
    {
        PolicyFor(
                "Server=sql01;BogusKeyword=1;",
                enforceEncryption: true, useAzureIdentity: false)
            .Should().Contain("invalid");
    }
}
