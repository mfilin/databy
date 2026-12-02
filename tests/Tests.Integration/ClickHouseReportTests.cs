using System.Globalization;
using System.Text;
using Databy.Reports.Catalog;
using Databy.Reports.Export;
using Databy.Reports.Providers.ClickHouse;
using Databy.Reports.Services;

namespace Tests.Integration;

[Trait("Category", "T2")]
[Trait("Source", "ClickHouse")]
[Collection(ClickHouseCollection.Name)]
public sealed class ClickHouseReportTests(ClickHouseFixture fixture)
{
    private static readonly IReadOnlyDictionary<string, object?> NoParameters =
        new Dictionary<string, object?>();

    [Fact]
    public async Task ChT01_QueryReportReturnsTypedRowsAndStage()
    {
        var report = QueryReport(
            """
            SELECT region, sold_at, product, quantity, unit_price
            FROM reports.demo_sales
            WHERE sold_at BETWEEN {p_from:Date} AND {p_to:Date}
            ORDER BY sold_at
            """,
            Parameter("p_from", "date", "Date"),
            Parameter("p_to", "date", "Date"));

        using var result = await Execute(report, new Dictionary<string, object?>
        {
            ["p_from"] = new DateOnly(2026, 10, 1),
            ["p_to"] = new DateOnly(2026, 10, 3)
        });

        Assert.Equal(3, result.RowCount);
        Assert.Equal(3L, result.Preview.TotalRows);
        Assert.Equal(["region", "sold_at", "product", "quantity", "unit_price"],
            result.Preview.Table.Columns.Cast<System.Data.DataColumn>().Select(column => column.ColumnName));
        Assert.Equal(typeof(string), result.Preview.Table.Columns["region"]!.DataType);
        Assert.Equal(typeof(DateOnly), result.Preview.Table.Columns["sold_at"]!.DataType);
        Assert.Equal(typeof(uint), result.Preview.Table.Columns["quantity"]!.DataType);
        Assert.Equal(typeof(decimal), result.Preview.Table.Columns["unit_price"]!.DataType);

        var stage = ReadStage(result);
        Assert.Equal(4, stage.Count);
        Assert.Equal("2026-10-01", stage[1][1]);
        Assert.Equal("2", stage[1][3]);
        Assert.Equal("89990.00", stage[1][4]);
    }

    [Fact]
    public async Task ChT02_EmptyResultKeepsColumnSchema()
    {
        var report = QueryReport(
            "SELECT region, sold_at FROM reports.demo_sales WHERE 1 = 0");

        using var result = await Execute(report, NoParameters);

        Assert.Equal(0, result.RowCount);
        Assert.Equal(2, result.Preview.Table.Columns.Count);
        Assert.Empty(result.Preview.Table.Rows);
        var stage = ReadStage(result);
        Assert.Single(stage);
        Assert.Equal(["region", "sold_at"], stage[0]);
    }

    [Fact]
    public async Task ChT03_PreviewIsCappedButRowCountIsComplete()
    {
        var report = QueryReport("SELECT number AS n FROM numbers(5100)");

        using var result = await Execute(report, NoParameters);

        Assert.Equal(5100, result.RowCount);
        Assert.Equal(5100L, result.Preview.TotalRows);
        Assert.Equal(PostgresReportQueryService.PreviewRowLimit, result.Preview.Table.Rows.Count);
        Assert.Equal(typeof(ulong), result.Preview.Table.Columns["n"]!.DataType);
        Assert.Equal(5100, ReadStage(result).Count - 1);
    }

    [Fact]
    public async Task ChT04_ViewReportRunsWithTypedParameters()
    {
        var report = ViewReport(
            "reports.v_sales_by_period",
            Parameter("p_from", "date", "Date"),
            Parameter("p_to", "date", "Date"));

        using var result = await Execute(report, new Dictionary<string, object?>
        {
            ["p_from"] = new DateOnly(2026, 10, 1),
            ["p_to"] = new DateOnly(2026, 10, 5)
        });

        Assert.Equal(5, result.RowCount);
        Assert.Equal("Москва", result.Preview.Table.Rows[0]["region"]);
        Assert.Equal("Ноутбук Pro", result.Preview.Table.Rows[0]["product"]);
        Assert.Equal(typeof(decimal), result.Preview.Table.Columns["total"]!.DataType);
        Assert.Equal("2026-10-01", ReadStage(result)[1][1]);
    }

    [Fact]
    public async Task ChT05_ViewReportRequiresEveryPlaceholder()
    {
        var report = ViewReport(
            "reports.v_sales_by_period",
            Parameter("p_from", "date", "Date"));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Execute(report, new Dictionary<string, object?>
            {
                ["p_from"] = new DateOnly(2026, 10, 1)
            }));

        Assert.Contains("p_to", exception.Message);
    }

    [Fact]
    public async Task ChT06_MissingViewFailsWithClearMessage()
    {
        var report = ViewReport("reports.v_missing");

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Execute(report, NoParameters));

        Assert.Contains("отсутствует", exception.Message);
    }

    [Fact]
    public async Task ChT07_NullForNonNullableParameterNamesParameter()
    {
        var report = QueryReport(
            "SELECT {p_value:String} AS value",
            Parameter("p_value", "string", "String", required: false));

        var exception = await Assert.ThrowsAsync<ArgumentException>(
            () => Execute(report, new Dictionary<string, object?> { ["p_value"] = null }));

        Assert.Contains("p_value", exception.Message);
        Assert.Contains("NULL", exception.Message);
    }

    [Fact]
    public async Task ChT08_ServerErrorHidesSqlAndValues()
    {
        var report = QueryReport(
            "SELECT * FROM reports.table_that_does_not_exist WHERE 1 = 1");

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Execute(report, NoParameters));

        Assert.Contains("60", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("table_that_does_not_exist", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("SELECT", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ChT09_ServerTimeoutMapsToTimeoutException()
    {
        var report = QueryReport("SELECT sleep(3)");
        report.Routine.TimeoutSec = 1;

        var exception = await Assert.ThrowsAsync<TimeoutException>(
            () => Execute(report, NoParameters));

        Assert.Contains("159", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ChT10_CancellationKillsQueryAndRemovesStage()
    {
        var report = QueryReport("SELECT sleep(3) AS databy_cancel_probe");
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Execute(report, NoParameters, cancellation.Token));

        using var admin = fixture.CreateClient(fixture.AdminConnectionString);
        long running = -1;
        for (var attempt = 0; attempt < 30; attempt++)
        {
            running = Convert.ToInt64(
                await admin.ExecuteScalarAsync(
                    "SELECT count() FROM system.processes " +
                    "WHERE query = 'SELECT sleep(3) AS databy_cancel_probe'"),
                CultureInfo.InvariantCulture);
            if (running == 0) break;
            await Task.Delay(100);
        }

        Assert.True(running == 0, $"В system.processes осталось запросов: {running}");

        var leaked = TempStageTracker.NewResultFilesSince(fixture.StagedFilesAtStart)
            .Select(name => Path.Combine(Path.GetTempPath(), name))
            .Where(path => File.Exists(path))
            .Where(path => File.ReadAllText(path).Contains("databy_cancel_probe", StringComparison.Ordinal))
            .ToArray();
        Assert.Empty(leaked);
    }

    [Fact]
    public async Task ChT11_ReadOnlyOneProfileRunsWithoutSettings()
    {
        var report = QueryReport("SELECT count() AS total FROM reports.demo_sales");
        var connection = new ConnectionSettings(
            "ch", ConnectionTypes.ClickHouse, fixture.ReadOnlyOnceConnectionString);

        // На 26.8 драйвер 1.5.0 всё равно отправляет enable_http_compression,
        // который readonly = 1 запрещает (код 164). Продуктовый профиль — readonly = 2.
        if (fixture.Version.StartsWith("26.", StringComparison.Ordinal))
        {
            var denied = await Assert.ThrowsAsync<InvalidOperationException>(
                () => new ClickHouseProvider().ExecuteAsync(
                    report, connection, NoParameters, CancellationToken.None));
            Assert.Contains("164", denied.Message, StringComparison.Ordinal);
            return;
        }

        using var result = await new ClickHouseProvider().ExecuteAsync(
            report, connection, NoParameters, CancellationToken.None);

        Assert.Equal(1, result.RowCount);
        Assert.Equal(10UL, Assert.IsType<ulong>(result.Preview.Table.Rows[0]["total"]));
    }

    [Fact]
    public async Task ChT12_TypedFormattingMatchesClickHouseRules()
    {
        var report = QueryReport(
            """
            SELECT d, d32, dt, dt64, dt_msk, dt64_msk, dec_18, dec_38, f64, i128, u256,
                   nullable_text, lc, e, fixed, flag, uid, ip4, ip6, arr, m, tup
            FROM reports.type_samples
            WHERE id = 1
            """);

        using var result = await Execute(report, NoParameters);

        Assert.Equal(1, result.RowCount);
        var stage = ReadStage(result)[1];
        var columns = ReadStage(result)[0];
        string Value(string name) => stage[Array.IndexOf(columns, name)];

        Assert.Equal("2026-10-07", Value("d"));
        Assert.Equal("2026-10-07", Value("d32"));
        Assert.Equal("2026-10-07 12:34:56", Value("dt"));
        Assert.Equal("2026-10-07 12:34:56.789", Value("dt64"));
        Assert.Equal("2026-10-07 12:34:56", Value("dt_msk"));
        Assert.Equal("2026-10-07 12:34:56.789", Value("dt64_msk"));
        Assert.Equal("1234.50", Value("dec_18"));
        Assert.Equal("12345678901234567890.1234567890", Value("dec_38"));
        Assert.Equal("1.25", Value("f64"));
        Assert.Equal("-170141183460469231731687303715884105728", Value("i128"));
        Assert.Equal(
            "115792089237316195423570985008687907853269984665640564039457584007913129639935",
            Value("u256"));
        Assert.Equal(ReportExportNullMarker(), Value("nullable_text"));
        Assert.Equal("low", Value("lc"));
        Assert.Equal("beta", Value("e"));
        Assert.Equal("ab", Value("fixed"));
        Assert.Equal("True", Value("flag"));
        Assert.Equal("123e4567-e89b-12d3-a456-426614174000", Value("uid"));
        Assert.Equal("192.168.1.1", Value("ip4"));
        Assert.Equal("2001:db8::1", Value("ip6"));
        Assert.Equal("[1,2,3]", Value("arr"));
        Assert.Contains("\"a\":1", Value("m"), StringComparison.Ordinal);
        Assert.Contains("\"b\":2", Value("m"), StringComparison.Ordinal);
        Assert.Equal("[7,\"t\"]", Value("tup"));

        Assert.Equal(typeof(DateOnly), result.Preview.Table.Columns["d"]!.DataType);
        Assert.Equal(typeof(DateTime), result.Preview.Table.Columns["dt"]!.DataType);
        Assert.Equal(typeof(decimal), result.Preview.Table.Columns["dec_18"]!.DataType);
        Assert.Equal(typeof(string), result.Preview.Table.Columns["dec_38"]!.DataType);
        Assert.Equal(typeof(string), result.Preview.Table.Columns["i128"]!.DataType);
        Assert.Equal(typeof(string), result.Preview.Table.Columns["arr"]!.DataType);
        Assert.Equal(typeof(bool), result.Preview.Table.Columns["flag"]!.DataType);
        Assert.Equal(DBNull.Value, result.Preview.Table.Rows[0]["nullable_text"]);
    }

    [Fact]
    public async Task ChT13_IntegerTypesExportAsNumericXlsxAndCsv()
    {
        var report = QueryReport(
            """
            SELECT
                count() AS total,
                toUInt32(4294967295) AS u32,
                toUInt64(1234567890123) AS u64,
                toInt8(-128) AS i8
            FROM numbers(3)
            """);

        using var result = await Execute(report, NoParameters);

        Assert.Equal(1, result.RowCount);
        Assert.Equal(typeof(ulong), result.Preview.Table.Columns["total"]!.DataType);
        Assert.Equal(typeof(uint), result.Preview.Table.Columns["u32"]!.DataType);
        Assert.Equal(typeof(ulong), result.Preview.Table.Columns["u64"]!.DataType);
        Assert.Equal(typeof(sbyte), result.Preview.Table.Columns["i8"]!.DataType);

        var xlsxPath = Path.Combine(fixture.TempDirectory, "ch-integers.xlsx");
        var csvPath = Path.Combine(fixture.TempDirectory, "ch-integers.csv");
        new ReportExportWriter().Save(
            result.Stage.Path, result.Preview.Table, xlsxPath, "CH", null, result.RowCount);
        new ReportExportWriter().Save(
            result.Stage.Path, result.Preview.Table, csvPath, null, null, result.RowCount);

        using (var reader = ExcelDataReader.ExcelReaderFactory.CreateReader(File.OpenRead(xlsxPath)))
        {
            Assert.True(reader.Read());
            Assert.True(reader.Read());
            Assert.Equal(3d, reader.GetDouble(0));
            Assert.Equal(4294967295d, reader.GetDouble(1));
            Assert.Equal(1234567890123d, reader.GetDouble(2));
            Assert.Equal(-128d, reader.GetDouble(3));
            for (var column = 0; column < 4; column++)
            {
                Assert.Equal(typeof(double), reader.GetFieldType(column));
                Assert.Equal("0", reader.GetNumberFormatString(column));
            }
        }

        var csv = File.ReadAllLines(csvPath, Encoding.UTF8);
        Assert.Equal("total;u32;u64;i8", csv[0]);
        Assert.Equal("3;4294967295;1234567890123;-128", csv[1]);
    }

    private async Task<ReportQueryResult> Execute(ReportDefinition report,
        IReadOnlyDictionary<string, object?> parameters, CancellationToken cancellationToken = default)
    {
        var connection = new ConnectionSettings(
            "ch", ConnectionTypes.ClickHouse, fixture.ReadOnlyConnectionString);
        return await new ClickHouseProvider().ExecuteAsync(
            report, connection, parameters, cancellationToken);
    }

    private static ParameterDefinition Parameter(string name, string type, string dbType,
        bool required = true) => new()
        {
            Name = name,
            Type = type,
            DbType = dbType,
            Required = required
        };

    private static ReportDefinition QueryReport(string sql,
        params ParameterDefinition[] parameters) => new()
        {
            Code = "ch.query",
            Title = "ClickHouse query",
            Routine = new RoutineDefinition { Kind = "query", TimeoutSec = 30 },
            Parameters = [.. parameters],
            Script = new SqlScript("query.sql", "query.sql", sql, "hash")
        };

    private static ReportDefinition ViewReport(string name, params ParameterDefinition[] parameters) => new()
    {
        Code = "ch.view",
        Title = "ClickHouse view",
        Routine = new RoutineDefinition { Kind = "view", Name = name, TimeoutSec = 30 },
        Parameters = [.. parameters]
    };

    private static IReadOnlyList<string[]> ReadStage(ReportQueryResult result) =>
        File.ReadAllLines(result.Stage.Path)
            .Select(line => line.Split(';')
                .Select(value => value.Trim('"').Replace("\"\"", "\"", StringComparison.Ordinal))
                .ToArray())
            .ToArray();

    private static string ReportExportNullMarker() => Databy.Reports.Export.ReportExportWriter.NullMarker;
}
