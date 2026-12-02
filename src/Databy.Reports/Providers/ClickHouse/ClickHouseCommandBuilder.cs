using System.Globalization;
using System.Text.RegularExpressions;
using ClickHouse.Driver;
using ClickHouse.Driver.ADO.Parameters;
using Databy.Reports.Catalog;

namespace Databy.Reports.Providers.ClickHouse;

internal sealed record ClickHouseCommand(
    string Text,
    ClickHouseParameterCollection Parameters,
    string QueryId);

/// <summary>
/// Построение SQL и параметров для ClickHouse. Значения никогда не склеиваются
/// с текстом запроса: имена и типы проверяются, значения передаёт драйвер.
/// </summary>
internal static class ClickHouseCommandBuilder
{
    private static readonly Regex RoutineNamePattern = new(
        @"^[a-zA-Z_][a-zA-Z0-9_]*\.[a-zA-Z_][a-zA-Z0-9_]*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static async Task<ClickHouseCommand> BuildAsync(ClickHouseClient client, ReportDefinition report,
        IReadOnlyDictionary<string, object?> values, CancellationToken cancellationToken)
    {
        var kind = report.Routine.Kind?.Trim() ?? "";
        return kind.ToLowerInvariant() switch
        {
            "query" => BuildQuery(report, values),
            "view" => await BuildViewAsync(client, report, values, cancellationToken),
            _ => throw new NotSupportedException(
                $"Вид вызова '{kind}' не поддерживается для ClickHouse; используйте kind: query или kind: view")
        };
    }

    private static ClickHouseCommand BuildQuery(ReportDefinition report,
        IReadOnlyDictionary<string, object?> values)
    {
        var sql = report.Script?.Text;
        if (string.IsNullOrWhiteSpace(sql))
            throw new InvalidOperationException(
                $"Для отчёта '{report.Code}' с kind: query не загружен SQL-файл");

        var placeholders = ExtractPlaceholders(sql, $"SQL-файле отчёта '{report.Code}'");
        var parameters = BuildParameters(report, values, placeholders, $"SQL-файле отчёта '{report.Code}'");
        return new ClickHouseCommand(sql, parameters, ClickHouseQueryIds.New());
    }

    private static async Task<ClickHouseCommand> BuildViewAsync(ClickHouseClient client,
        ReportDefinition report, IReadOnlyDictionary<string, object?> values, CancellationToken cancellationToken)
    {
        var routineName = report.Routine.Name?.Trim() ?? "";
        if (!RoutineNamePattern.IsMatch(routineName))
            throw new InvalidOperationException(
                $"Недопустимое имя представления ClickHouse '{report.Routine.Name}' (ожидается database.view)");

        var parts = routineName.Split('.');
        var metadataSql =
            "SELECT engine, create_table_query, as_select FROM system.tables " +
            "WHERE database = {database:String} AND name = {name:String}";
        var metadataParameters = new ClickHouseParameterCollection();
        metadataParameters.Add(new ClickHouseDbParameter { ParameterName = "database", Value = parts[0] });
        metadataParameters.Add(new ClickHouseDbParameter { ParameterName = "name", Value = parts[1] });

        string engine;
        string definition;
        await using (var reader = await client.ExecuteReaderAsync(
                         metadataSql, metadataParameters,
                         new QueryOptions { QueryId = ClickHouseQueryIds.New() }, cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken))
                throw new InvalidOperationException($"Представление {routineName} отсутствует в ClickHouse");

            engine = reader.IsDBNull(0) ? "" : reader.GetString(0);
            var createTableQuery = reader.IsDBNull(1) ? "" : reader.GetString(1);
            var asSelect = reader.IsDBNull(2) ? "" : reader.GetString(2);
            definition = createTableQuery + "\n" + asSelect;
        }

        if (!string.Equals(engine, "View", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"Объект {routineName} в ClickHouse не является представлением (движок '{engine}')");

        var placeholders = ExtractPlaceholders(definition, $"представлении {routineName}");
        var parameters = BuildParameters(report, values, placeholders, $"представлении {routineName}");

        var assignments = report.Parameters.Select(parameter =>
            $"{parameter.Name} = {{{parameter.Name}:{placeholders[parameter.Name].TypeText}}}");
        var text = $"SELECT * FROM {routineName}({string.Join(", ", assignments)})";
        return new ClickHouseCommand(text, parameters, ClickHouseQueryIds.New());
    }

    private static ClickHouseParameterCollection BuildParameters(ReportDefinition report,
        IReadOnlyDictionary<string, object?> values,
        IReadOnlyDictionary<string, Placeholder> placeholders, string source)
    {
        if (placeholders.Count == 0 && report.Parameters.Count > 0)
            throw new InvalidOperationException($"В {source} не найдены плейсхолдеры параметров");

        var parameters = new ClickHouseParameterCollection();
        foreach (var parameter in report.Parameters)
        {
            var typeIssue = ClickHouseTypeRules.ValidateParameter(parameter, out var effective);
            if (typeIssue is not null)
                throw new InvalidOperationException(typeIssue);

            if (!placeholders.TryGetValue(parameter.Name, out var placeholder))
                throw new InvalidOperationException($"Параметр '{parameter.Name}' не используется в {source}");

            var placeholderIssue = ClickHouseTypeRules.ValidatePlaceholder(placeholder.Type, parameter, effective!);
            if (placeholderIssue is not null)
                throw new InvalidOperationException(placeholderIssue);

            var value = ResolveValue(parameter, values);
            if (value is null)
            {
                if (parameter.Required)
                    throw new ArgumentException(
                        $"Не задано значение обязательного параметра '{parameter.Name}'", parameter.Name);
                if (!IsNullable(placeholder.Type))
                    throw new ArgumentException(
                        $"Для параметра '{parameter.Name}' не задано значение, а тип " +
                        $"'{placeholder.TypeText}' не допускает NULL", parameter.Name);
            }

            parameters.Add(new ClickHouseDbParameter
            {
                ParameterName = parameter.Name,
                Value = value ?? DBNull.Value
            });
        }

        var known = report.Parameters.Select(parameter => parameter.Name)
            .ToHashSet(StringComparer.Ordinal);
        var extra = placeholders.Keys.Where(name => !known.Contains(name)).ToArray();
        if (extra.Length > 0)
            throw new InvalidOperationException(
                $"В {source} есть плейсхолдеры, не описанные в parameters: {string.Join(", ", extra)}");

        return parameters;
    }

    private static object? ResolveValue(ParameterDefinition parameter,
        IReadOnlyDictionary<string, object?> values)
    {
        if (values.TryGetValue(parameter.Name, out var value) && value is not (null or DBNull))
            return value;

        return string.IsNullOrWhiteSpace(parameter.Default)
            ? null
            : ParameterDefaults.Resolve(parameter, DateOnly.FromDateTime(DateTime.Today));
    }

    private static bool IsNullable(ClickHouseType type)
    {
        while (true)
        {
            var name = type.Name.ToLowerInvariant();
            if (name == "nullable") return true;
            if (name != "lowcardinality"
                || type.Arguments.Count != 1
                || type.Arguments[0].Type is not { } inner)
            {
                return false;
            }

            type = inner;
        }
    }

    private static Dictionary<string, Placeholder> ExtractPlaceholders(string sql, string source)
    {
        IReadOnlyList<SqlToken> tokens;
        try
        {
            tokens = SqlTokenizer.Tokenize(sql);
        }
        catch (SqlSyntaxException exception)
        {
            throw new InvalidOperationException($"Некорректный SQL в {source}: {exception.Message}", exception);
        }

        var placeholders = new Dictionary<string, Placeholder>(StringComparer.Ordinal);
        foreach (var token in tokens.Where(token => token.Kind == SqlTokenKind.Placeholder))
        {
            var name = token.Name;
            var typeText = token.TypeText?.Trim();
            if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(typeText)) continue;

            if (!ClickHouseTypeParser.TryParse(typeText, out var type, out var parseError))
                throw new InvalidOperationException(
                    $"Некорректный тип плейсхолдера '{name}' в {source}: {parseError}");

            if (placeholders.TryGetValue(name, out var existing))
            {
                if (!string.Equals(existing.Type.Normalized, type.Normalized, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException(
                        $"Плейсхолдер '{name}' в {source} указан с разными типами: " +
                        $"'{existing.TypeText}' и '{typeText}'");
                continue;
            }

            placeholders[name] = new Placeholder(name, typeText, type);
        }

        return placeholders;
    }

    private sealed record Placeholder(string Name, string TypeText, ClickHouseType Type);
}

internal static class ClickHouseQueryIds
{
    public static string New() => "databy-" + Guid.NewGuid().ToString("N");
}
