using Databy.Spike.ClickHouse;

var cliArgs = Environment.GetCommandLineArgs().Skip(1).ToArray();
var command = cliArgs.FirstOrDefault()?.ToLowerInvariant();

if (command is null or "help" or "-h" or "--help")
{
    PrintUsage();
    return 0;
}

var options = ParseOptions(cliArgs.Skip(1).ToArray());

try
{
    switch (command)
    {
        case "init":
            return await InitAsync(options);
        case "seed":
            return await SeedAsync(options);
        case "run":
            return await RunAsync(options);
        case "real":
            return await RunAsync(options with { Server = "real", Scenario = "real" });
        case "status":
            ResultStore.DumpAll();
            return 0;
        default:
            Console.Error.WriteLine($"Неизвестная команда '{command}'.");
            PrintUsage();
            return 1;
    }
}
catch (Exception ex)
{
    Console.Error.WriteLine($"ОШИБКА: {ex.GetType().FullName}: {ex.Message}");
    if (ex.InnerException is not null)
        Console.Error.WriteLine($"  inner: {ex.InnerException.GetType().FullName}: {ex.InnerException.Message}");
    return 2;
}

static async Task<int> InitAsync(Options options)
{
    var servers = SpikeEnv.Select(options.Server).Where(x => !x.IsReal).ToList();
    var withOrgs = !options.NoOrgs;

    foreach (var server in servers)
    {
        Console.WriteLine($"== init {server.Display} ==");
        using var admin = SpikeEnv.Admin(server);
        Console.WriteLine($"   version: {await H.ScalarString(admin, "SELECT version()")}");
        Console.WriteLine($"   timezone: {await H.ScalarString(admin, "SELECT timezone()")}");
        var schema = await H.ExecFileAsync(admin, Path.Combine(SpikeEnv.SqlDir, "01_schema.sql"));
        Console.WriteLine($"   01_schema.sql: {schema} statement(s)");
        if (withOrgs)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var orgs = await H.ExecFileAsync(admin, Path.Combine(SpikeEnv.SqlDir, "02_orgs.sql"));
            sw.Stop();
            Console.WriteLine($"   02_orgs.sql: {orgs} statement(s), {sw.Elapsed.TotalSeconds:0.0} s");
            Console.WriteLine($"   demo.orgs rows: {await H.ScalarString(admin, "SELECT count() FROM demo.orgs")}");
        }
    }

    return 0;
}

static async Task<int> SeedAsync(Options options)
{
    var servers = SpikeEnv.Select(options.Server).Where(x => !x.IsReal).ToList();
    foreach (var server in servers)
    {
        Console.WriteLine($"== seed {server.Display} ==");
        using var admin = SpikeEnv.Admin(server);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var statements = await H.ExecFileAsync(admin, Path.Combine(SpikeEnv.SqlDir, "02_orgs.sql"));
        sw.Stop();
        Console.WriteLine($"   02_orgs.sql: {statements} statement(s), {sw.Elapsed.TotalSeconds:0.0} s");
        Console.WriteLine($"   demo.orgs rows: {await H.ScalarString(admin, "SELECT count() FROM demo.orgs")}");
    }
    return 0;
}

static async Task<int> RunAsync(Options options)
{
    var scenarioArg = options.Scenario ?? "core";
    var plan = Scenarios.Resolve(scenarioArg);
    var servers = SpikeEnv.Select(options.Server).ToList();
    if (servers.Count == 0)
        throw new InvalidOperationException("Не выбран ни один сервер.");

    foreach (var server in servers)
    {
        var version = await GetVersionAsync(server);
        Console.WriteLine($"== run {scenarioArg} on {server.Display}; version={version} ==");

        var gateIds = new[] { "3.2", "3.3" };
        var gateResults = new List<ScenarioResult>();

        // 3.2 и 3.3 — обязательный вход. Если они не проходят, остальные
        // сценарии не запускаются без явного --force.
        foreach (var gateId in gateIds.Where(id => plan.Contains(id)))
        {
            var result = await Scenarios.ExecuteAsync(server, version, gateId);
            gateResults.Add(result);
        }

        var gateFailed = gateResults.Any(x => !x.GateOk || x.Status == "fail");
        if (gateFailed && !options.Force)
        {
            Console.WriteLine();
            Console.WriteLine("ОСТАНОВ: сценарии 3.2/3.3 не подтвердили базовые допущения.");
            Console.WriteLine("Остальные пункты не запускались. Нужно обсуждение до продолжения.");
            Console.WriteLine("Для принудительного продолжения: --force");
            return 3;
        }

        foreach (var id in plan.Where(id => !gateIds.Contains(id)))
            await Scenarios.ExecuteAsync(server, version, id);
    }

    return 0;
}

static async Task<string> GetVersionAsync(ServerTarget server)
{
    using var client = server.IsReal ? SpikeEnv.Real(server) : SpikeEnv.Admin(server);
    return await H.ScalarString(client, "SELECT version()");
}

static Options ParseOptions(string[] argv)
{
    var options = new Options();
    for (var i = 0; i < argv.Length; i++)
    {
        var arg = argv[i];
        switch (arg)
        {
            case "--server":
                options = options with { Server = argv[++i] };
                break;
            case "--force":
                options = options with { Force = true };
                break;
            case "--no-orgs":
                options = options with { NoOrgs = true };
                break;
            default:
                if (arg.StartsWith("--"))
                    throw new ArgumentException($"Неизвестный параметр '{arg}'.");
                options = options with { Scenario = arg };
                break;
        }
    }
    return options;
}

static void PrintUsage()
{
    Console.WriteLine("""
        Databy ClickHouse spike (TASK-030)

        Команды:
          dotnet run -- init  [--server 259|268|all] [--no-orgs]
          dotnet run -- seed  [--server 259|268|all]
          dotnet run -- run   [core|all|3.1|3.2|...|3.13] [--server 259|268|all] [--force]
          dotnet run -- real  [--force]
          dotnet run -- status

        Переменные:
          SPIKE_CH_REAL   строка подключения реального сервера (не коммитится)
          SPIKE_REPO_ROOT корень репозитория (обычно определяется автоматически)

        Сценарии:
          3.1  параметры и лимит URI
          3.2  сессия и временная таблица (readonly = 2)
          3.3  профили readonly = 1 / readonly = 2 и лимиты
          3.4  отмена запроса и KILL QUERY
          3.5  параметризованное представление
          3.6  типы результата
          3.7  1 млн строк x 12 колонок
          3.8  ASOF / INNER JOIN
          3.9  LEFT JOIN и NULL
          3.10 HTTP-лимиты и клиентские настройки
          3.11 тексты ошибок
          3.12 пример sales_by_cities.sql
          3.13 Windows/Linux и культуры
        """);
}

public sealed record Options
{
    public string? Server { get; init; }
    public string? Scenario { get; init; }
    public bool Force { get; init; }
    public bool NoOrgs { get; init; }
}
