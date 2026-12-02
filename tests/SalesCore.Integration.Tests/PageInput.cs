global using static SalesCore.Integration.Tests.PageInput;

using Bunit;
using Microsoft.AspNetCore.Components;

namespace SalesCore.Integration.Tests;

/// <summary>画面のテスト(bUnit)の入力。</summary>
internal static class PageInput
{
    /// <summary>
    /// 画面のテストが描画を待つ長さ。ユースケースは本物の DB を使うので長めにする(既定の1秒では CI の Release で足りないことがあった。2026-10-30)。
    /// 各テストのクラスもこれを使う(クラスごとに持つと値がずれる。PR #34 の AIレビュー3回目の Minor 4)。
    /// </summary>
    public static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    /// <summary>
    /// 欄に値を入れ、画面に入ったのを見てから次へ進む。
    /// 要素を探すのと入れるのを画面の描画と同じ順番待ち(InvokeAsync)の中で行う。外で探すと、入れるまでの間に描き直されて、
    /// 探した要素の操作の口が無くなることがある(UnknownEventHandlerIdException。2026-12-01 の CI)。
    /// </summary>
    public static void Type<TPage>(IRenderedComponent<TPage> page, string selector, string value) where TPage : IComponent
    {
        page.InvokeAsync(() => page.Find(selector).Change(value)).GetAwaiter().GetResult();
        page.WaitForAssertion(() => Assert.Equal(value, page.Find(selector).GetAttribute("value") ?? ""), Wait);
    }
}
