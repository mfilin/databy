using ClickHouse.Driver;
using Serilog;

namespace Databy.Reports.Providers.ClickHouse;

/// <summary>
/// Безопасный маппинг серверных ошибок ClickHouse. В лог всегда попадает только
/// код; первая строка сообщения пишется лишь для известных безопасных кодов,
/// в тексте которых нет значений списков или параметров. Полный SQL из
/// <see cref="ClickHouseServerException.Query"/> не пишется никогда.
/// </summary>
internal static class ClickHouseErrorMapper
{
    /// <summary>
    /// Коды, для которых первая строка сообщения сервера не содержит значений
    /// списков или параметров и её можно писать в лог.
    /// </summary>
    private static readonly HashSet<int> SafeFirstLineCodes = [159, 241, 396, 164, 497, 60, 456, 394];

    public static Exception Map(ClickHouseServerException exception)
    {
        var code = exception.ErrorCode;
        if (SafeFirstLineCodes.Contains(code))
            Log.Warning("ClickHouse error {Code}: {FirstLine}", code, FirstLine(exception.Message));
        else
            Log.Warning("ClickHouse error {Code}", code);

        return code switch
        {
            159 => new TimeoutException("Превышено время выполнения запроса ClickHouse (код 159)"),
            241 => new InvalidOperationException("Недостаточно памяти для выполнения запроса ClickHouse (код 241)"),
            396 => new InvalidOperationException("Превышен лимит строк или байт запроса ClickHouse (код 396)"),
            164 => new InvalidOperationException(
                "Пользователь ClickHouse работает в режиме только чтения (READONLY, код 164)"),
            497 => new InvalidOperationException("Недостаточно прав у пользователя ClickHouse (код 497)"),
            60 => new InvalidOperationException("Таблица или представление не найдены в ClickHouse (код 60)"),
            456 => new InvalidOperationException("Не задан параметр запроса ClickHouse (код 456)"),
            394 => new OperationCanceledException("Запрос ClickHouse отменён (код 394)"),
            _ => new InvalidOperationException($"Ошибка ClickHouse (код {code})")
        };
    }

    private static string FirstLine(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var end = text.IndexOfAny(['\r', '\n']);
        return (end < 0 ? text : text[..end]).Trim();
    }
}
