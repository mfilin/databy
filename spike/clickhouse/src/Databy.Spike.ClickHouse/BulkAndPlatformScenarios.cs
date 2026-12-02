using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using ClickHouse.Driver;
using ClickHouse.Driver.ADO.Parameters;
using ClickHouse.Driver.Utility;
using Databy.Spike.ClickHouse;

namespace Databy.Spike.ClickHouse;

public static partial class Scenarios
{
    public static async Task<ScenarioResult> Run37MillionRows(ServerTarget server)
    {
        var result = New("3.7", "1 млн строк x 12 колонок и вставка 1 млн ключей", server);
        using var ro2 = SpikeEnv.Ro2(server);

        const string sql = """
            SELECT
                number AS id,
                concat('name-', toString(number % 1000)) AS name,
                toDate('2026-01-01') + toIntervalDay(number % 365) AS d,
                toDateTime('2026-01-01 00:00:00', 'Europe/Moscow') + toIntervalSecond(number % 86400) AS dt,
                toDecimal64(number % 100000, 2) / 100 AS amount,
                number / 7.0 AS ratio,
                toInt32(number % 100000) AS qty,
                toUInt8(number % 256) AS flag,
                if(number % 10 = 0, NULL, concat('opt-', toString(number % 100))) AS opt,
                ['a', 'b', 'c'][toUInt8(number % 3) + 1] AS letter,
                toUUID('550e8400-e29b-41d4-a716-446655440000') AS uid,
                [number % 100, number % 100 + 1] AS arr
            FROM numbers(1000000)
            """;

        var before = GC.GetTotalAllocatedBytes(precise: true);
        var sw = Stopwatch.StartNew();
        long rows = 0;
        long sum = 0;
        long peak = Environment.WorkingSet;
        string first = "";
        string last = "";
        var columns = 0;
        try
        {
            using var reader = await ro2.ExecuteReaderAsync(sql);
            columns = reader.FieldCount;
            while (reader.Read())
            {
                if (rows == 0)
                    first = FormatRow(reader);
                sum += Convert.ToInt64(reader.GetValue(0));
                last = FormatRow(reader);
                rows++;
                if (rows % 100_000 == 0)
                    peak = Math.Max(peak, Environment.WorkingSet);
            }
        }
        catch (Exception ex)
        {
            result.Fail("read-1m", ex, ("rows_before_error", rows));
            return result;
        }
        sw.Stop();
        var allocated = GC.GetTotalAllocatedBytes(precise: true) - before;

        result.Add("read-1m",
            ("rows", rows),
            ("columns", columns),
            ("ms", sw.ElapsedMilliseconds),
            ("rows_per_sec", Rate(rows, sw.Elapsed)),
            ("sum_id", sum),
            ("allocated", H.Bytes(allocated)),
            ("working_set_peak", H.Bytes(peak)),
            ("first", first),
            ("last", last));

        if (rows != 1_000_000)
            result.Fail("read-1m-count", new InvalidOperationException($"Ожидалось 1000000, получено {rows}"));

        // Вставка 1 млн ключей в временную таблицу сессии.
        var sessionId = "spike-bulk-" + Guid.NewGuid().ToString("N");
        using var session = SpikeEnv.Ro2(server, useSession: true, sessionId: sessionId);
        try
        {
            await session.ExecuteNonQueryAsync(
                "CREATE TEMPORARY TABLE input_keys_bulk (row_id UInt32, p_inn String, p_date Date)");
            var insertBefore = GC.GetTotalAllocatedBytes(precise: true);
            var insertSw = Stopwatch.StartNew();
            await session.InsertBinaryAsync(
                "input_keys_bulk",
                new[] { "row_id", "p_inn", "p_date" },
                KeyRows(1_000_000));
            insertSw.Stop();
            var insertAllocated = GC.GetTotalAllocatedBytes(precise: true) - insertBefore;
            var count = await TryScalar(session, "SELECT count() FROM input_keys_bulk");
            result.Add("insert-1m-keys",
                ("rows", 1_000_000),
                ("count", count),
                ("ms", insertSw.ElapsedMilliseconds),
                ("rows_per_sec", Rate(1_000_000, insertSw.Elapsed)),
                ("allocated", H.Bytes(insertAllocated)));
            if (count != "1000000")
                result.Fail("insert-1m-count", new InvalidOperationException($"count()={count}"));
        }
        catch (Exception ex)
        {
            result.Fail("insert-1m-keys", ex);
        }
        finally
        {
            try
            {
                await session.ExecuteNonQueryAsync("DROP TEMPORARY TABLE IF EXISTS input_keys_bulk");
            }
            catch
            {
                // ignore
            }
        }

        result.Notes.Add("Замер чтения включает форматирование каждой строки в сценарии; это верхняя оценка, а не чистый сетевой throughput.");
        return result;
    }

    public static async Task<ScenarioResult> Run313Platform(ServerTarget server)
    {
        var result = New("3.13", "Windows/Linux, культуры и BOM/CRLF в SQL-файлах", server);
        using var ro2 = SpikeEnv.Ro2(server);

        result.Add("platform",
            ("os", RuntimeInformation.OSDescription),
            ("os_arch", RuntimeInformation.OSArchitecture),
            ("framework", RuntimeInformation.FrameworkDescription),
            ("newline", Environment.NewLine.Replace("\r", "\\r").Replace("\n", "\\n")),
            ("directory_separator", Path.DirectorySeparatorChar),
            ("culture", CultureInfo.CurrentCulture.Name),
            ("ui_culture", CultureInfo.CurrentUICulture.Name),
            ("invariant_culture", CultureInfo.InvariantCulture.Name));

        var oldCulture = CultureInfo.CurrentCulture;
        var oldUiCulture = CultureInfo.CurrentUICulture;
        try
        {
            var ru = new CultureInfo("ru-RU");
            CultureInfo.CurrentCulture = ru;
            CultureInfo.CurrentUICulture = ru;

            result.Add("ru-culture",
                ("decimal_separator", ru.NumberFormat.NumberDecimalSeparator),
                ("date_pattern", ru.DateTimeFormat.ShortDatePattern));

            // Драйвер и наш форматтер не должны зависеть от культуры.
            var rows = await H.Rows(ro2, """
                SELECT
                    toDecimal64('12345.67', 2) AS dec,
                    toFloat64(1.5) AS f,
                    toDate('2026-10-07') AS d,
                    toDateTime('2026-10-07 12:34:56', 'Europe/Moscow') AS dt,
                    toUInt64('18446744073709551615') AS u
                """);
            result.Add("ru-format-values",
                ("row", rows.Count == 0 ? "" : string.Join("|", rows[0])),
                ("raw_decimal_tostring", 12345.67m.ToString()),
                ("invariant_decimal_tostring", 12345.67m.ToString(CultureInfo.InvariantCulture)));

            if (rows.Count > 0 && rows[0][0] != "12345.67")
                result.Fail("ru-format-values", new InvalidOperationException($"Decimal отформатирован как {rows[0][0]}"));

            // Параметры под ru-RU: десятичный разделитель должен остаться точкой.
            var parameters = new ClickHouseParameterCollection();
            parameters.AddParameter("p_dec", 12345.67m);
            parameters.AddParameter("p_date", new DateOnly(2026, 10, 7));
            parameters.AddParameter("p_dt", new DateTime(2026, 10, 7, 12, 34, 56, DateTimeKind.Unspecified));
            var roundtrip = await H.Rows(ro2, """
                SELECT
                    toString({p_dec:Decimal(18,2)}) AS dec,
                    toString({p_date:Date}) AS d,
                    toString({p_dt:DateTime('Europe/Moscow')}) AS dt
                """, parameters);
            result.Add("ru-parameter-roundtrip",
                ("row", roundtrip.Count == 0 ? "" : string.Join("|", roundtrip[0])));
            if (roundtrip.Count > 0 && roundtrip[0][0] != "12345.67")
                result.Fail("ru-parameter-roundtrip",
                    new InvalidOperationException($"Параметр Decimal отформатирован как {roundtrip[0][0]}"));
        }
        finally
        {
            CultureInfo.CurrentCulture = oldCulture;
            CultureInfo.CurrentUICulture = oldUiCulture;
        }

        // SQL-файл с UTF-8 BOM и CRLF.
        var path = Path.Combine(SpikeEnv.OutDir, "bom-crlf.sql");
        Directory.CreateDirectory(SpikeEnv.OutDir);
        var content = "-- комментарий с кириллицей\r\nSELECT 'ok-1' AS x\r\n;\r\n";
        await File.WriteAllTextAsync(path, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        var bytes = await File.ReadAllBytesAsync(path);
        var hasBom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
        var text = await File.ReadAllTextAsync(path);
        var statements = H.SplitSql(text);
        result.Add("bom-crlf-file",
            ("has_bom", hasBom),
            ("crlf_in_file", content.Contains("\r\n")),
            ("statements", statements.Count),
            ("preview", statements.Count == 0 ? "" : H.Preview(statements[0], 120)));

        try
        {
            var rows = await H.Rows(ro2, statements[0]);
            result.Add("bom-crlf-execute",
                ("rows", rows.Count),
                ("first", rows.Count == 0 ? "" : string.Join("|", rows[0])));
            if (rows.Count != 1 || rows[0][0] != "ok-1")
                result.Fail("bom-crlf-execute", new InvalidOperationException("SQL-файл с BOM/CRLF выполнился неверно."));
        }
        catch (Exception ex)
        {
            result.Fail("bom-crlf-execute", ex);
        }

        return result;
    }

    private static string FormatRow(System.Data.Common.DbDataReader reader)
        => string.Join("|", Enumerable.Range(0, reader.FieldCount)
            .Select(i => reader.IsDBNull(i) ? "NULL" : H.Format(reader.GetValue(i))));
}
