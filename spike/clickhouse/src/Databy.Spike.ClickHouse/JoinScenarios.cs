using System.Diagnostics;
using ClickHouse.Driver;
using Databy.Spike.ClickHouse;

namespace Databy.Spike.ClickHouse;

public static partial class Scenarios
{
    public static async Task<ScenarioResult> Run38AsOfJoin(ServerTarget server)
    {
        var result = New("3.8", "ASOF / INNER JOIN: списки ключей и demo.orgs", server);
        var sessionId = "spike-asof-" + Guid.NewGuid().ToString("N");
        using var ro2 = SpikeEnv.Ro2(server, useSession: true, sessionId: sessionId);

        try
        {
            await ro2.ExecuteNonQueryAsync(
                "CREATE TEMPORARY TABLE input_keys_asof (row_id UInt32, p_inn String, p_date Date)");
            var insertSw = Stopwatch.StartNew();
            await ro2.InsertBinaryAsync(
                "input_keys_asof",
                new[] { "row_id", "p_inn", "p_date" },
                KeyRowsWithDate(100_000));
            insertSw.Stop();
            result.Add("insert-100k",
                ("rows", 100_000),
                ("ms", insertSw.ElapsedMilliseconds),
                ("rows_per_sec", Rate(100_000, insertSw.Elapsed)));
            Console.WriteLine($"  .. 3.8: вставлено 100000 ключей за {insertSw.ElapsedMilliseconds} мс");
        }
        catch (Exception ex)
        {
            result.Fail("insert-100k", ex);
            return result;
        }

        // ASOF LEFT JOIN: одна версия организации на ключ.
        var asofSql = """
            SELECT
                k.row_id AS row_id,
                o.inn AS o_inn,
                o.name AS o_name,
                o.status AS o_status,
                o.valid_from AS o_valid_from
            FROM input_keys_asof AS k
            ASOF LEFT JOIN demo.orgs AS o
                ON k.p_inn = o.inn AND k.p_date >= o.valid_from
            ORDER BY k.row_id
            """;
        var asof = await ReadJoinAsync(ro2, asofSql);
        Console.WriteLine($"  .. 3.8: ASOF 100k прочитан за {asof.Ms} мс, строк {asof.Rows}");
        result.Add("asof-left-join",
            ("rows", asof.Rows),
            ("matched", asof.Matched),
            ("ordered_by_row_id", asof.Ordered),
            ("first", asof.First),
            ("last", asof.Last),
            ("ms", asof.Ms),
            ("allocated", H.Bytes(asof.AllocatedBytes)));

        if (asof.Rows != 100_000)
            result.Fail("asof-row-count", new InvalidOperationException($"Ожидалось 100000, получено {asof.Rows}"));
        if (asof.Matched != 100_000)
            result.Fail("asof-matched-count", new InvalidOperationException($"Ожидалось 100000 совпадений, получено {asof.Matched}"));
        if (!asof.Ordered)
            result.Fail("asof-order", new InvalidOperationException("Строки не упорядочены по row_id"));

        // Проверка имени организации для первых 20 ключей.
        var expected = new List<string>();
        for (var i = 0; i < 20; i++)
        {
            var inn = (i % 1_000_000).ToString("D10");
            expected.Add($"{i}|ООО \"Организация {i % 1_000_000}\"");
        }
        var actual = await H.Rows(ro2, asofSql.Replace("ORDER BY k.row_id", "ORDER BY k.row_id LIMIT 20"));
        var matches = actual.Count == expected.Count && actual
            .Select(row => $"{row[0]}|{row[2]}")
            .SequenceEqual(expected);
        result.Add("asof-name-check", ("rows", actual.Count), ("matches_expected", matches));
        if (!matches)
            result.Fail("asof-name-check", new InvalidOperationException("Имена организаций не совпали с ожидаемыми."));

        // ASOF INNER JOIN должен дать столько же строк, сколько совпадений.
        var innerCount = await TryScalar(ro2, """
            SELECT count()
            FROM input_keys_asof AS k
            ASOF INNER JOIN demo.orgs AS o
                ON k.p_inn = o.inn AND k.p_date >= o.valid_from
            """);
        result.Add("asof-inner-count", ("rows", innerCount));

        // Обычный LEFT JOIN по ИНН размножает строки: у организации 10 версий.
        var multiplied = await TryScalar(ro2, """
            SELECT count()
            FROM (SELECT * FROM input_keys_asof WHERE row_id < 10) AS k
            LEFT JOIN demo.orgs AS o ON k.p_inn = o.inn
            """);
        result.Add("left-join-multiplies",
            ("input_rows", 10),
            ("joined_rows", multiplied),
            ("expected", 100));

        // Без ORDER BY порядок не гарантирован — фиксируем наблюдение.
        var noOrder = await H.Rows(ro2, asofSql.Replace("ORDER BY k.row_id", "LIMIT 1000"));
        var noOrderIds = noOrder.Select(r => uint.Parse(r[0])).ToArray();
        var noOrderSorted = noOrderIds.SequenceEqual(noOrderIds.OrderBy(x => x));
        result.Add("no-order-observed",
            ("first_ids", string.Join(",", noOrderIds.Take(10))),
            ("sorted_in_practice", noOrderSorted));

        // 1 млн ключей: вставка и join. Замер только если 100k прошли.
        try
        {
            await ro2.ExecuteNonQueryAsync(
                "CREATE TEMPORARY TABLE input_keys_asof_1m (row_id UInt32, p_inn String, p_date Date)");
            var sw = Stopwatch.StartNew();
            await ro2.InsertBinaryAsync(
                "input_keys_asof_1m",
                new[] { "row_id", "p_inn", "p_date" },
                KeyRowsWithDate(1_000_000));
            sw.Stop();
            Console.WriteLine($"  .. 3.8: вставлено 1000000 ключей за {sw.ElapsedMilliseconds} мс");
            result.Add("insert-1m",
                ("rows", 1_000_000),
                ("ms", sw.ElapsedMilliseconds),
                ("rows_per_sec", Rate(1_000_000, sw.Elapsed)));

            var joinSw = Stopwatch.StartNew();
            var count = await TryScalar(ro2, """
                SELECT count()
                FROM input_keys_asof_1m AS k
                ASOF LEFT JOIN demo.orgs AS o
                    ON k.p_inn = o.inn AND k.p_date >= o.valid_from
                """);
            joinSw.Stop();
            result.Add("asof-1m-count",
                ("rows", count),
                ("ms", joinSw.ElapsedMilliseconds));
        }
        catch (Exception ex)
        {
            result.Fail("1m-asof", ex);
        }
        finally
        {
            try
            {
                await ro2.ExecuteNonQueryAsync("DROP TEMPORARY TABLE IF EXISTS input_keys_asof_1m");
            }
            catch
            {
                // временная таблица могла не создаться
            }
        }

        await ro2.ExecuteNonQueryAsync("DROP TEMPORARY TABLE IF EXISTS input_keys_asof");
        return result;
    }

    public static async Task<ScenarioResult> Run39LeftJoinNulls(ServerTarget server)
    {
        var result = New("3.9", "LEFT JOIN, join_use_nulls и NULL в результате", server);
        var sessionId = "spike-left-" + Guid.NewGuid().ToString("N");
        using var ro2 = SpikeEnv.Ro2(server, useSession: true, sessionId: sessionId);

        try
        {
            await ro2.ExecuteNonQueryAsync(
                "CREATE TEMPORARY TABLE input_keys_join (row_id UInt32, p_inn String, p_date Date)");
            await ro2.InsertBinaryAsync(
                "input_keys_join",
                new[] { "row_id", "p_inn", "p_date" },
                JoinRows());
            result.Add("insert", ("rows", 1000));
        }
        catch (Exception ex)
        {
            result.Fail("insert", ex);
            return result;
        }

        foreach (var asof in new[] { false, true })
        {
            var join = asof ? "ASOF LEFT JOIN" : "LEFT JOIN";
            var condition = asof ? "k.p_inn = o.inn AND k.p_date >= o.valid_from" : "k.p_inn = o.inn";
            var label = asof ? "asof-left" : "left";

            foreach (var nulls in new[] { 0, 1 })
            {
                var options = new QueryOptions
                {
                    CustomSettings = new Dictionary<string, object> { ["join_use_nulls"] = nulls },
                };
                var sql = $"""
                    SELECT
                        k.row_id AS row_id,
                        o.inn AS o_inn,
                        o.name AS o_name,
                        toString(o.valid_from) AS o_valid_from
                    FROM input_keys_join AS k
                    {join} demo.orgs AS o ON {condition}
                    WHERE k.row_id IN (0, 999)
                    ORDER BY k.row_id
                    """;
                try
                {
                    var rows = await H.Rows(ro2, sql, options: options);
                    result.Add($"{label}-join-nulls-{nulls}",
                        ("join_use_nulls", nulls),
                        ("rows", rows.Count),
                        ("row0", rows.Count > 0 ? string.Join("|", rows[0]) : ""),
                        ("row999", rows.Count > 1 ? string.Join("|", rows[1]) : ""));
                }
                catch (Exception ex)
                {
                    result.Fail($"{label}-join-nulls-{nulls}", ex);
                }

                try
                {
                    var counts = await H.Rows(ro2, $"""
                        SELECT
                            count() AS total,
                            countIf(isNull(o.inn)) AS null_inn,
                            countIf(o.inn = '') AS empty_inn,
                            countIf(o.name = '') AS empty_name
                        FROM input_keys_join AS k
                        {join} demo.orgs AS o ON {condition}
                        """, options: options);
                    result.Add($"{label}-counts-nulls-{nulls}",
                        ("join_use_nulls", nulls),
                        ("counts", counts.Count == 0 ? "" : string.Join("|", counts[0])));
                }
                catch (Exception ex)
                {
                    result.Fail($"{label}-counts-nulls-{nulls}", ex);
                }
            }
        }

        // Nullable-колонка из данных и отсутствующее значение через LEFT JOIN.
        var nullable = await TryScalar(ro2, "SELECT if(nstr IS NULL, 'NULL', nstr) FROM demo.types");
        result.Add("nullable-column", ("value", nullable));

        await ro2.ExecuteNonQueryAsync("DROP TEMPORARY TABLE IF EXISTS input_keys_join");
        return result;
    }

    private static async Task<JoinStats> ReadJoinAsync(ClickHouseClient client, string sql)
    {
        var sw = Stopwatch.StartNew();
        var before = GC.GetTotalAllocatedBytes(precise: true);
        var reader = await client.ExecuteReaderAsync(sql);
        long rows = 0;
        long matched = 0;
        var ordered = true;
        uint previous = 0;
        string first = "";
        string last = "";
        while (reader.Read())
        {
            var rowId = Convert.ToUInt32(reader.GetValue(0));
            if (rows == 0)
                first = FormatJoinRow(reader);
            if (rows > 0 && rowId <= previous)
                ordered = false;
            previous = rowId;
            if (!reader.IsDBNull(1) && !string.IsNullOrEmpty(Convert.ToString(reader.GetValue(1))))
                matched++;
            last = FormatJoinRow(reader);
            rows++;
        }
        sw.Stop();
        var allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
        return new JoinStats(rows, matched, ordered, first, last, sw.ElapsedMilliseconds, allocated);
    }

    private static string FormatJoinRow(System.Data.Common.DbDataReader reader)
        => string.Join("|", Enumerable.Range(0, reader.FieldCount)
            .Select(i => reader.IsDBNull(i) ? "NULL" : H.Format(reader.GetValue(i))));

    private static long Rate(long rows, TimeSpan elapsed)
        => elapsed.TotalSeconds <= 0 ? 0 : (long)(rows / elapsed.TotalSeconds);

    private static IEnumerable<object[]> JoinRows()
    {
        var date = new DateOnly(2026, 10, 7);
        for (var i = 0; i < 500; i++)
            yield return new object[] { (uint)i, i.ToString("D10"), date };
        for (var i = 0; i < 500; i++)
            yield return new object[] { (uint)(500 + i), (9_000_000 + i).ToString("D10"), date };
    }

    private sealed record JoinStats(
        long Rows,
        long Matched,
        bool Ordered,
        string First,
        string Last,
        long Ms,
        long AllocatedBytes);
}
