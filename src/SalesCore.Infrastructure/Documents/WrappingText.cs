using System.Text.RegularExpressions;
using MigraDoc.DocumentObjectModel;

namespace SalesCore.Infrastructure.Documents;

/// <summary>
/// 長さの決まっていない文(名前・住所・商品名など)を段落に足す。MigraDoc は空白とハイフンでしか折り返さず、
/// 空白の無い日本語は欄や紙の右端を越えて出る(2026-12-28 の試作)。折り返してよい単位に切って、別々の要素として足す。
/// </summary>
public static partial class WrappingText
{
    // 1つの単位 = 開き括弧(2つまで) + 半角の英数の続き(10字まで)か1文字 + 行の頭に置かない字(3つまで)。
    // 数に上限を置くのは、同じ字だけが続く文でも欄の幅に収めるため
    // ponytail: 行の頭に置かない字は主なものだけ。JIS X 4051 の全部が要るなら組版の部品を使う
    [GeneratedRegex(@"[（「『【〔［｛([{]{0,2}(?:[A-Za-z0-9][A-Za-z0-9,.\-]{0,9}|[\uD800-\uDBFF][\uDC00-\uDFFF]|.)[、。，．）」』】〕］｝)\]},.・ーぁぃぅぇぉっゃゅょァィゥェォッャュョ々！？!?%％\p{M}]{0,3}", RegexOptions.Singleline)]
    private static partial Regex Unit();

    public static void AddWrappingText(this Paragraph paragraph, string text)
    {
        foreach (Match unit in Unit().Matches(text)) paragraph.AddText(unit.Value);
    }
}
