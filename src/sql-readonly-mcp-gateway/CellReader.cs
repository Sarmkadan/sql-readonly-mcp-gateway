using System.Data.Common;

namespace SqlReadonlyMcpGateway;

/// <summary>Stands in for a binary value too long to display inline; only its length is kept.</summary>
internal sealed record BlobCell(long Length);

/// <summary>
/// Reads one result cell without materialising more than the shaper can display: text is read up to
/// <see cref="ResultShaper.MaxCellLength"/> + 1 characters, and binary values longer than 32 bytes are reduced to their length.
/// </summary>
internal static class CellReader
{
    private const int MaxInlineBytes = 32;

    /// <summary>Returns null for DBNull, a bounded string, a <see cref="BlobCell"/> for long binary data, or the provider value otherwise.</summary>
    public static object? Read(DbDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal))
        {
            return null;
        }

        var fieldType = reader.GetFieldType(ordinal);
        if (fieldType == typeof(string))
        {
            var buffer = new char[ResultShaper.MaxCellLength + 1];
            var read = (int)reader.GetChars(ordinal, 0, buffer, 0, buffer.Length);
            return new string(buffer, 0, read);
        }

        if (fieldType == typeof(byte[]))
        {
            var length = reader.GetBytes(ordinal, 0, null, 0, 0);
            if (length > MaxInlineBytes)
            {
                return new BlobCell(length);
            }
        }

        return reader.GetValue(ordinal);
    }
}
