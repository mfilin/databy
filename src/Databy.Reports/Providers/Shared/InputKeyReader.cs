using System.Globalization;
using Databy.Reports.Catalog;
using Databy.Reports.Input;

namespace Databy.Reports.Providers.Shared;

/// <summary>
/// Чтение ключевых колонок списка из входного stage по сохранённому
/// сопоставлению. Общий для PostgreSQL (массивы) и ClickHouse (вставка),
/// чтобы правила разбора значений не расходились.
/// </summary>
public sealed class InputKeyReader
{
    private readonly IReadOnlyDictionary<string, int> _indices;

    public InputKeyReader(InputStage stage, InputDefinition definition)
    {
        _indices = definition.Columns.ToDictionary(
            column => column.Name,
            column => stage.GetSourceIndex(column.Name),
            StringComparer.Ordinal);
    }

    /// <summary>Пустое значение, включая строку, уходит в БД как NULL.</summary>
    public string? CellOrNull(InputRow row, InputColumnDefinition column)
    {
        var value = Cell(row, column);
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    /// <summary>Разбор значения теми же правилами, что и при проверке списка.</summary>
    public T? Parse<T>(InputRow row, InputColumnDefinition column) where T : struct
    {
        var value = Cell(row, column);
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (InputValue.TryParse(value, column.Type, out var parsed) && parsed is T typed) return typed;
        throw new InvalidOperationException(
            $"Не удалось разобрать значение ключевой колонки '{column.Name}' как {column.Type}.");
    }

    /// <summary>Разобранное значение произвольного типа для бинарной вставки.</summary>
    public object? Parse(InputRow row, InputColumnDefinition column) => column.Type.ToLowerInvariant() switch
    {
        "string" => CellOrNull(row, column),
        "int" => Parse<int>(row, column),
        "decimal" => Parse<decimal>(row, column),
        "date" => Parse<DateOnly>(row, column),
        "bool" => Parse<bool>(row, column),
        _ => throw new NotSupportedException($"Тип колонки '{column.Type}' не поддерживается")
    };

    private string Cell(InputRow row, InputColumnDefinition column)
    {
        var index = _indices[column.Name];
        return index < row.Cells.Count ? row.Cells[index] : "";
    }
}
