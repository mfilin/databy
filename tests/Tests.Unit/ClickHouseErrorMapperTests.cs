using ClickHouse.Driver;
using Databy.Reports.Providers.ClickHouse;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace Tests.Unit;

[Trait("Category", "T1")]
public sealed class ClickHouseErrorMapperTests
{
    [Theory]
    [InlineData(159, typeof(TimeoutException))]
    [InlineData(241, typeof(InvalidOperationException))]
    [InlineData(396, typeof(InvalidOperationException))]
    [InlineData(164, typeof(InvalidOperationException))]
    [InlineData(497, typeof(InvalidOperationException))]
    [InlineData(60, typeof(InvalidOperationException))]
    [InlineData(456, typeof(InvalidOperationException))]
    [InlineData(394, typeof(OperationCanceledException))]
    [InlineData(999, typeof(InvalidOperationException))]
    public void Ch24_ServerCodesMapToSafeExceptions(int code, Type expected)
    {
        var exception = ClickHouseErrorMapper.Map(new ClickHouseServerException(
            $"Code: {code}. DB::Exception: secret table secret_db.secret_table",
            "SELECT * FROM secret_db.secret_table",
            code));

        Assert.IsType(expected, exception);
        Assert.Contains(code.ToString(), exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("SELECT", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secret_db", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Ch25_BadQueryParameterDoesNotLeakValue()
    {
        var exception = ClickHouseErrorMapper.Map(new ClickHouseServerException(
            "Code: 457. DB::Exception: Value 'top-secret-value' cannot be parsed",
            "SELECT {p:String}",
            457));

        Assert.IsType<InvalidOperationException>(exception);
        Assert.Contains("457", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("top-secret-value", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Ch26_OnlySafeCodesWriteServerFirstLineToLog()
    {
        var sink = new CapturingSink();
        var previous = Log.Logger;
        Log.Logger = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(sink).CreateLogger();
        try
        {
            ClickHouseErrorMapper.Map(new ClickHouseServerException(
                "Code: 457. DB::Exception: Value 'top-secret-value' cannot be parsed",
                "SELECT {p:String}", 457));
            ClickHouseErrorMapper.Map(new ClickHouseServerException(
                "Code: 999. DB::Exception: secret table secret_db.secret_table",
                "SELECT * FROM secret_db.secret_table", 999));
            ClickHouseErrorMapper.Map(new ClickHouseServerException(
                "Code: 159. DB::Exception: Timeout exceeded",
                "SELECT 1", 159));
        }
        finally
        {
            Log.Logger = previous;
        }

        var text = string.Join('\n', sink.Events.Select(item => item.RenderMessage()));
        Assert.Contains("159", text, StringComparison.Ordinal);
        Assert.Contains("Timeout exceeded", text, StringComparison.Ordinal);
        Assert.DoesNotContain("top-secret-value", text, StringComparison.Ordinal);
        Assert.DoesNotContain("secret_db", text, StringComparison.Ordinal);
        Assert.DoesNotContain("secret_table", text, StringComparison.Ordinal);
    }

    private sealed class CapturingSink : ILogEventSink
    {
        public List<LogEvent> Events { get; } = [];

        public void Emit(LogEvent logEvent) => Events.Add(logEvent);
    }
}
