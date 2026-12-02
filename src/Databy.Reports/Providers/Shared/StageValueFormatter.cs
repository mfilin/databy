using System.Globalization;

namespace Databy.Reports.Providers.Shared;

/// <summary>
/// Форматирование значения, прочитанного из БД, в текст stage.
/// Не зависит от провайдера: значение приходит как <see cref="object"/>.
/// </summary>
public static class StageValueFormatter
{
    public static string Format(object? value) => value switch
    {
        null or DBNull => "",
        bool flag => flag ? "True" : "False",
        DateTime date => date.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
        DateOnly date => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture) ?? "",
        _ => value.ToString() ?? ""
    };
}
