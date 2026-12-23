using System.Text.RegularExpressions;

namespace SalesCore.Architecture.Tests;

/// <summary>
/// 画面のテストの操作は、共通の部品だけで行う(段階3の振り返りで決め、2026-12-23 に残りを直した)。
/// bUnit の <c>Click()</c>・<c>Submit()</c>・<c>Change()</c> を直接呼ぶと、探してから押すまでに描き直されて落ちることがあり、処理の終わりも待たない(<c>PageInput</c> を使う)。
/// Playwright の <c>WaitForURLAsync</c> は、画面の中の移動の後に読み込みの終わりを待ち続けて時間切れになることがある(<c>E2EScreens.WaitForPageAsync</c> を使う)。
/// 行ごとに文字で調べるので、間接的な呼び方までは止めない。
/// </summary>
public class PageTestOperationTests
{
    // 引数の無い Click()・Submit()・SubmitAsync() と、探した要素から続けて呼ぶ形。Playwright の ClickAsync()・Domain の quotation.Submit(日付) やユースケースの SubmitAsync(id) は当たらない
    private static readonly Regex Direct = new(
        @"\.(Click|Submit|SubmitAsync)\(\s*\)|\b(Find|FindAll)\(.*\)(\[[^\]]*\])?\.(Click|Submit|Change|Input)(Async)?\(|\.WaitForURLAsync\(");

    [Fact]
    public void 画面のテストは_操作の部品を通さずに押したり送ったりしない()
    {
        var tests = Path.Combine(RazorMoneyRuleTests.FindRepositoryRoot(), "tests");
        var files = Directory.GetFiles(tests, "*.cs", SearchOption.AllDirectories)
            .Where(f => !Regex.IsMatch(f, @"[\\/](bin|obj)[\\/]") && Path.GetFileName(f) is not ("PageInput.cs" or "PageTestOperationTests.cs")).ToList();
        Assert.Contains(files, f => Path.GetFileName(f) == "SalesOrderPageTests.cs"); // 場所を間違えて何も調べていない、ではないこと

        var direct = files.SelectMany(f => File.ReadLines(f).Select((line, i) => (Line: line, At: $"{Path.GetFileName(f)}:{i + 1}")))
            .Where(l => IsDirect(l.Line)).Select(l => $"{l.At} {l.Line.Trim()}");

        Assert.Empty(direct);
    }

    [Theory]
    [InlineData("page.Find(\"form\").Submit();", true)]
    [InlineData("button.Click();", true)]
    [InlineData("await page.InvokeAsync(() => page.Find($\"button.x-{id}\").ClickAsync(new()));", true)]
    [InlineData("page.FindAll(\"input\")[0].Change(\"5\");", true)]
    [InlineData("await page.WaitForURLAsync(\"**/orders\");", true)]
    [InlineData("Press(page, \"button.approve\");", false)]
    [InlineData("await page.ClickAsync(\"button.approve\");", false)] // Playwright
    [InlineData("await page.GetByRole(AriaRole.Button, new() { Name = \"登録\" }).ClickAsync();", false)] // Playwright
    [InlineData("await page.InvokeAsync(() => form.SubmitAsync());", true)]
    [InlineData("quotation.Submit(QuotedOn);", false)] // Domain
    [InlineData("await Quotations(Roles.Sales).SubmitAsync(quotation.Id);", false)] // ユースケース
    [InlineData("// WaitForURLAsync は使わない", false)]
    public void 調べ方の確認(string line, bool expected) => Assert.Equal(expected, IsDirect(line));

    private static bool IsDirect(string line) => !line.TrimStart().StartsWith("//") && Direct.IsMatch(line);
}
