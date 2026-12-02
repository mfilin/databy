using System.Diagnostics;
using ClickHouse.Driver;
using ClickHouse.Driver.ADO.Parameters;
using Databy.Spike.ClickHouse;

namespace Databy.Spike.ClickHouse;

public static partial class Scenarios
{
    public static async Task<ScenarioResult> Run32Sessions(ServerTarget server)
    {
        var result = New("3.2", "Сессия и временная таблица под readonly = 2", server);
        var gate = true;

        var sessionId = "spike-" + Guid.NewGuid().ToString("N");
        using var ro2 = SpikeEnv.Ro2(server, useSession: true, sessionId: sessionId);

        result.Add("session",
            ("user", server.IsReal ? "(из SPIKE_CH_REAL)" : "spike_ro2"),
            ("session_id", sessionId),
            ("use_session", true));
        result.Add("settings", ("values", string.Join("; ", await SettingsProbe(ro2))));

        try
        {
            await ro2.ExecuteNonQueryAsync(
                "CREATE TEMPORARY TABLE input_keys (row_id UInt32, p_inn String, p_date Date)");
            result.Add("create-temp-table", ("sql", "CREATE TEMPORARY TABLE input_keys (...)"), ("result", "ok"));
        }
        catch (Exception ex)
        {
            result.Fail("create-temp-table", ex);
            result.GateOk = false;
            return result;
        }

        try
        {
            var sw = Stopwatch.StartNew();
            await ro2.InsertBinaryAsync(
                "input_keys",
                new[] { "row_id", "p_inn", "p_date" },
                KeyRows(100));
            sw.Stop();
            result.Add("insert-100", ("rows", 100), ("ms", sw.ElapsedMilliseconds));
        }
        catch (Exception ex)
        {
            result.Fail("insert-100", ex);
            gate = false;
        }

        var count100 = await TryScalar(ro2, "SELECT count() FROM input_keys");
        result.Add("count-100", ("count", count100));
        if (count100 != "100")
            gate = false;

        var sample = await TryScalar(ro2,
            "SELECT toString(row_id) || '|' || p_inn || '|' || toString(p_date) FROM input_keys ORDER BY row_id LIMIT 1");
        result.Add("sample-row", ("value", sample));

        try
        {
            await ro2.ExecuteNonQueryAsync(
                "CREATE TEMPORARY TABLE input_keys_100k (row_id UInt32, p_inn String, p_date Date)");
            var sw = Stopwatch.StartNew();
            await ro2.InsertBinaryAsync(
                "input_keys_100k",
                new[] { "row_id", "p_inn", "p_date" },
                KeyRows(100_000));
            sw.Stop();
            var count = await TryScalar(ro2, "SELECT count() FROM input_keys_100k");
            result.Add("insert-100k",
                ("rows", 100_000),
                ("count", count),
                ("ms", sw.ElapsedMilliseconds),
                ("rows_per_sec", sw.Elapsed.TotalSeconds > 0 ? (long)(100_000 / sw.Elapsed.TotalSeconds) : 0));
            if (count != "100000")
                gate = false;
        }
        catch (Exception ex)
        {
            result.Fail("insert-100k", ex);
            gate = false;
        }

        // Вторая сессия не должна видеть временную таблицу первой.
        using (var other = SpikeEnv.Ro2(server, useSession: true, sessionId: "spike-other-" + Guid.NewGuid().ToString("N")))
        {
            var probe = await H.CaptureError(
                "other-session-cannot-see-temp",
                async () => await H.ScalarString(other, "SELECT count() FROM input_keys"));
            result.Add(probe);
        }

        // Без session_id CREATE TEMPORARY TABLE может выполниться, но живёт
        // только внутри одного HTTP-запроса и следующему запросу уже не видна.
        using (var noSession = SpikeEnv.Ro2(server, useSession: false))
        {
            try
            {
                await noSession.ExecuteNonQueryAsync("CREATE TEMPORARY TABLE t_no_session (x Int32)");
                result.Add("no-session-create-temp", ("result", "ok (таблица живёт только внутри запроса)"));
            }
            catch (Exception ex)
            {
                result.Fail("no-session-create-temp-error", ex);
            }

            result.Add(await H.CaptureError(
                "no-session-temp-not-usable",
                async () => await H.ScalarString(noSession, "SELECT count() FROM t_no_session")));
        }

        // Проверка утверждения ТЗ: временная таблица не видна через обычное представление.
        using (var admin = SpikeEnv.Admin(server))
        {
            var create = await H.CaptureError(
                "create-view-over-input_keys",
                async () =>
                {
                    await admin.ExecuteNonQueryAsync("DROP VIEW IF EXISTS demo.v_temp_probe");
                    await admin.ExecuteNonQueryAsync("CREATE VIEW demo.v_temp_probe AS SELECT count() AS c FROM input_keys");
                });
            result.Add(create);

            if (create.Error is null)
            {
                var viewProbe = await H.CaptureError(
                    "view-cannot-see-temp",
                    async () => await H.ScalarString(ro2, "SELECT c FROM demo.v_temp_probe"));
                result.Add(viewProbe);

                await admin.ExecuteNonQueryAsync("DROP VIEW IF EXISTS demo.v_temp_probe");
            }
            else
            {
                result.Notes.Add("Представление над input_keys не создалось — это само по себе подтверждает, что представления для списков не годятся.");
            }
        }

        // Удаление временной таблицы и проверка, что она исчезла.
        try
        {
            await ro2.ExecuteNonQueryAsync("DROP TEMPORARY TABLE input_keys");
            result.Add("drop-temp-table", ("result", "ok"));
        }
        catch (Exception ex)
        {
            result.Fail("drop-temp-table", ex);
        }

        var afterDrop = await H.CaptureError(
            "temp-gone-after-drop",
            async () => await H.ScalarString(ro2, "SELECT count() FROM input_keys"));
        result.Add(afterDrop);

        result.GateOk = gate;
        return result;
    }

    public static async Task<ScenarioResult> Run33Profiles(ServerTarget server)
    {
        var result = New("3.3", "Профили readonly = 1 / readonly = 2 и лимиты", server);
        var gate = true;

        using (var admin = SpikeEnv.Admin(server))
            result.Add("admin-settings", ("values", string.Join("; ", await SettingsProbe(admin))));

        using (var ro2 = SpikeEnv.Ro2(server))
        {
            result.Add("ro2-settings", ("values", string.Join("; ", await SettingsProbe(ro2))));
            result.Add("ro2-select", ("value", await TryScalar(ro2, "SELECT 42")));

            var options = new QueryOptions
            {
                CustomSettings = new Dictionary<string, object> { ["max_execution_time"] = 5 },
            };
            var overridden = await TryScalar(ro2, "SELECT getSetting('max_execution_time')", options: options);
            result.Add("ro2-per-query-setting", ("getSetting(max_execution_time)", overridden));
            if (overridden != "5")
                gate = false;

            result.Add(await H.CaptureError(
                "ro2-cannot-set-readonly",
                async () =>
                {
                    var readonlyOptions = new QueryOptions
                    {
                        CustomSettings = new Dictionary<string, object> { ["readonly"] = 1 },
                    };
                    await H.ScalarString(ro2, "SELECT 1", options: readonlyOptions);
                }));

            result.Add(await H.CaptureError(
                "ro2-cannot-create-permanent-table",
                async () => await ro2.ExecuteNonQueryAsync("CREATE TABLE demo.forbidden (x Int32) ENGINE = Memory")));

            result.Add(await H.CaptureError(
                "ro2-cannot-insert",
                async () => await ro2.ExecuteNonQueryAsync("INSERT INTO demo.types (id) VALUES (2)")));

            result.Add(await H.CaptureError(
                "ro2-cannot-read-system.users",
                async () => await H.ScalarString(ro2, "SELECT count() FROM system.users")));

            try
            {
                await ro2.ExecuteNonQueryAsync("CREATE TEMPORARY TABLE ro2_temp (x Int32)");
                result.Add("ro2-can-create-temp-table", ("result", "ok"));
            }
            catch (Exception ex)
            {
                result.Fail("ro2-can-create-temp-table", ex);
                gate = false;
            }
        }

        using (var ro1Default = SpikeEnv.Ro1(server))
        {
            // Клиент по умолчанию всегда отправляет enable_http_compression и
            // output_format_binary_write_json_as_string; readonly = 1 это запрещает.
            result.Add(await H.CaptureError(
                "ro1-default-client-blocked",
                async () => await H.ScalarString(ro1Default, "SELECT 1"),
                ("settings", "Compression=true, JsonReadMode=Binary, JsonWriteMode=String")));
        }

        // Рабочая комбинация для readonly = 1: без сжатия и без JSON-настроек.
        using (var ro1 = SpikeEnv.Ro1(server, compression: false, readMode: JsonReadMode.None, writeMode: JsonWriteMode.None))
        {
            result.Add("ro1-settings", ("values", string.Join("; ", await SettingsProbe(ro1))));

            // Версионно-зависимое поведение: на 25.9 false-сжатие проходит,
            // на 26.8 любой явный enable_http_compression запрещён. Это наблюдение,
            // а не отказ гейта: рабочий пользователь по ТЗ — readonly = 2.
            result.Add(await H.Observe(
                "ro1-without-compression",
                async () => await H.ScalarString(ro1, "SELECT 42"),
                ("settings", "Compression=false, JsonReadMode=None, JsonWriteMode=None")));

            result.Add(await H.Observe(
                "ro1-can-select-demo",
                async () => await H.ScalarString(ro1, "SELECT count() FROM reports.demo_sales")));

            result.Add(await H.CaptureError(
                "ro1-cannot-change-setting",
                async () =>
                {
                    var options = new QueryOptions
                    {
                        CustomSettings = new Dictionary<string, object> { ["max_execution_time"] = 5 },
                    };
                    await H.ScalarString(ro1, "SELECT 1", options: options);
                }));

            result.Add(await H.CaptureError(
                "ro1-cannot-create-temp-table",
                async () => await ro1.ExecuteNonQueryAsync("CREATE TEMPORARY TABLE ro1_temp (x Int32)")));

            result.Add(await H.CaptureError(
                "ro1-cannot-insert",
                async () => await ro1.ExecuteNonQueryAsync("INSERT INTO demo.types (id) VALUES (3)")));
        }

        result.GateOk = gate;
        return result;
    }
}
