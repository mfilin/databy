using Databy.Reports.Catalog;
using Databy.Reports.Input;
using Databy.Reports.Services;

namespace Databy.Reports.Providers;

/// <summary>Провайдер выполнения отчётов для одного типа подключения.</summary>
public interface IReportDataProvider
{
    /// <summary>Тип подключения; сравнивается с настройкой без учёта регистра.</summary>
    string Type { get; }

    Task<ReportQueryResult> ExecuteAsync(ReportDefinition report, ConnectionSettings connection,
        IReadOnlyDictionary<string, object?> parameters, CancellationToken cancellationToken);

    Task<ReportQueryResult> ExecuteListAsync(ReportDefinition report, ConnectionSettings connection,
        IReadOnlyDictionary<string, object?> parameters, InputStage input,
        IProgress<ListQueryProgress>? progress, CancellationToken cancellationToken);
}
