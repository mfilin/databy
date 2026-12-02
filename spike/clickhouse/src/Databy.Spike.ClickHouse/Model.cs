using System.Text.Json;
using System.Text.Json.Serialization;
using ClickHouse.Driver;

namespace Databy.Spike.ClickHouse;

public sealed class Probe
{
    public string Name { get; set; } = "";
    public bool Ok { get; set; } = true;
    public Dictionary<string, string?> Data { get; set; } = new();
    public string? Error { get; set; }
    public string? ErrorType { get; set; }
    public int? ErrorCode { get; set; }
}

public sealed class ScenarioResult
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string ServerKey { get; set; } = "";
    public string ServerVersion { get; set; } = "";
    public string StartedAt { get; set; } = "";
    public string Status { get; set; } = "pass";
    public bool GateOk { get; set; } = true;
    public List<Probe> Probes { get; set; } = new();
    public List<string> Notes { get; set; } = new();

    public Probe Add(Probe probe)
    {
        Probes.Add(probe);
        return probe;
    }

    public Probe Add(string name, params (string Key, object? Value)[] data)
    {
        var probe = new Probe { Name = name };
        foreach (var (key, value) in data)
            probe.Data[key] = H.Format(value);
        Probes.Add(probe);
        return probe;
    }

    public Probe Fail(string name, Exception ex, params (string Key, object? Value)[] data)
    {
        var probe = new Probe
        {
            Name = name,
            Ok = false,
            ErrorType = ex.GetType().FullName,
            Error = ex.Message,
            ErrorCode = ex is ClickHouseServerException ch ? ch.ErrorCode : null,
        };
        foreach (var (key, value) in data)
            probe.Data[key] = H.Format(value);
        Probes.Add(probe);
        return probe;
    }

}

public sealed class ServerTarget
{
    public string Key { get; init; } = "";
    public string Label { get; init; } = "";
    public string Host { get; init; } = "127.0.0.1";
    public ushort Port { get; init; } = 8123;
    public string Protocol { get; init; } = "http";
    public string AdminUser { get; init; } = "spike_admin";
    public string AdminPassword { get; init; } = "spike_admin";
    public string Ro2User { get; init; } = "spike_ro2";
    public string Ro2Password { get; init; } = "spike_ro2";
    public string Ro1User { get; init; } = "spike_ro1";
    public string Ro1Password { get; init; } = "spike_ro1";
    public string? RealConnectionString { get; init; }
    public bool IsReal => RealConnectionString is not null;

    public string Display => $"{Key} {Label}";
}

public static class ResultStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static string PathFor(string serverKey) =>
        Path.Combine(SpikeEnv.OutDir, $"results-{serverKey}.json");

    public static List<ScenarioResult> Load(string serverKey)
    {
        var path = PathFor(serverKey);
        if (!File.Exists(path))
            return new List<ScenarioResult>();

        try
        {
            return JsonSerializer.Deserialize<List<ScenarioResult>>(File.ReadAllText(path), JsonOptions)
                   ?? new List<ScenarioResult>();
        }
        catch
        {
            return new List<ScenarioResult>();
        }
    }

    public static void Save(ScenarioResult result)
    {
        Directory.CreateDirectory(SpikeEnv.OutDir);
        var all = Load(result.ServerKey);
        all.RemoveAll(x => x.Id == result.Id);
        all.Add(result);
        all.Sort((a, b) => string.CompareOrdinal(a.Id, b.Id));
        File.WriteAllText(PathFor(result.ServerKey), JsonSerializer.Serialize(all, JsonOptions));
    }

    public static void DumpAll()
    {
        var files = Directory.Exists(SpikeEnv.OutDir)
            ? Directory.GetFiles(SpikeEnv.OutDir, "results-*.json").OrderBy(x => x).ToArray()
            : Array.Empty<string>();
        foreach (var file in files)
        {
            var key = Path.GetFileNameWithoutExtension(file)["results-".Length..];
            var all = Load(key);
            Console.WriteLine($"== {key}: {all.Count} scenario(s) ==");
            foreach (var s in all)
            {
                var failed = s.Probes.Count(p => !p.Ok);
                Console.WriteLine($"  {s.Id,-5} {s.Status,-7} gate={s.GateOk,-5} probes={s.Probes.Count,-3} failed={failed} {s.Title}");
            }
        }
    }
}
