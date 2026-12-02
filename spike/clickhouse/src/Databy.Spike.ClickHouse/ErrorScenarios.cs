using ClickHouse.Driver;
using ClickHouse.Driver.ADO.Parameters;
using ClickHouse.Driver.Utility;
using Databy.Spike.ClickHouse;

namespace Databy.Spike.ClickHouse;

public static partial class Scenarios
{
    public static async Task<ScenarioResult> Run311Errors(ServerTarget server)
    {
        var result = New("3.11", "Тексты ошибок сервера и утечки значений", server);
        using var ro2 = SpikeEnv.Ro2(server);

        result.Add(await Err("syntax", async () =>
            await H.ScalarString(ro2, "SELECT FROM")));

        result.Add(await Err("unknown-table", async () =>
            await H.ScalarString(ro2, "SELECT count() FROM demo.no_such_table")));

        result.Add(await Err("unknown-column", async () =>
            await H.ScalarString(ro2, "SELECT no_such_column FROM demo.types")));

        // Обычное деление 1 / 0 в ClickHouse даёт inf (Float64), а не ошибку;
        // ошибку ILLEGAL_DIVISION даёт целочисленное intDiv.
        result.Add(await H.Observe(
            "division-by-zero-float",
            async () => await H.ScalarString(ro2, "SELECT 1 / 0"),
            ("expected", "inf, без ошибки")));
        result.Add(await Err("division-by-zero-int", async () =>
            await H.ScalarString(ro2, "SELECT intDiv(1, 0)")));

        result.Add(await Err("bad-cast", async () =>
            await H.ScalarString(ro2, "SELECT toUInt8('abc')")));

        result.Add(await Err("missing-parameter", async () =>
            await H.ScalarString(ro2, "SELECT {p:Date}")));

        const string secret = "secret-token-123";
        result.Add(await Err("bad-parameter-type", async () =>
        {
            var parameters = new ClickHouseParameterCollection();
            parameters.AddParameter("p", secret);
            await H.ScalarString(ro2, "SELECT {p:UInt64}", parameters);
        }, secret));

        result.Add(await Err("readonly-insert", async () =>
            await ro2.ExecuteNonQueryAsync("INSERT INTO demo.types (id) VALUES (9)")));

        result.Add(await Err("readonly-create", async () =>
            await ro2.ExecuteNonQueryAsync("CREATE TABLE demo.forbidden (x Int32) ENGINE = Memory")));

        result.Add(await Err("timeout", async () =>
            await H.ScalarString(ro2, "SELECT count() FROM numbers(10000000000000)",
                options: new QueryOptions { MaxExecutionTime = TimeSpan.FromSeconds(1) })));

        result.Add(await Err("memory-limit", async () =>
            await H.ScalarString(ro2, "SELECT groupArray(number) FROM numbers(50000000)",
                options: new QueryOptions
                {
                    CustomSettings = new Dictionary<string, object>
                    {
                        ["max_memory_usage"] = 100_000_000,
                        ["max_bytes_before_external_group_by"] = 0,
                    },
                })));

        result.Add(await Err("too-many-rows", async () =>
            await H.Rows(ro2, "SELECT number FROM numbers(10000)",
                options: new QueryOptions
                {
                    CustomSettings = new Dictionary<string, object>
                    {
                        ["max_result_rows"] = 100,
                        ["result_overflow_mode"] = "throw",
                    },
                })));

        result.Add(await Err("external-url", async () =>
            await H.ScalarString(ro2, "SELECT count() FROM url('http://example.com/', CSV)")));

        result.Add(await Err("external-file", async () =>
            await H.ScalarString(ro2, "SELECT count() FROM file('/etc/passwd', LineAsString)")));

        result.Add(await Err("external-s3", async () =>
            await H.ScalarString(ro2, "SELECT count() FROM s3('https://example.com/x.csv', CSV)")));

        using (var wrongPassword = SpikeEnv.WithCredentials(server, server.Ro2User, "wrong-password"))
        {
            result.Add(await Err("auth-wrong-password", async () =>
                await H.ScalarString(wrongPassword, "SELECT 1")));
        }

        // Полный текст ошибки: сколько строк, есть ли stack trace, эхо запроса.
        var syntax = result.Probes.First(p => p.Name == "syntax");
        result.Add("message-shape",
            ("first_line", H.FirstLine(syntax.Error)),
            ("lines", syntax.Data.GetValueOrDefault("lines")),
            ("has_stack_trace", syntax.Data.GetValueOrDefault("has_stack_trace")),
            ("query_echo_len", syntax.Data.GetValueOrDefault("query_echo_len")));

        result.Notes.Add("Для журнала запусков достаточно кода и первой строки ошибки: текст не содержит stack trace, но содержит эхо SQL, а для BAD_QUERY_PARAMETER — и само значение параметра. Значения параметров нельзя логировать/показывать как есть.");
        return result;
    }

    private static async Task<Probe> Err(string name, Func<Task> action, string secret = "")
    {
        try
        {
            await action();
            return new Probe
            {
                Name = name,
                Ok = false,
                Error = "Ожидалась ошибка, но запрос выполнился успешно.",
            };
        }
        catch (Exception ex)
        {
            var probe = H.ExpectedError(name, ex);
            var message = ex.Message;
            probe.Data["first_line"] = H.FirstLine(message);
            probe.Data["lines"] = (message.Count(c => c == '\n') + 1).ToString();
            probe.Data["message_len"] = message.Length.ToString();
            probe.Data["has_stack_trace"] = message.Contains("Stack trace", StringComparison.Ordinal).ToString();
            var query = ex is ClickHouseServerException ch ? ch.Query : null;
            probe.Data["query_echo_len"] = (query?.Length ?? 0).ToString();
            probe.Data["query_echo_prefix"] = query is null ? "" : H.Preview(query, 80);
            probe.Data["contains_secret"] = (secret.Length > 0 && message.Contains(secret, StringComparison.Ordinal)).ToString();
            return probe;
        }
    }
}
