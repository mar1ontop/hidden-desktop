using System.Text.Json;

namespace Nf10.Desktop.Services;

internal static class BookmarkFileStorage
{
    internal const int MaxFileBytes = 8 * 1024 * 1024;
    internal const int MaxRows = 10_000;

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    public static bool TryReadRows(string path, out List<MainWindow.BookmarkRow> rows)
    {
        rows = [];
        if (!BoundedFileReader.TryReadUtf8Bytes(path, MaxFileBytes, out var json))
        {
            return false;
        }

        if (!HasValidRowCount(json))
        {
            return false;
        }

        try
        {
            rows = JsonSerializer.Deserialize<List<MainWindow.BookmarkRow>>(json, SerializerOptions) ?? [];
            return rows.Count <= MaxRows;
        }
        catch (JsonException)
        {
            rows = [];
            return false;
        }
    }

    private static bool HasValidRowCount(ReadOnlySpan<byte> json)
    {
        try
        {
            var reader = new Utf8JsonReader(json, isFinalBlock: true, state: default);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
            {
                return false;
            }

            var count = 0;
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndArray)
                {
                    return reader.Read() is false;
                }

                if (reader.TokenType != JsonTokenType.StartObject || ++count > MaxRows)
                {
                    return false;
                }

                reader.Skip();
            }

            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
