using System.Globalization;
using System.Text.Json;
using Microsoft.SharePoint.Client;
using SPO2SQL.SqlServer;

namespace SPO2SQL.SharePoint.Graph;

/// <summary>
/// SPIKE (not wired into the sync pipeline): adapts a Microsoft Graph list
/// item to <see cref="ISyncItem"/> so the existing staging/bulk-copy path can
/// consume it unchanged. See docs/GRAPH-SPIKE.md for findings and the
/// production integration plan.
/// </summary>
internal sealed class GraphSyncItem : ISyncItem
{
    private readonly Dictionary<string, object> _fields;

    public GraphSyncItem(int id, Dictionary<string, object> fields)
    {
        ArgumentNullException.ThrowIfNull(fields);
        Id = id;
        _fields = fields;
    }

    public int Id { get; }

    public object this[string fieldName] =>
        _fields.TryGetValue(fieldName, out object? value) ? value : DBNull.Value;

    public static GraphSyncItem FromJson(JsonElement item)
    {
        if (!GraphFieldConverter.TryGetProperty(item, "fields", out JsonElement fields) ||
            fields.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException(
                "Graph list item has no 'fields' object; request items with $expand=fields.");
        }

        Dictionary<string, object> converted = GraphFieldConverter.ConvertFields(fields);
        return new GraphSyncItem(ExtractIntegerId(converted), converted);
    }

    private static int ExtractIntegerId(Dictionary<string, object> fields)
    {
        // Graph's item "id" is a string GUID. The SQL layer's SourceItemId is
        // SharePoint's integer ID, which Graph carries inside fields as
        // "Id"/"ID". Without it the item cannot participate in the upsert.
        if (fields.TryGetValue("ID", out object? value))
        {
            return value switch
            {
                int i => i,
                long l => checked((int)l),
                string s when int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) => parsed,
                _ => throw new InvalidOperationException(
                    $"Graph item field 'ID' is not an integer (was '{value}').")
            };
        }

        throw new InvalidOperationException(
            "Graph list item has no integer 'ID' field; expected fields to contain SharePoint's internal Id.");
    }
}

/// <summary>
/// Converts Graph `fields` JSON values into the CLR shapes the existing
/// <see cref="SQLInteraction.ConvertFieldValue"/> pipeline understands
/// (<see cref="FieldLookupValue"/>/<see cref="FieldUrlValue"/>/primitives).
/// </summary>
internal static class GraphFieldConverter
{
    public static Dictionary<string, object> ConvertFields(JsonElement fields)
    {
        var converted = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        foreach (JsonProperty property in fields.EnumerateObject())
        {
            converted[property.Name] = ConvertElement(property.Value);
        }

        return converted;
    }

    public static bool TryGetProperty(JsonElement obj, string name, out JsonElement value)
    {
        foreach (JsonProperty property in obj.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static object ConvertElement(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => DBNull.Value,
        JsonValueKind.String => element.GetString()!,
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Number => ConvertNumber(element),
        JsonValueKind.Array => ConvertArray(element),
        JsonValueKind.Object => ConvertObject(element),
        _ => element.GetRawText()
    };

    private static object ConvertNumber(JsonElement element)
    {
        if (element.TryGetInt64(out long integral))
        {
            return integral is >= int.MinValue and <= int.MaxValue ? (object)(int)integral : integral;
        }

        return element.GetDouble();
    }

    private static object ConvertArray(JsonElement element)
    {
        var items = element.EnumerateArray().ToList();
        if (items.Count == 0)
        {
            return DBNull.Value;
        }

        if (items.All(item => item.ValueKind == JsonValueKind.Object &&
                              TryGetProperty(item, "lookupValue", out _)))
        {
            return items.Select(ToLookupValue).ToArray();
        }

        // Multi-choice / multi-user / scalars: join like CSOM multi-values.
        return string.Join("; ", items.Select(item =>
            Convert.ToString(ConvertElement(item), CultureInfo.InvariantCulture) ?? string.Empty));
    }

    private static object ConvertObject(JsonElement element)
    {
        if (TryGetProperty(element, "lookupValue", out JsonElement lookupValue))
        {
            return ToLookupValue(element, lookupValue);
        }

        if (TryGetProperty(element, "url", out JsonElement url) && url.ValueKind == JsonValueKind.String)
        {
            string description = TryGetProperty(element, "description", out JsonElement desc) &&
                                 desc.ValueKind == JsonValueKind.String
                ? desc.GetString() ?? string.Empty
                : string.Empty;
            return new FieldUrlValue
            {
                Url = url.GetString() ?? string.Empty,
                Description = description
            };
        }

        // Person/user field: Graph identifies users by GUID/UPN, not by the
        // integer LookupId CSOM returns. The spike surfaces email/UPN/name as
        // text; a production Graph reader must decide the SQL type for User
        // columns ([int] today) before this can replace CSOM reads. See docs.
        if (TryGetStringProperty(element, "email", out string? email))
        {
            return email!;
        }

        if (TryGetStringProperty(element, "userPrincipalName", out string? upn))
        {
            return upn!;
        }

        if (TryGetStringProperty(element, "displayName", out string? displayName))
        {
            return displayName!;
        }

        // Calculated fields arrive as { value = ..., format = ... }.
        if (TryGetProperty(element, "value", out JsonElement calculated))
        {
            return ConvertElement(calculated);
        }

        return element.GetRawText();
    }

    private static FieldLookupValue ToLookupValue(JsonElement element) =>
        ToLookupValue(element, GetRequiredProperty(element, "lookupValue"));

    private static FieldLookupValue ToLookupValue(JsonElement element, JsonElement lookupValue)
    {
        string lookupId = TryGetProperty(element, "id", out JsonElement id)
            ? id.ValueKind == JsonValueKind.Number
                ? id.GetRawText()
                : id.GetString() ?? string.Empty
            : string.Empty;

        // CSOM's FieldLookupValue.LookupValue is read-only (no constructor
        // sets it); the sync pipeline only consumes LookupId, so that is all
        // the converter needs to populate.
        _ = lookupValue;
        if (!int.TryParse(lookupId, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedId))
        {
            throw new InvalidOperationException(
                $"Graph lookup field has a non-integer id '{lookupId}'.");
        }

        return new FieldLookupValue { LookupId = parsedId };
    }

    private static JsonElement GetRequiredProperty(JsonElement obj, string name) =>
        TryGetProperty(obj, name, out JsonElement value)
            ? value
            : throw new InvalidOperationException($"JSON object is missing required property '{name}'.");

    private static bool TryGetStringProperty(JsonElement obj, string name, out string? value)
    {
        if (TryGetProperty(obj, name, out JsonElement property) && property.ValueKind == JsonValueKind.String)
        {
            value = property.GetString();
            return true;
        }

        value = null;
        return false;
    }
}
