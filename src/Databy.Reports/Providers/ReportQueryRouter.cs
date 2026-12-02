using Databy.Reports.Catalog;
using Databy.Reports.Input;
using Databy.Reports.Services;

namespace Databy.Reports.Providers;

/// <summary>
/// Маршрутизация отчётов по типу подключения из <c>report.Source</c>.
/// Неподходящий провайдер не выбирается, исключения провайдера не искажаются.
/// </summary>
public sealed class ReportQueryRouter : IReportQueryService, IListReportQueryService
{
    private readonly IApplicationSettings _settings;
    private readonly IReadOnlyList<IReportDataProvider> _providers;

    public ReportQueryRouter(IApplicationSettings settings, IEnumerable<IReportDataProvider> providers)
    {
        _settings = settings;
        _providers = [.. providers];
    }

    public Task<ReportQueryResult> ExecuteAsync(ReportDefinition report,
        IReadOnlyDictionary<string, object?> parameters, CancellationToken cancellationToken = default)
    {
        var connection = _settings.GetConnection(report.Source);
        return ProviderFor(connection, report).ExecuteAsync(report, connection, parameters, cancellationToken);
    }

    public Task<ReportQueryResult> ExecuteAsync(ReportDefinition report,
        IReadOnlyDictionary<string, object?> parameters, InputStage input,
        IProgress<ListQueryProgress>? progress, CancellationToken cancellationToken)
    {
        var connection = _settings.GetConnection(report.Source);
        return ProviderFor(connection, report)
            .ExecuteListAsync(report, connection, parameters, input, progress, cancellationToken);
    }

    private IReportDataProvider ProviderFor(ConnectionSettings connection, ReportDefinition report) =>
        _providers.FirstOrDefault(provider =>
            string.Equals(provider.Type, connection.Type, StringComparison.OrdinalIgnoreCase))
        ?? throw new InvalidOperationException(
            $"Для подключения '{connection.Name}' типа '{connection.Type}' нет провайдера данных " +
            $"(отчёт '{report.Code}')");
}
