using System.Collections;
using System.Data;
using Microsoft.SharePoint.Client;

namespace SPO2SQL.SqlServer;

/// <summary>
/// Forward-only <see cref="IDataReader"/> over SharePoint list items. Feeds
/// <see cref="Microsoft.Data.SqlClient.SqlBulkCopy"/> one row at a time so the
/// whole list does not have to be duplicated into a <see cref="DataTable"/>
/// before the write. The column layout is: Snapshot, followed by the mapped
/// destination columns in the order supplied by the caller.
/// </summary>
internal sealed class ListItemDataReader : IDataReader
{
    private readonly IReadOnlyList<ListItem> _items;
    private readonly (string Column, string Field)[] _fields;
    private readonly DateTime _snapshot;
    private readonly object?[] _values;
    private int _index = -1;
    private bool _closed;

    public ListItemDataReader(
        IReadOnlyList<ListItem> items,
        (string Column, string Field)[] fields,
        DateTime snapshot)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(fields);

        _items = items;
        _fields = fields;
        _snapshot = snapshot;
        _values = new object?[fields.Length + 1];
    }

    public int FieldCount => _fields.Length + 1;

    public object GetValue(int i) => _values[i] ?? DBNull.Value;

    public int GetValues(object[] values)
    {
        ArgumentNullException.ThrowIfNull(values);
        int count = Math.Min(values.Length, FieldCount);
        for (int i = 0; i < count; i++)
        {
            values[i] = GetValue(i);
        }

        return count;
    }

    public bool Read()
    {
        if (_closed)
        {
            throw new InvalidOperationException("The reader is closed.");
        }

        if (++_index >= _items.Count)
        {
            return false;
        }

        ListItem item = _items[_index];
        _values[0] = _snapshot;
        for (int i = 0; i < _fields.Length; i++)
        {
            object rawValue = item[_fields[i].Field];
            _values[i + 1] = SQLInteraction.ConvertFieldValue(rawValue);
        }

        return true;
    }

    public bool NextResult() => false;

    public int Depth => 0;

    public void Close() => _closed = true;

    public bool IsClosed => _closed;

    public int RecordsAffected => -1;

    public void Dispose() => Close();

    public string GetName(int i) => i == 0 ? "Snapshot" : _fields[i - 1].Column;

    public int GetOrdinal(string name)
    {
        if (string.Equals(name, "Snapshot", StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        for (int i = 0; i < _fields.Length; i++)
        {
            if (string.Equals(name, _fields[i].Column, StringComparison.OrdinalIgnoreCase))
            {
                return i + 1;
            }
        }

        throw new ArgumentException($"Column '{name}' was not found in the reader schema.", nameof(name));
    }

    public Type GetFieldType(int i) => i == 0 ? typeof(DateTime) : typeof(object);

    // Matches the DataTable-based reader this replaces: Snapshot was DateTime,
    // and every mapped column was added with typeof(object).
    public string GetDataTypeName(int i) => i == 0 ? nameof(DateTime) : nameof(Object);

    public bool IsDBNull(int i) => _values[i] is null or DBNull;

    public bool GetBoolean(int i) => (bool)GetValue(i);
    public byte GetByte(int i) => (byte)GetValue(i);
    public char GetChar(int i) => (char)GetValue(i);

    public long GetBytes(int i, long fieldOffset, byte[]? buffer, int bufferoffset, int length) =>
        throw new NotSupportedException();

    public long GetChars(int i, long fieldoffset, char[]? buffer, int bufferoffset, int length) =>
        throw new NotSupportedException();

    public IDataReader GetData(int i) => throw new NotSupportedException();
    public string GetString(int i) => (string)GetValue(i);
    public decimal GetDecimal(int i) => (decimal)GetValue(i);
    public double GetDouble(int i) => (double)GetValue(i);
    public float GetFloat(int i) => (float)GetValue(i);
    public Guid GetGuid(int i) => (Guid)GetValue(i);
    public short GetInt16(int i) => (short)GetValue(i);
    public int GetInt32(int i) => (int)GetValue(i);
    public long GetInt64(int i) => (long)GetValue(i);
    public DateTime GetDateTime(int i) => (DateTime)GetValue(i);

    public DataTable? GetSchemaTable() => null;

    public object this[int i] => GetValue(i);
    public object this[string name] => GetValue(GetOrdinal(name));
}
