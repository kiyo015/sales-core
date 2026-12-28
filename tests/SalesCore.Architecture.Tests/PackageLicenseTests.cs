using System.Text.Json;

namespace SalesCore.Architecture.Tests;

/// <summary>
/// 部品の版とライセンス。PDF を作る MigraDoc は 6.2.4 までが MIT で、6.5.0 から AGPL-3.0(2026-12-25 に NuGet の各版の情報で確かめた)。
/// 版を上げると、このシステムを使わせる相手にソースコードを渡す義務が生じうるので、上げたら落とす。
/// </summary>
public class PackageLicenseTests
{
    [Theory]
    [InlineData("PDFsharp-MigraDoc")]
    [InlineData("PDFsharp")] // MigraDoc が引く。直接参照を足すと、こちらだけ上げられる
    public void PDFを作る部品は_MITの版のまま(string package)
    {
        Assert.Equal([$"{package}/6.2.4"], ProductPackages().Where(p => p.StartsWith(package + "/", StringComparison.OrdinalIgnoreCase)));
    }

    // PDF を読む PdfPig はテストだけで使う(2026-12-28 本人の決定)
    [Fact]
    public void PDFを読む部品は_製品に入れない()
    {
        Assert.DoesNotContain(ProductPackages(), p => p.StartsWith("PdfPig/", StringComparison.OrdinalIgnoreCase));
    }

    // このテストのプロジェクトは Api と Web を参照しているので、製品が使う部品(間接のものも)が全部並ぶ
    private static List<string> ProductPackages()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "SalesCore.Architecture.Tests.deps.json");
        using var json = JsonDocument.Parse(File.ReadAllText(path));
        return json.RootElement.GetProperty("libraries").EnumerateObject().Select(p => p.Name).ToList();
    }
}
