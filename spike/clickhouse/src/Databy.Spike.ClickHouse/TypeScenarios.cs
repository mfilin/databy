using System.Globalization;
using ClickHouse.Driver;
using ClickHouse.Driver.ADO.Parameters;
using ClickHouse.Driver.Utility;
using Databy.Spike.ClickHouse;

namespace Databy.Spike.ClickHouse;

public static partial class Scenarios
{
    public static async Task<ScenarioResult> Run36Types(ServerTarget server)
    {
        var result = New("3.6", "Типы результата: CLR, Kind, NULL, Decimal, большие числа", server);
        using var ro2 = SpikeEnv.Ro2(server);

        result.Add("server-timezone", ("value", await TryScalar(ro2, "SELECT timezone()")));

        using var reader = await ro2.ExecuteReaderAsync("SELECT * FROM demo.types");
        var columns = Enumerable.Range(0, reader.FieldCount)
            .Select(i => new
            {
                Name = reader.GetName(i),
                ClickHouse = reader.GetDataTypeName(i),
                Clr = SafeFieldType(reader, i),
            })
            .ToArray();

        result.Add("column-count", ("value", reader.FieldCount));

        if (!reader.Read())
        {
            result.Fail("read-row", new InvalidOperationException("demo.types пуста"));
            return result;
        }

        for (var index = 0; index < columns.Length; index++)
        {
            var column = columns[index];
            var isNull = reader.IsDBNull(index);
            string value;
            string? valueError = null;
            try
            {
                value = isNull ? "NULL" : H.Format(reader.GetValue(index));
            }
            catch (Exception ex)
            {
                value = "";
                valueError = $"{ex.GetType().Name}: {H.FirstLine(ex.Message)}";
            }

            result.Add($"col-{column.Name}",
                ("clickhouse", column.ClickHouse),
                ("clr", column.Clr),
                ("isNull", isNull),
                ("value", value),
                ("valueError", valueError));
        }

        // Date/Date32/DateTime/DateTime64: фактический Kind и смещение.
        using (var dtReader = await ro2.ExecuteReaderAsync("""
            SELECT
                toDate('2026-10-07') AS d,
                toDate32('1900-01-01') AS d32_old,
                toDate32('2299-12-31') AS d32_far,
                toDateTime('2026-10-07 12:34:56', 'Europe/Moscow') AS dt_msk,
                toDateTime64('2026-10-07 12:34:56.789', 3, 'Europe/Moscow') AS dt64_msk,
                toDateTime('2026-10-07 12:34:56', 'UTC') AS dt_utc,
                toDateTime('2026-10-07 12:34:56') AS dt_server_tz,
                toUnixTimestamp(toDateTime('2026-10-07 12:34:56', 'Europe/Moscow')) AS ts
            """))
        {
            if (dtReader.Read())
            {
                for (var i = 0; i < dtReader.FieldCount; i++)
                {
                    var name = dtReader.GetName(i);
                    var value = dtReader.GetValue(i);
                    var kind = value is DateTime dt ? dt.Kind.ToString() : "-";
                    result.Add($"datetime-{name}",
                        ("clickhouse", dtReader.GetDataTypeName(i)),
                        ("value", H.Format(value)),
                        ("kind", kind));
                }

                // GetDateTime / GetDateTimeOffset для DateTime('Europe/Moscow').
                var mskIndex = dtReader.GetOrdinal("dt_msk");
                var plain = dtReader.GetDateTime(mskIndex);
                var withOffset = dtReader.GetDateTimeOffset(mskIndex);
                result.Add("datetime-msk-accessors",
                    ("GetDateTime", H.Format(plain)),
                    ("GetDateTime.Kind", plain.Kind),
                    ("GetDateTimeOffset", withOffset.ToString("O", CultureInfo.InvariantCulture)),
                    ("Offset", withOffset.Offset));
            }
        }

        // Параметры Date / DateTime и Decimal проходят без потери точности.
        var parameters = new ClickHouseParameterCollection();
        parameters.AddParameter("p_date", new DateOnly(2026, 10, 7));
        parameters.AddParameter("p_dt", new DateTime(2026, 10, 7, 12, 34, 56, DateTimeKind.Utc));
        parameters.AddParameter("p_dec", 1234567890.12m);
        var roundtrip = await H.Rows(ro2, """
            SELECT
                toString({p_date:Date}) AS d,
                toString({p_dt:DateTime('Europe/Moscow')}) AS dt,
                toString({p_dec:Decimal(18,2)}) AS dec
            """, parameters);
        result.Add("parameter-roundtrip",
            ("row", roundtrip.Count == 0 ? "" : string.Join("|", roundtrip[0])));

        // Decimal(38,10) и UInt256: как драйвер отдаёт большие числа.
        result.Add(await H.Observe(
            "big-numbers",
            async () => await H.ScalarString(ro2, """
                SELECT concat(
                    toString(dec38), '|',
                    toString(u256), '|',
                    toString(i128), '|',
                    toString(u64))
                FROM demo.types
                """),
            ("columns", "Decimal(38,10), UInt256, Int128, UInt64")));

        return result;
    }

    private static string SafeFieldType(System.Data.Common.DbDataReader reader, int index)
    {
        try
        {
            return reader.GetFieldType(index).FullName ?? reader.GetFieldType(index).Name;
        }
        catch (Exception ex)
        {
            return $"ERROR {ex.GetType().Name}";
        }
    }
}
