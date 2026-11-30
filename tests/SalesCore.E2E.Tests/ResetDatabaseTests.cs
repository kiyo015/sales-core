namespace SalesCore.E2E.Tests;

/// <summary>端から端までのテストの DB を作り直す SQL は、その DB の時だけ作る(開発用・結合テスト用の DB を消さない。2026-11-30 本人の決定)。</summary>
public sealed class ResetDatabaseTests
{
    [Theory]
    [InlineData("salescore")]
    [InlineData("salescore_dev")]
    [InlineData("salescore_test")] // 結合テストの DB(接続文字列の DB 名を替え忘れた時)
    [InlineData("SALESCORE_E2E_TEST")]
    [InlineData("salescore_e2e_test2")]
    [InlineData("")]
    public void 端から端までのテストのDBでなければ_作り直さない(string database) =>
        Assert.Throws<InvalidOperationException>(() => WebAppFixture.ResetSql(database));

    [Fact]
    public void 端から端までのテストのDBなら_作り直す() => Assert.Contains("DROP SCHEMA", WebAppFixture.ResetSql("salescore_e2e_test"));
}
