using System.Globalization;
using ClickHouse.Driver;
using Databy.Reports.Services;
using Serilog;

namespace Databy.Reports.Providers.ClickHouse;

/// <summary>Настройки сервера, которые влияют на выполнение отчёта.</summary>
internal sealed record ClickHouseServerProfile(int ReadOnly, string TimeZone, int MaxSessionTimeoutSec);

/// <summary>
/// Короткоживущая сессия отчёта: клиент, профиль сервера, таймауты и KILL.
/// Отдельный безопасный клиент используется, чтобы определить <c>readonly</c>
/// до включения сжатия и JSON-настроек.
/// </summary>
internal sealed class ClickHouseSession : IDisposable
{
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan KillTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Верхняя граница <c>session_timeout</c> по умолчанию на сервере.</summary>
    private const int MaximumSessionTimeoutSec = 3600;

    private readonly ConnectionSettings _connection;
    private readonly ClickHouseClient _client;
    private readonly string? _sessionId;

    private ClickHouseSession(ConnectionSettings connection, ClickHouseClient client,
        ClickHouseServerProfile profile, int timeoutSec, string? sessionId, int sessionTimeoutSec)
    {
        _connection = connection;
        _client = client;
        _sessionId = sessionId;
        Profile = profile;
        TimeoutSec = timeoutSec;
        SessionTimeoutSec = sessionTimeoutSec;
    }

    public ClickHouseClient Client => _client;
    public ClickHouseServerProfile Profile { get; }
    public int TimeoutSec { get; }

    /// <summary>Время простоя, после которого сервер закрывает HTTP-сессию.</summary>
    public int SessionTimeoutSec { get; }

    public string? SessionId => _sessionId;

    /// <summary>Под readonly = 1 сервер запрещает менять max_execution_time.</summary>
    public bool SupportsMaxExecutionTime => Profile.ReadOnly != 1;

    public QueryOptions CreateOptions(string queryId, bool joinUseNulls = false) => new()
    {
        QueryId = queryId,
        MaxExecutionTime = SupportsMaxExecutionTime ? TimeSpan.FromSeconds(TimeoutSec) : null,
        CustomSettings = BuildCustomSettings(joinUseNulls)
    };

    /// <summary>
    /// Параметры бинарной вставки в сессионную временную таблицу. Параллелизм
    /// запрещён сервером, поэтому батчи отправляются строго последовательно.
    /// </summary>
    public InsertOptions CreateInsertOptions(IReadOnlyDictionary<string, string> columnTypes,
        int batchSize, string queryId) => new()
        {
            QueryId = queryId,
            UseSession = _sessionId is not null,
            SessionId = _sessionId,
            MaxDegreeOfParallelism = 1,
            BatchSize = batchSize,
            ColumnTypes = columnTypes,
            CustomSettings = BuildCustomSettings(joinUseNulls: false),
            MaxExecutionTime = SupportsMaxExecutionTime ? TimeSpan.FromSeconds(TimeoutSec) : null
        };

    private IDictionary<string, object>? BuildCustomSettings(bool joinUseNulls)
    {
        if (_sessionId is null && !joinUseNulls) return null;

        var settings = new Dictionary<string, object>(StringComparer.Ordinal);
        if (_sessionId is not null)
        {
            // Продлеваем жизнь сессии на время отчёта; значение ограничено
            // серверным max_session_timeout (по умолчанию 3600 секунд).
            settings["session_timeout"] = SessionTimeoutSec;
        }
        if (joinUseNulls) settings["join_use_nulls"] = 1;
        return settings;
    }

    public static async Task<ClickHouseSession> OpenAsync(ConnectionSettings connection,
        int timeoutSec, CancellationToken cancellationToken)
    {
        timeoutSec = Math.Max(1, timeoutSec);

        ClickHouseServerProfile profile;
        using (var probe = ClickHouseClientFactory.Create(connection, ProbeTimeout, readonlyMode: 1))
        {
            profile = await ReadProfileAsync(probe, cancellationToken);
        }

        var httpTimeout = TimeSpan.FromSeconds(timeoutSec + 15.0);
        var client = ClickHouseClientFactory.Create(connection, httpTimeout, profile.ReadOnly);
        return new ClickHouseSession(connection, client, profile, timeoutSec, null, 0);
    }

    /// <summary>
    /// Открывает клиент с уникальной HTTP-сессией. Временная таблица списка
    /// видна только внутри этой сессии, поэтому <c>session_id</c> создаётся
    /// на каждый запуск отчёта.
    /// </summary>
    public static async Task<ClickHouseSession> OpenSessionAsync(ConnectionSettings connection,
        int timeoutSec, CancellationToken cancellationToken)
    {
        timeoutSec = Math.Max(1, timeoutSec);

        ClickHouseServerProfile profile;
        using (var probe = ClickHouseClientFactory.Create(connection, ProbeTimeout, readonlyMode: 1))
        {
            profile = await ReadProfileAsync(probe, cancellationToken);
        }

        var sessionId = "databy-" + Guid.NewGuid().ToString("N");
        var maxSessionTimeoutSec = profile.MaxSessionTimeoutSec > 0
            ? profile.MaxSessionTimeoutSec
            : MaximumSessionTimeoutSec;
        var requiredSessionTimeoutSec = timeoutSec + 30;
        if (requiredSessionTimeoutSec > maxSessionTimeoutSec)
        {
            throw new InvalidOperationException(
                $"ClickHouse ограничивает время жизни сессии max_session_timeout = {maxSessionTimeoutSec} с, " +
                $"а отчёту нужно не меньше {requiredSessionTimeoutSec} с (timeout_sec = {timeoutSec}). " +
                "Увеличьте max_session_timeout пользователя ClickHouse или уменьшите timeout_sec отчёта");
        }

        // Запас нужен, чтобы сессия не закрылась между вставкой ключей и запросом.
        var sessionTimeoutSec = Math.Clamp(
            Math.Max(requiredSessionTimeoutSec, 60), requiredSessionTimeoutSec, maxSessionTimeoutSec);
        var httpTimeout = TimeSpan.FromSeconds(timeoutSec + 15.0);
        var client = ClickHouseClientFactory.Create(connection, httpTimeout, profile.ReadOnly, sessionId);
        return new ClickHouseSession(connection, client, profile, timeoutSec, sessionId, sessionTimeoutSec);
    }

    private static async Task<ClickHouseServerProfile> ReadProfileAsync(ClickHouseClient client,
        CancellationToken cancellationToken)
    {
        const string sql =
            "SELECT getSetting('readonly') AS ro, timezone() AS tz, " +
            "getSettingOrDefault('max_session_timeout', 3600) AS max_session_timeout";
        try
        {
            await using var reader = await client.ExecuteReaderAsync(
                sql, null, new QueryOptions { QueryId = ClickHouseQueryIds.New() }, cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                throw new InvalidOperationException("ClickHouse не вернул профиль сервера");

            var readOnly = reader.IsDBNull(0)
                ? 0
                : Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture);
            var timeZone = reader.IsDBNull(1)
                ? ""
                : Convert.ToString(reader.GetValue(1), CultureInfo.InvariantCulture) ?? "";
            if (string.IsNullOrWhiteSpace(timeZone))
                throw new InvalidOperationException("ClickHouse не вернул часовую зону сервера");

            var maxSessionTimeout = reader.IsDBNull(2)
                ? 0
                : Convert.ToInt32(reader.GetValue(2), CultureInfo.InvariantCulture);

            return new ClickHouseServerProfile(readOnly, timeZone.Trim(), maxSessionTimeout);
        }
        catch (ClickHouseServerException exception)
        {
            throw ClickHouseErrorMapper.Map(exception);
        }
    }

    /// <summary>
    /// Гасит серверный запрос по QueryId. Ошибка KILL намеренно не заменяет
    /// исходную отмену и логируется без текста SQL и значений.
    /// </summary>
    /// <param name="prefix">
    /// Для составных запросов (бинарная вставка добавляет к QueryId суффикс)
    /// гасит все запросы с указанным префиксом.
    /// </param>
    public async Task KillAsync(string queryId, bool prefix = false)
    {
        try
        {
            using var client = ClickHouseClientFactory.Create(_connection, KillTimeout, readonlyMode: 1);
            var escaped = queryId.Replace("'", "''", StringComparison.Ordinal);
            var condition = prefix
                ? $"query_id LIKE '{escaped}%'"
                : $"query_id = '{escaped}'";
            await using var reader = await client.ExecuteReaderAsync(
                $"KILL QUERY WHERE {condition} SYNC",
                null,
                new QueryOptions { QueryId = ClickHouseQueryIds.New() },
                CancellationToken.None);
            while (await reader.ReadAsync(CancellationToken.None))
            {
                // Результат KILL не нужен: важен сам факт SYNC-завершения.
            }
        }
        catch (Exception exception)
        {
            Log.Warning("ClickHouse: KILL QUERY для {QueryId} не выполнен ({ErrorType})",
                queryId, exception.GetType().Name);
        }
    }

    public void Dispose() => _client.Dispose();
}
