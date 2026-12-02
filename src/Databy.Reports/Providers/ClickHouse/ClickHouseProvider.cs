using Databy.Reports.Catalog;
using Databy.Reports.Input;
using Databy.Reports.Services;

namespace Databy.Reports.Providers.ClickHouse;

/// <summary>Провайдер обычных отчётов ClickHouse (kind: query и kind: view).</summary>
public sealed class ClickHouseProvider : IReportDataProvider
{
    public string Type => ConnectionTypes.ClickHouse;

    public Task<ReportQueryResult> ExecuteAsync(ReportDefinition report, ConnectionSettings connection,
        IReadOnlyDictionary<string, object?> parameters, CancellationToken cancellationToken) =>
        ClickHouseReportRunner.ExecuteAsync(report, connection, parameters, cancellationToken);

    public Task<ReportQueryResult> ExecuteListAsync(ReportDefinition report, ConnectionSettings connection,
        IReadOnlyDictionary<string, object?> parameters, InputStage input,
        IProgress<ListQueryProgress>? progress, CancellationToken cancellationToken) =>
        Task.FromException<ReportQueryResult>(
            new NotSupportedException("Отчёты по списку для ClickHouse будут в следующем релизе"));
}
