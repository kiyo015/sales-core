using MigraDoc.DocumentObjectModel;
using MigraDoc.Rendering;
using PdfSharp.Fonts;

namespace SalesCore.Infrastructure.Documents;

/// <summary>
/// 帳票の PDF の土台(段階5)。用紙・余白・フォントをそろえて文書を作り、PDF のバイト列にする。
/// 同じ文書でも、作り直すとバイト列は変わる(作成日時などが入る)。発行した PDF は作り直さず、保存した本体を使う。
/// </summary>
public static class PdfDocuments
{
    private const string FontFamily = "BIZ UDGothic";

    // PDFsharp の設定はプロセスに1つ。機械に入っているフォントは使わない(手元と CI・サーバーで同じ字形にする)
    static PdfDocuments() => GlobalFontSettings.FontResolver = new EmbeddedFont();

    /// <summary>A4 縦・余白 20mm・10pt の文書。</summary>
    public static Document Create(string title)
    {
        var document = new Document { Info = { Title = title } };
        var normal = document.Styles[StyleNames.Normal]!;
        normal.Font.Name = FontFamily;
        normal.Font.Size = 10;
        var page = document.AddSection().PageSetup;
        page.PageFormat = PageFormat.A4;
        page.LeftMargin = page.RightMargin = page.TopMargin = page.BottomMargin = "20mm";
        return document;
    }

    public static byte[] Render(Document document)
    {
        var renderer = new PdfDocumentRenderer { Document = document };
        renderer.RenderDocument();
        using var stream = new MemoryStream();
        renderer.PdfDocument.Save(stream, closeStream: false);
        return stream.ToArray();
    }

    // どの書体の名前にも、埋め込んだ1つを返す。太字は PDFsharp が太らせる(Bold のファイルは入れない。2026-12-28 本人の決定)
    private sealed class EmbeddedFont : IFontResolver
    {
        private const string FileName = "BIZUDGothic-Regular.ttf";

        public FontResolverInfo ResolveTypeface(string familyName, bool isBold, bool isItalic) => new(FileName, isBold, isItalic);

        public byte[] GetFont(string faceName)
        {
            using var resource = typeof(PdfDocuments).Assembly.GetManifestResourceStream(FileName)
                ?? throw new InvalidOperationException($"フォント {FileName} がアセンブリに無い。");
            using var stream = new MemoryStream();
            resource.CopyTo(stream);
            return stream.ToArray();
        }
    }
}
