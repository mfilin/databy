using System.Diagnostics;
using System.Text;
using ClickHouse.Driver;
using ClickHouse.Driver.ADO.Parameters;
using ClickHouse.Driver.Utility;
using Databy.Spike.ClickHouse;

namespace Databy.Spike.ClickHouse;

public static partial class Scenarios
{
    public static async Task<ScenarioResult> Run31ParametersAndUri(ServerTarget server)
    {
        var result = New("3.1", "Параметры и лимит URI", server);

        using var ro2 = SpikeEnv.Ro2(server);
        result.Add("http_max_uri_size", ("value", await TryScalar(ro2, "SELECT getSetting('http_max_uri_size')")));

        var array100k = BuildInnArray(100_000);
        var array1m = BuildInnArray(1_000_000);
        result.Add("array-payload-size",
            ("100k_raw", H.Bytes(Encoding.UTF8.GetByteCount(array100k))),
            ("100k_urlencoded", H.Bytes(Encoding.UTF8.GetByteCount(System.Net.WebUtility.UrlEncode(array100k)))),
            ("1m_raw", H.Bytes(Encoding.UTF8.GetByteCount(array1m))),
            ("1m_urlencoded", H.Bytes(Encoding.UTF8.GetByteCount(System.Net.WebUtility.UrlEncode(array1m)))));

        // Сырые GET-запросы: ищем фактическую границу URI на локальном сервере.
        // HttpClient/.NET не даёт построить URI длиннее ~65 519 символов, поэтому
        // здесь TCP-запрос пишется вручную.
        foreach (var size in new[] { 65_536, 524_288, 1_048_000, 1_100_000 })
        {
            var payload = new string('a', size);
            var probe = await RawHttpGetAsync(server, "SELECT length({p:String})", "p", payload);
            result.Add($"raw-http-get-{size}",
                ("request_url_bytes", H.Bytes(probe.RequestBytes)),
                ("status", probe.Status),
                ("body", H.FirstLine(probe.Body)),
                ("error", probe.Error));
        }

        // 100 000 ИНН одним параметром в URI.
        var uriProbe = await RawHttpGetAsync(server, "SELECT length({p_inns:Array(String)})", "p_inns", array100k);
        result.Add("http-get-100k-inns",
            ("status", uriProbe.Status),
            ("body", uriProbe.Body),
            ("error", uriProbe.Error));

        // Тот же массив через драйвер в режиме по умолчанию (параметры в URI).
        using (var driverClient = SpikeEnv.Ro2(server))
        {
            foreach (var count in new[] { 1_000, 100_000 })
            {
                var array = BuildInnList(count);
                var parameters = new ClickHouseParameterCollection();
                parameters.AddParameter("p_inns", array);
                var sw = Stopwatch.StartNew();
                var probe = await H.Observe(
                    $"driver-uri-{count}-inns",
                    async () => await H.ScalarString(driverClient, "SELECT length({p_inns:Array(String)})", parameters),
                    ("count", count),
                    ("payload", H.Bytes(array.Sum(x => x.Length + 3))));
                probe.Data["ms"] = sw.ElapsedMilliseconds.ToString();
                result.Add(probe);
            }
        }

        // Форма с параметрами в теле запроса: обходит лимит URI, но упирается
        // в http_max_field_value_size (по умолчанию 128 КиБ).
        using (var formClient = SpikeEnv.Ro2(server, useFormDataParameters: true))
        {
            foreach (var count in new[] { 100_000, 1_000_000 })
            {
                var array = BuildInnList(count);
                var parameters = new ClickHouseParameterCollection();
                parameters.AddParameter("p_inns", array);
                var sw = Stopwatch.StartNew();
                var probe = await H.Observe(
                    $"driver-formdata-{count}-inns",
                    async () => await H.ScalarString(formClient, "SELECT length({p_inns:Array(String)})", parameters),
                    ("count", count),
                    ("payload", H.Bytes(array.Sum(x => x.Length + 3))));
                probe.Data["ms"] = sw.ElapsedMilliseconds.ToString();
                probe.Data["rows_per_sec"] = sw.Elapsed.TotalSeconds > 0
                    ? ((long)(count / sw.Elapsed.TotalSeconds)).ToString()
                    : "0";
                result.Add(probe);
            }

            // Если сервер разрешает поднять http_max_field_value_size, форма
            // перестаёт упираться в 128 КиБ. Это требует изменения настроек
            // сервера, а не только клиента.
            result.Add("formdata-field-size-setting",
                ("default", await TryScalar(formClient, "SELECT getSetting('http_max_field_value_size')")),
                ("http_max_fields", await TryScalar(formClient, "SELECT getSetting('http_max_fields')")));

            var bigArray = BuildInnList(1_000_000);
            var bigParameters = new ClickHouseParameterCollection();
            bigParameters.AddParameter("p_inns", bigArray);
            var raisedOptions = new QueryOptions
            {
                CustomSettings = new Dictionary<string, object> { ["http_max_field_value_size"] = 20_000_000 },
            };
            var raisedSw = Stopwatch.StartNew();
            var raised = await H.Observe(
                "driver-formdata-1m-raised-limit",
                async () => await H.ScalarString(
                    formClient, "SELECT length({p_inns:Array(String)})", bigParameters, raisedOptions),
                ("count", 1_000_000),
                ("payload", H.Bytes(bigArray.Sum(x => x.Length + 3))));
            raised.Data["ms"] = raisedSw.ElapsedMilliseconds.ToString();
            result.Add(raised);
        }

        result.Notes.Add(
            "URI-параметры: сервер режет поле на http_max_field_value_size (128 КиБ по умолчанию), " +
            "а .NET Uri не даёт собрать URL длиннее ~65 519 символов. " +
            "Форма с параметрами в теле тоже упирается в 128 КиБ; поднятие пользовательской настройки до 20 МиБ не помогло. " +
            "Вывод: списки ключей передаются только через временную таблицу в сессии.");
        return result;
    }

    public static async Task<ScenarioResult> Run35ParameterizedView(ServerTarget server)
    {
        var result = New("3.5", "Параметризованное представление", server);
        using var ro2 = SpikeEnv.Ro2(server);

        var parameters = new ClickHouseParameterCollection();
        parameters.AddParameter("p_from", new DateOnly(2026, 10, 1));
        parameters.AddParameter("p_to", new DateOnly(2026, 10, 31));
        parameters.AddParameter("p_limit", 100UL);

        var viewSql = """
            SELECT region, sold_at, product, quantity, total
            FROM reports.v_sales_by_cities(p_from = {p_from:Date}, p_to = {p_to:Date})
            ORDER BY sold_at, product
            LIMIT {p_limit:UInt64}
            """;

        var sw = Stopwatch.StartNew();
        try
        {
            var rows = await H.Rows(ro2, viewSql, parameters);
            sw.Stop();
            result.Add("view-select",
                ("rows", rows.Count),
                ("first", rows.Count == 0 ? "" : string.Join("|", rows[0])),
                ("ms", sw.ElapsedMilliseconds));
        }
        catch (Exception ex)
        {
            result.Fail("view-select", ex, ("sql", H.Preview(viewSql)));
        }

        // Литеральные именованные аргументы без плейсхолдеров.
        result.Add(await H.Observe(
            "view-literal-args",
            async () => await H.ScalarString(ro2,
                "SELECT count() FROM reports.v_sales_by_cities(p_from = '2026-10-01', p_to = '2026-10-31')")));

        // Недостающий параметр представления.
        result.Add(await H.CaptureError(
            "view-missing-parameter",
            async () => await H.ScalarString(ro2,
                "SELECT count() FROM reports.v_sales_by_cities(p_from = '2026-10-01')")));

        // Типы параметров: Date и Decimal.
        var typed = new ClickHouseParameterCollection();
        typed.AddParameter("p_date", new DateOnly(2026, 10, 7));
        typed.AddParameter("p_sum", 12345.67m);
        typed.AddParameter("p_text", "O'Reilly");
        var typedRows = await H.Rows(ro2,
            "SELECT {p_date:Date} AS d, {p_sum:Decimal(18,2)} AS s, {p_text:String} AS t",
            typed);
        result.Add("parameter-types",
            ("row", typedRows.Count == 0 ? "" : string.Join("|", typedRows[0])));

        return result;
    }

    public static async Task<ScenarioResult> Run312Example(ServerTarget server)
    {
        var result = New("3.12", "Пример sales_by_cities.sql", server);
        var path = Path.Combine(SpikeEnv.RepoRoot, "examples", "clickhouse", "sales_by_cities.sql");
        var sql = await File.ReadAllTextAsync(path);
        using var ro2 = SpikeEnv.Ro2(server);

        var parameters = new ClickHouseParameterCollection();
        parameters.AddParameter("p_from", new DateOnly(2026, 10, 1));
        parameters.AddParameter("p_to", new DateOnly(2026, 10, 31));
        parameters.AddParameter("p_limit", 1000UL);

        var sw = Stopwatch.StartNew();
        try
        {
            var rows = await H.Rows(ro2, sql, parameters);
            sw.Stop();
            result.Add("example-query",
                ("file", Path.GetRelativePath(SpikeEnv.RepoRoot, path)),
                ("rows", rows.Count),
                ("first", rows.Count == 0 ? "" : string.Join("|", rows[0])),
                ("ms", sw.ElapsedMilliseconds));
        }
        catch (Exception ex)
        {
            result.Fail("example-query", ex, ("sql", H.Preview(sql)));
        }

        var viewParameters = new ClickHouseParameterCollection();
        viewParameters.AddParameter("p_from", new DateOnly(2026, 10, 1));
        viewParameters.AddParameter("p_to", new DateOnly(2026, 10, 31));
        try
        {
            var rows = await H.Rows(ro2, """
                SELECT region, sold_at, product, quantity, total
                FROM reports.v_sales_by_cities(p_from = {p_from:Date}, p_to = {p_to:Date})
                ORDER BY sold_at, product
                """, viewParameters);
            result.Add("same-as-view", ("rows", rows.Count), ("first", rows.Count == 0 ? "" : string.Join("|", rows[0])));
        }
        catch (Exception ex)
        {
            result.Fail("same-as-view", ex);
        }

        return result;
    }

    private static string[] BuildInnList(int count)
        => Enumerable.Range(0, count).Select(i => (i % 1_000_000).ToString("D10")).ToArray();

    private static string BuildInnArray(int count)
    {
        var list = BuildInnList(count);
        var sb = new StringBuilder(count * 14);
        sb.Append('[');
        for (var i = 0; i < list.Length; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append('\'').Append(list[i]).Append('\'');
        }
        sb.Append(']');
        return sb.ToString();
    }

    private sealed record RawResult(long RequestBytes, int Status, string Body, string? Error);

    private static async Task<RawResult> RawHttpGetAsync(
        ServerTarget server,
        string query,
        string parameterName,
        string value)
    {
        var path = $"/?user={server.Ro2User}&password={server.Ro2Password}"
                   + $"&query={Uri.EscapeDataString(query)}"
                   + $"&param_{parameterName}={Uri.EscapeDataString(value)}";
        var requestBytes = Encoding.UTF8.GetByteCount(path);

        try
        {
            using var tcp = new System.Net.Sockets.TcpClient();
            await tcp.ConnectAsync(server.Host, server.Port);
            using var stream = tcp.GetStream();
            var request = $"GET {path} HTTP/1.1\r\nHost: {server.Host}:{server.Port}\r\nConnection: close\r\n\r\n";
            var requestRaw = Encoding.ASCII.GetBytes(request);
            await stream.WriteAsync(requestRaw);
            await stream.FlushAsync();

            using var ms = new MemoryStream();
            await stream.CopyToAsync(ms);
            var response = Encoding.UTF8.GetString(ms.ToArray());
            var firstLine = H.FirstLine(response);
            var status = 0;
            var parts = firstLine.Split(' ');
            if (parts.Length >= 2 && int.TryParse(parts[1], out var parsed))
                status = parsed;
            var body = response.Length > 700 ? response[..700] + "..." : response;
            return new RawResult(requestBytes, status, body.Replace("\r", "").Replace("\n", " | "), null);
        }
        catch (Exception ex)
        {
            return new RawResult(requestBytes, -1, "", $"{ex.GetType().Name}: {H.FirstLine(ex.Message)}");
        }
    }
}
