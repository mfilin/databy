using System.Collections;
using System.Globalization;
using System.Net;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using ClickHouse.Driver.Numerics;
using Databy.Reports.Catalog;

namespace Databy.Reports.Providers.ClickHouse;

/// <summary>
/// Форматирование значений ClickHouse для stage и предпросмотра.
/// Правила не смешиваются с общим <c>StageValueFormatter</c>: типы ClickHouse
/// (Date/DateTime с зоной, Decimal128, FixedString, Array/Map/Tuple) требуют
/// собственной обработки.
/// </summary>
public sealed class ClickHouseValueFormatter
{
    private readonly string _serverTimeZoneId;
    private TimeZoneInfo? _serverTimeZone;

    public ClickHouseValueFormatter(string serverTimeZoneId) => _serverTimeZoneId = serverTimeZoneId;

    /// <summary>Строка для CSV-stage. NULL обрабатывается вызывающим кодом отдельно.</summary>
    public string Format(string typeName, object? value)
    {
        if (value is null or DBNull) return "";

        var type = Unwrap(typeName);
        var name = type.Name.ToLowerInvariant();

        return name switch
        {
            "date" or "date32" => ToDateTime(value).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            "datetime" or "datetime32" or "datetime64" => FormatDateTimeValue(type, value),
            "decimal" or "decimal32" or "decimal64" or "decimal128" or "decimal256" => FormatNumber(value),
            "float32" or "float64" => FormatNumber(value),
            "int128" or "int256" or "uint128" or "uint256" => FormatBigInteger(value),
            "int8" or "int16" or "int32" or "int64"
                or "uint8" or "uint16" or "uint32" or "uint64" => FormatNumber(value),
            "bool" => value is bool flag ? (flag ? "True" : "False") : value.ToString() ?? "",
            "fixedstring" => FormatFixedString(value),
            "uuid" => value is Guid guid ? guid.ToString("D") : Convert.ToString(value, CultureInfo.InvariantCulture) ?? "",
            "ipv4" or "ipv6" => value is IPAddress address
                ? address.ToString()
                : Convert.ToString(value, CultureInfo.InvariantCulture) ?? "",
            "string" or "enum8" or "enum16" => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "",
            "array" or "map" or "tuple" => ClickHouseJson.Serialize(value),
            _ => throw Unsupported(typeName)
        };
    }

    /// <summary>Тип колонки предпросмотра для DataTable.</summary>
    public Type PreviewType(string typeName)
    {
        var type = Unwrap(typeName);
        var name = type.Name.ToLowerInvariant();

        return name switch
        {
            "date" or "date32" => typeof(DateOnly),
            "datetime" or "datetime32" or "datetime64" => typeof(DateTime),
            "decimal" or "decimal32" or "decimal64" or "decimal128" or "decimal256" =>
                DecimalPrecision(type) <= 28 ? typeof(decimal) : typeof(string),
            "int8" => typeof(sbyte),
            "int16" => typeof(short),
            "int32" => typeof(int),
            "int64" => typeof(long),
            "uint8" => typeof(byte),
            "uint16" => typeof(ushort),
            "uint32" => typeof(uint),
            "uint64" => typeof(ulong),
            "int128" or "int256" or "uint128" or "uint256" => typeof(string),
            "float32" => typeof(float),
            "float64" => typeof(double),
            "bool" => typeof(bool),
            "string" or "fixedstring" or "enum8" or "enum16" or "uuid"
                or "ipv4" or "ipv6" or "array" or "map" or "tuple" => typeof(string),
            _ => throw Unsupported(typeName)
        };
    }

    /// <summary>Значение для DataTable с учётом правил форматирования ClickHouse.</summary>
    public object ToPreviewValue(string typeName, object? value)
    {
        if (value is null or DBNull) return DBNull.Value;

        var type = Unwrap(typeName);
        var name = type.Name.ToLowerInvariant();

        return name switch
        {
            "date" or "date32" => DateOnly.FromDateTime(ToDateTime(value)),
            "datetime" or "datetime32" or "datetime64" => ToPreviewDateTime(type, value),
            "decimal" or "decimal32" or "decimal64" or "decimal128" or "decimal256" =>
                DecimalPrecision(type) <= 28 ? ToDecimal(value) : FormatNumber(value),
            "int8" => Convert.ToSByte(value, CultureInfo.InvariantCulture),
            "int16" => Convert.ToInt16(value, CultureInfo.InvariantCulture),
            "int32" => Convert.ToInt32(value, CultureInfo.InvariantCulture),
            "int64" => Convert.ToInt64(value, CultureInfo.InvariantCulture),
            "uint8" => Convert.ToByte(value, CultureInfo.InvariantCulture),
            "uint16" => Convert.ToUInt16(value, CultureInfo.InvariantCulture),
            "uint32" => Convert.ToUInt32(value, CultureInfo.InvariantCulture),
            "uint64" => Convert.ToUInt64(value, CultureInfo.InvariantCulture),
            "int128" or "int256" or "uint128" or "uint256" => FormatBigInteger(value),
            "float32" => Convert.ToSingle(value, CultureInfo.InvariantCulture),
            "float64" => Convert.ToDouble(value, CultureInfo.InvariantCulture),
            "bool" => Convert.ToBoolean(value, CultureInfo.InvariantCulture),
            _ => Format(typeName, value)
        };
    }

    private string FormatDateTimeValue(ClickHouseType type, object value)
    {
        var dateTime = TypeNode.DateTimeValue(type, value, () => ServerTimeZone);
        return TypeNode.FormatDateTime(dateTime, TypeNode.DateTimePrecision(type));
    }

    private DateTime ToPreviewDateTime(ClickHouseType type, object value) =>
        DateTime.SpecifyKind(
            TypeNode.DateTimeValue(type, value, () => ServerTimeZone), DateTimeKind.Unspecified);

    private static string FormatNumber(object value) => value switch
    {
        ClickHouseDecimal custom => custom.ToString(CultureInfo.InvariantCulture),
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture) ?? "",
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? ""
    };

    private static string FormatBigInteger(object value) => value is BigInteger integer
        ? integer.ToString(CultureInfo.InvariantCulture)
        : Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";

    private static string FormatFixedString(object value)
    {
        var text = value switch
        {
            string valueText => valueText,
            byte[] bytes => Encoding.UTF8.GetString(bytes),
            _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? ""
        };

        return text.TrimEnd('\0');
    }

    private static decimal ToDecimal(object value) => value switch
    {
        decimal number => number,
        ClickHouseDecimal custom => (decimal)custom,
        _ => Convert.ToDecimal(value, CultureInfo.InvariantCulture)
    };

    private static DateTime ToDateTime(object value) => value switch
    {
        DateTime dateTime => dateTime,
        DateOnly dateOnly => dateOnly.ToDateTime(TimeOnly.MinValue),
        DateTimeOffset offset => offset.DateTime,
        _ => Convert.ToDateTime(value, CultureInfo.InvariantCulture)
    };

    private TimeZoneInfo ServerTimeZone => _serverTimeZone ??= ResolveServerTimeZone();

    private TimeZoneInfo ResolveServerTimeZone()
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(_serverTimeZoneId);
        }
        catch (TimeZoneNotFoundException)
        {
            throw UnknownTimeZone();
        }
        catch (InvalidTimeZoneException)
        {
            throw UnknownTimeZone();
        }
    }

    private InvalidOperationException UnknownTimeZone() =>
        new($"Неизвестная часовая зона сервера ClickHouse: {_serverTimeZoneId}");

    private static int DecimalPrecision(ClickHouseType type)
    {
        var name = type.Name.ToLowerInvariant();
        if (name != "decimal")
        {
            return name switch
            {
                "decimal32" => 9,
                "decimal64" => 18,
                "decimal128" => 38,
                "decimal256" => 76,
                _ => 28
            };
        }

        if (type.Arguments.Count == 0
            || !int.TryParse(type.Arguments[0].Literal, NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var precision))
        {
            return 28;
        }

        return precision;
    }

    /// <summary>
    /// Снимает текстовые обёртки Nullable/LowCardinality. Полный разбор типа нужен
    /// только DateTime/Decimal: Enum, Array, Map и Tuple разбираются драйвером в CLR
    /// и не обязаны проходить строгий синтаксический анализатор параметров каталога.
    /// </summary>
    private static ClickHouseType Unwrap(string typeName)
    {
        var text = typeName.Trim();
        while (true)
        {
            var open = text.IndexOf('(');
            if (open < 0) break;

            var name = text[..open].Trim();
            if (!name.Equals("Nullable", StringComparison.OrdinalIgnoreCase)
                && !name.Equals("LowCardinality", StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            if (!text.EndsWith(')')) break;
            text = text[(open + 1)..^1].Trim();
        }

        if (!ClickHouseTypeParser.TryParse(text, out var type, out _))
        {
            var open = text.IndexOf('(');
            var name = open < 0 ? text : text[..open].Trim();
            return new ClickHouseType(name, []);
        }

        return type;
    }

    private static NotSupportedException Unsupported(string typeName) =>
        new($"Форматирование типа ClickHouse '{typeName}' не поддерживается");
}

/// <summary>Работа с DateTime-типами ClickHouse: пояс, точность и формат.</summary>
internal static class TypeNode
{
    public static DateTime DateTimeValue(ClickHouseType type, object value, Func<TimeZoneInfo> serverTimeZone)
    {
        var (hasTimeZone, _, _) = Shape(type);
        var dateTime = ToDateTime(value);
        return hasTimeZone ? dateTime : ToServerTime(dateTime, serverTimeZone());
    }

    public static int? DateTimePrecision(ClickHouseType type) => Shape(type).Precision;

    public static (bool HasTimeZone, string? TimeZone, int? Precision) Shape(ClickHouseType type)
    {
        if (type.Name.Equals("DateTime", StringComparison.OrdinalIgnoreCase)
            || type.Name.Equals("DateTime32", StringComparison.OrdinalIgnoreCase))
        {
            var zone = type.Arguments.Count > 0 && type.Arguments[0].Type is null
                ? type.Arguments[0].Literal
                : null;
            return (zone is not null, zone, null);
        }

        if (!type.Name.Equals("DateTime64", StringComparison.OrdinalIgnoreCase))
            return (false, null, null);

        int? precision = null;
        string? timeZone = null;
        if (type.Arguments.Count > 0
            && type.Arguments[0].Type is null
            && int.TryParse(type.Arguments[0].Literal, NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var parsedPrecision))
        {
            precision = parsedPrecision;
        }

        if (type.Arguments.Count > 1 && type.Arguments[1].Type is null)
            timeZone = type.Arguments[1].Literal;

        return (timeZone is not null, timeZone, precision);
    }

    public static string FormatDateTime(DateTime value, int? precision)
    {
        var text = value.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        if (precision is null or <= 0) return text;

        var fraction = value.ToString("fffffff", CultureInfo.InvariantCulture);
        if (precision.Value > 7)
            fraction += new string('0', precision.Value - 7);

        return text + "." + fraction[..Math.Min(precision.Value, fraction.Length)];
    }

    private static DateTime ToServerTime(DateTime value, TimeZoneInfo serverTimeZone)
    {
        var utc = value.Kind switch
        {
            DateTimeKind.Utc => value,
            DateTimeKind.Local => value.ToUniversalTime(),
            _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
        };
        return TimeZoneInfo.ConvertTimeFromUtc(utc, serverTimeZone);
    }

    private static DateTime ToDateTime(object value) => value switch
    {
        DateTime dateTime => dateTime,
        DateOnly dateOnly => dateOnly.ToDateTime(TimeOnly.MinValue),
        DateTimeOffset offset => offset.DateTime,
        _ => Convert.ToDateTime(value, CultureInfo.InvariantCulture)
    };
}

/// <summary>JSON для Array/Map/Tuple без зависимости от настроек сериализатора.</summary>
internal static class ClickHouseJson
{
    private static readonly JsonSerializerOptions Options = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static string Serialize(object? value)
    {
        var builder = new StringBuilder();
        Write(builder, value);
        return builder.ToString();
    }

    private static void Write(StringBuilder builder, object? value)
    {
        switch (value)
        {
            case null or DBNull:
                builder.Append("null");
                return;
            case string text:
                builder.Append(JsonSerializer.Serialize(text, Options));
                return;
            case char character:
                builder.Append(JsonSerializer.Serialize(character.ToString(), Options));
                return;
            case bool flag:
                builder.Append(flag ? "true" : "false");
                return;
            case byte or sbyte or short or ushort or int or uint or long or ulong:
                builder.Append(Convert.ToString(value, CultureInfo.InvariantCulture));
                return;
            case BigInteger integer:
                builder.Append(integer.ToString(CultureInfo.InvariantCulture));
                return;
            case decimal number:
                builder.Append(number.ToString(CultureInfo.InvariantCulture));
                return;
            case ClickHouseDecimal custom:
                builder.Append(custom.ToString(CultureInfo.InvariantCulture));
                return;
            case float single:
                WriteFloating(builder, single.ToString("R", CultureInfo.InvariantCulture), float.IsFinite(single));
                return;
            case double numberDouble:
                WriteFloating(builder, numberDouble.ToString("R", CultureInfo.InvariantCulture), double.IsFinite(numberDouble));
                return;
            case DateTime dateTime:
                builder.Append(JsonSerializer.Serialize(dateTime.ToString("O", CultureInfo.InvariantCulture), Options));
                return;
            case DateOnly dateOnly:
                builder.Append(JsonSerializer.Serialize(dateOnly.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), Options));
                return;
            case Guid guid:
                builder.Append(JsonSerializer.Serialize(guid.ToString("D"), Options));
                return;
            case IPAddress address:
                builder.Append(JsonSerializer.Serialize(address.ToString(), Options));
                return;
            case IDictionary dictionary:
                WriteObject(builder, dictionary);
                return;
            case ITuple tuple:
                WriteTuple(builder, tuple);
                return;
            case IEnumerable enumerable:
                WriteArray(builder, enumerable);
                return;
            default:
                builder.Append(JsonSerializer.Serialize(Convert.ToString(value, CultureInfo.InvariantCulture) ?? "", Options));
                return;
        }
    }

    private static void WriteFloating(StringBuilder builder, string text, bool finite)
    {
        if (finite) builder.Append(text);
        else builder.Append(JsonSerializer.Serialize(text, Options));
    }

    private static void WriteObject(StringBuilder builder, IDictionary dictionary)
    {
        builder.Append('{');
        var first = true;
        foreach (DictionaryEntry entry in dictionary)
        {
            if (!first) builder.Append(',');
            first = false;
            builder.Append(JsonSerializer.Serialize(Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? "", Options));
            builder.Append(':');
            Write(builder, entry.Value);
        }
        builder.Append('}');
    }

    private static void WriteTuple(StringBuilder builder, ITuple tuple)
    {
        builder.Append('[');
        for (var i = 0; i < tuple.Length; i++)
        {
            if (i > 0) builder.Append(',');
            Write(builder, tuple[i]);
        }
        builder.Append(']');
    }

    private static void WriteArray(StringBuilder builder, IEnumerable enumerable)
    {
        builder.Append('[');
        var first = true;
        foreach (var item in enumerable)
        {
            if (!first) builder.Append(',');
            first = false;
            Write(builder, item);
        }
        builder.Append(']');
    }
}
