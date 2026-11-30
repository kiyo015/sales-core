using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Xunit.Abstractions;
using static Microsoft.Playwright.Assertions;
using static SalesCore.E2E.Tests.E2EScreens;

namespace SalesCore.E2E.Tests;

/// <summary>
/// 段階3の端から端まで(Day60 の完了条件)。営業が見積 → 受注 → 出荷、経理が締め → 入金(一部・過入金)→ 次の締めで繰越 → 月次締めで残高、を
/// 本物のブラウザで1本通す。日付は画面のプロセスの時計(<see cref="WebAppFixture.SetClockAsync"/>)を 2025年10月〜2026年1月に動かして作る
/// (見積から作る受注の受注日は今日、月次締めは終わった月だけなので、時計が1つでは通せない)。
/// <para>
/// 金額は結合テスト(CarryOverApiTests・MonthlyClosingTests の10月〜12月)と同じ。違うのは年(1年前)と、11月の入金が 11/15 と、11月の出荷が同じ受注の残り、の3つで、
/// どれも同じ月の中なので金額は変わらない。手で計算した値:
///   10月: 10箱 1,050 ＋ 税105 ＝ 請求 1,155。残高 0 ＋ 1,155 ＝ 1,155
///   11月: 2箱 231。請求 ＝ 1,155 − 500(一部)＋ 231 ＝ 886。締めの後に 11/28 付けの100円。残高 1,155 ＋ 210 ＋ 21 − 600 ＝ 786
///   12月: 1箱 116。2,000円(過入金)。請求 ＝ 886 − 2,100 ＋ 116 ＝ −1,098(支払い不要)。残高 786 ＋ 105 ＋ 11 − 2,000 ＝ −1,098
/// </para>
/// <para>
/// 月次締めは全部の請求先を一度に締め、取引の一番古い月から順にしか締められない。ほかのテストの取引は 2026年10月以後なので、
/// この月次締めに入らず、締めた月(2025年12月まで)に止められもしない。DB は実行の始めに作り直す(WebAppFixture)。
/// </para>
/// </summary>
[Collection(WebCollection.Name)]
public sealed class SalesToClosingE2ETests(WebAppFixture app, ITestOutputHelper output) : IAsyncLifetime
{
    private readonly RequestFailures _failures = new();
    private readonly List<IBrowserContext> _contexts = [];
    private E2EData _data = null!;

    public async Task InitializeAsync() => _data = await E2EData.SeedAsync(app);

    public async Task DisposeAsync()
    {
        foreach (var context in _contexts) await context.DisposeAsync();
        await app.SetClockAsync(null); // ほかのテストは本当の今日で動く
    }

    [Fact]
    public async Task 見積から出荷_締め_入金_繰越_月次締めまで通り_結合テストと同じ金額になる()
    {
        try
        {
            // ── 10/1 営業: 見積 → 提出 → 受注(受注日は時計の今日)→ 承認 → 10箱を出荷 ──
            var sales = await LogInAtAsync("2025-10-01 09:00", _data.Sales);
            await sales.GotoAsync("/quotations/new");
            await SelectAsync(sales, "#customer", _data.Branch);
            await Expect(sales.Locator("#quoted-on")).ToHaveValueAsync("2025-10-01");
            await sales.FillAsync("#valid-until", "2025-10-31");
            await sales.SelectOptionAsync("#product-0", _data.Bolt);
            await Expect(sales.Locator("#unit-price-0")).Not.ToHaveValueAsync("");
            await sales.FillAsync("#quantity-0", "12");
            await sales.GetByRole(AriaRole.Button, new() { Name = "登録" }).ClickAsync();
            await sales.WaitForURLAsync(new Regex(@"/quotations/\d+$"));
            await Expect(sales.Locator("dd.amount")).ToHaveTextAsync("1,260 円");
            await sales.ClickAsync("button.submit");
            await Expect(sales.Locator("dd.status")).ToHaveTextAsync("提出済");
            await sales.ClickAsync("button.order");
            await sales.WaitForURLAsync(new Regex(@"/orders/\d+$"));
            var orderUrl = sales.Url;
            await sales.ClickAsync("button.approve");
            await Expect(sales.Locator("dd.status")).ToHaveTextAsync("承認済");
            await ShipAsync(sales, _data.Warehouse, "2025-10-10", (_data.Bolt, "10"));
            await Expect(sales.Locator("dd.status")).ToHaveTextAsync("一部出荷");

            // ── 10/31 23:59 経理: 10月末で締める。月はまだ終わっていないので、月次締めは押せない ──
            var accounting = await LogInAtAsync("2025-10-31 23:59", _data.Accounting);
            await CloseInvoiceAsync(accounting, "2025-10-31", previous: "0", received: "0", carriedOver: "0", salesAmount: "1,050", tax: "105", total: "1,155");
            await accounting.GotoAsync("/monthly-closings");
            await Expect(accounting.Locator(".next-month")).ToHaveTextAsync("2025年10月");
            await Expect(accounting.Locator("button.close-month")).ToBeDisabledAsync();

            // ── 11/1 0:30 経理: 10月を月次締め(UTC ではまだ 10/31)──
            accounting = await LogInAtAsync("2025-11-01 00:30", _data.Accounting);
            await CloseMonthAsync(accounting, 2025, 10, opening: "0", salesAmount: "1,050", tax: "105", received: "0", closing: "1,155");

            // ── 11/30 経理: 一部の入金(500円)、営業: 残りの2箱を出荷、経理: 11月末で締める(繰越)──
            accounting = await LogInAtAsync("2025-11-30 10:00", _data.Accounting);
            await PayAsync(accounting, "2025-11-15", "500");
            await Expect(accounting.Locator("table.allocations tbody tr")).ToHaveTextAsync([new Regex(@"2025-10-31\s*500$")]);
            sales = await LogInAsyncNewPage(_data.Sales);
            await sales.GotoAsync(orderUrl);
            await ShipAsync(sales, _data.Warehouse, "2025-11-10", (_data.Bolt, "2"));
            await Expect(sales.Locator("dd.status")).ToHaveTextAsync("出荷済");
            await CloseInvoiceAsync(accounting, "2025-11-30", previous: "1,155", received: "500", carriedOver: "655", salesAmount: "210", tax: "21", total: "886");

            // ── 12/1 0:30 経理: 締めの後に 11/28 付けの100円。11月を月次締めすると、残高は請求額より100円少ない ──
            accounting = await LogInAtAsync("2025-12-01 00:30", _data.Accounting);
            await PayAsync(accounting, "2025-11-28", "100");
            await CloseMonthAsync(accounting, 2025, 11, opening: "1,155", salesAmount: "210", tax: "21", received: "600", closing: "786");
            // 締めた月の末日の入金は、理由を出して止める
            await FillReceiptAsync(accounting, "2025-11-30", "1");
            await accounting.GetByRole(AriaRole.Button, new() { Name = "登録" }).ClickAsync();
            await Expect(accounting.Locator(".operation-error")).ToContainTextAsync("入金日 2025-11-30 は、月次締めした2025年11月以前の日付");

            // ── 12/31 経理: 過入金(2,000円)。営業: 1箱を受注・出荷。経理: 12月末で締めると、請求額は負(前受)で支払い不要 ──
            accounting = await LogInAtAsync("2025-12-31 10:00", _data.Accounting);
            await PayAsync(accounting, "2025-12-20", "2000");
            await Expect(accounting.Locator("dd.unallocated")).ToHaveTextAsync("1,214"); // 2,000 − 10月の残り 555 − 11月の 231
            sales = await LogInAsyncNewPage(_data.Sales);
            await RegisterOrderAsync(sales, _data.Branch, "2025-12-01", (_data.Bolt, "1"));
            await sales.ClickAsync("button.approve");
            await Expect(sales.Locator("dd.status")).ToHaveTextAsync("承認済");
            await ShipAsync(sales, _data.Warehouse, "2025-12-10", (_data.Bolt, "1"));
            await CloseInvoiceAsync(accounting, "2025-12-31", previous: "886", received: "2,100", carriedOver: "-1,214", salesAmount: "105", tax: "11", total: "-1,098");
            await Expect(accounting.Locator("p.no-payment")).ToBeVisibleAsync();
            await Expect(accounting.Locator("td.allocated-amount")).ToHaveTextAsync("116"); // 締めた時に、前受を今回分に充てる
            await Expect(accounting.Locator("td.outstanding")).ToHaveTextAsync("0");

            // ── 1/1 0:30 経理: 12月を月次締め。残高は前受で負。一覧と推移にも出る ──
            accounting = await LogInAtAsync("2026-01-01 00:30", _data.Accounting);
            await CloseMonthAsync(accounting, 2025, 12, opening: "786", salesAmount: "105", tax: "11", received: "2,000", closing: "-1,098");
            await accounting.GotoAsync("/monthly-closings");
            await Expect(accounting.Locator("table.monthly-closings tbody tr"))
                .ToHaveTextAsync([new Regex(@"2025年12月\s*-1,098$"), new Regex(@"2025年11月\s*786$"), new Regex(@"2025年10月\s*1,155$")]);
            await accounting.GotoAsync($"/receivable-balances/{_data.HeadOffice}");
            await Expect(accounting.Locator("table.history tbody tr")).ToHaveTextAsync([
                new Regex(@"2025年10月\s*0\s*1,050\s*105\s*0\s*1,155$"),
                new Regex(@"2025年11月\s*1,155\s*210\s*21\s*600\s*786$"),
                new Regex(@"2025年12月\s*786\s*105\s*11\s*2,000\s*-1,098$")]);

            _failures.AssertNone();
        }
        catch
        {
            await SaveScreenshotsAsync("sales-to-closing", [.. _contexts.SelectMany(c => c.Pages)]);
            throw;
        }
        finally
        {
            output.WriteLine(app.WebLog);
        }
    }

    // 時計を動かしてログインし直す(Cookie の期限も同じ時計で切れるので、動かすたびに新しいブラウザの文脈でログインする)
    private async Task<IPage> LogInAtAsync(string japanTime, E2EUser user)
    {
        await app.SetClockAsync(new DateTimeOffset(DateTime.ParseExact(japanTime, "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), TimeSpan.FromHours(9)));
        return await LogInAsyncNewPage(user);
    }

    private async Task<IPage> LogInAsyncNewPage(E2EUser user)
    {
        var context = await app.Browser.NewContextAsync(new() { BaseURL = app.BaseUrl });
        _contexts.Add(context);
        var page = await context.NewPageAsync();
        _failures.Watch(page);
        await LogInAsync(page, user);
        return page;
    }

    private static async Task SelectAsync(IPage page, string selector, string value)
    {
        await page.Locator($"{selector} option[value='{value}']").WaitForAsync(new() { State = WaitForSelectorState.Attached });
        await page.SelectOptionAsync(selector, value);
    }

    private async Task CloseInvoiceAsync(IPage page, string closingDate, string previous, string received, string carriedOver, string salesAmount, string tax, string total)
    {
        await page.GotoAsync("/invoices/new");
        await SelectAsync(page, "#billing-customer", _data.HeadOffice);
        await Expect(page.Locator("#closing-date")).ToHaveValueAsync(closingDate); // 初期値は、時計の今日以前で最近の締め日(今日が締め日)
        await page.GetByRole(AriaRole.Button, new() { Name = "締める" }).ClickAsync();
        await page.WaitForURLAsync(new Regex(@"/invoices/\d+$"));
        // 上から 前回請求額・入金額・繰越額・今回売上・消費税・請求額
        await Expect(page.Locator("table.amounts tr:nth-child(-n+6) td")).ToHaveTextAsync([previous, received, carriedOver, salesAmount, tax, total]);
    }

    private async Task FillReceiptAsync(IPage page, string receivedOn, string amount)
    {
        await page.GotoAsync("/receipts/new");
        await SelectAsync(page, "#billing-customer", _data.HeadOffice);
        await page.FillAsync("#received-on", receivedOn);
        await page.FillAsync("#amount", amount);
    }

    private async Task PayAsync(IPage page, string receivedOn, string amount)
    {
        await FillReceiptAsync(page, receivedOn, amount);
        await page.GetByRole(AriaRole.Button, new() { Name = "登録" }).ClickAsync();
        await page.WaitForURLAsync(new Regex(@"/receipts/\d+$"));
    }

    // 次に締める月を締め、移った先の月の画面で、請求先(本社)の行と合計を確かめる
    private async Task CloseMonthAsync(IPage page, int year, int month, string opening, string salesAmount, string tax, string received, string closing)
    {
        await page.GotoAsync("/monthly-closings");
        await Expect(page.Locator(".next-month")).ToHaveTextAsync($"{year}年{month}月");
        await page.ClickAsync("button.close-month");
        await page.WaitForURLAsync(new Regex($"/monthly-closings/{year}/{month}$"));
        var amounts = new[] { opening, salesAmount, tax, received, closing };
        await Expect(page.Locator("table.balances tbody td")).ToHaveTextAsync([_data.HeadOffice, "E2E 本社", .. amounts]); // 支店の売上も本社の1行に入る
        await Expect(page.Locator("table.balances tfoot td")).ToHaveTextAsync(amounts);
    }
}
