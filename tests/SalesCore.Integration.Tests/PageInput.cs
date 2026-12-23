global using static SalesCore.Integration.Tests.PageInput;

using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;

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

    /// <summary>入力の欄を並びの番号で指す <see cref="Type{TPage}(IRenderedComponent{TPage}, string, string)"/>(id の無い、マスタの登録の欄)。</summary>
    public static void Type<TPage>(IRenderedComponent<TPage> page, int index, string value) where TPage : IComponent
    {
        page.InvokeAsync(() => page.FindAll("fieldset input")[index].Change(value)).GetAwaiter().GetResult();
        page.WaitForAssertion(() => Assert.Equal(value, page.FindAll("fieldset input")[index].GetAttribute("value") ?? ""), Wait);
    }

    /// <summary>
    /// ボタンを押し、押した処理が終わるまで待つ。欄の入力と同じ理由で、探すのと押すのを描画と同じ順番待ちの中で行う。
    /// 画面のテストは、<c>Click()</c>・<c>Submit()</c>・<c>Change()</c> を直接呼ばない(PageTestOperationTests が止める。2026-12-23)。
    /// </summary>
    public static void Press<TPage>(IRenderedComponent<TPage> page, string selector) where TPage : IComponent =>
        page.InvokeAsync(() => page.Find(selector).ClickAsync(new MouseEventArgs())).GetAwaiter().GetResult();

    /// <summary>フォームを送り、送った処理が終わるまで待つ。<see cref="Press"/> と同じ。</summary>
    public static void SubmitForm<TPage>(IRenderedComponent<TPage> page, string selector = "form") where TPage : IComponent =>
        SubmitFormAsync(page, selector).GetAwaiter().GetResult();

    /// <summary>フォームを送り、終わりを待たずに返る。処理を途中で止めておくテスト(問い合わせの門)で使い、門を開けてから待つ。</summary>
    public static Task SubmitFormAsync<TPage>(IRenderedComponent<TPage> page, string selector = "form") where TPage : IComponent =>
        page.InvokeAsync(() => page.Find(selector).SubmitAsync());
}
