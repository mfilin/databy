using System.Collections.ObjectModel;
using System.Data;
using Databy.Reports.Catalog;
using Databy.Reports.Export;
using Databy.Reports.Input;
using Databy.Reports.Providers;
using Databy.Reports.Services;

namespace Tests.Unit;

/// <summary>
/// Rt01–Rt08: выбор провайдера по типу подключения и передача аргументов без изменений.
/// </summary>
[Collection("temp-stage")]
[Trait("Category", "T1")]
public sealed class ReportQueryRouterTests
{
    private static readonly IReadOnlyDictionary<string, object?> NoParameters =
        new Dictionary<string, object?>();

    [Fact]
    public async Task Rt01_SelectsProviderByTypeIgnoringCase()
    {
        var settings = new RoutingSettings("main", Connection("main", "Postgres"));
        var provider = new FakeProvider("postgres");
        var router = new ReportQueryRouter(settings, [provider]);

        using var result = await router.ExecuteAsync(Report(null), NoParameters);

        Assert.Equal(1, provider.ReportCalls);
        Assert.Equal("main", provider.Connection!.Name);
        Assert.Equal(0, result.RowCount);
    }

    [Fact]
    public async Task Rt02_NamedSourceUsesItsOwnConnectionAndProvider()
    {
        var settings = new RoutingSettings("main",
            Connection("main", ConnectionTypes.Postgres),
            Connection("ch", ConnectionTypes.ClickHouse));
        var postgres = new FakeProvider(ConnectionTypes.Postgres);
        var clickHouse = new FakeProvider(ConnectionTypes.ClickHouse);
        var router = new ReportQueryRouter(settings, [postgres, clickHouse]);

        using var result = await router.ExecuteAsync(Report("ch"), NoParameters);

        Assert.Equal(0, postgres.ReportCalls);
        Assert.Equal(1, clickHouse.ReportCalls);
        Assert.Equal("ch", clickHouse.Connection!.Name);
    }

    [Fact]
    public async Task Rt03_NullSourceUsesDefaultConnection()
    {
        var settings = new RoutingSettings("reporting", Connection("reporting", ConnectionTypes.Postgres));
        var provider = new FakeProvider(ConnectionTypes.Postgres);
        var router = new ReportQueryRouter(settings, [provider]);

        using var result = await router.ExecuteAsync(Report(null), NoParameters);

        Assert.Equal("reporting", provider.Connection!.Name);
    }

    [Fact]
    public async Task Rt04_UnknownSourceReportsGetConnectionError()
    {
        var settings = new RoutingSettings("main", Connection("main", ConnectionTypes.Postgres));
        var provider = new FakeProvider(ConnectionTypes.Postgres);
        var router = new ReportQueryRouter(settings, [provider]);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => router.ExecuteAsync(Report("ghost"), NoParameters));

        Assert.Contains("ghost", exception.Message);
        Assert.Contains("main", exception.Message);
        Assert.Equal(0, provider.ReportCalls);
    }

    [Fact]
    public async Task Rt05_ConnectionTypeWithoutProviderIsReported()
    {
        var settings = new RoutingSettings("main", Connection("ch", ConnectionTypes.ClickHouse));
        var router = new ReportQueryRouter(settings, [new FakeProvider(ConnectionTypes.Postgres)]);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => router.ExecuteAsync(Report("ch"), NoParameters));

        Assert.Equal(
            "Для подключения 'ch' типа 'clickhouse' нет провайдера данных (отчёт 'rep.code')",
            exception.Message);
    }

    [Fact]
    public async Task Rt06_ListArgumentsArePassedUnchanged()
    {
        var settings = new RoutingSettings("main", Connection("main", ConnectionTypes.Postgres));
        var provider = new FakeProvider(ConnectionTypes.Postgres);
        var router = new ReportQueryRouter(settings, [provider]);
        var parameters = new Dictionary<string, object?> { ["p_asof"] = new DateOnly(2026, 1, 1) };
        using var input = Input();
        var progress = new Progress<ListQueryProgress>(_ => { });
        using var cancellation = new CancellationTokenSource();

        using var result = await router.ExecuteAsync(
            Report(null), parameters, input.Stage, progress, cancellation.Token);

        Assert.Equal(1, provider.ListCalls);
        Assert.Same(parameters, provider.Parameters);
        Assert.Same(input.Stage, provider.Input);
        Assert.Same(progress, provider.Progress);
        Assert.Equal(cancellation.Token, provider.Token);
    }

    [Fact]
    public async Task Rt07_ReportArgumentsArePassedUnchanged()
    {
        var settings = new RoutingSettings("main", Connection("main", ConnectionTypes.Postgres));
        var provider = new FakeProvider(ConnectionTypes.Postgres);
        var router = new ReportQueryRouter(settings, [provider]);
        var parameters = new Dictionary<string, object?> { ["p_from"] = new DateOnly(2026, 2, 3) };
        using var cancellation = new CancellationTokenSource();

        using var result = await router.ExecuteAsync(Report(null), parameters, cancellation.Token);

        Assert.Same(parameters, provider.Parameters);
        Assert.Equal(cancellation.Token, provider.Token);
    }

    [Fact]
    public async Task Rt08_ProviderExceptionIsNotWrapped()
    {
        var settings = new RoutingSettings("main", Connection("main", ConnectionTypes.Postgres));
        var failure = new ApplicationException("провайдер упал");
        var provider = new FakeProvider(ConnectionTypes.Postgres) { Failure = failure };
        var router = new ReportQueryRouter(settings, [provider]);

        var thrown = await Assert.ThrowsAsync<ApplicationException>(
            () => router.ExecuteAsync(Report(null), NoParameters));

        Assert.Same(failure, thrown);
    }

    private static ConnectionSettings Connection(string name, string type) =>
        new(name, type, "Host=unused");

    private static ReportDefinition Report(string? source) => new()
    {
        Code = "rep.code",
        Title = "Отчёт",
        Source = source,
        Routine = new RoutineDefinition { Name = "public.fn_report" },
        Parameters = [],
        Result = new ResultDefinition()
    };

    private static InputParseResult Input() =>
        new ListInputParser().ParseText("1\n", new InputParseOptions
        {
            Delimiter = InputDelimiter.None,
            Columns = [new InputColumnDefinition { Name = "p_inn", Type = "string" }],
            ColumnMapping = new Dictionary<string, int> { ["p_inn"] = 0 },
            MaxRows = 100
        });

    private sealed class FakeProvider(string type) : IReportDataProvider
    {
        public string Type { get; } = type;
        public Exception? Failure { get; init; }
        public int ReportCalls { get; private set; }
        public int ListCalls { get; private set; }
        public ConnectionSettings? Connection { get; private set; }
        public IReadOnlyDictionary<string, object?>? Parameters { get; private set; }
        public InputStage? Input { get; private set; }
        public IProgress<ListQueryProgress>? Progress { get; private set; }
        public CancellationToken Token { get; private set; }

        public Task<ReportQueryResult> ExecuteAsync(ReportDefinition report, ConnectionSettings connection,
            IReadOnlyDictionary<string, object?> parameters, CancellationToken cancellationToken)
        {
            ReportCalls++;
            Capture(connection, parameters, cancellationToken);
            return Result();
        }

        public Task<ReportQueryResult> ExecuteListAsync(ReportDefinition report, ConnectionSettings connection,
            IReadOnlyDictionary<string, object?> parameters, InputStage input,
            IProgress<ListQueryProgress>? progress, CancellationToken cancellationToken)
        {
            ListCalls++;
            Capture(connection, parameters, cancellationToken);
            Input = input;
            Progress = progress;
            return Result();
        }

        private void Capture(ConnectionSettings connection, IReadOnlyDictionary<string, object?> parameters,
            CancellationToken cancellationToken)
        {
            Connection = connection;
            Parameters = parameters;
            Token = cancellationToken;
        }

        private Task<ReportQueryResult> Result() =>
            Failure is { } failure
                ? Task.FromException<ReportQueryResult>(failure)
                : Task.FromResult(new ReportQueryResult(
                    new ReportPreview(new DataTable(), 0), new TemporaryCsvStage(), 0));
    }

    private sealed class RoutingSettings : IApplicationSettings
    {
        private readonly IReadOnlyDictionary<string, ConnectionSettings> _connections;

        public RoutingSettings(string defaultConnectionName, params ConnectionSettings[] connections)
        {
            DefaultConnectionName = defaultConnectionName;
            _connections = new ReadOnlyDictionary<string, ConnectionSettings>(
                connections.ToDictionary(connection => connection.Name, StringComparer.OrdinalIgnoreCase));
        }

        public string ConnectionString => throw new InvalidOperationException("Не используется в маршрутизаторе");
        public IReadOnlyDictionary<string, ConnectionSettings> Connections => _connections;
        public string DefaultConnectionName { get; }
        public string CatalogRoot => "";
        public string LogDirectory => "";

        public ConnectionSettings GetConnection(string? name)
        {
            var key = string.IsNullOrWhiteSpace(name) ? DefaultConnectionName : name;
            if (_connections.TryGetValue(key, out var connection)) return connection;
            throw new InvalidOperationException(
                $"Подключение '{key}' не настроено. Известные подключения: {string.Join(", ", _connections.Keys)}.");
        }
    }
}
