using System.Globalization;
using Databy.Reports.Input;
using Databy.Reports.Providers.Shared;
using Databy.Reports.Services;

namespace Tests.Unit;

[Trait("Category", "T1")]
public sealed class ListStreamMergerTests
{
    private static readonly string[] DatabaseColumns = ["Результат"];

    [Fact]
    public async Task Lm01_BatchesAndNotFoundRowsFollowSourceOrder()
    {
        using var stage = Stage(
            (1, null, "one"),
            (2, null, "two"),
            (3, null, "three"),
            (4, null, "four"));
        var database = new[]
        {
            new BatchRow(1, ["a"]),
            new BatchRow(2, ["b1"]),
            new BatchRow(2, ["b2"]),
            new BatchRow(4, ["d"])
        };

        var result = await Merge(stage, database, batchSize: 2);

        using (result)
        {
            Assert.Equal(5, result.RowCount);
            var rows = Rows(result);
            Assert.Equal(["Найдено", "Найдено", "Найдено", "Не найдено", "Найдено"],
                rows.Select(row => row[^1]));
            Assert.Equal(["one", "two", "two", "three", "four"], rows.Select(row => row[0]));
            Assert.Equal(["a", "b1", "b2", "", "d"], rows.Select(row => row[1]));
        }
    }

    [Fact]
    public async Task Lm02_InputErrorGetsReasonAndNoDatabaseRow()
    {
        using var stage = Stage(
            (1, null, "one"),
            (2, "неверная дата", "two"),
            (3, null, "three"));
        var database = new[]
        {
            new BatchRow(1, ["a"]),
            new BatchRow(3, ["c"])
        };

        var result = await Merge(stage, database, batchSize: 2);

        using (result)
        {
            var rows = Rows(result);
            Assert.Equal("Ошибка во входных данных: неверная дата", rows[1][^1]);
            Assert.Equal("", rows[1][1]);
            Assert.Equal(["Найдено", "Найдено"], new[] { rows[0][^1], rows[2][^1] });
        }
    }

    [Fact]
    public async Task Lm03_EmptyDatabaseGivesNotFoundForAllRows()
    {
        using var stage = Stage((1, null, "one"), (2, null, "two"));

        var result = await Merge(stage, [], batchSize: 10);

        using (result)
        {
            Assert.Equal(2, result.RowCount);
            Assert.All(Rows(result), row => Assert.Equal("Не найдено", row[^1]));
        }
    }

    [Fact]
    public async Task Lm04_ForeignRowIdIsRejectedWithoutValue()
    {
        using var stage = Stage((1, null, "one"));
        var database = new[] { new BatchRow(1, ["a"]), new BatchRow(7, ["x"]) };

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Merge(stage, database, batchSize: 10));

        Assert.Contains("чужой row_id", exception.Message);
        Assert.DoesNotContain("7", exception.Message);
        Assert.DoesNotContain("x", exception.Message);
    }

    [Fact]
    public async Task Lm05_DescendingRowIdsAreRejectedWithoutValue()
    {
        using var stage = Stage((1, null, "one"), (2, null, "two"));
        var database = new[] { new BatchRow(2, ["b"]), new BatchRow(1, ["a"]) };

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Merge(stage, database, batchSize: 10));

        Assert.Contains("не отсортирован", exception.Message);
    }

    [Fact]
    public async Task Lm06_ProgressIsReportedPerMergeBatch()
    {
        using var stage = Stage((1, null, "one"), (2, null, "two"), (3, null, "three"));
        var progress = new List<ListQueryProgress>();

        var result = await Merge(stage, [new BatchRow(1, ["a"])], batchSize: 2,
            new InlineProgress<ListQueryProgress>(progress.Add));

        using (result)
        {
            Assert.Equal([2, 3], progress.Select(item => item.ProcessedRows));
            Assert.Equal([1, 2], progress.Select(item => item.BatchNumber));
            Assert.All(progress, item => Assert.Equal(3, item.TotalRows));
            Assert.True(progress[^1].IsFinal);
        }
    }

    [Fact]
    public void Lc01_ResultKeyMustBePresentAndInteger()
    {
        var missing = new ListContractValidator("lst.test");
        var wrongType = new ListContractValidator("lst.test");

        Assert.Contains("нет колонки результата",
            Assert.Throws<InvalidOperationException>(() => missing.ValidateResultKey(false, null, 1)).Message);
        Assert.Contains("целочисленной",
            Assert.Throws<InvalidOperationException>(
                () => wrongType.ValidateResultKey(true, typeof(string), 1)).Message);
    }

    [Fact]
    public void Lc02_SchemaDifferenceAndForeignKeyAreRejected()
    {
        var schema = new ListContractValidator("lst.test");
        schema.ValidateColumns(["a", "b"], 1);
        Assert.Contains("отличается",
            Assert.Throws<InvalidOperationException>(
                () => schema.ValidateColumns(["a", "c"], 2)).Message);

        var keys = new ListContractValidator("lst.test");
        Assert.Contains("чужой row_id",
            Assert.Throws<InvalidOperationException>(
                () => keys.ValidateKeys([1, 2], [3], 1)).Message);
    }

    [Fact]
    public void Lc04_ColumnTypesMustMatchBetweenBatches()
    {
        var schema = new ListContractValidator("lst.test");
        schema.ValidateColumns(["a", "b"], [typeof(int), typeof(string)], 1);

        var exception = Assert.Throws<InvalidOperationException>(
            () => schema.ValidateColumns(["a", "b"], [typeof(int), typeof(decimal)], 2));

        Assert.Contains("отличается", exception.Message);
        Assert.DoesNotContain("decimal", exception.Message);
    }

    [Fact]
    public void Lc03_EmptyOrNonIntegerKeyIsRejected()
    {
        var empty = new ListContractValidator("lst.test");
        var text = new ListContractValidator("lst.test");

        Assert.Contains("пустой row_id",
            Assert.Throws<InvalidOperationException>(() => empty.ReadRowId(null, 1)).Message);
        Assert.Contains("не является целым",
            Assert.Throws<InvalidOperationException>(() => text.ReadRowId("abc", 1)).Message);
    }

    private static async Task<ReportQueryResult> Merge(InputStage stage,
        IEnumerable<BatchRow> databaseRows, int batchSize,
        IProgress<ListQueryProgress>? progress = null)
    {
        var rows = new Queue<BatchRow>(databaseRows);
        return await ListStreamMerger.MergeAsync(
            stage,
            DatabaseColumns,
            _ => new ValueTask<BatchRow?>(rows.Count > 0 ? rows.Dequeue() : null),
            new ListContractValidator("lst.test"),
            batchSize,
            "Статус поиска",
            100,
            progress,
            CancellationToken.None);
    }

    private static string[][] Rows(ReportQueryResult result) =>
        result.Preview.Table.Rows.Cast<System.Data.DataRow>()
            .Select(row => row.ItemArray.Select(value => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "")
                .ToArray())
            .ToArray();

    private static InputStage Stage(params (int RowId, string? Error, string Value)[] rows)
    {
        var stage = new InputStage(
            InputStage.CreatePath(),
            ["Ключ"],
            new Dictionary<string, int>(StringComparer.Ordinal) { ["p_key"] = 0 });

        using (var writer = stage.OpenWriter())
        {
            InputStage.WriteRecord(writer, ["Ключ", InputStage.RowIdColumn, InputStage.ErrorColumn]);
            foreach (var row in rows)
            {
                InputStage.WriteRecord(writer, [
                    row.Value,
                    row.RowId.ToString(CultureInfo.InvariantCulture),
                    row.Error ?? ""
                ]);
            }
        }

        stage.TotalRows = rows.Length;
        return stage;
    }

    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
