using Databy.Reports.Input;
using Databy.Reports.Services;

namespace Databy.Reports.Providers.Shared;

/// <summary>
/// Потоковое слияние результата БД с исходным списком. Исходный stage читается
/// порциями по <c>batch_size</c>, а строки БД — через функцию чтения одной строки.
/// В памяти находится только текущая порция и одна строка опережающего чтения,
/// поэтому расход памяти не зависит от размера списка.
/// </summary>
public static class ListStreamMerger
{
    /// <summary>Читает следующую строку результата БД или <c>null</c> в конце потока.</summary>
    public delegate ValueTask<BatchRow?> ReadDatabaseRow(CancellationToken cancellationToken);

    public static async Task<ReportQueryResult> MergeAsync(
        InputStage input,
        IReadOnlyList<string> databaseColumns,
        ReadDatabaseRow readDatabaseRow,
        ListContractValidator contract,
        int batchSize,
        string statusColumn,
        int previewLimit,
        IProgress<ListQueryProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (batchSize <= 0) throw new ArgumentOutOfRangeException(nameof(batchSize));

        var sourceColumns = input.SourceColumns;
        if (sourceColumns.Count == 0)
            throw new InvalidOperationException(
                "Временный файл списка не содержит сведений о колонках источника. Загрузите список значений заново.");

        contract.ValidateColumns(databaseColumns, 1);

        var writer = new ListResultWriter(previewLimit);
        try
        {
            writer.Start(sourceColumns, databaseColumns, statusColumn);

            var total = input.TotalRows;
            var batchCount = (int)Math.Ceiling(total / (double)batchSize);
            var processed = 0L;
            var batchNumber = 0;
            BatchRow? pending = null;
            var endOfDatabase = false;

            foreach (var sourceRows in EnumerateBatches(input.ReadRows(), batchSize))
            {
                cancellationToken.ThrowIfCancellationRequested();
                batchNumber++;

                var valid = sourceRows.Where(row => row.Error is null).ToArray();
                var maxRowId = valid.Length > 0 ? valid.Max(row => row.RowId) : (int?)null;
                var databaseRows = new List<BatchRow>();

                while (true)
                {
                    BatchRow? databaseRow;
                    if (pending is not null)
                    {
                        databaseRow = pending;
                        pending = null;
                    }
                    else if (endOfDatabase)
                    {
                        break;
                    }
                    else
                    {
                        databaseRow = await readDatabaseRow(cancellationToken);
                        if (databaseRow is null)
                        {
                            endOfDatabase = true;
                            break;
                        }
                    }

                    // Одна строка опережающего чтения: она относится к следующей порции.
                    if (maxRowId is null || databaseRow.RowId > maxRowId)
                    {
                        pending = databaseRow;
                        break;
                    }

                    databaseRows.Add(databaseRow);
                }

                contract.ValidateKeys(
                    valid.Select(row => row.RowId).ToArray(),
                    databaseRows.Select(row => row.RowId).ToArray(),
                    batchNumber);

                writer.WriteBatch(new BatchResult(sourceRows, databaseRows));

                processed += sourceRows.Count;
                progress?.Report(new ListQueryProgress(processed, total, batchNumber, batchCount));
            }

            var extra = pending;
            if (extra is null && !endOfDatabase)
                extra = await readDatabaseRow(cancellationToken);

            // Пустой список отправленных ключей заставляет общий валидатор
            // сообщить о чужом row_id без вывода самого значения.
            if (extra is not null)
                contract.ValidateKeys([], [extra.RowId], batchNumber + 1);

            return writer.Complete();
        }
        catch
        {
            writer.Dispose();
            throw;
        }
    }

    private static IEnumerable<IReadOnlyList<InputRow>> EnumerateBatches(
        IEnumerable<InputRow> rows, int batchSize)
    {
        var batch = new List<InputRow>(batchSize);
        foreach (var row in rows)
        {
            batch.Add(row);
            if (batch.Count < batchSize) continue;

            yield return batch;
            batch = new List<InputRow>(batchSize);
        }

        if (batch.Count > 0) yield return batch;
    }
}
