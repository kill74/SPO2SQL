using System.ComponentModel.DataAnnotations;

namespace SPO2SQL.Configuration;

public record SqlOptions
{
    public const string SectionName = "Sql";

    [Required(ErrorMessage = "SQL connection string is required")]
    [MinLength(10, ErrorMessage = "SQL connection string appears to be invalid")]
    public string ConnectionString { get; init; } = string.Empty;

    [Range(10, 3600, ErrorMessage = "Command timeout must be between 10 and 3600 seconds")]
    public int CommandTimeoutSeconds { get; init; } = 300;

    [Range(10, 1000, ErrorMessage = "Batch size must be between 10 and 1000")]
    public int BatchSize { get; init; } = 500;

    /// <summary>
    /// Items requested per SharePoint page. Independent of the SQL bulk-copy
    /// batch size because the two want different values (fewer CSOM round
    /// trips vs. fewer bulk-copy flushes). Falls back to BatchSize when unset.
    /// </summary>
    [Range(10, 2000, ErrorMessage = "SharePoint page size must be between 10 and 2000")]
    public int? SharePointPageSize { get; init; }

    /// <summary>Rows per SQL bulk-copy batch. Falls back to BatchSize when unset.</summary>
    [Range(10, 10000, ErrorMessage = "SQL bulk copy batch size must be between 10 and 10000")]
    public int? SqlBulkCopyBatchSize { get; init; }

    public bool EnforceEncryption { get; init; } = true;

    /// <summary>
    /// Days to keep soft-deleted rows before hard-deleting them during a
    /// successful apply. 0 (default) disables retention entirely.
    /// </summary>
    [Range(0, 3650, ErrorMessage = "Soft-delete retention must be between 0 and 3650 days")]
    public int SoftDeleteRetentionDays { get; init; }
}
