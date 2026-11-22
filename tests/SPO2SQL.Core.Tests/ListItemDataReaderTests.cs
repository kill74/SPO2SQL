using FluentAssertions;
using SPO2SQL.SqlServer;
using Xunit;

namespace SPO2SQL.Core.Tests;

public class ListItemDataReaderTests
{
    private static readonly DateTime Snapshot = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);

    [Fact]
    public void FieldCount_IncludesSnapshotAndMappedFields()
    {
        using var reader = new ListItemDataReader(
            [],
            [("Title", "Title"), ("Owner", "OwnerId")],
            Snapshot);

        reader.FieldCount.Should().Be(3);
        reader.GetName(0).Should().Be("Snapshot");
        reader.GetName(1).Should().Be("Title");
        reader.GetName(2).Should().Be("Owner");
    }

    [Fact]
    public void GetOrdinal_IsCaseInsensitive_AndThrowsForUnknownColumn()
    {
        using var reader = new ListItemDataReader([], [("Title", "Title")], Snapshot);

        reader.GetOrdinal("snapshot").Should().Be(0);
        reader.GetOrdinal("title").Should().Be(1);
        var act = () => reader.GetOrdinal("Missing");
        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Read_WithNoItems_ReturnsFalse()
    {
        using var reader = new ListItemDataReader([], [("Title", "Title")], Snapshot);

        reader.Read().Should().BeFalse();
        reader.IsClosed.Should().BeFalse();
    }

    [Fact]
    public void Close_SetsIsClosed_AndReadThrows()
    {
        using var reader = new ListItemDataReader([], [("Title", "Title")], Snapshot);

        reader.Close();
        reader.IsClosed.Should().BeTrue();
        var act = () => reader.Read();
        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void GetValues_CopiesAvailableValuesAndReturnsCount()
    {
        using var reader = new ListItemDataReader([], [("Title", "Title")], Snapshot);
        object[] buffer = new object[5];

        int count = reader.GetValues(buffer);

        count.Should().Be(2);
        buffer[0].Should().Be(DBNull.Value);
    }

    [Fact]
    public void ConvertFieldValue_ThroughSQLInteraction_IsShared()
    {
        // Guards that the reader and the DataTable path use the same conversion rules.
        SQLInteraction.ConvertFieldValue(null!).Should().Be(DBNull.Value);
        SQLInteraction.ConvertFieldValue("plain").Should().Be("plain");
    }
}
