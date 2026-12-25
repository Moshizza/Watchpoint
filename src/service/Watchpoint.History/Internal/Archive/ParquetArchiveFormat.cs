using System.IO.Compression;
using System.Runtime.CompilerServices;
using Parquet;
using Parquet.Schema;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.History.Internal.Archive;

/// <summary>Parquet files, one row group per batch, compressed with zstd at its fastest level (the best one takes ten times as long for 2 % less).</summary>
internal sealed class ParquetArchiveFormat : IArchiveFormat
{
    public string Extension => "parquet";

    public async Task WriteAsync(
        Stream file, HistoryArchiveTable table, IReadOnlyDictionary<string, string> metadata, IAsyncEnumerable<HistoryArchiveRows> rows, CancellationToken ct)
    {
        DataField[] fields = [.. table.Columns.Select(Field)];
        var options = new ParquetOptions { CompressionMethod = CompressionMethod.Zstd, CompressionLevel = CompressionLevel.Fastest };
        var writer = await ParquetWriter.CreateAsync(new ParquetSchema(fields), file, options, false, ct).ConfigureAwait(false);
        await using (writer.ConfigureAwait(false))
        {
            writer.CustomMetadata = new Dictionary<string, string>(metadata, StringComparer.Ordinal);
            await foreach (var batch in rows.WithCancellation(ct).ConfigureAwait(false))
            {
                using var group = writer.CreateRowGroup();
                for (var i = 0; i < fields.Length; i++)
                {
                    await WriteColumnAsync(group, fields[i], batch.Columns[i], batch.Count, ct).ConfigureAwait(false);
                }

                group.CompleteValidate();
            }
        }
    }

    public async IAsyncEnumerable<HistoryArchiveRows> ReadAsync(Stream file, IReadOnlyList<HistoryArchiveColumn> columns, [EnumeratorCancellation] CancellationToken ct)
    {
        var reader = await ParquetReader.CreateAsync(file, null, true, ct).ConfigureAwait(false);
        await using (reader.ConfigureAwait(false))
        {
            var known = reader.Schema.GetDataFields();
            DataField?[] fields = [.. columns.Select(c => known.FirstOrDefault(f => string.Equals(f.Name, c.Name, StringComparison.Ordinal))
                ?? (c.Added ? null : throw new InvalidDataException($"The archive file has no column {c.Name}.")))];
            for (var g = 0; g < reader.RowGroupCount; g++)
            {
                using var group = reader.OpenRowGroupReader(g);
                var count = checked((int)group.RowCount);
                var arrays = new Array[fields.Length];
                for (var i = 0; i < fields.Length; i++)
                {
                    // A column the file does not have yet has no values.
                    arrays[i] = fields[i] is { } field
                        ? await ReadColumnAsync(group, field, columns[i].Type, count, ct).ConfigureAwait(false)
                        : Empty(columns[i].Type, count);
                }

                yield return new HistoryArchiveRows(count, arrays);
            }
        }
    }

    private static Array Empty(HistoryArchiveType type, int count) => type switch
    {
        HistoryArchiveType.Time => new DateTime?[count],
        HistoryArchiveType.Uuid => new Guid?[count],
        HistoryArchiveType.Whole => new long?[count],
        HistoryArchiveType.Number => new double?[count],
        HistoryArchiveType.Boolean => new bool?[count],
        _ => new string?[count],
    };

    private static DataField Field(HistoryArchiveColumn column) => column.Type switch
    {
        HistoryArchiveType.Time => new DateTimeDataField(column.Name, DateTimeFormat.Timestamp, isAdjustedToUTC: true, unit: DateTimeTimeUnit.Micros, isNullable: true),
        HistoryArchiveType.Uuid => new DataField(column.Name, typeof(Guid), isNullable: true),
        HistoryArchiveType.Whole => new DataField(column.Name, typeof(long), isNullable: true),
        HistoryArchiveType.Number => new DataField(column.Name, typeof(double), isNullable: true),
        HistoryArchiveType.Boolean => new DataField(column.Name, typeof(bool), isNullable: true),
        _ => new DataField(column.Name, typeof(string), isNullable: true),
    };

    private static async Task WriteColumnAsync(ParquetRowGroupWriter group, DataField field, Array column, int count, CancellationToken ct)
    {
        switch (column)
        {
            case DateTime?[] times: await group.WriteAsync<DateTime>(field, times.AsMemory(0, count), cancellationToken: ct).ConfigureAwait(false); break;
            case Guid?[] ids: await group.WriteAsync<Guid>(field, ids.AsMemory(0, count), cancellationToken: ct).ConfigureAwait(false); break;
            case long?[] integers: await group.WriteAsync<long>(field, integers.AsMemory(0, count), cancellationToken: ct).ConfigureAwait(false); break;
            case double?[] numbers: await group.WriteAsync<double>(field, numbers.AsMemory(0, count), cancellationToken: ct).ConfigureAwait(false); break;
            case bool?[] flags: await group.WriteAsync<bool>(field, flags.AsMemory(0, count), cancellationToken: ct).ConfigureAwait(false); break;
            case string?[] texts: await group.WriteAsync(field, new ArraySegment<string?>(texts, 0, count)).ConfigureAwait(false); break;
            default: throw new NotSupportedException(column.GetType().Name);
        }
    }

    private static async Task<Array> ReadColumnAsync(ParquetRowGroupReader group, DataField field, HistoryArchiveType type, int count, CancellationToken ct)
    {
        switch (type)
        {
            case HistoryArchiveType.Time:
                var times = new DateTime?[count];
                await group.ReadAsync<DateTime>(field, times.AsMemory(), cancellationToken: ct).ConfigureAwait(false);
                return times;
            case HistoryArchiveType.Uuid:
                var ids = new Guid?[count];
                await group.ReadAsync<Guid>(field, ids.AsMemory(), cancellationToken: ct).ConfigureAwait(false);
                return ids;
            case HistoryArchiveType.Whole:
                var integers = new long?[count];
                await group.ReadAsync<long>(field, integers.AsMemory(), cancellationToken: ct).ConfigureAwait(false);
                return integers;
            case HistoryArchiveType.Number:
                var numbers = new double?[count];
                await group.ReadAsync<double>(field, numbers.AsMemory(), cancellationToken: ct).ConfigureAwait(false);
                return numbers;
            case HistoryArchiveType.Boolean:
                var flags = new bool?[count];
                await group.ReadAsync<bool>(field, flags.AsMemory(), cancellationToken: ct).ConfigureAwait(false);
                return flags;
            default:
                var texts = new string?[count];
                await group.ReadAsync(field, texts.AsMemory()!, cancellationToken: ct).ConfigureAwait(false);
                return texts;
        }
    }
}
