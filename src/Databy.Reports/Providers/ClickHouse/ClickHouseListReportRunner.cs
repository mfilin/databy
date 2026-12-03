using ClickHouse.Driver;
using ClickHouse.Driver.ADO.Readers;
using Databy.Reports.Catalog;
using Databy.Reports.Input;
using Databy.Reports.Providers.Shared;
using Databy.Reports.Services;
using Serilog;

namespace Databy.Reports.Providers.ClickHouse;

/// <summary>
/// Отчёт по списку на ClickHouse. Ключи загружаются во временную таблицу
/// <c>input_keys</c> внутри одной HTTP-сессии, затем один раз выполняется SQL
/// отчёта и результат читается потоком, сливаясь с исходным списком порциями.
/// </summary>
internal static class ClickHouseListReportRunner
{
    private const string InputKeysTable = "input_keys";
    private const string RowIdColumn = "row_id";
    private const int PreviewLimit = PostgresReportQueryService.PreviewRowLimit;

    public static async Task<ReportQueryResult> ExecuteAsync(ReportDefinition report,
        ConnectionSettings connection, IReadOnlyDictionary<string, object?> parameters,
        InputStage input, IProgress<ListQueryProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(report.Routine.Kind, "query", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"Отчёты по списку ClickHouse поддерживают только routine.kind 'query', а не '{report.Routine.Kind}'");

        var definition = report.Input ?? throw new InvalidOperationException(
            $"Отчёт {report.Code} не описывает список значений (секция input)");
        if (definition.Columns.Count == 0)
            throw new InvalidOperationException($"Отчёт {report.Code}: в секции input нет ключевых колонок");

        var timeoutSec = Math.Max(1, report.Routine.TimeoutSec);
        using var session = await ClickHouseSession.OpenSessionAsync(connection, timeoutSec, cancellationToken);

        if (session.Profile.ReadOnly == 1)
            throw new InvalidOperationException(
                "Для отчётов по списку нужен пользователь ClickHouse с readonly = 2 и правом CREATE TEMPORARY TABLE");

        ClickHouseCommand command;
        try
        {
            command = await ClickHouseCommandBuilder.BuildAsync(
                session.Client, report, parameters, cancellationToken);
        }
        catch (ClickHouseServerException exception)
        {
            throw ClickHouseErrorMapper.Map(exception);
        }

        EnsureUsesInputKeys(command.Text, report.Code);
        EnsureOrderedByResultKey(command.Text, definition.ResultKey, report.Code);

        var keyColumns = BuildKeyColumns(definition);
        var keyReader = new InputKeyReader(input, definition);
        var contract = new ListContractValidator(report.Routine.Name);
        var createSql = BuildCreateTableSql(keyColumns);

        var activeQueryId = command.QueryId;
        var activeIsInsert = false;
        var created = false;
        var keysLoaded = false;
        try
        {
            var createId = ClickHouseQueryIds.New();
            activeQueryId = createId;
            await session.Client.ExecuteNonQueryAsync(
                createSql, null, session.CreateOptions(createId), cancellationToken);
            created = true;

            await LoadKeysAsync(session, input, definition, keyColumns, keyReader, progress,
                cancellationToken, queryId =>
                {
                    activeQueryId = queryId;
                    activeIsInsert = true;
                });
            keysLoaded = true;

            activeQueryId = command.QueryId;
            activeIsInsert = false;

            await using var reader = await session.Client.ExecuteReaderAsync(
                command.Text, command.Parameters,
                session.CreateOptions(command.QueryId, joinUseNulls: true), cancellationToken);

            var count = reader.FieldCount;
            var names = new string[count];
            var typeNames = new string[count];
            for (var column = 0; column < count; column++)
            {
                names[column] = reader.GetName(column);
                typeNames[column] = reader.GetDataTypeName(column);
            }

            var keyIndex = Array.FindIndex(names,
                name => string.Equals(name, definition.ResultKey, StringComparison.Ordinal));
            if (keyIndex < 0)
                throw new InvalidOperationException(
                    $"{Prefix(report)}: нет колонки результата '{definition.ResultKey}'");
            contract.ValidateResultKey(true, reader.GetFieldType(keyIndex), 1);

            var databaseColumns = new string[count - 1];
            var databaseIndexes = new int[count - 1];
            var target = 0;
            for (var column = 0; column < count; column++)
            {
                if (column == keyIndex) continue;
                databaseColumns[target] = names[column];
                databaseIndexes[target] = column;
                target++;
            }

            var formatter = new ClickHouseValueFormatter(session.Profile.TimeZone);
            ValueTask<BatchRow?> ReadRowAsync(CancellationToken token) =>
                ReadDatabaseRowAsync(reader, keyIndex, databaseIndexes, typeNames, formatter, contract, token);

            return await ListStreamMerger.MergeAsync(
                input, databaseColumns, ReadRowAsync, contract,
                definition.BatchSize, definition.StatusColumn, PreviewLimit, progress, cancellationToken);
        }
        catch (ClickHouseServerException exception) when (cancellationToken.IsCancellationRequested)
        {
            await session.KillAsync(activeQueryId, activeIsInsert);
            throw ClickHouseErrorMapper.Map(exception);
        }
        catch (ClickHouseServerException exception)
        {
            throw MapQueryError(exception, report, keysLoaded);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await session.KillAsync(activeQueryId, activeIsInsert);
            throw;
        }
        catch (OperationCanceledException exception)
        {
            await session.KillAsync(activeQueryId, activeIsInsert);
            throw new TimeoutException(
                $"Превышено время ожидания ответа ClickHouse (отчёт '{report.Code}')", exception);
        }
        finally
        {
            if (created) await DropInputKeysAsync(session);
        }
    }

    private static async Task LoadKeysAsync(ClickHouseSession session, InputStage input,
        InputDefinition definition, KeyColumns keyColumns, InputKeyReader keyReader,
        IProgress<ListQueryProgress>? progress, CancellationToken cancellationToken,
        Action<string> onQueryId)
    {
        var total = input.TotalRows;
        var batchCount = (int)Math.Ceiling(total / (double)definition.BatchSize);
        var inserted = 0L;
        var batch = new List<InputRow>(definition.BatchSize);

        foreach (var row in input.ReadRows())
        {
            batch.Add(row);
            if (batch.Count < definition.BatchSize) continue;

            inserted += await InsertBatchAsync(
                session, batch, definition, keyColumns, keyReader, cancellationToken, onQueryId);
            progress?.Report(new ListQueryProgress(inserted, total, 0, batchCount));
            batch.Clear();
        }

        if (batch.Count > 0)
        {
            inserted += await InsertBatchAsync(
                session, batch, definition, keyColumns, keyReader, cancellationToken, onQueryId);
            progress?.Report(new ListQueryProgress(inserted, total, 0, batchCount));
        }
        else if (total == 0)
        {
            progress?.Report(new ListQueryProgress(0, 0, 0, 0));
        }
    }

    private static async Task<long> InsertBatchAsync(ClickHouseSession session,
        IReadOnlyList<InputRow> sourceRows, InputDefinition definition, KeyColumns keyColumns,
        InputKeyReader keyReader, CancellationToken cancellationToken, Action<string> onQueryId)
    {
        var rows = new List<object[]>();
        foreach (var source in sourceRows)
        {
            if (source.Error is not null) continue;

            var values = new object[keyColumns.Names.Length];
            values[0] = (uint)source.RowId;
            for (var column = 0; column < definition.Columns.Count; column++)
                values[column + 1] = keyReader.Parse(source, definition.Columns[column]) ?? DBNull.Value;
            rows.Add(values);
        }

        if (rows.Count == 0) return 0;

        var queryId = ClickHouseQueryIds.New();
        onQueryId(queryId);
        return await session.Client.InsertBinaryAsync(
            InputKeysTable,
            keyColumns.Names,
            rows,
            session.CreateInsertOptions(keyColumns.ColumnTypes, definition.BatchSize, queryId),
            cancellationToken);
    }

    private static async ValueTask<BatchRow?> ReadDatabaseRowAsync(ClickHouseDataReader reader,
        int keyIndex, int[] databaseIndexes, string[] typeNames, ClickHouseValueFormatter formatter,
        ListContractValidator contract, CancellationToken cancellationToken)
    {
        if (!await reader.ReadAsync(cancellationToken)) return null;
        cancellationToken.ThrowIfCancellationRequested();

        var key = contract.ReadRowId(
            reader.IsDBNull(keyIndex) ? null : reader.GetValue(keyIndex), 1);
        var values = new string[databaseIndexes.Length];
        for (var i = 0; i < databaseIndexes.Length; i++)
        {
            var column = databaseIndexes[i];
            values[i] = reader.IsDBNull(column)
                ? ""
                : formatter.Format(typeNames[column], reader.GetValue(column));
        }

        return new BatchRow(key, values);
    }

    private static KeyColumns BuildKeyColumns(InputDefinition definition)
    {
        var names = new List<string>(definition.Columns.Count + 1) { RowIdColumn };
        var types = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [RowIdColumn] = "UInt32"
        };

        foreach (var column in definition.Columns)
        {
            var type = ClickHouseTypeRules.DefaultFor(column.Type);
            if (string.IsNullOrEmpty(type))
                throw new InvalidOperationException(
                    $"Тип ключевой колонки '{column.Name}' не поддерживается для ClickHouse");
            names.Add(column.Name);
            types[column.Name] = column.Required ? type : $"Nullable({type})";
        }

        return new KeyColumns([.. names], types);
    }

    private static string BuildCreateTableSql(KeyColumns keyColumns)
    {
        var columns = keyColumns.Names.Select(name =>
            $"`{name.Replace("`", "``", StringComparison.Ordinal)}` {keyColumns.ColumnTypes[name]}");
        return $"CREATE TEMPORARY TABLE {InputKeysTable} ({string.Join(", ", columns)})";
    }

    /// <summary>
    /// Отчёт по списку обязан ссылаться на временную таблицу <c>input_keys</c>.
    /// Проверка идёт по токенам: имя в строке или комментарии не считается.
    /// </summary>
    internal static void EnsureUsesInputKeys(string sql, string reportCode)
    {
        IReadOnlyList<SqlToken> tokens;
        try
        {
            tokens = SqlTokenizer.Tokenize(sql);
        }
        catch (SqlSyntaxException exception)
        {
            throw new InvalidOperationException(
                $"SQL-файл отчёта '{reportCode}' некорректен: {exception.Message}", exception);
        }

        foreach (var token in tokens)
        {
            if (token.Kind is SqlTokenKind.Word or SqlTokenKind.QuotedIdentifier
                && token.Text.Equals(InputKeysTable, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }

        throw new InvalidOperationException(
            $"SQL отчёта '{reportCode}' не использует таблицу input_keys");
    }

    /// <summary>
    /// Контракт списка требует, чтобы SQL заканчивался возрастающей сортировкой
    /// по ключу результата. Проверка статическая: без ORDER BY порядок строк
    /// ClickHouse не гарантирует, а по убыванию слияние по порциям невозможно.
    /// </summary>
    internal static void EnsureOrderedByResultKey(string sql, string resultKey, string reportCode)
    {
        IReadOnlyList<SqlToken> tokens;
        try
        {
            tokens = SqlTokenizer.Tokenize(sql);
        }
        catch (SqlSyntaxException exception)
        {
            throw new InvalidOperationException(
                $"SQL-файл отчёта '{reportCode}' некорректен: {exception.Message}", exception);
        }

        var depth = 0;
        var order = -1;
        for (var i = 0; i + 1 < tokens.Count; i++)
        {
            var token = tokens[i];
            if (token.Kind == SqlTokenKind.Punctuation)
            {
                if (token.Text == "(") depth++;
                else if (token.Text == ")") depth--;
                continue;
            }

            if (depth == 0
                && token.Kind == SqlTokenKind.Word
                && token.Text.Equals("ORDER", StringComparison.OrdinalIgnoreCase)
                && tokens[i + 1].Kind == SqlTokenKind.Word
                && tokens[i + 1].Text.Equals("BY", StringComparison.OrdinalIgnoreCase))
            {
                order = i;
            }
        }

        if (order < 0)
            throw new InvalidOperationException(
                $"SQL-файл отчёта '{reportCode}' по списку должен завершаться ORDER BY {resultKey}");

        // Первый ключ сортировки — цепочка идентификаторов (k.row_id или "row_id").
        // Дополнительные ключи после запятой допустимы: они не ломают слияние по порциям.
        var index = order + 2;
        var identifiers = new List<string>();
        while (index < tokens.Count)
        {
            var token = tokens[index];
            if (token.Kind == SqlTokenKind.Punctuation && token.Text is "," or ";")
                break;

            if (token.Kind == SqlTokenKind.Word
                && (token.Text.Equals("ASC", StringComparison.OrdinalIgnoreCase)
                    || token.Text.Equals("DESC", StringComparison.OrdinalIgnoreCase)
                    || token.Text.Equals("NULLS", StringComparison.OrdinalIgnoreCase)))
            {
                break;
            }

            if (token.Kind is SqlTokenKind.Word or SqlTokenKind.QuotedIdentifier)
            {
                identifiers.Add(token.Text);
                index++;
                continue;
            }

            if (token.Kind == SqlTokenKind.Punctuation && token.Text == ".")
            {
                index++;
                continue;
            }

            break;
        }

        var first = identifiers.Count > 0 ? identifiers[^1] : "";
        if (!first.Equals(resultKey, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"SQL-файл отчёта '{reportCode}' по списку должен быть отсортирован по возрастанию {resultKey}");

        if (index < tokens.Count
            && tokens[index].Kind == SqlTokenKind.Word
            && tokens[index].Text.Equals("DESC", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"SQL-файл отчёта '{reportCode}' по списку не должен сортировать {resultKey} по убыванию");
        }

        if (index < tokens.Count
            && tokens[index].Kind == SqlTokenKind.Word
            && tokens[index].Text.Equals("ASC", StringComparison.OrdinalIgnoreCase))
        {
            index++;
        }

        if (index + 1 < tokens.Count
            && tokens[index].Kind == SqlTokenKind.Word
            && tokens[index].Text.Equals("NULLS", StringComparison.OrdinalIgnoreCase)
            && tokens[index + 1].Kind == SqlTokenKind.Word
            && (tokens[index + 1].Text.Equals("FIRST", StringComparison.OrdinalIgnoreCase)
                || tokens[index + 1].Text.Equals("LAST", StringComparison.OrdinalIgnoreCase)))
        {
            index += 2;
        }

        // Выражение вроде row_id + 1 формально содержит row_id, но порядок не гарантирует.
        if (index < tokens.Count
            && !(tokens[index].Kind == SqlTokenKind.Punctuation
                 && tokens[index].Text is "," or ";"))
        {
            throw new InvalidOperationException(
                $"SQL-файл отчёта '{reportCode}' по списку должен быть отсортирован по возрастанию {resultKey}");
        }
    }

    private static async Task DropInputKeysAsync(ClickHouseSession session)
    {
        try
        {
            await session.Client.ExecuteNonQueryAsync(
                $"DROP TEMPORARY TABLE IF EXISTS {InputKeysTable}",
                null,
                session.CreateOptions(ClickHouseQueryIds.New()),
                CancellationToken.None);
        }
        catch (Exception exception)
        {
            Log.Warning("ClickHouse: DROP TEMPORARY TABLE {Table} не выполнен ({ErrorType})",
                InputKeysTable, exception.GetType().Name);
        }
    }

    private static Exception MapQueryError(ClickHouseServerException exception,
        ReportDefinition report, bool keysLoaded)
    {
        if (!keysLoaded || exception.ErrorCode != 60)
            return ClickHouseErrorMapper.Map(exception);

        // Код 60 после успешной загрузки ключей означает, что сервер закрыл сессию
        // и временная таблица input_keys исчезла. Значения строк не логируем.
        Log.Warning("ClickHouse error {Code}", exception.ErrorCode);
        return new InvalidOperationException(
            $"Сессия ClickHouse закрылась до выполнения запроса отчёта '{report.Code}' (код 60): " +
            "временная таблица input_keys недоступна. Увеличьте timeout_sec отчёта " +
            "или max_session_timeout пользователя ClickHouse.", exception);
    }

    private static string Prefix(ReportDefinition report) =>
        string.IsNullOrWhiteSpace(report.Routine.Name)
            ? $"Отчёт {report.Code}"
            : $"Отчёт {report.Code} ({report.Routine.Name})";

    private sealed record KeyColumns(string[] Names, IReadOnlyDictionary<string, string> ColumnTypes);
}
