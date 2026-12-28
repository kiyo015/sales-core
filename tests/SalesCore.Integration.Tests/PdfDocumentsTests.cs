using MigraDoc.DocumentObjectModel;
using SalesCore.Infrastructure.Documents;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;

namespace SalesCore.Integration.Tests;

/// <summary>帳票の PDF の土台(段階5)。作った PDF を、作る部品とは別の部品(PdfPig)で読んで確かめる。DB は使わない。手元(Windows)と CI(Linux)の両方で流れる。</summary>
public class PdfDocumentsTests
{
    private const double MarginInPoints = 20 / 25.4 * 72; // 20mm

    // 空白の無い長い文。MigraDoc は空白でしか折り返さず、そのままだと紙の右端を越える(2026-12-28 の試作)
    private const string Long = "第一製造部資材購買課向けの特別仕様で、長い商品の名前を空白なしで続けて書いた時に（株）見本商店の請求書の右の余白からはみ出さず、行の終わりで折り返すことを確かめる文。";

    [Theory]
    [InlineData("請求書　株式会社見本商店　御中")]
    [InlineData("髙﨑德濵閒①㈱№Ⅲ")] // 人名の異体字と機種依存文字
    [InlineData("～−－￥1,234▲500※軽減税率8%")]
    public void 日本語がPDFに入り_同じ文字で読み出せる(string text)
    {
        var letters = Letters(Pdf(section => section.AddParagraph(text)));

        Assert.Equal(WithoutSpaces(text), WithoutSpaces(string.Concat(letters.Select(l => l.Value))));
        Assert.All(letters, l => Assert.Contains("BIZ UDGothic", l.FontName)); // 別のフォントに置き換わっていない
        Assert.All(letters, l => Assert.Matches("^[A-Z]{6}\\+", l.FontName!)); // 使った字だけを埋め込んでいる(見る機械にフォントが無くても出る)
    }

    [Fact]
    public void 太字も同じフォントで出る()
    {
        var letters = Letters(Pdf(section => section.AddParagraph("請求書").Format.Font.Bold = true));

        Assert.Equal("請求書", string.Concat(letters.Select(l => l.Value)));
        Assert.All(letters, l => Assert.Contains("BIZ UDGothic", l.FontName));
    }

    [Fact]
    public void 空白の無い長い文は_右の余白の内側で折り返す()
    {
        var pdf = Pdf(section => section.AddParagraph().AddWrappingText(Long));

        using var document = PdfDocument.Open(pdf);
        var page = document.GetPage(1);
        Assert.InRange(page.Letters.Max(l => l.BoundingBox.Right), 0, page.Width - MarginInPoints);
        Assert.Equal(Long, string.Concat(page.Letters.Select(l => l.Value)));
        Assert.True(Lines(page.Letters).Count > 1);
    }

    [Theory]
    [InlineData(Long)]
    [InlineData("ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ")] // 空白の無い長い型番
    [InlineData("ーーーーーーーーーーーーーーーーーーーーーーーーーーーーーー")] // 行の頭に置かない字だけが続く
    [InlineData("（（（（（（（（（（（（（（（（（（（（（（（（（（（（（（")]
    public void 表の欄でも_欄の幅の内側で折り返す(string text)
    {
        var pdf = Pdf(section =>
        {
            var table = section.AddTable();
            table.AddColumn("30mm");
            table.AddColumn("30mm");
            var row = table.AddRow();
            row.Cells[0].AddParagraph().AddWrappingText(text);
            row.Cells[1].AddParagraph("隣");
        });

        var letters = Letters(pdf);
        var next = letters.Single(l => l.Value == "隣");
        var cell = letters.Where(l => l != next).ToList();
        Assert.Equal(text, string.Concat(cell.Select(l => l.Value)));
        Assert.InRange(cell.Max(l => l.BoundingBox.Right), 0, next.BoundingBox.Left);
    }

    [Fact]
    public void 句読点と閉じ括弧で行を始めず_開き括弧で行を終えない()
    {
        // 幅を1mmずつ変えて、いろいろな所で折り返させる
        for (var width = 30; width <= 60; width++)
        {
            var pdf = Pdf(section =>
            {
                var table = section.AddTable();
                table.AddColumn($"{width}mm");
                table.AddRow().Cells[0].AddParagraph().AddWrappingText(Long);
            });

            var lines = Lines(Letters(pdf));
            Assert.All(lines, line => Assert.DoesNotContain(line[0], "、。）"));
            Assert.All(lines, line => Assert.DoesNotContain(line[^1], "（"));
        }
    }

    [Fact]
    public void 短い型番と数は_ハイフンの後のほかでは折り返さない()
    {
        for (var width = 25; width <= 60; width++)
        {
            var pdf = Pdf(section =>
            {
                var table = section.AddTable();
                table.AddColumn($"{width}mm");
                table.AddRow().Cells[0].AddParagraph().AddWrappingText("業務用の緑茶の袋入り AB-1234 を1,250個まとめて納める");
            });

            var lines = Lines(Letters(pdf));
            Assert.Contains(lines, line => line.Contains("AB-")); // ハイフンの後は MigraDoc が折り返すことがある
            Assert.Contains(lines, line => line.Contains("1234"));
            Assert.Contains(lines, line => line.Contains("1,250"));
        }
    }

    [Fact]
    public void 同時に作っても_中身が混ざらない()
    {
        // PDFsharp のフォントの設定と控えはプロセスに1つ。画面と API は同時に発行する
        var wrong = Enumerable.Range(0, 100).AsParallel().WithDegreeOfParallelism(8)
            .Select(i => (Expected: $"請求書{i}番", Actual: string.Concat(Letters(Pdf(s => s.AddParagraph($"請求書{i}番"))).Select(l => l.Value))))
            .Where(x => x.Expected != x.Actual).ToList();

        Assert.Empty(wrong);
    }

    private static byte[] Pdf(Action<Section> write)
    {
        var document = PdfDocuments.Create("見本");
        write(document.LastSection);
        return PdfDocuments.Render(document);
    }

    private static List<Letter> Letters(byte[] pdf)
    {
        using var document = PdfDocument.Open(pdf);
        return document.GetPages().SelectMany(p => p.Letters).ToList();
    }

    // 同じ高さの字を1行にする(上から下、左から右)
    private static List<string> Lines(IEnumerable<Letter> letters) => letters
        .GroupBy(l => (int)l.StartBaseLine.Y)
        .OrderByDescending(g => g.Key)
        .Select(g => string.Concat(g.OrderBy(l => l.StartBaseLine.X).Select(l => l.Value)))
        .ToList();

    private static string WithoutSpaces(string text) => string.Concat(text.Where(c => !char.IsWhiteSpace(c)));
}
