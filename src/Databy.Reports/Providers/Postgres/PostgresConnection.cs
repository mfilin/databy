using Databy.Reports.Catalog;
using Databy.Reports.Services;

namespace Databy.Reports.Providers.Postgres;

/// <summary>
/// Единая проверка подключения PostgreSQL: публичные сервисы сохраняют прежние
/// сообщения о неподдерживаемом типе подключения.
/// </summary>
public static class PostgresConnection
{
    public static ConnectionSettings Resolve(IApplicationSettings settings, ReportDefinition report)
    {
        var connection = settings.GetConnection(report.Source);
        if (!string.Equals(connection.Type, ConnectionTypes.Postgres, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Отчёт '{report.Code}' использует подключение '{connection.Name}' типа " +
                $"'{connection.Type}', которое пока не поддерживается");
        }

        return connection;
    }
}
