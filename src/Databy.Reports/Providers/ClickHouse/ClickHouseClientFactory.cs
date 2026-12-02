using ClickHouse.Driver;
using ClickHouse.Driver.ADO;
using Databy.Reports.Services;

namespace Databy.Reports.Providers.ClickHouse;

/// <summary>
/// Создание HTTP-клиента ClickHouse по строке подключения.
/// Строка подключения и пароль никогда не логируются.
/// </summary>
public static class ClickHouseClientFactory
{
    /// <summary>
    /// Для продуктового профиля readonly = 2 включаем gzip и не предлагаем snappy.
    /// Для readonly = 1 драйвер не должен отправлять настройки сжатия и JSON:
    /// такие запросы сервер отклоняет кодом 164.
    /// </summary>
    /// <param name="readonlyMode">
    /// Значение <c>readonly</c>, если оно уже известно. <c>1</c> принудительно включает
    /// безопасный профиль без сжатия и JSON-настроек.
    /// </param>
    /// <param name="sessionId">
    /// Идентификатор HTTP-сессии. Если задан, клиент включает <c>UseSession</c>,
    /// и все запросы этого клиента работают в одной сессии ClickHouse.
    /// </param>
    public static ClickHouseClient Create(ConnectionSettings connection, TimeSpan timeout, int? readonlyMode = null,
        string? sessionId = null)
    {
        var builder = new ClickHouseConnectionStringBuilder(connection.ConnectionString);
        builder.Timeout = timeout;

        if (!string.IsNullOrEmpty(sessionId))
        {
            builder.UseSession = true;
            builder.SessionId = sessionId;
        }

        if (readonlyMode == 1)
        {
            builder.Compression = false;
            builder.JsonReadMode = JsonReadMode.None;
            builder.JsonWriteMode = JsonWriteMode.None;
            builder.Remove("AcceptEncoding");
        }
        else if (builder.Compression)
        {
            // Продуктовый профиль readonly = 2: только gzip, без snappy.
            builder.AcceptEncoding = "gzip";
        }
        else
        {
            // AcceptEncoding включает enable_http_compression даже при Compression=false,
            // поэтому при явном отключении сжатия заголовок не задаём.
            builder.Remove("AcceptEncoding");
        }

        return new ClickHouseClient(builder.ToSettings());
    }
}
