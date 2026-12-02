using Databy.Reports.Catalog;
using Databy.Reports.Input;
using Databy.Reports.Services;

namespace Databy.Reports.Providers.Postgres;

/// <summary>Провайдер PostgreSQL: делегирует существующим сервисам отчётов.</summary>
public sealed class PostgresProvider : IReportDataProvider
{
    private readonly PostgresReportQueryService _query;
    private readonly ListReportQueryService _list;

    public PostgresProvider(PostgresReportQueryService query, ListReportQueryService list)
    {
        _query = query;
        _list = list;
    }

    public string Type => ConnectionTypes.Postgres;

    public Task<ReportQueryResult> ExecuteAsync(ReportDefinition report, ConnectionSettings connection,
        IReadOnlyDictionary<string, object?> parameters, CancellationToken cancellationToken) =>
        _query.ExecuteAsync(report, connection, parameters, cancellationToken);

    public Task<ReportQueryResult> ExecuteListAsync(ReportDefinition report, ConnectionSettings connection,
        IReadOnlyDictionary<string, object?> parameters, InputStage input,
        IProgress<ListQueryProgress>? progress, CancellationToken cancellationToken) =>
        _list.ExecuteAsync(report, connection, parameters, input, progress, cancellationToken);
}
