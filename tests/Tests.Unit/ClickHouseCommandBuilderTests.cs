using ClickHouse.Driver;
using ClickHouse.Driver.ADO.Parameters;
using Databy.Reports.Catalog;
using Databy.Reports.Providers.ClickHouse;
using Databy.Reports.Services;

namespace Tests.Unit;

[Trait("Category", "T1")]
public sealed class ClickHouseCommandBuilderTests
{
    private static readonly IReadOnlyDictionary<string, object?> Empty =
        new Dictionary<string, object?>();

    [Fact]
    public async Task Ch14_QueryUsesSqlPlaceholdersAndUniqueQueryId()
    {
        using var client = CreateClient();
        var report = QueryReport(
            "SELECT * FROM reports.demo_sales WHERE sold_at >= {p_from:Date}",
            new ParameterDefinition { Name = "p_from", Type = "date", DbType = "Date", Required = true });

        var first = await Build(client, report,
            new Dictionary<string, object?> { ["p_from"] = new DateOnly(2026, 10, 1) });
        var second = await Build(client, report,
            new Dictionary<string, object?> { ["p_from"] = new DateOnly(2026, 10, 1) });

        Assert.Equal(report.Script!.Text, first.Text);
        Assert.Single(first.Parameters);
        var parameter = Assert.IsType<ClickHouseDbParameter>(first.Parameters[0]);
        Assert.Equal("p_from", parameter.ParameterName);
        Assert.Equal(new DateOnly(2026, 10, 1), parameter.Value);
        Assert.StartsWith("databy-", first.QueryId, StringComparison.Ordinal);
        Assert.NotEqual(first.QueryId, second.QueryId);
    }

    [Fact]
    public async Task Ch15_QueryWithoutDeclaredParametersRunsWithoutParameters()
    {
        using var client = CreateClient();
        var report = QueryReport("SELECT count() AS total FROM reports.demo_sales");

        var command = await Build(client, report, Empty);

        Assert.Equal(0, command.Parameters.Count);
        Assert.Contains("count()", command.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Ch16_MissingRequiredValueReportsParameterName()
    {
        using var client = CreateClient();
        var report = QueryReport(
            "SELECT {p_text:String} AS value",
            new ParameterDefinition { Name = "p_text", Type = "string", Required = true });

        var exception = await Assert.ThrowsAsync<ArgumentException>(
            () => Build(client, report, Empty));

        Assert.Contains("p_text", exception.Message);
    }

    [Fact]
    public async Task Ch17_NullForNonNullableParameterReportsParameterName()
    {
        using var client = CreateClient();
        var report = QueryReport(
            "SELECT {p_text:String} AS value",
            new ParameterDefinition { Name = "p_text", Type = "string" });

        var exception = await Assert.ThrowsAsync<ArgumentException>(
            () => Build(client, report, new Dictionary<string, object?> { ["p_text"] = null }));

        Assert.Contains("p_text", exception.Message);
        Assert.Contains("NULL", exception.Message);
    }

    [Fact]
    public async Task Ch18_NullForNullableParameterIsAllowed()
    {
        using var client = CreateClient();
        var report = QueryReport(
            "SELECT {p_text:Nullable(String)} AS value",
            new ParameterDefinition { Name = "p_text", Type = "string" });

        var command = await Build(client, report,
            new Dictionary<string, object?> { ["p_text"] = null });

        var parameter = Assert.IsType<ClickHouseDbParameter>(command.Parameters[0]);
        Assert.Equal(DBNull.Value, parameter.Value);
    }

    [Fact]
    public async Task Ch19_PlaceholderMustBeDeclaredAndMatchDbType()
    {
        using var client = CreateClient();
        var extra = QueryReport(
            "SELECT {p_other:Int32} + {p_extra:Int32} AS value",
            new ParameterDefinition { Name = "p_other", Type = "int", DbType = "Int32" });
        var mismatch = QueryReport(
            "SELECT {p_from:Date32} AS value",
            new ParameterDefinition { Name = "p_from", Type = "date", DbType = "Date" });

        var extraError = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Build(client, extra, new Dictionary<string, object?> { ["p_other"] = 1 }));
        var mismatchError = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Build(client, mismatch,
                new Dictionary<string, object?> { ["p_from"] = new DateOnly(2026, 10, 1) }));

        Assert.Contains("p_extra", extraError.Message);
        Assert.Contains("p_from", mismatchError.Message);
    }

    [Fact]
    public async Task Ch20_FunctionKindIsRejectedWithHumanMessage()
    {
        using var client = CreateClient();
        var report = QueryReport("SELECT 1");
        report.Routine.Kind = "function";
        report.Routine.Name = "reports.fn";

        var exception = await Assert.ThrowsAsync<NotSupportedException>(
            () => Build(client, report, Empty));

        Assert.Contains("не поддерживается для ClickHouse", exception.Message);
        Assert.Contains("query", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("view", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Ch21_InvalidViewNameIsRejectedBeforeServerCall()
    {
        using var client = CreateClient();
        var report = QueryReport("SELECT 1");
        report.Routine.Kind = "view";
        report.Routine.Name = "not-a-view";

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Build(client, report, Empty));

        Assert.Contains("database.view", exception.Message);
    }

    [Fact]
    public async Task Ch22_ProviderTypeAndListReportRejectsNonQueryKind()
    {
        var provider = new ClickHouseProvider();
        var report = QueryReport("SELECT 1");
        report.Routine.Kind = "function";
        var connection = new ConnectionSettings("ch", ConnectionTypes.ClickHouse,
            "Host=localhost;Port=8123;Protocol=http;Database=default;Username=test;Password=test");

        Assert.Equal(ConnectionTypes.ClickHouse, provider.Type);
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => provider.ExecuteListAsync(report, connection, Empty, null!, null, CancellationToken.None));
        Assert.Contains("kind 'query'", exception.Message);
    }

    [Fact]
    public void Ch23_CatalogAcceptsViewKindAndDbType()
    {
        using var directory = new TempDirectory();
        CatalogTests.Write(directory.Path, "view.yml", """
            code: ch.view
            title: Продажи по периодам
            routine:
              name: reports.v_sales_by_period
              kind: view
              timeout_sec: 30
            parameters:
              - name: p_from
                type: date
                db_type: Date
                label: С
                required: true
              - name: p_to
                type: date
                db_type: Date
                label: По
                required: true
            roles: [admin, user]
            """);

        var catalog = new ReportCatalogLoader().Load(directory.Path);

        Assert.Empty(catalog.Errors);
        var report = Assert.Single(catalog.Reports);
        Assert.Equal("view", report.Routine.Kind);
    }

    [Fact]
    public void Ch26_ClientProfileUsesGzipAndSafeReadOnlyMode()
    {
        var connection = new ConnectionSettings("ch", ConnectionTypes.ClickHouse,
            "Host=localhost;Port=8123;Protocol=http;Database=default;Username=test;Password=test");

        using var client = ClickHouseClientFactory.Create(connection, TimeSpan.FromSeconds(25));
        Assert.True(client.Settings.UseCompression);
        Assert.Equal("gzip", client.Settings.AcceptEncoding);
        Assert.Equal(TimeSpan.FromSeconds(25), client.Settings.Timeout);

        using var readOnly = ClickHouseClientFactory.Create(
            connection, TimeSpan.FromSeconds(25), readonlyMode: 1);
        Assert.False(readOnly.Settings.UseCompression);
        Assert.Null(readOnly.Settings.AcceptEncoding);
        Assert.Equal(JsonReadMode.None, readOnly.Settings.JsonReadMode);
        Assert.Equal(JsonWriteMode.None, readOnly.Settings.JsonWriteMode);
    }

    private static async Task<ClickHouseCommand> Build(ClickHouseClient client,
        ReportDefinition report, IReadOnlyDictionary<string, object?> values) =>
        await ClickHouseCommandBuilder.BuildAsync(client, report, values, CancellationToken.None);

    private static ClickHouseClient CreateClient() => ClickHouseClientFactory.Create(
        new ConnectionSettings("ch", ConnectionTypes.ClickHouse,
            "Host=localhost;Port=8123;Protocol=http;Database=default;Username=test;Password=test"),
        TimeSpan.FromSeconds(10), readonlyMode: 1);

    private static ReportDefinition QueryReport(string sql, params ParameterDefinition[] parameters) => new()
    {
        Code = "ch.query",
        Title = "ClickHouse query",
        Routine = new RoutineDefinition { Kind = "query", TimeoutSec = 30 },
        Parameters = [.. parameters],
        Script = new SqlScript("query.sql", "query.sql", sql, "hash")
    };
}
