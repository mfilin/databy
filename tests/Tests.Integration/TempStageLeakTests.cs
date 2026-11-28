using Xunit;

namespace Tests.Integration;

/// <summary>Проверка, что после T2-набора не остаётся временных stage-файлов.</summary>
[Trait("Category", "T2")]
[Collection(PostgresCollection.Name)]
public sealed class TempStageLeakTests(PostgresFixture fixture)
{
    [Fact]
    public void PQ15_NoStagedFilesRemainAfterSuite()
    {
        // Сравниваем набор имён с зафиксированным на старте набора: файлы,
        // оставшиеся от аварийно прерванного прогона, не считаются утечкой.
        var leaked = TempStageTracker.NewResultFilesSince(fixture.StagedFilesAtStart);
        Assert.Empty(leaked);
    }
}
