using System.Diagnostics;
using ClickHouse.Driver;
using Databy.Spike.ClickHouse;

namespace Databy.Spike.ClickHouse;

public static partial class Scenarios
{
    public static async Task<ScenarioResult> Run34Cancel(ServerTarget server)
    {
        var result = New("3.4", "Отмена запроса, KILL QUERY и права readonly = 2", server);
        using var ro2 = SpikeEnv.Ro2(server);
        using var admin = SpikeEnv.Admin(server);

        // 1. Клиентская отмена: CancellationToken закрывает HTTP-соединение.
        // Сжатие отключено: иначе драйвер может не разобрать ответ на убитый запрос.
        var cancelQueryId = "spike-cancel-" + Guid.NewGuid().ToString("N");
        var cancelOptions = new QueryOptions
        {
            QueryId = cancelQueryId,
            MaxExecutionTime = TimeSpan.FromSeconds(30),
            AcceptEncoding = "identity",
        };
        var sw = Stopwatch.StartNew();
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await H.ScalarString(ro2,
                "SELECT count() FROM numbers(1000000000000)",
                options: cancelOptions,
                cancellationToken: cts.Token);
            result.Fail("client-cancel", new InvalidOperationException("Запрос завершился до отмены."));
        }
        catch (Exception ex)
        {
            sw.Stop();
            result.Add("client-cancel",
                ("exception", ex.GetType().FullName),
                ("ms_to_cancel", sw.ElapsedMilliseconds),
                ("message", H.FirstLine(ex.Message)));
        }

        // Опрашиваем system.processes до 10 секунд: успевает ли сервер
        // заметить оборванное HTTP-соединение.
        await Task.Delay(1000);
        var cancelPolls = new List<string>();
        var stillRunning = "?";
        for (var i = 1; i <= 10; i++)
        {
            await Task.Delay(1000);
            stillRunning = await TryScalar(admin,
                $"SELECT count() FROM system.processes WHERE query_id = '{cancelQueryId}'");
            cancelPolls.Add($"{i}s={stillRunning}");
            if (stillRunning == "0")
                break;
        }
        result.Add("client-cancel-server-state",
            ("query_id", cancelQueryId),
            ("processes", stillRunning),
            ("polls", string.Join(", ", cancelPolls)));

        // Если HTTP-обрыв не остановил запрос, добиваем KILL QUERY от того же
        // readonly = 2 пользователя.
        if (stillRunning != "0")
        {
            result.Add(await H.Observe(
                "client-cancel-followup-kill",
                async () =>
                {
                    var rows = await H.Rows(ro2,
                        $"KILL QUERY WHERE query_id = '{cancelQueryId}' SYNC");
                    return rows.Count == 0 ? "no rows" : string.Join("|", rows[0]);
                }));
            await Task.Delay(1000);
            var afterKill = await TryScalar(admin,
                $"SELECT count() FROM system.processes WHERE query_id = '{cancelQueryId}'");
            result.Add("client-cancel-after-kill", ("processes", afterKill));
        }

        // 2. KILL QUERY суперпользователем.
        var killQueryId = "spike-kill-" + Guid.NewGuid().ToString("N");
        var killOptions = new QueryOptions
        {
            QueryId = killQueryId,
            MaxExecutionTime = TimeSpan.FromSeconds(30),
            AcceptEncoding = "identity",
        };
        var longTask = ro2.ExecuteScalarAsync(
            "SELECT count() FROM numbers(1000000000000)",
            options: killOptions);
        await Task.Delay(1000);
        try
        {
            var killRows = await H.Rows(admin,
                $"KILL QUERY WHERE query_id = '{killQueryId}' SYNC");
            result.Add("admin-kill-query",
                ("rows", killRows.Count),
                ("result", killRows.Count == 0 ? "" : string.Join("|", killRows[0])));
        }
        catch (Exception ex)
        {
            result.Fail("admin-kill-query", ex);
        }

        try
        {
            var value = await longTask.WaitAsync(TimeSpan.FromSeconds(10));
            result.Add("admin-kill-query-task", ("outcome", "completed"), ("value", H.Format(value)));
        }
        catch (Exception ex)
        {
            result.Add("admin-kill-query-task",
                ("outcome", "error"),
                ("exception", ex.GetType().FullName),
                ("message", H.FirstLine(ex.Message)));
        }

        // 3. Может ли readonly = 2 сам убить свой запрос?
        var selfKillQueryId = "spike-selfkill-" + Guid.NewGuid().ToString("N");
        var selfKillOptions = new QueryOptions
        {
            QueryId = selfKillQueryId,
            MaxExecutionTime = TimeSpan.FromSeconds(30),
            AcceptEncoding = "identity",
        };
        var selfTask = ro2.ExecuteScalarAsync(
            "SELECT count() FROM numbers(1000000000000)",
            options: selfKillOptions);
        await Task.Delay(1000);
        using (var ro2b = SpikeEnv.Ro2(server))
        {
            result.Add(await H.Observe(
                "ro2-kill-own-query",
                async () =>
                {
                    var rows = await H.Rows(ro2b,
                        $"KILL QUERY WHERE query_id = '{selfKillQueryId}' SYNC");
                    return rows.Count == 0 ? "no rows" : string.Join("|", rows[0]);
                },
                ("query_id", selfKillQueryId)));
        }

        try
        {
            await selfTask.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch
        {
            try
            {
                await H.Rows(admin, $"KILL QUERY WHERE query_id = '{selfKillQueryId}' SYNC");
            }
            catch
            {
                // ignore cleanup errors
            }
        }

        // 4. Отмена во время чтения потока.
        var streamQueryId = "spike-stream-" + Guid.NewGuid().ToString("N");
        try
        {
            using var cts = new CancellationTokenSource();
            using var reader = await ro2.ExecuteReaderAsync(
                "SELECT number FROM numbers(1000000000)",
                options: new QueryOptions { QueryId = streamQueryId },
                cancellationToken: cts.Token);
            for (var i = 0; i < 10 && reader.Read(); i++)
            {
                // читаем несколько строк
            }
            cts.Cancel();
            var read = reader.Read();
            result.Add("stream-cancel", ("outcome", read ? "row-read-after-cancel" : "ended"));
        }
        catch (Exception ex)
        {
            result.Add("stream-cancel",
                ("exception", ex.GetType().FullName),
                ("message_is_binary", IsProbablyBinary(ex.Message)),
                ("message", IsProbablyBinary(ex.Message) ? "<binary>" : H.FirstLine(ex.Message)));
        }

        await Task.Delay(1000);
        var streamState = await TryScalar(admin,
            $"SELECT count() FROM system.processes WHERE query_id = '{streamQueryId}'");
        result.Add("stream-cancel-server-state",
            ("query_id", streamQueryId),
            ("processes", streamState));

        return result;
    }

    public static async Task<ScenarioResult> Run310HttpLimits(ServerTarget server)
    {
        var result = New("3.10", "HTTP-лимиты, таймаут и клиентские настройки", server);
        using var ro2 = SpikeEnv.Ro2(server);

        result.Add("settings",
            ("max_execution_time", await TryScalar(ro2, "SELECT getSetting('max_execution_time')")),
            ("max_memory_usage", await TryScalar(ro2, "SELECT getSetting('max_memory_usage')")),
            ("max_result_rows", await TryScalar(ro2, "SELECT getSetting('max_result_rows')")),
            ("max_result_bytes", await TryScalar(ro2, "SELECT getSetting('max_result_bytes')")));

        result.Add(await H.CaptureError(
            "timeout",
            async () =>
            {
                var options = new QueryOptions { MaxExecutionTime = TimeSpan.FromSeconds(2) };
                var sw = Stopwatch.StartNew();
                try
                {
                    await H.ScalarString(ro2, "SELECT count() FROM numbers(10000000000000)", options: options);
                }
                catch
                {
                    result.Add("timeout-elapsed", ("ms", sw.ElapsedMilliseconds));
                    throw;
                }
            }));

        result.Add(await H.CaptureError(
            "memory-limit",
            async () =>
            {
                var options = new QueryOptions
                {
                    CustomSettings = new Dictionary<string, object>
                    {
                        ["max_memory_usage"] = 100_000_000,
                        ["max_bytes_before_external_group_by"] = 0,
                    },
                };
                var sw = Stopwatch.StartNew();
                try
                {
                    await H.ScalarString(ro2, "SELECT groupArray(number) FROM numbers(50000000)", options: options);
                }
                catch
                {
                    result.Add("memory-limit-elapsed", ("ms", sw.ElapsedMilliseconds));
                    throw;
                }
            }));

        result.Add(await H.CaptureError(
            "max-result-rows",
            async () =>
            {
                var options = new QueryOptions
                {
                    CustomSettings = new Dictionary<string, object>
                    {
                        ["max_result_rows"] = 100,
                        ["result_overflow_mode"] = "throw",
                    },
                };
                await H.Rows(ro2, "SELECT number FROM numbers(10000)", options: options);
            }));

        result.Add(await H.CaptureError(
            "max-result-bytes",
            async () =>
            {
                var options = new QueryOptions
                {
                    CustomSettings = new Dictionary<string, object>
                    {
                        ["max_result_bytes"] = 1_000,
                        ["result_overflow_mode"] = "throw",
                    },
                };
                await H.Rows(ro2, "SELECT number FROM numbers(10000)", options: options);
            },
            ("note", "repeat('x',100) не срабатывает: константная колонка считается один раз")));

        // Сжатие: штатное и явное отключение, неподдерживаемый кодек.
        result.Add(await H.Observe(
            "accept-encoding-identity",
            async () => await H.ScalarString(ro2, "SELECT 42",
                options: new QueryOptions { AcceptEncoding = "identity" })));
        result.Add(await H.CaptureError(
            "accept-encoding-snappy",
            async () => await H.ScalarString(ro2, "SELECT 42",
                options: new QueryOptions { AcceptEncoding = "snappy" })));

        // readonly = 2 разрешает менять настройки запроса.
        result.Add(await H.Observe(
            "ro2-change-setting",
            async () => await H.ScalarString(ro2, "SELECT getSetting('max_threads')",
                options: new QueryOptions
                {
                    CustomSettings = new Dictionary<string, object> { ["max_threads"] = 2 },
                }),
            ("expected", "2")));

        return result;
    }

    private static bool IsProbablyBinary(string text)
        => text.Any(c => char.IsControl(c) && c != '\r' && c != '\n' && c != '\t');
}
