using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using Microsoft.SharePoint.Client;
using SPO2SQL.Logging;

namespace SPO2SQL.SharePoint;

public class SPOList : Context
{
    private static readonly string[] s_nullArray = ["NULL"];

    private List? _list;
    private string? _camlQueryViewXml;
    private RetryPolicy? _retryPolicy;
    private int _pageEnumerationActive;

    /// <summary>
    /// Number of SharePoint items requested per page. Bound to
    /// Sql:SharePointPageSize (falling back to Sql:BatchSize).
    /// </summary>
    public int PageSize { get; set; } = 500;

    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// All items returned by the query, across every SharePoint page.
    /// </summary>
    public IReadOnlyList<ListItem> ItemCollection { get; private set; } = Array.Empty<ListItem>();

    public FieldCollection Fields { get; set; } = null!;

    /// <summary>
    /// Fully custom CAML. When set, it bypasses the generated query (and its
    /// ViewFields projection, RowLimit and stable ID ordering), so the caller
    /// is responsible for paging-compatible ordering and a RowLimit.
    /// </summary>
    public string? CAMLQuery { get; set; }

    /// <summary>
    /// Internal field names the caller actually consumes (e.g. the mapped SQL
    /// columns). When set, paging requests only these fields via CAML
    /// ViewFields — intersected with the list's real fields before use, so a
    /// stale name in configuration cannot break the read. Null = all fields.
    /// </summary>
    public IReadOnlyList<string>? RequestedFieldInternalNames { get; set; }

    /// <summary>
    /// When set (and <see cref="CAMLQuery"/> is empty), read only items whose
    /// Modified falls in this inclusive UTC range instead of the whole list.
    /// </summary>
    public DateTime? IncrementalFromUtc { get; set; }

    public DateTime? IncrementalToUtc { get; set; }

    /// <summary>Retries per SharePoint page request before giving up on the page.</summary>
    public int MaxRetries { get; set; } = 3;

    public int InitialRetryDelayMs { get; set; } = 1000;

    /// <summary>
    /// Loads the list object and its fields and prepares the paging query.
    /// Call this before <see cref="ReadPagesAsync"/> (or <see cref="BuildAsync"/>).
    /// </summary>
    public async Task LoadListMetadataAsync(CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(Name))
        {
            throw new InvalidOperationException("List 'Name' property must be set before calling BuildAsync()");
        }

        Logger.Log(2, $"Building list '{Name}' from site '{Site}'");

        if (web == null)
        {
            await BuildContextAsync(cancellationToken).ConfigureAwait(false);
        }

        _list = (web ?? throw new InvalidOperationException("SharePoint context is not initialized."))
            .Lists.GetByTitle(Name);
        Fields = _list.Fields;

        // Retry per request (not per whole-list build): a transient failure
        // on page N must not re-read pages 0..N-1.
        _retryPolicy = new RetryPolicy(MaxRetries, InitialRetryDelayMs);

        // Queue the loads once; retries re-execute the same pending batch
        // instead of queueing duplicate Load actions on every attempt.
        Ctx.Load(_list);
        Ctx.Load(Fields);
        await _retryPolicy.ExecuteWithRetryAsync(
            () => ExecuteQueryAsync(cancellationToken),
            cancellationToken,
            $"Load list '{Name}' metadata").ConfigureAwait(false);

        // Fields are known now, so the paging query can be restricted to
        // the fields the caller consumes (see BuildCamlQuery). Only the XML
        // is retained: each enumeration builds a fresh CamlQuery so a retry
        // of the whole read restarts from the first page instead of resuming
        // mid-list.
        _camlQueryViewXml = BuildCamlQuery().ViewXml;
    }

    /// <summary>
    /// Streams the list one page at a time. Each enumeration starts again
    /// from the first page. Requires <see cref="LoadListMetadataAsync"/> first.
    /// </summary>
    public async IAsyncEnumerable<List<ListItem>> ReadPagesAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (_list == null || _camlQueryViewXml == null || _retryPolicy == null)
        {
            throw new InvalidOperationException(
                "LoadListMetadataAsync must complete before ReadPagesAsync.");
        }

        if (Interlocked.Exchange(ref _pageEnumerationActive, 1) != 0)
        {
            throw new InvalidOperationException(
                $"List '{Name}' already has an active page enumeration; concurrent enumerations would interleave loads on one CSOM context.");
        }

        try
        {
            var camlQuery = new CamlQuery { ViewXml = _camlQueryViewXml };
            string? lastPosition = null;

            do
            {
                cancellationToken.ThrowIfCancellationRequested();

                ListItemCollection page = _list.GetItems(camlQuery);

                Ctx.Load(page);
                await _retryPolicy.ExecuteWithRetryAsync(
                    () => ExecuteQueryAsync(cancellationToken),
                    cancellationToken,
                    $"Load page of list '{Name}'").ConfigureAwait(false);

                string? position = page.ListItemCollectionPosition?.PagingInfo;
                if (position != null && string.Equals(position, lastPosition, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"SharePoint paging for list '{Name}' returned the same position twice; aborting to avoid an infinite read loop.");
                }

                lastPosition = position;
                camlQuery.ListItemCollectionPosition = page.ListItemCollectionPosition;

                yield return new List<ListItem>(page);
            }
            while (camlQuery.ListItemCollectionPosition != null);
        }
        finally
        {
            Volatile.Write(ref _pageEnumerationActive, 0);
        }
    }

    /// <summary>
    /// Loads every item into <see cref="ItemCollection"/>. Retained for
    /// callers that need random access; the sync pipeline streams via
    /// <see cref="ReadPagesAsync"/> instead to bound memory on large lists.
    /// </summary>
    public async Task BuildAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await LoadListMetadataAsync(cancellationToken).ConfigureAwait(false);

            var items = new List<ListItem>();
            await foreach (List<ListItem> page in ReadPagesAsync(cancellationToken).ConfigureAwait(false))
            {
                items.AddRange(page);
            }

            ItemCollection = items;

            Logger.LogDebug($"Successfully loaded {ItemCollection.Count} items from list '{Name}'");
        }
        catch (Exception ex)
        {
            Logger.LogError($"Failed to build list '{Name}'", ex);
            throw;
        }
    }

    private CamlQuery BuildCamlQuery()
    {
        if (!string.IsNullOrEmpty(CAMLQuery))
        {
            return new CamlQuery { ViewXml = CAMLQuery };
        }

        IReadOnlyList<string>? viewFields = GetEffectiveViewFields();

        if (IncrementalFromUtc.HasValue)
        {
            return new CamlQuery
            {
                ViewXml = CamlQueryBuilder.BuildDateRangeQuery(
                    "Modified",
                    IncrementalFromUtc.Value,
                    IncrementalToUtc ?? DateTime.UtcNow,
                    PageSize,
                    viewFields)
            };
        }

        return viewFields != null
            ? new CamlQuery { ViewXml = CamlQueryBuilder.BuildAllItemsQuery(PageSize, viewFields) }
            : CamlQuery.CreateAllItemsQuery(PageSize);
    }

    /// <summary>
    /// Requested fields intersected with the list's actual fields (using the
    /// field's real internal name). Returns null — meaning "fetch all fields" —
    /// when nothing was requested or no requested name matches a real field,
    /// so stale configuration degrades to the previous behaviour instead of
    /// failing the read.
    /// </summary>
    private List<string>? GetEffectiveViewFields()
    {
        if (RequestedFieldInternalNames == null || RequestedFieldInternalNames.Count == 0)
        {
            return null;
        }

        var actual = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Field field in Fields)
        {
            actual[field.InternalName] = field.InternalName;
        }

        var effective = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string requested in RequestedFieldInternalNames)
        {
            if (!string.IsNullOrWhiteSpace(requested) &&
                actual.TryGetValue(requested, out string? actualName) &&
                seen.Add(actualName))
            {
                effective.Add(actualName);
            }
        }

        return effective.Count > 0 ? effective : null;
    }

    public ListItem GetItemById(int id) =>
        ItemCollection.FirstOrDefault(item => item.Id == id)
        ?? throw new InvalidOperationException($"Item with ID {id} was not loaded from list '{Name}'.");

    public void PrintItemProperties(ListItem item)
    {
        try
        {
            if (item == null)
            {
                Logger.LogWarning("Cannot print properties of a null list item");
                return;
            }

            if (Fields == null || Fields.Count == 0)
            {
                Logger.LogWarning($"No fields available in list '{Name}' to print");
                return;
            }

            StringBuilder sb = new StringBuilder();
            sb.AppendLine("Field|InternalName|Value|CanBeDeleted|Hidden|FieldType|ReadOnly|FromBaseType|Required|ItemValueType");

            foreach (Field field in (IEnumerable<Field>)Fields)
            {
                try
                {
                    object fieldValue = item[field.InternalName];
                    string formattedValue = FormatFieldOutput(field, fieldValue);
                    sb.AppendLine(CultureInfo.InvariantCulture, $"{field.Title}|{field.InternalName}|{formattedValue}|{field.CanBeDeleted}|{field.Hidden}|{field.TypeAsString}|{field.ReadOnlyField}|{field.FromBaseType}|{field.Required}|{fieldValue?.GetType().Name ?? "NULL"}");
                }
                catch (Exception ex)
                {
                    Logger.LogWarning($"Could not retrieve value for field '{field.Title}': {ex.Message}");
                    sb.AppendLine(CultureInfo.InvariantCulture, $"{field.Title}|{field.InternalName}|ERROR|{field.CanBeDeleted}|{field.Hidden}|{field.TypeAsString}|{field.ReadOnlyField}|{field.FromBaseType}|{field.Required}|ERROR");
                }
            }

            Logger.Log(1, sb.ToString());
        }
        catch (Exception ex)
        {
            Logger.LogError("Failed to print item properties", ex);
        }
    }

    private static string FormatFieldOutput(Field field, object value)
    {
        if (value == null)
        {
            return "NULL";
        }

        try
        {
            if (value is FieldLookupValue lookupValue)
            {
                return lookupValue?.LookupValue ?? "NULL";
            }

            if (value is FieldUserValue userValue)
            {
                return userValue?.LookupValue ?? "NULL";
            }

            if (value is FieldLookupValue[] lookupArray)
            {
                return string.Join("; ", lookupArray?.Select(v => v?.LookupValue ?? "?") ?? s_nullArray);
            }

            if (value is FieldUserValue[] userArray)
            {
                return string.Join("; ", userArray?.Select(v => v?.LookupValue ?? "?") ?? s_nullArray);
            }

            return value?.ToString() ?? "NULL";
        }
        catch (Exception ex)
        {
            Logger.LogDebug($"Error formatting field value: {ex.Message}");
            return "ERROR";
        }
    }
}
