using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using ClickHouse.Driver;
using Databy.Reports.Catalog;
using Databy.Reports.Input;
using Databy.Reports.Providers.ClickHouse;
using Databy.Reports.Services;
using Xunit;

namespace Tests.Integration;

[Trait("Category", "T2")]
[Trait("Source", "ClickHouse")]
[Collection(ClickHouseCollection.Name)]
public sealed class ClickHouseListReportTests(ClickHouseFixture fixture)
{
    private const string ScenarioASql = """
        SELECT
            k.row_id AS row_id,
            o.inn AS inn,
            o.name AS name,
            o.status AS status
        FROM input_keys AS k
        INNER JOIN (
            SELECT
                inn,
                argMax(name, valid_from) AS name,
                argMax(status, valid_from) AS status,
                argMax(valid_to, valid_from) AS valid_to
            FROM demo.orgs
            WHERE valid_from <= {p_asof:Date}
            GROUP BY inn
        ) AS o
            ON k.p_inn = o.inn
        WHERE o.valid_to > {p_asof:Date}
        ORDER BY k.row_id
        """;

    private const string ScenarioBSql = """
        SELECT
            k.row_id AS row_id,
            o.inn AS inn,
            o.name AS name,
            o.status AS status
        FROM input_keys AS k
        ASOF INNER JOIN demo.orgs AS o
            ON k.p_inn = o.inn AND k.p_dt >= o.valid_from
        WHERE o.valid_to > k.p_dt
        ORDER BY k.row_id
        """;

    [Fact]
    public async Task ChL01_ScenarioACommonDateAndNotFound()
    {
        var report = ScenarioA();
        using var input = InputText(
            "ИНН\n7707083893\n500100732259\n7736050003\n5047000001\n9999999999\n",
            [Column("p_inn", "string")], Map("p_inn"), hasHeader: true, InputDelimiter.None);

        using var result = await Execute(report, Parameters("2025-06-01"), input.Stage);
        var rows = ReadResult(result);

        Assert.Equal(5, result.RowCount);
        Assert.Equal(["Найдено", "Найдено", "Найдено", "Не найдено", "Не найдено"],
            rows.Select(row => row[^1]));
        Assert.Equal("ООО \"Ромашка\"", rows[0][2]);
        Assert.Equal("liquidating", rows[2][3]);
    }

    [Fact]
    public async Task ChL02_ScenarioBPerRowDate()
    {
        var report = ScenarioB();
        using var input = InputText(
            "ИНН\tДата\n" +
            "7707083893\t01.06.2025\n" +
            "500100732259\t01.06.2025\n" +
            "7736050003\t01.06.2020\n" +
            "5047000001\t01.06.2025\n" +
            "9999999999\t01.06.2025\n",
            [Column("p_inn", "string"), Column("p_dt", "date")], Map("p_inn", "p_dt"),
            hasHeader: true, InputDelimiter.Tab);

        using var result = await Execute(report, Parameters(), input.Stage);
        var rows = ReadResult(result);

        Assert.Equal(5, result.RowCount);
        Assert.Equal(["Найдено", "Найдено", "Найдено", "Не найдено", "Не найдено"],
            rows.Select(row => row[^1]));
        // На 2020 год у ИНН 7736050003 действует первая версия, а не liquidating.
        Assert.Equal("active", rows[2][4]);
    }

    [Fact]
    public async Task ChL03_OneToManyRepeatsSourceRow()
    {
        var report = ListReport(
            """
            SELECT k.row_id AS row_id, toString(n.number) AS variant
            FROM input_keys AS k
            CROSS JOIN numbers(2) AS n
            ORDER BY k.row_id
            """,
            ListInput([Column("p_inn", "string")]));
        using var input = InputText("ИНН\n7707083893\n", [Column("p_inn", "string")],
            Map("p_inn"), hasHeader: true, InputDelimiter.None);

        using var result = await Execute(report, Parameters(), input.Stage);
        var rows = ReadResult(result);

        Assert.Equal(2, result.RowCount);
        Assert.All(rows, row => Assert.Equal("7707083893", row[0]));
        Assert.Equal("Найдено", rows[0][^1]);
        Assert.Equal("Найдено", rows[1][^1]);
        Assert.Equal(["0", "1"], rows.Select(row => row[1]).OrderBy(value => value, StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public async Task ChL04_InvalidRowsStayBetweenValidRows()
    {
        var report = ScenarioB();
        using var input = InputText(
            "ИНН\tДата\n7707083893\t01.06.2025\n500100732259\tnot-a-date\n7736050003\t01.06.2020\n",
            [Column("p_inn", "string"), Column("p_dt", "date")], Map("p_inn", "p_dt"),
            hasHeader: true, InputDelimiter.Tab);

        using var result = await Execute(report, Parameters(), input.Stage);
        var rows = ReadResult(result);

        Assert.Equal(3, result.RowCount);
        Assert.Equal("Найдено", rows[0][^1]);
        Assert.StartsWith("Ошибка во входных данных", rows[1][^1]);
        Assert.Equal("Найдено", rows[2][^1]);
        Assert.Equal("", rows[1][3]);
    }

    [Fact]
    public async Task ChL05_NoValidRowsStillGetsSchema()
    {
        var report = ScenarioB();
        using var input = InputText(
            "ИНН\tДата\n7707083893\tnot-a-date\n500100732259\talso-bad\n",
            [Column("p_inn", "string"), Column("p_dt", "date")], Map("p_inn", "p_dt"),
            hasHeader: true, InputDelimiter.Tab);

        using var result = await Execute(report, Parameters(), input.Stage);
        var rows = ReadResult(result);

        Assert.Equal(2, rows.Count);
        Assert.All(rows, row => Assert.StartsWith("Ошибка во входных данных", row[^1]));
        Assert.Equal(["ИНН", "Дата", "inn", "name", "status", "Статус поиска"],
            result.Preview.Table.Columns.Cast<DataColumn>().Select(column => column.ColumnName));
    }

    [Fact]
    public async Task ChL06_ExtraFirstColumnAndNonIdentityMapping()
    {
        var report = ScenarioA();
        using var input = InputText(
            "Комментарий\tИНН\nстрока\t7707083893\nдругая\t500100732259\n",
            [Column("p_inn", "string")], MapWith("p_inn", 1), hasHeader: true, InputDelimiter.Tab);

        using var result = await Execute(report, Parameters("2025-06-01"), input.Stage);
        var rows = ReadResult(result);

        Assert.Equal(["Комментарий", "ИНН", "inn", "name", "status", "Статус поиска"],
            result.Preview.Table.Columns.Cast<DataColumn>().Select(column => column.ColumnName));
        Assert.Equal("строка", rows[0][0]);
        Assert.Equal("7707083893", rows[0][1]);
        Assert.Equal("7707083893", rows[0][2]);
        Assert.Equal("Найдено", rows[0][^1]);
        Assert.Equal("Найдено", rows[1][^1]);
    }

    [Fact]
    public async Task ChL07_MissingOrderByIsRejectedWithoutValues()
    {
        var report = ListReport(
            """
            SELECT k.row_id AS row_id, o.name AS name
            FROM input_keys AS k
            ASOF INNER JOIN demo.orgs AS o
                ON k.p_inn = o.inn AND k.p_dt >= o.valid_from
            """,
            ListInput([Column("p_inn", "string"), Column("p_dt", "date")]));
        using var input = InputText("ИНН\tДата\n7707083893\t01.06.2025\n",
            [Column("p_inn", "string"), Column("p_dt", "date")], Map("p_inn", "p_dt"),
            hasHeader: true, InputDelimiter.Tab);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Execute(report, Parameters(), input.Stage));

        Assert.Contains("ORDER BY row_id", exception.Message);
        Assert.DoesNotContain("7707083893", exception.Message);
    }

    [Fact]
    public async Task ChL08_DescendingOrderIsRejectedWithoutValues()
    {
        var report = ListReport(
            """
            SELECT k.row_id AS row_id, o.name AS name
            FROM input_keys AS k
            ASOF INNER JOIN demo.orgs AS o
                ON k.p_inn = o.inn AND k.p_dt >= o.valid_from
            ORDER BY k.row_id DESC
            """,
            ListInput([Column("p_inn", "string"), Column("p_dt", "date")]));
        using var input = InputText("ИНН\tДата\n7707083893\t01.06.2025\n",
            [Column("p_inn", "string"), Column("p_dt", "date")], Map("p_inn", "p_dt"),
            hasHeader: true, InputDelimiter.Tab);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Execute(report, Parameters(), input.Stage));

        Assert.Contains("по убыванию", exception.Message);
        Assert.DoesNotContain("7707083893", exception.Message);
    }

    [Fact]
    public async Task ChL09_ForeignRowIdIsRejectedWithoutValue()
    {
        var report = ListReport(
            """
            SELECT k.row_id + 1000 AS row_id, o.name AS name
            FROM input_keys AS k
            ASOF INNER JOIN demo.orgs AS o
                ON k.p_inn = o.inn AND k.p_dt >= o.valid_from
            ORDER BY row_id
            """,
            ListInput([Column("p_inn", "string"), Column("p_dt", "date")]));
        using var input = InputText("ИНН\tДата\n7707083893\t01.06.2025\n",
            [Column("p_inn", "string"), Column("p_dt", "date")], Map("p_inn", "p_dt"),
            hasHeader: true, InputDelimiter.Tab);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Execute(report, Parameters(), input.Stage));

        Assert.Contains("чужой row_id", exception.Message);
        Assert.DoesNotContain("1001", exception.Message);
        Assert.DoesNotContain("Ромашка", exception.Message);
    }

    [Fact]
    public async Task ChL10_CancellationDuringInsertRemovesResultStage()
    {
        var report = ScenarioA();
        report.Input!.BatchSize = 1000;
        using var input = InputText(
            "ИНН\n" + string.Join('\n', Enumerable.Range(0, 50_000)
                .Select(index => index % 10 == 0 ? "7707083893" : "missing" + index)) + "\n",
            [Column("p_inn", "string")], Map("p_inn"), hasHeader: true, InputDelimiter.None);
        using var cancellation = new CancellationTokenSource();
        var progress = new InlineProgress<ListQueryProgress>(value =>
        {
            if (value.BatchNumber == 0) cancellation.Cancel();
        });
        var before = TempStageTracker.Snapshot();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Execute(report, Parameters("2025-06-01"), input.Stage, progress, cancellation.Token));

        Assert.Empty(TempStageTracker.NewResultFilesSince(before));
    }

    [Fact]
    public async Task ChL11_CancellationDuringQueryKillsProcess()
    {
        var report = ListReport(
            """
            SELECT k.row_id AS row_id, sleepEachRow(3) AS databy_list_cancel_probe
            FROM input_keys AS k
            ORDER BY k.row_id
            """,
            ListInput([Column("p_inn", "string")]));
        using var input = InputText("ИНН\n7707083893\n", [Column("p_inn", "string")],
            Map("p_inn"), hasHeader: true, InputDelimiter.None);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Execute(report, Parameters(), input.Stage, cancellationToken: cancellation.Token));

        using var admin = fixture.CreateClient(fixture.AdminConnectionString);
        long running = -1;
        for (var attempt = 0; attempt < 30; attempt++)
        {
            running = Convert.ToInt64(
                await admin.ExecuteScalarAsync(
                    "SELECT count() FROM system.processes " +
                    "WHERE query LIKE '%databy_list_cancel_probe%' AND query_id != queryID()"),
                CultureInfo.InvariantCulture);
            if (running == 0) break;
            await Task.Delay(100);
        }

        Assert.True(running == 0, $"В system.processes осталось запросов: {running}");
    }

    [Fact]
    public async Task ChL12_HundredThousandRowsAreMerged()
    {
        var report = ScenarioA();
        report.Input!.BatchSize = 10_000;
        var text = new StringBuilder("ИНН\n");
        for (var index = 0; index < 100_000; index++)
            text.Append(index % 10 == 0 ? "7707083893" : "missing" + index).Append('\n');
        using var input = InputText(text.ToString(), [Column("p_inn", "string")],
            Map("p_inn"), hasHeader: true, InputDelimiter.None);
        var progress = new List<ListQueryProgress>();
        var stopwatch = Stopwatch.StartNew();

        using var result = await Execute(report, Parameters("2025-06-01"), input.Stage,
            new InlineProgress<ListQueryProgress>(progress.Add));

        stopwatch.Stop();
        Assert.Equal(100_000, result.RowCount);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromMinutes(3),
            $"Обработка 100 000 строк заняла {stopwatch.Elapsed}");
        Assert.Equal(100_000, progress[^1].ProcessedRows);
        Assert.True(progress[^1].IsFinal);
        var rows = ReadResult(result);
        Assert.Equal(10_000, rows.Count(row => row[^1] == "Найдено"));
        Assert.Equal(90_000, rows.Count(row => row[^1] == "Не найдено"));
    }

    [Fact]
    public async Task ChL13_TemporaryTableIsNotVisibleFromNewSession()
    {
        var report = ScenarioA();
        using var input = InputText("ИНН\n7707083893\n", [Column("p_inn", "string")],
            Map("p_inn"), hasHeader: true, InputDelimiter.None);
        using var result = await Execute(report, Parameters("2025-06-01"), input.Stage);

        using var client = fixture.CreateClient(fixture.ReadOnlyConnectionString);
        var exception = await Assert.ThrowsAsync<ClickHouseServerException>(
            () => client.ExecuteScalarAsync("SELECT count() FROM input_keys"));

        Assert.Equal(60, exception.ErrorCode);
    }

    [Fact]
    public async Task ChL14_ExamplesLoadAndRunBothScenarios()
    {
        var directory = Path.Combine(fixture.TempDirectory, "ch-examples-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var source = Path.Combine(AppContext.BaseDirectory, "clickhouse-examples");
        foreach (var file in Directory.EnumerateFiles(source))
            File.Copy(file, Path.Combine(directory, Path.GetFileName(file)), true);

        var catalog = new ReportCatalogLoader().Load(directory);
        Assert.Empty(catalog.Errors);
        Assert.Equal(["ch.orgs_by_inn", "ch.orgs_by_inn_date", "ch.sales_by_cities"],
            catalog.Reports.Select(report => report.Code).Order(StringComparer.Ordinal));

        var common = catalog.Reports.Single(report => report.Code == "ch.orgs_by_inn");
        using (var input = InputText(
                   "ИНН\n7707083893\n500100732259\n7736050003\n5047000001\n9999999999\n",
                   [Column("p_inn", "string")], Map("p_inn"), hasHeader: true, InputDelimiter.None))
        using (var result = await Execute(common, Parameters("2025-06-01"), input.Stage))
        {
            var rows = ReadResult(result);
            Assert.Equal(5, rows.Count);
            Assert.Equal(3, rows.Count(row => row[^1] == "Найдено"));
        }

        var perRow = catalog.Reports.Single(report => report.Code == "ch.orgs_by_inn_date");
        using (var input = InputText(
                   "ИНН\tДата\n7707083893\t01.06.2025\n7736050003\t01.06.2020\n5047000001\t01.06.2025\n",
                   [Column("p_inn", "string"), Column("p_dt", "date")], Map("p_inn", "p_dt"),
                   hasHeader: true, InputDelimiter.Tab))
        using (var result = await Execute(perRow, Parameters(), input.Stage))
        {
            var rows = ReadResult(result);
            Assert.Equal(3, rows.Count);
            Assert.Equal(2, rows.Count(row => row[^1] == "Найдено"));
            Assert.Equal("active", rows[1][4]);
        }
    }

    [Fact]
    public async Task ChL15_ReadonlyOneProfileIsRejected()
    {
        var report = ScenarioA();
        using var input = InputText("ИНН\n7707083893\n", [Column("p_inn", "string")],
            Map("p_inn"), hasHeader: true, InputDelimiter.None);
        var connection = new ConnectionSettings(
            "ch", ConnectionTypes.ClickHouse, fixture.ReadOnlyOnceConnectionString);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => new ClickHouseProvider().ExecuteListAsync(
                report, connection, Parameters("2025-06-01"), input.Stage, null, default));

        Assert.Contains("readonly = 2", exception.Message);
        Assert.Contains("CREATE TEMPORARY TABLE", exception.Message);
    }

    [Fact]
    public async Task ChL16_UnknownTableAfterKeyLoadIsReportedAsClosedSession()
    {
        var report = ListReport(
            """
            SELECT k.row_id AS row_id, m.name AS name
            FROM input_keys AS k
            INNER JOIN demo.missing_orgs AS m ON m.inn = k.p_inn
            ORDER BY k.row_id
            """,
            ListInput([Column("p_inn", "string")]));
        using var input = InputText("ИНН\n7707083893\n", [Column("p_inn", "string")],
            Map("p_inn"), hasHeader: true, InputDelimiter.None);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Execute(report, Parameters(), input.Stage));

        Assert.Contains("Сессия ClickHouse", exception.Message);
        Assert.Contains("timeout_sec", exception.Message);
        Assert.Contains("max_session_timeout", exception.Message);
        Assert.DoesNotContain("7707083893", exception.Message);
    }

    [Fact]
    public async Task ChL17_ServerSessionTimeoutLimitIsReported()
    {
        var report = ScenarioA();
        report.Routine.TimeoutSec = 3600;
        using var input = InputText("ИНН\n7707083893\n", [Column("p_inn", "string")],
            Map("p_inn"), hasHeader: true, InputDelimiter.None);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Execute(report, Parameters("2025-06-01"), input.Stage));

        Assert.Contains("max_session_timeout", exception.Message);
        Assert.Contains("timeout_sec", exception.Message);
        Assert.DoesNotContain("7707083893", exception.Message);
    }

    private async Task<ReportQueryResult> Execute(ReportDefinition report,
        IReadOnlyDictionary<string, object?> parameters, InputStage input,
        IProgress<ListQueryProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var connection = new ConnectionSettings(
            "ch", ConnectionTypes.ClickHouse, fixture.ReadOnlyConnectionString);
        return await new ClickHouseProvider().ExecuteListAsync(
            report, connection, parameters, input, progress, cancellationToken);
    }

    private static ReportDefinition ScenarioA() => ListReport(ScenarioASql,
        ListInput([Column("p_inn", "string")]),
        new ParameterDefinition
        {
            Name = "p_asof",
            Type = "date",
            DbType = "Date",
            Label = "Дата",
            Required = true
        });

    private static ReportDefinition ScenarioB() => ListReport(ScenarioBSql,
        ListInput([Column("p_inn", "string"), Column("p_dt", "date")]));

    private static ReportDefinition ListReport(string sql, InputDefinition input,
        params ParameterDefinition[] parameters) => new()
        {
            Code = "ch.list",
            Title = "ClickHouse list",
            Routine = new RoutineDefinition { Kind = "query", TimeoutSec = 60 },
            Parameters = [.. parameters],
            Input = input,
            Script = new SqlScript("list.sql", "list.sql", sql, "hash")
        };

    private static InputDefinition ListInput(params InputColumnDefinition[] columns) => new()
    {
        Label = "Список",
        MaxRows = InputDefinition.MaximumRows,
        BatchSize = 1000,
        RowIdParameter = "p_row_id",
        ResultKey = "row_id",
        StatusColumn = "Статус поиска",
        Columns = [.. columns]
    };

    private static InputColumnDefinition Column(string name, string type) => new()
    {
        Name = name,
        Type = type,
        Label = name,
        Required = true
    };

    private static Dictionary<string, int> Map(params string[] names) =>
        names.Select((name, index) => (name, index)).ToDictionary(item => item.name, item => item.index);

    private static Dictionary<string, int> MapWith(string name, int index) =>
        new(StringComparer.Ordinal) { [name] = index };

    private static IReadOnlyDictionary<string, object?> Parameters(string? asof = null) =>
        asof is null
            ? new Dictionary<string, object?>()
            : new Dictionary<string, object?>
            {
                ["p_asof"] = DateOnly.ParseExact(asof, "yyyy-MM-dd", CultureInfo.InvariantCulture)
            };

    private static InputScope InputText(string text, List<InputColumnDefinition> columns,
        Dictionary<string, int> mapping, bool hasHeader, InputDelimiter delimiter)
    {
        var parse = new ListInputParser().ParseText(text, new InputParseOptions
        {
            Delimiter = delimiter,
            HasHeader = hasHeader,
            Columns = columns,
            ColumnMapping = mapping,
            MaxRows = InputDefinition.MaximumRows
        });
        return new InputScope(parse);
    }

    private static List<string[]> ReadResult(ReportQueryResult result) =>
        File.ReadAllLines(result.Stage.Path, Encoding.UTF8)
            .Where(line => line.Length > 0)
            .Skip(1)
            .Select(SplitRecord)
            .ToList();

    private static string[] SplitRecord(string line)
    {
        var fields = new List<string>();
        var builder = new StringBuilder();
        var inQuotes = false;
        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];
            if (inQuotes)
            {
                if (ch == '"')
                {
                    if (i + 1 < line.Length && line[i + 1] == '"') { builder.Append('"'); i++; }
                    else inQuotes = false;
                }
                else builder.Append(ch);
                continue;
            }
            if (ch == '"') { inQuotes = true; continue; }
            if (ch == ';') { fields.Add(builder.ToString()); builder.Clear(); continue; }
            builder.Append(ch);
        }
        fields.Add(builder.ToString());
        return fields.ToArray();
    }

    private sealed class InputScope(InputParseResult result) : IDisposable
    {
        public InputStage Stage { get; } = result.Stage;

        public void Dispose() => result.Dispose();
    }

    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
