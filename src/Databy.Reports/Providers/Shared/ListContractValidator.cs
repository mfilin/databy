using System.Globalization;

namespace Databy.Reports.Providers.Shared;

/// <summary>
/// Общая проверка контракта отчёта по списку для PostgreSQL и ClickHouse:
/// наличие целочисленной колонки результата, одинаковый набор колонок,
/// возрастающий порядок row_id и принадлежность ключей отправленным строкам.
/// Проверка потоковая: хранится только последний ключ и позиция в отправленных.
/// Значения ключей в сообщения не попадают.
/// </summary>
public sealed class ListContractValidator
{
    private readonly string _routineName;
    private string[]? _columns;
    private Type[]? _types;
    private int? _lastRowId;

    public ListContractValidator(string? routineName) => _routineName = routineName?.Trim() ?? "";

    /// <summary>Проверяет наличие колонки результата и её целочисленный тип.</summary>
    public void ValidateResultKey(bool present, Type? fieldType, int batchNumber)
    {
        if (!present)
            throw new InvalidOperationException(
                $"{Prefix}: нет колонки результата в пакете {batchNumber}");

        if (fieldType is not null && !IsInteger(fieldType))
            throw new InvalidOperationException(
                $"{Prefix}: колонка результата должна быть целочисленной (пакет {batchNumber})");
    }

    /// <summary>Фиксирует схему первого пакета и проверяет совпадение следующих.</summary>
    public void ValidateColumns(IReadOnlyList<string> databaseColumns, int batchNumber) =>
        ValidateColumns(databaseColumns, null, batchNumber);

    /// <summary>
    /// Фиксирует имена и типы колонок первого пакета и проверяет, что следующие
    /// пакеты возвращают тот же набор. Типы сравниваются, когда переданы оба раза.
    /// </summary>
    public void ValidateColumns(IReadOnlyList<string> databaseColumns,
        IReadOnlyList<Type>? databaseTypes, int batchNumber)
    {
        if (_columns is null)
        {
            _columns = [.. databaseColumns];
            _types = databaseTypes is null ? null : [.. databaseTypes];
            return;
        }

        var sameNames = _columns.Length == databaseColumns.Count
            && _columns.Select((name, index) => name == databaseColumns[index]).All(match => match);
        var sameTypes = _types is null
            || databaseTypes is null
            || (_types.Length == databaseTypes.Count
                && _types.Select((type, index) => type == databaseTypes[index]).All(match => match));

        if (!sameNames || !sameTypes)
        {
            throw new InvalidOperationException(
                $"{Prefix}: набор колонок или типов пакета {batchNumber} отличается от предыдущих");
        }
    }

    /// <summary>
    /// Читает row_id результата. Пустой или нецелый ключ — ошибка контракта
    /// без вывода значения.
    /// </summary>
    public int ReadRowId(object? value, int batchNumber)
    {
        if (value is null or DBNull)
            throw new InvalidOperationException(
                $"{Prefix}: пустой row_id в пакете {batchNumber}");

        try
        {
            return Convert.ToInt32(value, CultureInfo.InvariantCulture);
        }
        catch (Exception exception) when (exception is FormatException or InvalidCastException or OverflowException)
        {
            throw new InvalidOperationException(
                $"{Prefix}: row_id в пакете {batchNumber} не является целым числом", exception);
        }
    }

    /// <summary>
    /// Проверяет порядок ключей во всём потоке и вхождение каждого ключа в
    /// отправленные номера текущего пакета. Оба списка предполагаются
    /// возрастающими, поэтому дополнительная структура на весь список не нужна.
    /// </summary>
    public void ValidateKeys(IReadOnlyList<int> sentRowIds, IReadOnlyList<int> resultRowIds, int batchNumber)
    {
        var position = 0;
        foreach (var key in resultRowIds)
        {
            if (_lastRowId is { } previous && key < previous)
                throw new InvalidOperationException(
                    $"{Prefix}: результат пакета {batchNumber} не отсортирован по row_id");

            _lastRowId = key;

            while (position < sentRowIds.Count && sentRowIds[position] < key) position++;
            if (position >= sentRowIds.Count || sentRowIds[position] != key)
                throw new InvalidOperationException(
                    $"{Prefix}: пакет {batchNumber} вернул чужой row_id");
        }
    }

    private string Prefix => _routineName.Length == 0 ? "Запрос" : $"Функция {_routineName}";

    private static bool IsInteger(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        return type == typeof(sbyte) || type == typeof(byte)
            || type == typeof(short) || type == typeof(ushort)
            || type == typeof(int) || type == typeof(uint)
            || type == typeof(long) || type == typeof(ulong);
    }
}
