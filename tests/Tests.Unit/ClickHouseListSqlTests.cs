using Databy.Reports.Providers.ClickHouse;

namespace Tests.Unit;

[Trait("Category", "T1")]
public sealed class ClickHouseListSqlTests
{
    [Theory]
    [InlineData("SELECT k.row_id AS row_id FROM input_keys AS k ORDER BY k.row_id")]
    [InlineData("SELECT k.row_id AS row_id FROM input_keys AS k ORDER BY row_id")]
    [InlineData("SELECT k.row_id AS row_id FROM input_keys AS k ORDER BY k.row_id, k.row_id")]
    [InlineData("SELECT k.row_id AS row_id FROM input_keys AS k ORDER BY k.row_id ASC")]
    [InlineData("SELECT k.row_id AS row_id FROM input_keys AS k ORDER BY k.row_id ASC NULLS LAST")]
    [InlineData("SELECT k.row_id AS row_id FROM input_keys AS k ORDER BY k.row_id NULLS LAST")]
    [InlineData("SELECT k.row_id AS row_id FROM input_keys AS k ORDER BY k.row_id, k.row_id DESC")]
    public void Cl01_AscendingRowIdIsAccepted(string sql)
    {
        ClickHouseListReportRunner.EnsureOrderedByResultKey(sql, "row_id", "ch.list");
    }

    [Theory]
    [InlineData("SELECT k.row_id AS row_id FROM input_keys AS k")]
    [InlineData("SELECT k.row_id AS row_id FROM input_keys AS k ORDER BY k.row_id DESC")]
    [InlineData("SELECT k.row_id AS row_id FROM input_keys AS k ORDER BY k.name, k.row_id")]
    [InlineData("SELECT k.row_id AS row_id FROM input_keys AS k ORDER BY k.row_id + 1")]
    public void Cl02_MissingOrWrongOrderIsRejected(string sql)
    {
        var exception = Assert.Throws<InvalidOperationException>(
            () => ClickHouseListReportRunner.EnsureOrderedByResultKey(sql, "row_id", "ch.list"));

        Assert.Contains("row_id", exception.Message);
        Assert.DoesNotContain("SELECT", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("SELECT k.row_id AS row_id FROM input_keys AS k ORDER BY k.row_id")]
    [InlineData("SELECT k.row_id AS row_id FROM INPUT_KEYS AS k ORDER BY k.row_id")]
    [InlineData("SELECT k.row_id AS row_id FROM \"input_keys\" AS k ORDER BY k.row_id")]
    public void Cl03_InputKeysTokenIsAccepted(string sql)
    {
        ClickHouseListReportRunner.EnsureUsesInputKeys(sql, "ch.list");
    }

    [Theory]
    [InlineData("SELECT 'input_keys' AS name FROM demo.orgs")]
    [InlineData("SELECT k.row_id AS row_id FROM demo.orgs AS k -- input_keys\nORDER BY k.row_id")]
    [InlineData("SELECT k.row_id AS row_id FROM demo.orgs AS k /* input_keys */ ORDER BY k.row_id")]
    public void Cl04_InputKeysInStringOrCommentIsRejected(string sql)
    {
        var exception = Assert.Throws<InvalidOperationException>(
            () => ClickHouseListReportRunner.EnsureUsesInputKeys(sql, "ch.list"));

        Assert.Contains("не использует таблицу input_keys", exception.Message);
    }
}
