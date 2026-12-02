using System.Globalization;
using ClickHouse.Driver;
using Databy.Reports.Services;
using Serilog;

namespace Databy.Reports.Providers.ClickHouse;

/// <summary>Настройки сервера, которые влияют на выполнение отчёта.</summary>
internal sealed record ClickHouseServerProfile(int ReadOnly, string TimeZone);

/// <summary>
/// Короткоживущая сессия отчёта: клиент, профиль сервера, таймауты и KILL.
/// Отдельный безопасный клиент используется, чтобы определить <c>readonly</c>
/// до включения сжатия и JSON-настроек.
/// </summary>
internal sealed class ClickHouseSession : IDisposable
{
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan KillTimeout = TimeSpan.FromSeconds(10);

    private readonly ConnectionSettings _connection;
    private readonly ClickHouseClient _client;

    private ClickHouseSession(ConnectionSettings connection, ClickHouseClient client,
        ClickHouseServerProfile profile, int timeoutSec)
    {
        _connection = connection;
        _client = client;
        Profile = profile;
        TimeoutSec = timeoutSec;
    }

    public ClickHouseClient Client => _client;
    public ClickHouseServerProfile Profile { get; }
    public int TimeoutSec { get; }

    /// <summary>Под readonly = 1 сервер запрещает менять max_execution_time.</summary>
    public bool SupportsMaxExecutionTime => Profile.ReadOnly != 1;

    public QueryOptions CreateOptions(string queryId) => new()
    {
        QueryId = queryId,
        MaxExecutionTime = SupportsMaxExecutionTime ? TimeSpan.FromSeconds(TimeoutSec) : null
    };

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
        return new ClickHouseSession(connection, client, profile, timeoutSec);
    }

    private static async Task<ClickHouseServerProfile> ReadProfileAsync(ClickHouseClient client,
        CancellationToken cancellationToken)
    {
        const string sql = "SELECT getSetting('readonly') AS ro, timezone() AS tz";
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

            return new ClickHouseServerProfile(readOnly, timeZone.Trim());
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
    public async Task KillAsync(string queryId)
    {
        try
        {
            using var client = ClickHouseClientFactory.Create(_connection, KillTimeout, readonlyMode: 1);
            var escaped = queryId.Replace("'", "''", StringComparison.Ordinal);
            await using var reader = await client.ExecuteReaderAsync(
                $"KILL QUERY WHERE query_id = '{escaped}' SYNC",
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
