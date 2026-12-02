using ClickHouse.Driver;

namespace Databy.Spike.ClickHouse;

public static partial class Scenarios
{
    private static readonly Dictionary<string, (string Title, Func<ServerTarget, Task<ScenarioResult>> Run)> Map = new()
    {
        ["3.1"] = ("Параметры и лимит URI", Run31ParametersAndUri),
        ["3.2"] = ("Сессия и временная таблица под readonly = 2", Run32Sessions),
        ["3.3"] = ("Профили readonly = 1 / readonly = 2 и лимиты", Run33Profiles),
        ["3.4"] = ("Отмена запроса, KILL QUERY и права readonly = 2", Run34Cancel),
        ["3.5"] = ("Параметризованное представление", Run35ParameterizedView),
        ["3.6"] = ("Типы результата: CLR, Kind, NULL, Decimal, большие числа", Run36Types),
        ["3.7"] = ("1 млн строк x 12 колонок и вставка 1 млн ключей", Run37MillionRows),
        ["3.8"] = ("ASOF / INNER JOIN: списки ключей и demo.orgs", Run38AsOfJoin),
        ["3.9"] = ("LEFT JOIN, join_use_nulls и NULL в результате", Run39LeftJoinNulls),
        ["3.10"] = ("HTTP-лимиты, таймаут и клиентские настройки", Run310HttpLimits),
        ["3.11"] = ("Тексты ошибок сервера и утечки значений", Run311Errors),
        ["3.12"] = ("Пример sales_by_cities.sql", Run312Example),
        ["3.13"] = ("Windows/Linux, культуры и BOM/CRLF в SQL-файлах", Run313Platform),
    };

    public static IReadOnlyList<string> Resolve(string? scenario)
    {
        if (string.IsNullOrWhiteSpace(scenario) || scenario == "core")
            return new[] { "3.2", "3.3" };

        if (scenario == "all")
            return Map.Keys.OrderBy(ParseId).ToArray();

        if (scenario == "real")
            return new[] { "3.2", "3.3", "3.4", "3.6", "3.12" };

        var ids = scenario.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var id in ids)
        {
            if (!Map.ContainsKey(id))
                throw new ArgumentException($"Неизвестный сценарий '{id}'. Доступно: {string.Join(", ", Map.Keys)}.");
        }
        return ids;
    }

    private static double ParseId(string id)
        => double.TryParse(id, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var value) ? value : 0;

    public static async Task<ScenarioResult> ExecuteAsync(ServerTarget server, string version, string id)
    {
        var (title, run) = Map[id];
        var result = await run(server);
        result.Id = id;
        result.Title = title;
        result.ServerKey = server.Key;
        result.ServerVersion = version;
        result.StartedAt = H.UtcNowIso();
        result.Status = result.Probes.Any(p => !p.Ok) ? "fail" : result.Status;
        ResultStore.Save(result);
        Print(result);
        return result;
    }

    private static void Print(ScenarioResult result)
    {
        Console.WriteLine();
        Console.WriteLine($"[{result.Id}] {result.Status} gate={result.GateOk}: {result.Title}");
        foreach (var probe in result.Probes)
        {
            var marker = probe.Ok ? "  ok  " : " FAIL ";
            var extra = probe.Data.Count == 0
                ? ""
                : "  " + string.Join("; ", probe.Data.Select(kv => $"{kv.Key}={kv.Value}"));
            var error = probe.Error is null ? "" : $"  <{probe.ErrorType} code={probe.ErrorCode}> {H.FirstLine(probe.Error)}";
            Console.WriteLine($"{marker}{probe.Name}{extra}{error}");
        }
        foreach (var note in result.Notes)
            Console.WriteLine($"  note: {note}");
        Console.WriteLine($"  saved: {ResultStore.PathFor(result.ServerKey)}");
    }

    private static ScenarioResult New(string id, string title, ServerTarget server)
        => new() { Id = id, Title = title, ServerKey = server.Key, StartedAt = H.UtcNowIso() };

    private static async Task<string> TryScalar(ClickHouseClient client, string sql, QueryOptions? options = null)
    {
        try
        {
            return await H.ScalarString(client, sql, options: options);
        }
        catch (Exception ex)
        {
            return $"ERROR {ex.GetType().Name} code={(ex as ClickHouseServerException)?.ErrorCode}: {H.FirstLine(ex.Message)}";
        }
    }

    private static async Task<string[]> SettingsProbe(ClickHouseClient client)
    {
        var values = new List<string>();
        foreach (var setting in new[]
                 {
                     "readonly", "max_execution_time", "max_memory_usage",
                     "max_result_rows", "max_result_bytes",
                     "join_use_nulls", "http_max_uri_size", "session_timezone",
                 })
        {
            values.Add($"{setting}={await TryScalar(client, $"SELECT getSetting('{setting}')")}");
        }
        return values.ToArray();
    }

    internal static IEnumerable<object[]> KeyRows(int count, long start = 0)
    {
        for (long i = 0; i < count; i++)
        {
            var n = start + i;
            yield return new object[]
            {
                (uint)n,
                (n % 1000000).ToString("D10"),
                DateOnly.FromDateTime(new DateTime(2016, 1, 1).AddDays((int)(n % 3650))),
            };
        }
    }

    internal static IEnumerable<object[]> KeyRowsWithDate(int count, long start = 0)
    {
        for (long i = 0; i < count; i++)
        {
            var n = start + i;
            yield return new object[]
            {
                (uint)n,
                (n % 1000000).ToString("D10"),
                DateOnly.FromDateTime(new DateTime(2016, 1, 1).AddDays((int)((n * 37) % 3650))),
            };
        }
    }
}
