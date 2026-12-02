using Databy.Reports.Catalog;
using Databy.Reports.Export;
using Databy.Reports.Providers;
using Databy.Reports.Providers.ClickHouse;
using Databy.Reports.Providers.Postgres;
using Databy.Reports.Services;
using Databy.Reports.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace Databy.Reports.Composition;

public static class ServiceRegistration
{
    public static IServiceProvider BuildServiceProvider(string? baseDirectory = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IApplicationSettings>(_ => new ApplicationSettings(baseDirectory));
        services.AddSingleton<ICurrentUser, CurrentUser>();
        services.AddSingleton<IReportAuditService, SerilogReportAuditService>();
        services.AddSingleton<ReportCatalogLoader>();
        services.AddSingleton<IReportCatalogService, ReportCatalogService>();
        services.AddSingleton<PostgresReportQueryService>();
        services.AddSingleton<ListReportQueryService>();
        services.AddSingleton<IReportDataProvider, PostgresProvider>();
        services.AddSingleton<IReportDataProvider, ClickHouseProvider>();
        services.AddSingleton<ReportQueryRouter>();
        services.AddSingleton<IReportQueryService>(provider => provider.GetRequiredService<ReportQueryRouter>());
        services.AddSingleton<IListReportQueryService>(provider => provider.GetRequiredService<ReportQueryRouter>());
        services.AddSingleton<ReportExportWriter>();
        services.AddSingleton<IReportExportService, ReportExportService>();
        services.AddTransient<MainWindowViewModel>();
        return services.BuildServiceProvider();
    }
}
