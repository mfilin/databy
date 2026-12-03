using Databy.Reports.Catalog;
using Databy.Reports.Input;
using Databy.Reports.Providers.Postgres;
using Databy.Reports.Providers.Shared;
using Npgsql;
using NpgsqlTypes;

namespace Databy.Reports.Services;

/// <summary>
/// Отчёт по списку значений: отправляет ключи пакетами в функцию PostgreSQL
/// и собирает итог (исходные колонки + колонки БД + статус).
/// </summary>
public sealed class ListReportQueryService : IListReportQueryService
{
    private const int PreviewLimit = PostgresReportQueryService.PreviewRowLimit;

    private readonly IApplicationSettings _settings;

    public ListReportQueryService(IApplicationSettings settings) => _settings = settings;

    public Task<ReportQueryResult> ExecuteAsync(ReportDefinition report,
        IReadOnlyDictionary<string, object?> parameters,
        InputStage input,
        IProgress<ListQueryProgress>? progress,
        CancellationToken cancellationToken) =>
        ExecuteAsync(report, null, parameters, input, progress, cancellationToken);

    internal async Task<ReportQueryResult> ExecuteAsync(ReportDefinition report, ConnectionSettings? sourceConnection,
        IReadOnlyDictionary<string, object?> parameters,
        InputStage input,
        IProgress<ListQueryProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(report.Routine.Kind, "function", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"Выполнение отчётов по списку с routine.kind '{report.Routine.Kind}' пока не поддерживается");

        var connectionSettings = sourceConnection ?? PostgresConnection.Resolve(_settings, report);

        var definition = report.Input ?? throw new InvalidOperationException(
            $"Отчёт {report.Code} не описывает список значений (секция input)");

        var writer = new ListResultWriter(PreviewLimit);
        var contract = new ListContractValidator(report.Routine.Name);
        var keyReader = new InputKeyReader(input, definition);
        var processed = 0L;
        long total;

        try
        {
            total = input.TotalRows;
            await using var connection = new NpgsqlConnection(connectionSettings.ConnectionString);
            await connection.OpenAsync(cancellationToken);
            var arguments = await RoutineCatalog.LoadArgumentsAsync(connection, report, cancellationToken);
            ValidateContract(report, definition, arguments);

            var sourceColumns = input.SourceColumns.ToArray();
            if (sourceColumns.Length == 0)
                throw new InvalidOperationException(
                    "Временный файл списка не содержит сведений о колонках источника. Загрузите список значений заново.");
            var batchNumber = 0;
            var batchCount = (int)Math.Ceiling(total / (double)definition.BatchSize);

            var batch = new List<InputRow>(definition.BatchSize);
            foreach (var row in input.ReadRows())
            {
                batch.Add(row);
                if (batch.Count < definition.BatchSize) continue;

                batchNumber++;
                await FlushBatchAsync(batch, batchNumber);
                batch.Clear();
            }

            if (batch.Count > 0)
            {
                batchNumber++;
                await FlushBatchAsync(batch, batchNumber);
            }

            if (!writer.SchemaKnown)
            {
                var empty = await QueryBatchAsync(
                    connection, report, definition, keyReader, contract, parameters, [], 1,
                    cancellationToken);
                contract.ValidateColumns(empty.Columns, empty.Types, 1);
                writer.Start(sourceColumns, empty.Columns, definition.StatusColumn);
            }

            if (total == 0)
            {
                progress?.Report(new ListQueryProgress(0, 0, 0, 0));
            }

            return writer.Complete();

            async Task FlushBatchAsync(List<InputRow> rows, int number)
            {
                var valid = rows.Where(row => row.Error is null).ToArray();
                var database = await QueryBatchAsync(
                    connection, report, definition, keyReader, contract, parameters, valid, number,
                    cancellationToken);
                contract.ValidateColumns(database.Columns, database.Types, number);
                if (!writer.SchemaKnown)
                {
                    writer.Start(sourceColumns, database.Columns, definition.StatusColumn);
                }

                contract.ValidateKeys(
                    valid.Select(row => row.RowId).ToArray(),
                    database.Rows.Select(row => row.RowId).ToArray(),
                    number);

                writer.WriteBatch(new BatchResult(rows.ToArray(), database.Rows));

                processed += rows.Count;
                progress?.Report(new ListQueryProgress(processed, total, number, batchCount));
            }
        }
        catch
        {
            writer.Dispose();
            throw;
        }
    }

    private static void ValidateContract(ReportDefinition report, InputDefinition definition,
        IReadOnlyList<RoutineArgument> arguments)
    {
        foreach (var parameter in report.Parameters)
            RoutineCatalog.RequireInput(report, arguments, parameter.Name, ScalarType(parameter.Type));

        RoutineCatalog.RequireInput(report, arguments, definition.RowIdParameter, "int4[]");

        foreach (var column in definition.Columns)
            RoutineCatalog.RequireInput(report, arguments, column.Name, ArrayType(column.Type));
    }

    private async Task<BatchRows> QueryBatchAsync(NpgsqlConnection connection, ReportDefinition report,
        InputDefinition definition, InputKeyReader keyReader, ListContractValidator contract,
        IReadOnlyDictionary<string, object?> parameters,
        IReadOnlyList<InputRow> rows, int batchNumber, CancellationToken cancellationToken)
    {
        var routineCommand = PostgresReportQueryService.BuildCommand(report, parameters);
        var arrays = BuildArrays(definition, keyReader, rows).ToArray();
        var names = new List<string>();
        foreach (var parameter in report.Parameters) names.Add($"{parameter.Name} => @{parameter.Name}");
        names.Add($"{definition.RowIdParameter} => @{definition.RowIdParameter}");
        foreach (var column in definition.Columns) names.Add($"{column.Name} => @{column.Name}");

        await using var command = new NpgsqlCommand(
            $"SELECT * FROM {report.Routine.Name}({string.Join(", ", names)})", connection)
        {
            CommandTimeout = report.Routine.TimeoutSec
        };
        foreach (var parameter in routineCommand.Parameters)
            command.Parameters.AddWithValue(parameter.Name, parameter.NpgsqlType, parameter.Value ?? DBNull.Value);
        foreach (var (name, type, value) in arrays)
            command.Parameters.AddWithValue(name, type, value);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var columns = new List<string>(Math.Max(0, reader.FieldCount - 1));
        var types = new List<Type>(Math.Max(0, reader.FieldCount - 1));
        var keyIndex = -1;
        for (var c = 0; c < reader.FieldCount; c++)
        {
            if (reader.GetName(c) == definition.ResultKey) keyIndex = c;
            else
            {
                columns.Add(reader.GetName(c));
                types.Add(reader.GetFieldType(c));
            }
        }
        if (keyIndex < 0)
            throw new InvalidOperationException(
                $"Функция {report.Routine.Name}: нет колонки результата '{definition.ResultKey}' в пакете {batchNumber}");
        contract.ValidateResultKey(true, reader.GetFieldType(keyIndex), batchNumber);

        var rowsOut = new List<BatchRow>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var key = contract.ReadRowId(
                reader.IsDBNull(keyIndex) ? null : reader.GetValue(keyIndex), batchNumber);
            var values = new string[columns.Count];
            for (var i = 0; i < columns.Count; i++)
            {
                var index = i < keyIndex ? i : i + 1;
                values[i] = StageValueFormatter.Format(reader.IsDBNull(index) ? null : reader.GetValue(index));
            }
            rowsOut.Add(new BatchRow(key, values));
        }

        return new BatchRows(columns.ToArray(), types.ToArray(), rowsOut);
    }

    private static IEnumerable<(string Name, NpgsqlDbType Type, object Value)> BuildArrays(
        InputDefinition definition, InputKeyReader keyReader, IReadOnlyList<InputRow> rows)
    {
        yield return (definition.RowIdParameter, NpgsqlDbType.Array | NpgsqlDbType.Integer,
            rows.Select(row => row.RowId).ToArray());

        foreach (var column in definition.Columns)
        {
            var type = column.Type.ToLowerInvariant();
            object value = type switch
            {
                "string" => rows.Select(row => keyReader.CellOrNull(row, column)).ToArray(),
                "int" => rows.Select(row => keyReader.Parse<int>(row, column)).ToArray(),
                "decimal" => rows.Select(row => keyReader.Parse<decimal>(row, column)).ToArray(),
                "date" => rows.Select(row => keyReader.Parse<DateOnly>(row, column)).ToArray(),
                "bool" => rows.Select(row => keyReader.Parse<bool>(row, column)).ToArray(),
                _ => throw new NotSupportedException($"Тип колонки '{column.Type}' не поддерживается")
            };
            yield return (column.Name, ArrayTypeOf(type), value);
        }
    }

    private static string[] ScalarType(string type) => type.ToLowerInvariant() switch
    {
        "string" => ["text", "varchar"],
        "int" => ["int4"],
        "decimal" => ["numeric"],
        "date" => ["date"],
        "bool" => ["bool"],
        _ => []
    };

    private static string[] ArrayType(string type) => type.ToLowerInvariant() switch
    {
        "string" => ["text[]", "varchar[]"],
        "int" => ["int4[]"],
        "decimal" => ["numeric[]"],
        "date" => ["date[]"],
        "bool" => ["bool[]"],
        _ => []
    };

    private static NpgsqlDbType ArrayTypeOf(string type) => type switch
    {
        "string" => NpgsqlDbType.Array | NpgsqlDbType.Text,
        "int" => NpgsqlDbType.Array | NpgsqlDbType.Integer,
        "decimal" => NpgsqlDbType.Array | NpgsqlDbType.Numeric,
        "date" => NpgsqlDbType.Array | NpgsqlDbType.Date,
        "bool" => NpgsqlDbType.Array | NpgsqlDbType.Boolean,
        _ => throw new NotSupportedException($"Тип колонки '{type}' не поддерживается")
    };

    private sealed record BatchRows(string[] Columns, Type[] Types, IReadOnlyList<BatchRow> Rows);
}
