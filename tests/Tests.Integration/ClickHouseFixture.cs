using ClickHouse.Driver;
using ClickHouse.Driver.ADO;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using Xunit;

namespace Tests.Integration;

/// <summary>
/// Один контейнер ClickHouse на весь T2-набор. Пользователь приложения работает
/// с профилем readonly = 2; отдельный пользователь readonly = 1 проверяет
/// безопасный режим без сжатия и JSON-настроек.
/// </summary>
public sealed class ClickHouseFixture : IAsyncLifetime
{
    public const string AdminUser = "databy_admin";
    public const string AdminPassword = "databy_admin";
    public const string ReadOnlyUser = "databy_ro2";
    public const string ReadOnlyPassword = "databy_ro2";
    public const string ReadOnlyOnceUser = "databy_ro1";
    public const string ReadOnlyOncePassword = "databy_ro1";

    private const int HttpPort = 8123;

    public ClickHouseFixture()
        : this(Environment.GetEnvironmentVariable("CLICKHOUSE_TEST_VERSION") ?? "25.9")
    {
    }

    private ClickHouseFixture(string version)
    {
        Version = version;
        Container = new ContainerBuilder()
            .WithImage($"clickhouse/clickhouse-server:{version}")
            .WithEnvironment("TZ", "Europe/Moscow")
            .WithEnvironment("CLICKHOUSE_USER", AdminUser)
            .WithEnvironment("CLICKHOUSE_PASSWORD", AdminPassword)
            .WithEnvironment("CLICKHOUSE_DEFAULT_ACCESS_MANAGEMENT", "1")
            .WithPortBinding(HttpPort, true)
            .WithWaitStrategy(Wait.ForUnixContainer()
                .UntilHttpRequestIsSucceeded(request => request.ForPort(HttpPort).ForPath("/ping")))
            .Build();
    }

    public string Version { get; }
    public IContainer Container { get; }
    public string TempDirectory { get; } = Path.Combine(Path.GetTempPath(), "databy-t2-" + Guid.NewGuid().ToString("N"));
    public IReadOnlySet<string> StagedFilesAtStart { get; private set; } =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    public string AdminConnectionString =>
        ConnectionString(Container.GetMappedPublicPort(HttpPort), "default", AdminUser, AdminPassword);
    public string ReadOnlyConnectionString =>
        ConnectionString(Container.GetMappedPublicPort(HttpPort), "reports", ReadOnlyUser, ReadOnlyPassword);
    public string ReadOnlyOnceConnectionString =>
        ConnectionString(Container.GetMappedPublicPort(HttpPort), "reports", ReadOnlyOnceUser, ReadOnlyOncePassword);

    /// <summary>Отдельный контейнер указанной версии для локальной проверки матрицы.</summary>
    public static ClickHouseFixture ForVersion(string version) => new(version);

    public async Task InitializeAsync()
    {
        StagedFilesAtStart = TempStageTracker.Snapshot();
        Directory.CreateDirectory(TempDirectory);
        await Container.StartAsync();

        using var admin = CreateClient(AdminConnectionString);
        var schema = await File.ReadAllTextAsync(
            Path.Combine(AppContext.BaseDirectory, "clickhouse", "schema.sql"));
        foreach (var statement in SplitStatements(schema))
            await admin.ExecuteNonQueryAsync(statement);

        foreach (var statement in SplitStatements(TypesTable))
            await admin.ExecuteNonQueryAsync(statement);
        await admin.ExecuteNonQueryAsync(TypesInsert);
        foreach (var statement in SplitStatements(SalesView))
            await admin.ExecuteNonQueryAsync(statement);
        foreach (var statement in UsersAndGrants)
            await admin.ExecuteNonQueryAsync(statement);
    }

    public async Task DisposeAsync()
    {
        await Container.DisposeAsync();
        try { Directory.Delete(TempDirectory, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    public ClickHouseClient CreateClient(string connectionString)
    {
        var builder = new ClickHouseConnectionStringBuilder(connectionString)
        {
            Timeout = TimeSpan.FromSeconds(30)
        };
        builder.JsonReadMode = JsonReadMode.None;
        builder.JsonWriteMode = JsonWriteMode.None;
        return new ClickHouseClient(builder.ToSettings());
    }

    private static string ConnectionString(int port, string database, string user, string password) =>
        $"Host=localhost;Port={port};Protocol=http;Database={database};" +
        $"Username={user};Password={password}";

    private static IEnumerable<string> SplitStatements(string sql) =>
        sql.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(statement => statement.Length > 0 && statement.Any(char.IsLetter));

    private const string TypesTable = """
        DROP TABLE IF EXISTS reports.type_samples;
        CREATE TABLE reports.type_samples
        (
            id UInt32,
            d Date,
            d32 Date32,
            dt DateTime,
            dt64 DateTime64(3),
            dt_msk DateTime('Europe/Moscow'),
            dt64_msk DateTime64(3, 'Europe/Moscow'),
            dec_18 Decimal(18, 2),
            dec_38 Decimal(38, 10),
            f64 Float64,
            i128 Int128,
            u256 UInt256,
            nullable_text Nullable(String),
            lc LowCardinality(String),
            e Enum8('alpha' = 1, 'beta' = 2),
            fixed FixedString(4),
            flag Bool,
            uid UUID,
            ip4 IPv4,
            ip6 IPv6,
            arr Array(Int32),
            m Map(String, Int32),
            tup Tuple(Int32, String)
        )
        ENGINE = MergeTree
        ORDER BY id
        """;

    private const string TypesInsert = """
        INSERT INTO reports.type_samples
        (
            id, d, d32, dt, dt64, dt_msk, dt64_msk, dec_18, dec_38, f64, i128, u256,
            nullable_text, lc, e, fixed, flag, uid, ip4, ip6, arr, m, tup
        )
        VALUES
        (
            1,
            '2026-10-07',
            '2026-10-07',
            toDateTime('2026-10-07 09:34:56', 'UTC'),
            toDateTime64('2026-10-07 09:34:56.789', 3, 'UTC'),
            toDateTime('2026-10-07 12:34:56', 'Europe/Moscow'),
            toDateTime64('2026-10-07 12:34:56.789', 3, 'Europe/Moscow'),
            1234.50,
            12345678901234567890.1234567890,
            1.25,
            -170141183460469231731687303715884105728,
            115792089237316195423570985008687907853269984665640564039457584007913129639935,
            NULL,
            'low',
            'beta',
            'ab',
            true,
            '123e4567-e89b-12d3-a456-426614174000',
            '192.168.1.1',
            '2001:db8::1',
            [1, 2, 3],
            map('a', 1, 'b', 2),
            tuple(7, 't')
        )
        """;

    private const string SalesView = """
        DROP VIEW IF EXISTS reports.v_sales_by_period;
        CREATE VIEW reports.v_sales_by_period AS
        SELECT
            region,
            sold_at,
            product,
            quantity,
            unit_price,
            quantity * unit_price AS total
        FROM reports.demo_sales
        WHERE sold_at BETWEEN {p_from:Date} AND {p_to:Date}
        ORDER BY sold_at
        """;

    private static readonly string[] UsersAndGrants =
    [
        $"DROP USER IF EXISTS {ReadOnlyUser}",
        $"CREATE USER {ReadOnlyUser} IDENTIFIED WITH plaintext_password BY '{ReadOnlyPassword}' " +
        "SETTINGS readonly = 2, max_execution_time = 60, max_memory_usage = 4000000000, " +
        "max_result_rows = 1000000, max_result_bytes = 1000000000",
        $"GRANT SELECT ON reports.* TO {ReadOnlyUser}",
        $"GRANT SELECT ON demo.* TO {ReadOnlyUser}",
        $"GRANT SELECT ON system.processes TO {ReadOnlyUser}",
        $"GRANT CREATE TEMPORARY TABLE ON *.* TO {ReadOnlyUser}",
        $"DROP USER IF EXISTS {ReadOnlyOnceUser}",
        $"CREATE USER {ReadOnlyOnceUser} IDENTIFIED WITH plaintext_password BY '{ReadOnlyOncePassword}' " +
        "SETTINGS readonly = 1, max_execution_time = 60, max_memory_usage = 4000000000, " +
        "max_result_rows = 1000000, max_result_bytes = 1000000000",
        $"GRANT SELECT ON reports.* TO {ReadOnlyOnceUser}",
        $"GRANT SELECT ON demo.* TO {ReadOnlyOnceUser}",
        $"GRANT SELECT ON system.processes TO {ReadOnlyOnceUser}"
    ];
}

[CollectionDefinition(Name)]
public sealed class ClickHouseCollection : ICollectionFixture<ClickHouseFixture>
{
    public const string Name = "clickhouse-t2";
}
