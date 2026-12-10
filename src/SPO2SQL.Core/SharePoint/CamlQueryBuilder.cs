using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace SPO2SQL.SharePoint;

public static class CamlQueryBuilder
{
    public static string BuildNullFieldQuery(string fieldName)
    {
        if (string.IsNullOrWhiteSpace(fieldName))
        {
            throw new ArgumentException("Field name cannot be empty.", nameof(fieldName));
        }

        return $@"<View>
    <Query>
        <Where>
            <IsNull>
                <FieldRef Name='{EscapeXmlValue(fieldName)}' />
            </IsNull>
        </Where>
    </Query>
</View>";
    }

    public static string BuildNotNullFieldQuery(string fieldName)
    {
        if (string.IsNullOrWhiteSpace(fieldName))
        {
            throw new ArgumentException("Field name cannot be empty.", nameof(fieldName));
        }

        return $@"<View>
    <Query>
        <Where>
            <IsNotNull>
                <FieldRef Name='{EscapeXmlValue(fieldName)}' />
            </IsNotNull>
        </Where>
    </Query>
</View>";
    }

    public static string BuildDateRangeQuery(
        string fieldName,
        DateTime from,
        DateTime to,
        int? rowLimit = null,
        IEnumerable<string>? viewFields = null)
    {
        if (string.IsNullOrWhiteSpace(fieldName))
        {
            throw new ArgumentException("Field name cannot be empty.", nameof(fieldName));
        }

        if (to < from)
        {
            throw new ArgumentException("'to' date must be greater than or equal to 'from' date.");
        }

        if (rowLimit.HasValue && rowLimit.Value <= 0)
        {
            throw new ArgumentException("'rowLimit' must be greater than 0.", nameof(rowLimit));
        }

        var fromValue = EscapeXmlValue(from.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
        var toValue = EscapeXmlValue(to.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));

        string viewFieldsXml = BuildViewFieldsXml(viewFields);
        string rowLimitXml = rowLimit.HasValue ? $"    <RowLimit>{rowLimit.Value}</RowLimit>\n" : string.Empty;

        return $@"<View>
    <Query>
        <Where>
            <And>
                <Geq>
                    <FieldRef Name='{EscapeXmlValue(fieldName)}' />
                    <Value Type='DateTime' IncludeTimeValue='TRUE'>{fromValue}</Value>
                </Geq>
                <Leq>
                    <FieldRef Name='{EscapeXmlValue(fieldName)}' />
                    <Value Type='DateTime' IncludeTimeValue='TRUE'>{toValue}</Value>
                </Leq>
            </And>
        </Where>
        <OrderBy>
            <FieldRef Name='ID' Ascending='TRUE' />
        </OrderBy>
    </Query>
{viewFieldsXml}{rowLimitXml}</View>";
    }

    /// <summary>
    /// Full-list query with an explicit page size and, optionally, only the
    /// requested fields. Restricting ViewFields avoids paying the payload cost
    /// of every field on the list for values that are never written to SQL.
    /// </summary>
    public static string BuildAllItemsQuery(int rowLimit, IEnumerable<string>? viewFields = null)
    {
        if (rowLimit <= 0)
        {
            throw new ArgumentException("'rowLimit' must be greater than 0.", nameof(rowLimit));
        }

        string viewFieldsXml = BuildViewFieldsXml(viewFields);

        // OrderBy ID pins a unique, stable sort order for position-token
        // paging; without it, concurrent edits between pages can skip or
        // duplicate items (a skipped item in a full sync would be
        // soft-deleted as if absent).
        return $@"<View>
    <Query>
        <OrderBy>
            <FieldRef Name='ID' Ascending='TRUE' />
        </OrderBy>
    </Query>
{viewFieldsXml}    <RowLimit>{rowLimit}</RowLimit>
</View>";
    }

    private static string BuildViewFieldsXml(IEnumerable<string>? viewFields)
    {
        if (viewFields == null)
        {
            return string.Empty;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var refs = new List<string>();
        foreach (string field in viewFields)
        {
            if (!string.IsNullOrWhiteSpace(field) && seen.Add(field.Trim()))
            {
                refs.Add($"<FieldRef Name='{EscapeXmlValue(field.Trim())}' />");
            }
        }

        return refs.Count == 0
            ? string.Empty
            : $"    <ViewFields>{string.Concat(refs)}</ViewFields>\n";
    }

    public static string BuildEqualTextQuery(string fieldName, string value)
    {
        if (string.IsNullOrWhiteSpace(fieldName))
        {
            throw new ArgumentException("Field name cannot be empty.", nameof(fieldName));
        }

        ArgumentNullException.ThrowIfNull(value);

        return $@"<View>
    <Query>
        <Where>
            <Eq>
                <FieldRef Name='{EscapeXmlValue(fieldName)}' />
                <Value Type='Text'>{EscapeXmlValue(value)}</Value>
            </Eq>
        </Where>
    </Query>
</View>";
    }

    public static string BuildContainsTextQuery(string fieldName, string value)
    {
        if (string.IsNullOrWhiteSpace(fieldName))
        {
            throw new ArgumentException("Field name cannot be empty.", nameof(fieldName));
        }

        ArgumentNullException.ThrowIfNull(value);

        return $@"<View>
    <Query>
        <Where>
            <Contains>
                <FieldRef Name='{EscapeXmlValue(fieldName)}' />
                <Value Type='Text'>{EscapeXmlValue(value)}</Value>
            </Contains>
        </Where>
    </Query>
</View>";
    }

    public static string BuildEqualNumberQuery(string fieldName, decimal value)
    {
        if (string.IsNullOrWhiteSpace(fieldName))
        {
            throw new ArgumentException("Field name cannot be empty.", nameof(fieldName));
        }

        return $@"<View>
    <Query>
        <Where>
            <Eq>
                <FieldRef Name='{EscapeXmlValue(fieldName)}' />
                <Value Type='Number'>{EscapeXmlValue(value.ToString(CultureInfo.InvariantCulture))}</Value>
            </Eq>
        </Where>
    </Query>
</View>";
    }

    public static string BuildAndQuery(params string[] fieldConditions)
    {
        if (fieldConditions == null || fieldConditions.Length == 0)
        {
            throw new ArgumentException("At least one condition is required.", nameof(fieldConditions));
        }

        if (fieldConditions.Length == 1)
        {
            return fieldConditions[0];
        }

        var conditions = string.Join("", fieldConditions.Take(fieldConditions.Length - 1)
            .Select(c => $"<And>{c}"));

        var where = fieldConditions[fieldConditions.Length - 1];
        for (int i = 0; i < fieldConditions.Length - 1; i++)
        {
            where += "</And>";
        }

        return $@"<View>
    <Query>
        <Where>
            {conditions}{where}
        </Where>
    </Query>
</View>";
    }

    public static string BuildOrQuery(params string[] fieldConditions)
    {
        if (fieldConditions == null || fieldConditions.Length == 0)
        {
            throw new ArgumentException("At least one condition is required.", nameof(fieldConditions));
        }

        if (fieldConditions.Length == 1)
        {
            return fieldConditions[0];
        }

        var conditions = string.Join("", fieldConditions.Take(fieldConditions.Length - 1)
            .Select(c => $"<Or>{c}"));

        var where = fieldConditions[fieldConditions.Length - 1];
        for (int i = 0; i < fieldConditions.Length - 1; i++)
        {
            where += "</Or>";
        }

        return $@"<View>
    <Query>
        <Where>
            {conditions}{where}
        </Where>
    </Query>
</View>";
    }

    public static string BuildOrderedQuery(string whereClause, string orderByField, bool ascending = true)
    {
        if (string.IsNullOrWhiteSpace(whereClause))
        {
            throw new ArgumentException("Where clause cannot be empty.", nameof(whereClause));
        }

        if (string.IsNullOrWhiteSpace(orderByField))
        {
            throw new ArgumentException("Order by field cannot be empty.", nameof(orderByField));
        }

        var orderDirection = ascending ? "TRUE" : "FALSE";

        return $@"<View>
    <Query>
        <Where>
            {ExtractWhereContent(whereClause)}
        </Where>
        <OrderBy>
            <FieldRef Name='{EscapeXmlValue(orderByField)}' Ascending='{orderDirection}' />
        </OrderBy>
    </Query>
</View>";
    }

    public static string BuildLimitedQuery(string whereClause, int rowLimit)
    {
        if (string.IsNullOrWhiteSpace(whereClause))
        {
            throw new ArgumentException("Where clause cannot be empty.", nameof(whereClause));
        }

        if (rowLimit <= 0)
        {
            throw new ArgumentException("Row limit must be greater than 0.", nameof(rowLimit));
        }

        return $@"<View>
    <Query>
        <Where>
            {ExtractWhereContent(whereClause)}
        </Where>
    </Query>
    <RowLimit>{rowLimit}</RowLimit>
</View>";
    }

    public static string EscapeXmlValue(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return value;
        }

        return value
            .Replace("&", "&amp;")
            .Replace("<", "&lt;")
            .Replace(">", "&gt;")
            .Replace("\"", "&quot;")
            .Replace("'", "&apos;");
    }

    private static string ExtractWhereContent(string query)
    {
        const string whereStart = "<Where>";
        const string whereEnd = "</Where>";

        var startIndex = query.IndexOf(whereStart, StringComparison.OrdinalIgnoreCase);
        var endIndex = query.IndexOf(whereEnd, StringComparison.OrdinalIgnoreCase);

        if (startIndex < 0 || endIndex < 0)
        {
            return query;
        }

        return query.Substring(startIndex + whereStart.Length, endIndex - startIndex - whereStart.Length);
    }
}
