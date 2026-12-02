using ClickHouse.Driver;
using ClickHouse.Driver.ADO;
using ClickHouse.Driver.ADO.Parameters;

namespace Databy.Spike.ClickHouse;

public static class SpikeEnv
{
    public static string RepoRoot { get; } = FindRepoRoot();

    public static string SpikeRoot => Path.Combine(RepoRoot, "spike", "clickhouse");

    public static string OutDir => Path.Combine(SpikeRoot, "out");

    public static string SqlDir => Path.Combine(SpikeRoot, "sql");

    private static string FindRepoRoot()
    {
        var fromEnv = Environment.GetEnvironmentVariable("SPIKE_REPO_ROOT");
        if (!string.IsNullOrWhiteSpace(fromEnv))
            return Path.GetFullPath(fromEnv);

        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Databy.Reports.sln")))
                return dir.FullName;
            dir = dir.Parent;
        }

        return Directory.GetCurrentDirectory();
    }

    public static IReadOnlyList<ServerTarget> AllServers()
    {
        var real = Environment.GetEnvironmentVariable("SPIKE_CH_REAL");
        return new[]
        {
            new ServerTarget
            {
                Key = "259",
                Label = "ClickHouse 25.9.2.1 (порт 18123)",
                Host = Environment.GetEnvironmentVariable("SPIKE_CH259_HOST") ?? "127.0.0.1",
                Port = ReadPort("SPIKE_CH259_PORT", 18123),
            },
            new ServerTarget
            {
                Key = "268",
                Label = "ClickHouse 26.8.26.12 (порт 28123)",
                Host = Environment.GetEnvironmentVariable("SPIKE_CH268_HOST") ?? "127.0.0.1",
                Port = ReadPort("SPIKE_CH268_PORT", 28123),
            },
            new ServerTarget
            {
                Key = "real",
                Label = "реальный сервер из SPIKE_CH_REAL",
                RealConnectionString = string.IsNullOrWhiteSpace(real) ? null : real,
            },
        };
    }

    private static ushort ReadPort(string name, ushort fallback)
        => ushort.TryParse(Environment.GetEnvironmentVariable(name), out var port) ? port : fallback;

    public static ServerTarget Get(string key)
    {
        var server = AllServers().FirstOrDefault(x => x.Key == key);
        if (server is null)
            throw new ArgumentException($"Неизвестный сервер '{key}'. Допустимо: 259, 268, real.");
        if (server.Key == "real" && server.RealConnectionString is null)
            throw new InvalidOperationException(
                "SPIKE_CH_REAL не задан. Реальный сервер проверяется только при наличии этой переменной.");
        return server;
    }

    public static IEnumerable<ServerTarget> Select(string? key)
    {
        if (string.IsNullOrWhiteSpace(key) || key == "all")
            return AllServers().Where(x => x.Key != "real");

        return new[] { Get(key) };
    }

    public static ClickHouseClient Admin(ServerTarget s, TimeSpan? timeout = null)
    {
        if (s.IsReal)
            throw new InvalidOperationException("На реальном сервере суперпользователь спайка недоступен.");

        return Create(s, s.AdminUser, s.AdminPassword, timeout: timeout);
    }

    public static ClickHouseClient Ro2(
        ServerTarget s,
        bool useSession = false,
        string? sessionId = null,
        bool compression = true,
        JsonReadMode readMode = JsonReadMode.Binary,
        JsonWriteMode writeMode = JsonWriteMode.String,
        TimeSpan? timeout = null,
        bool useFormDataParameters = false)
    {
        if (s.IsReal)
            return CreateReal(s, useSession, sessionId, compression, readMode, writeMode, timeout, useFormDataParameters);

        return Create(s, s.Ro2User, s.Ro2Password, useSession, sessionId, compression, readMode, writeMode, timeout, useFormDataParameters);
    }

    public static ClickHouseClient Ro1(
        ServerTarget s,
        bool compression = true,
        JsonReadMode readMode = JsonReadMode.Binary,
        JsonWriteMode writeMode = JsonWriteMode.String,
        TimeSpan? timeout = null)
    {
        if (s.IsReal)
            return CreateReal(s, false, null, compression, readMode, writeMode, timeout);

        return Create(s, s.Ro1User, s.Ro1Password, false, null, compression, readMode, writeMode, timeout);
    }

    public static ClickHouseClient Real(ServerTarget s, TimeSpan? timeout = null)
    {
        if (!s.IsReal)
            throw new InvalidOperationException("Сервер не является реальным.");
        return CreateReal(s, false, null, true, JsonReadMode.Binary, JsonWriteMode.String, timeout);
    }

    public static ClickHouseClient WithCredentials(ServerTarget s, string user, string password)
        => Create(s, user, password);

    private static ClickHouseClient Create(
        ServerTarget s,
        string user,
        string password,
        bool useSession = false,
        string? sessionId = null,
        bool compression = true,
        JsonReadMode readMode = JsonReadMode.Binary,
        JsonWriteMode writeMode = JsonWriteMode.String,
        TimeSpan? timeout = null,
        bool useFormDataParameters = false)
    {
        var settings = new ClickHouseClientSettings
        {
            Host = s.Host,
            Port = s.Port,
            Protocol = s.Protocol,
            Username = user,
            Password = password,
            UseSession = useSession,
            SessionId = sessionId,
            UseCompression = compression,
            JsonReadMode = readMode,
            JsonWriteMode = writeMode,
            Timeout = timeout ?? TimeSpan.FromMinutes(10),
            UseFormDataParameters = useFormDataParameters,
        };
        return new ClickHouseClient(settings);
    }

    private static ClickHouseClient CreateReal(
        ServerTarget s,
        bool useSession,
        string? sessionId,
        bool compression,
        JsonReadMode readMode,
        JsonWriteMode writeMode,
        TimeSpan? timeout,
        bool useFormDataParameters = false)
    {
        var settings = new ClickHouseClientSettings(s.RealConnectionString!)
        {
            UseSession = useSession,
            SessionId = sessionId,
            UseCompression = compression,
            JsonReadMode = readMode,
            JsonWriteMode = writeMode,
            Timeout = timeout ?? TimeSpan.FromMinutes(10),
            UseFormDataParameters = useFormDataParameters,
        };
        return new ClickHouseClient(settings);
    }
}

public static class H
{
    public static string Format(object? value)
    {
        return value switch
        {
            null => "NULL",
            DBNull => "NULL",
            bool b => b ? "true" : "false",
            DateTime dt => dt.ToString("yyyy-MM-dd HH:mm:ss.fffffff", System.Globalization.CultureInfo.InvariantCulture)
                           + $" (Kind={dt.Kind})",
            DateOnly d => d.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            TimeSpan t => t.ToString("c", System.Globalization.CultureInfo.InvariantCulture),
            byte[] bytes => Convert.ToHexString(bytes),
            decimal m => m.ToString(System.Globalization.CultureInfo.InvariantCulture),
            double d => d.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
            float f => f.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
            string s => s,
            System.Collections.IEnumerable e => "[" + string.Join(", ", e.Cast<object?>().Select(Format)) + "]",
            _ => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? "",
        };
    }

    public static string FirstLine(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return "";
        var idx = text.IndexOf('\n');
        return (idx < 0 ? text : text[..idx]).TrimEnd('\r');
    }

    public static Probe ExpectedError(string name, Exception ex, params (string Key, object? Value)[] data)
    {
        var probe = new Probe
        {
            Name = name,
            Ok = true,
            ErrorType = ex.GetType().FullName,
            Error = ex.Message,
            ErrorCode = ex is ClickHouseServerException ch ? ch.ErrorCode : null,
        };
        probe.Data["observed"] = "error";
        foreach (var (key, value) in data)
            probe.Data[key] = Format(value);
        return probe;
    }

    public static async Task<Probe> Observe(
        string name,
        Func<Task<string>> action,
        params (string Key, object? Value)[] data)
    {
        try
        {
            var value = await action();
            var probe = new Probe { Name = name };
            probe.Data["outcome"] = "ok";
            probe.Data["value"] = value;
            foreach (var (key, item) in data)
                probe.Data[key] = Format(item);
            return probe;
        }
        catch (Exception ex)
        {
            var probe = ExpectedError(name, ex, data);
            probe.Data["outcome"] = "error";
            return probe;
        }
    }

    public static async Task<Probe> CaptureError(
        string name,
        Func<Task> action,
        params (string Key, object? Value)[] data)
    {
        try
        {
            await action();
            var probe = new Probe { Name = name, Ok = false, Error = "Ожидалась ошибка, но запрос выполнился успешно." };
            foreach (var (key, value) in data)
                probe.Data[key] = Format(value);
            return probe;
        }
        catch (Exception ex)
        {
            return ExpectedError(name, ex, data);
        }
    }

    public static async Task<string> ScalarString(
        ClickHouseClient client,
        string sql,
        ClickHouseParameterCollection? parameters = null,
        QueryOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var value = await client.ExecuteScalarAsync(sql, parameters, options, cancellationToken);
        return Format(value);
    }

    public static async Task<List<string[]>> Rows(
        ClickHouseClient client,
        string sql,
        ClickHouseParameterCollection? parameters = null,
        QueryOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        using var reader = await client.ExecuteReaderAsync(sql, parameters, options, cancellationToken);
        var rows = new List<string[]>();
        var columns = reader.FieldCount;
        while (reader.Read())
        {
            var row = new string[columns];
            for (var i = 0; i < columns; i++)
                row[i] = reader.IsDBNull(i) ? "NULL" : Format(reader.GetValue(i));
            rows.Add(row);
        }
        return rows;
    }

    public static async Task<long> ExecFileAsync(ClickHouseClient client, string path)
    {
        var text = await File.ReadAllTextAsync(path);
        var statements = SplitSql(text);
        var executed = 0L;
        foreach (var statement in statements)
        {
            try
            {
                await client.ExecuteNonQueryAsync(statement);
                executed++;
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    $"Ошибка в {Path.GetFileName(path)}, оператор #{executed + 1}: {FirstLine(ex.Message)}. SQL: {Preview(statement)}",
                    ex);
            }
        }
        return executed;
    }

    public static IReadOnlyList<string> SplitSql(string text)
    {
        var result = new List<string>();
        var current = new System.Text.StringBuilder();
        var inSingle = false;
        var inDouble = false;
        var inBacktick = false;
        var inLineComment = false;
        var inBlockComment = false;

        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            var next = i + 1 < text.Length ? text[i + 1] : '\0';

            if (inLineComment)
            {
                current.Append(c);
                if (c == '\n') inLineComment = false;
                continue;
            }

            if (inBlockComment)
            {
                current.Append(c);
                if (c == '*' && next == '/')
                {
                    current.Append(next);
                    i++;
                    inBlockComment = false;
                }
                continue;
            }

            if (inSingle)
            {
                current.Append(c);
                if (c == '\\' && next != '\0')
                {
                    current.Append(next);
                    i++;
                }
                else if (c == '\'')
                {
                    if (next == '\'')
                    {
                        current.Append(next);
                        i++;
                    }
                    else
                    {
                        inSingle = false;
                    }
                }
                continue;
            }

            if (inDouble)
            {
                current.Append(c);
                if (c == '\\' && next != '\0')
                {
                    current.Append(next);
                    i++;
                }
                else if (c == '"')
                {
                    if (next == '"')
                    {
                        current.Append(next);
                        i++;
                    }
                    else
                    {
                        inDouble = false;
                    }
                }
                continue;
            }

            if (inBacktick)
            {
                current.Append(c);
                if (c == '`') inBacktick = false;
                continue;
            }

            if (c == '-' && next == '-')
            {
                inLineComment = true;
                current.Append(c);
                continue;
            }

            if (c == '/' && next == '*')
            {
                inBlockComment = true;
                current.Append(c);
                continue;
            }

            if (c == '\'')
            {
                inSingle = true;
                current.Append(c);
                continue;
            }

            if (c == '"')
            {
                inDouble = true;
                current.Append(c);
                continue;
            }

            if (c == '`')
            {
                inBacktick = true;
                current.Append(c);
                continue;
            }

            if (c == ';')
            {
                var statement = current.ToString().Trim();
                if (statement.Length > 0)
                    result.Add(statement);
                current.Clear();
                continue;
            }

            current.Append(c);
        }

        var tail = current.ToString().Trim();
        if (tail.Length > 0)
            result.Add(tail);

        return result;
    }

    public static string Preview(string text, int max = 240)
    {
        var oneLine = string.Join(" ", text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries));
        return oneLine.Length <= max ? oneLine : oneLine[..max] + "...";
    }

    public static string UtcNowIso() => DateTimeOffset.UtcNow.ToString("O");

    public static (long AllocatedBytes, long WorkingSet) SnapshotMemory()
        => (GC.GetTotalAllocatedBytes(precise: true), Environment.WorkingSet);

    public static string Bytes(long value)
    {
        string[] units = { "B", "KB", "MB", "GB" };
        double v = value;
        var unit = 0;
        while (v >= 1024 && unit < units.Length - 1)
        {
            v /= 1024;
            unit++;
        }
        return $"{v:0.##} {units[unit]}";
    }
}
