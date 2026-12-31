using DuckDB.NET.Data;

namespace Tests.Integration.Fixtures;

// Parquet's bytes opened by DuckDB as any Parquet file: every value as text, times on UTC's clock.
public static class ParquetRows
{
    public static async Task<IReadOnlyList<string?[]>> OfAsync(byte[] bytes, string columns = "columns(*)")
    {
        var file = Path.Combine(Path.GetTempPath(), $"rows-{Guid.NewGuid():N}.parquet");
        await File.WriteAllBytesAsync(file, bytes);
        try
        {
            await using var connection = new DuckDBConnection("DataSource=:memory:;threads=1;async_threads=1");
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = $"SET TimeZone = 'UTC'; select {columns}::varchar from read_parquet('{file}')";
            await using var reader = await command.ExecuteReaderAsync();
            var rows = new List<string?[]>();
            while (await reader.ReadAsync())
            {
                rows.Add([.. Enumerable.Range(0, reader.FieldCount).Select(i => reader.IsDBNull(i) ? null : reader.GetString(i))]);
            }

            return rows;
        }
        finally
        {
            File.Delete(file);
        }
    }
}