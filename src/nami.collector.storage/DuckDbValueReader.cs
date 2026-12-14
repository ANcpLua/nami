namespace Nami.Collector.Storage;

internal static class DuckDbValueReader
{
    public static T? Read<T>(DbDataReader reader, int ordinal) where T : struct =>
        reader.IsDBNull(ordinal) ? null : reader.GetFieldValue<T>(ordinal);

    public static T Read<T>(DbDataReader reader, int ordinal, T defaultValue) where T : struct =>
        Read<T>(reader, ordinal) ?? defaultValue;

    public static string? ReadString(DbDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    public static byte[]? ReadBytes(DbDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetFieldValue<byte[]>(ordinal);
}
