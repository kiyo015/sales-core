using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Playwright;
using SalesCore.Domain;
using Xunit.Abstractions;
using Xunit.Sdk;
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
/// この月次締めに入らず、締めた月(2026年3月まで)に止められもしない。DB は実行の始めに作り直す(WebAppFixture)。
/// </para>
/// <para>
/// 段階4の端から端まで(Day75 の完了条件)も、このクラスに置く。月次締めは DB に1つで、締めた月の日付は入れられないので、
/// 2026年1月〜3月を締める段階4のテストは、2025年12月まで締める段階3のテストの後に流す(<see cref="OrderAttribute"/> の番号の順)。
/// 段階4のテストだけを流しても通る(取引の一番古い月が2026年1月になる)。
/// </para>
/// </summary>
[Collection(WebCollection.Name)]
[TestCaseOrderer("SalesCore.E2E.Tests.NumberedOrderer", "SalesCore.E2E.Tests")]
public sealed class SalesToClosingE2ETests(WebAppFixture app, ITestOutputHelper output) : IAsyncLifetime
{
    private readonly RequestFailures _failures = new();
    private readonly List<IBrowserContext> _contexts = [];
    private E2EData _data = null!;

    public async Task InitializeAsync() => _data = await E2EData.SeedAsync(app);

    public async Task DisposeAsync()
    {
        foreach (var context in _contexts) await context.DisposeAsync();
        await app.SetClockAsync(null); // 利用者を作らないテストも、本当の今日で動く(利用者を作るテストは、始めにも戻す)
    }

    [Fact, Order(1)]
    public async Task 見積から出荷_締め_入金_繰越_月次締めまで通り_結合テストと同じ金額になる()
    {
        try
        {
            // ── 10/1 営業: 見積 → 提出 → 受注(受注日は時計の今日)→ 承認。10/10 に10箱を出荷(出荷日は今日まで) ──
            var sales = await LogInAtAsync("2025-10-01 09:00", _data.Sales);
            await sales.GotoAsync("/quotations/new");
            await SelectAsync(sales, "#customer", _data.Branch);
            await Expect(sales.Locator("#quoted-on")).ToHaveValueAsync("2025-10-01");
            await sales.FillAsync("#valid-until", "2025-10-31");
            await sales.SelectOptionAsync("#product-0", _data.Bolt);
            await Expect(sales.Locator("#unit-price-0")).Not.ToHaveValueAsync("");
            await sales.FillAsync("#quantity-0", "12");
            await sales.GetByRole(AriaRole.Button, new() { Name = "登録" }).ClickAsync();
            await WaitForPageAsync(sales, new Regex(@"/quotations/\d+$"));
            await Expect(sales.Locator("dd.amount")).ToHaveTextAsync("1,260 円");
            await sales.ClickAsync("button.submit");
            await Expect(sales.Locator("dd.status")).ToHaveTextAsync("提出済");
            await sales.ClickAsync("button.order");
            await WaitForPageAsync(sales, new Regex(@"/orders/\d+$"));
            var orderUrl = sales.Url;
            await sales.ClickAsync("button.approve");
            await Expect(sales.Locator("dd.status")).ToHaveTextAsync("承認済");
            sales = await LogInAtAsync("2025-10-10 09:00", _data.Sales);
            await sales.GotoAsync(orderUrl);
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
                .ToHaveTextAsync([new Regex(@"2025年12月\s*-1,098\s*0$"), new Regex(@"2025年11月\s*786\s*0$"), new Regex(@"2025年10月\s*1,155\s*0$")]); // 買掛金の期末の合計は0(仕入が無い)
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

    /// <summary>
    /// 段階4の端から端まで(Day75 の完了条件。2026-12-21 本人の決定: 結合テストと同じ3か月)。営業の受注110箱は在庫(100箱)が足りず出荷を指示できない →
    /// 購買の発注 → 入荷・検収(2回)→ 出荷できる → 経理の請求の締め・仕入先の請求書の照合 → 1月を締める → 仕入の取消(赤伝)・2月の請求書・支払 → 2月 →
    /// 支払 → 3月、を本物のブラウザで1本通す。日付は 2026年1月〜3月(段階3のテストが 2025年12月まで締める)。
    /// <para>
    /// 金額は結合テスト(PayableClosingTests の6月〜8月)と同じ。違うのは年月と、発注日・検収日の日だけ(どれも同じ月の中)。手で計算した値:
    ///   1/28 にボルト10(80円)・お茶1(33.33円)で 833円、1/29 にお茶1(累計 66.66 → 67 で 34円)。1/31 締めの請求書 952円 = 800 + 80 + 67 + 5
    ///   1月: 0 ＋ 仕入 867 ＋ 税85 − 0 ＝ 952
    ///   2月: 952 ＋ 赤伝 −34(2/1 に 1/29 の仕入を取消) ＋ 税 −3(2/28 締め −37円) − 2/28 の500 ＝ 415
    ///   3月: 415 − 3/10 の415 ＝ 0
    /// 売掛金(本社): 1月にボルト110箱 11,550 ＋ 税1,155 ＝ 12,705。入金は無いので2月・3月も 12,705
    /// </para>
    /// </summary>
    [Fact, Order(2)]
    public async Task 受注から在庫不足_発注_検収_出荷_照合_支払_月次締めまで通り_買掛金が結合テストと同じ金額になる()
    {
        var supplier = $"S{_data.Warehouse[1..]}";
        await using (var db = app.CreateContext())
        {
            var registered = new Supplier(supplier, "E2E 部品メーカー", 31); // 月末締め翌月末払い
            var bolt = await db.Products.SingleAsync(p => p.Code == _data.Bolt);
            var tea = await db.Products.SingleAsync(p => p.Code == _data.Tea);
            db.AddRange(registered,
                SupplierPrice.Register(registered, bolt, 80m, new DateOnly(2025, 1, 1), null, []).Registered,
                SupplierPrice.Register(registered, tea, 33.33m, new DateOnly(2025, 1, 1), null, []).Registered);
            await db.SaveChangesAsync();
        }

        try
        {
            // ── 1/5 営業: 本社の支店から110箱を受注・承認。在庫は100箱なので、出荷を指示できない ──
            var sales = await LogInAtAsync("2026-01-05 09:00", _data.Sales);
            await RegisterOrderAsync(sales, _data.Branch, "2026-01-05", (_data.Bolt, "110"));
            var orderUrl = sales.Url;
            await sales.ClickAsync("button.approve");
            await Expect(sales.Locator("dd.status")).ToHaveTextAsync("承認済");
            await sales.ClickAsync("a.new-shipment");
            await SelectAsync(sales, "#warehouse", _data.Warehouse);
            await sales.Locator("tbody tr", new() { HasText = _data.Bolt }).Locator("input").FillAsync("110");
            await sales.GetByRole(AriaRole.Button, new() { Name = "指示" }).ClickAsync();
            await Expect(sales.Locator(".operation-error"))
                .ToContainTextAsync($"倉庫 {_data.Warehouse} の在庫が足りない: {_data.Bolt} は指示 110、使える数 100(実在庫 100、引当済み 0)");

            // ── 1/5 購買: ボルト10・お茶5を発注。単価は仕入単価が入る ──
            var purchasing = await LogInAsyncNewPage(_data.Purchasing);
            await purchasing.GotoAsync("/purchase-orders/new");
            await SelectAsync(purchasing, "#supplier", supplier);
            await SelectAsync(purchasing, "#warehouse", _data.Warehouse);
            await Expect(purchasing.Locator("#ordered-on")).ToHaveValueAsync("2026-01-05");
            await purchasing.SelectOptionAsync("#product-0", _data.Bolt);
            await Expect(purchasing.Locator("#unit-cost-0")).ToHaveValueAsync("80.00"); // 仕入単価は小数2桁
            await purchasing.FillAsync("#quantity-0", "10");
            await purchasing.ClickAsync("button.add-line");
            await purchasing.SelectOptionAsync("#product-1", _data.Tea);
            await Expect(purchasing.Locator("#unit-cost-1")).ToHaveValueAsync("33.33");
            await purchasing.FillAsync("#quantity-1", "5");
            await purchasing.GetByRole(AriaRole.Button, new() { Name = "登録" }).ClickAsync();
            await WaitForPageAsync(purchasing, new Regex(@"/purchase-orders/\d+$"));
            var purchaseOrderUrl = purchasing.Url;
            await Expect(purchasing.Locator("dd.status")).ToHaveTextAsync("発注済");

            // ── 1/28 購買: ボルト10・お茶1を入荷して検収(833円)。1/29 にお茶1(34円)──
            purchasing = await LogInAtAsync("2026-01-28 09:00", _data.Purchasing);
            await ReceiveAndInspectAsync(purchasing, purchaseOrderUrl, row: 0, ("10", "1"), "833");
            purchasing = await LogInAtAsync("2026-01-29 09:00", _data.Purchasing);
            await ReceiveAndInspectAsync(purchasing, purchaseOrderUrl, row: 1, ("", "1"), "34");

            // ── 1/29 営業: 在庫が110箱になったので出荷できる ──
            sales = await LogInAsyncNewPage(_data.Sales);
            await sales.GotoAsync(orderUrl);
            await ShipAsync(sales, _data.Warehouse, "2026-01-29", (_data.Bolt, "110"));
            await Expect(sales.Locator("dd.status")).ToHaveTextAsync("出荷済");

            // ── 1/31 経理: 本社の請求を締め、仕入先の請求書(952円)を登録すると照合済 ──
            var accounting = await LogInAtAsync("2026-01-31 10:00", _data.Accounting);
            await CloseInvoiceAsync(accounting, "2026-01-31", previous: "0", received: "0", carriedOver: "0", salesAmount: "11,550", tax: "1,155", total: "12,705");
            await RegisterSupplierInvoiceAsync(accounting, supplier, "INV-0131", "2026-01-31", ("800", "80"), ("67", "5"), "952 円");

            // ── 2/1 0:30 経理: 1月を月次締め ──
            accounting = await LogInAtAsync("2026-02-01 00:30", _data.Accounting);
            await ClosePayablesAsync(accounting, 2026, 1, supplier, receivable: ["0", "11,550", "1,155", "0", "12,705"], payable: ["0", "867", "85", "0", "952"]);

            // ── 2/1 購買: 1/29 の仕入(お茶1)を取り消す。赤伝は取り消した日(2/1)の −34円 ──
            purchasing = await LogInAsyncNewPage(_data.Purchasing);
            await purchasing.GotoAsync(purchaseOrderUrl);
            await purchasing.Locator("#receipt-1 button.cancel-purchase").ClickAsync();
            await Expect(purchasing.Locator("#receipt-1 td.reversal-amount")).ToHaveTextAsync("-34");

            // ── 3/10 経理: 2/28 締めの請求書(赤伝だけの −37円)、2/28 に500円を支払う。2月を月次締め ──
            accounting = await LogInAtAsync("2026-03-10 09:00", _data.Accounting);
            await RegisterSupplierInvoiceAsync(accounting, supplier, "INV-0228", "2026-02-28", null, ("-34", "-3"), "-37 円");
            await PaySupplierAsync(accounting, supplier, "2026-02-28", "500");
            await ClosePayablesAsync(accounting, 2026, 2, supplier, receivable: ["12,705", "0", "0", "0", "12,705"], payable: ["952", "-34", "-3", "500", "415"]);

            // ── 3/10 経理: 残りの415円を支払う。4/1 0:30 に3月を月次締めすると0円 ──
            await PaySupplierAsync(accounting, supplier, "2026-03-10", "415");
            accounting = await LogInAtAsync("2026-04-01 00:30", _data.Accounting);
            await ClosePayablesAsync(accounting, 2026, 3, supplier, receivable: ["12,705", "0", "0", "0", "12,705"], payable: ["415", "0", "0", "415", "0"]);

            // 一覧(新しい順。買掛金の期末の合計は最後の列)と仕入先の推移
            await accounting.GotoAsync("/monthly-closings");
            await Expect(accounting.Locator("table.monthly-closings tbody tr").First).ToHaveTextAsync(new Regex(@"^2026年3月\s*[-\d,]+\s*0$"));
            await Expect(accounting.Locator("table.monthly-closings tbody tr", new() { HasText = "2026年2月" })).ToHaveTextAsync(new Regex(@"\s415$"));
            await Expect(accounting.Locator("table.monthly-closings tbody tr", new() { HasText = "2026年1月" })).ToHaveTextAsync(new Regex(@"\s952$"));
            await accounting.GotoAsync($"/payable-balances/{supplier}");
            await Expect(accounting.Locator("table.history tbody tr")).ToHaveTextAsync([
                new Regex(@"2026年1月\s*0\s*867\s*85\s*0\s*952$"),
                new Regex(@"2026年2月\s*952\s*-34\s*-3\s*500\s*415$"),
                new Regex(@"2026年3月\s*415\s*0\s*0\s*415\s*0$")]);

            _failures.AssertNone();
        }
        catch
        {
            await SaveScreenshotsAsync("purchasing-to-closing", [.. _contexts.SelectMany(c => c.Pages)]);
            throw;
        }
        finally
        {
            output.WriteLine(app.WebLog);
        }
    }

    // 発注の画面で、今回の入荷数を入れて今日の日付で入荷し、その入荷(row 行目)の全行を入荷数どおり合格にして今日の日付で検収する
    private static async Task ReceiveAndInspectAsync(IPage page, string purchaseOrderUrl, int row, (string Bolt, string Tea) quantities, string amount)
    {
        await page.GotoAsync(purchaseOrderUrl);
        if (quantities.Bolt != "") await page.FillAsync("#receive-0", quantities.Bolt);
        await page.FillAsync("#receive-1", quantities.Tea);
        await page.ClickAsync("button.receive");
        var receipt = page.Locator($"#receipt-{row}");
        await Expect(receipt.Locator("td.receipt-status")).ToHaveTextAsync("検収待ち");
        var accepted = new[] { quantities.Bolt, quantities.Tea }.Where(q => q != "").ToList();
        for (var i = 0; i < accepted.Count; i++)
        {
            await page.FillAsync($"#accept-{row}-{i}", accepted[i]);
        }
        await receipt.Locator("button.inspect").ClickAsync();
        await Expect(receipt.Locator("td.purchase-amount")).ToHaveTextAsync(amount);
    }

    // 仕入先の請求書を登録して照合する。税率の行は 10% と 8%(空の行は送らない)。締め日の初期値は、今日以前で最近の締め日
    private static async Task RegisterSupplierInvoiceAsync(IPage page, string supplier, string number, string closingDate,
        (string Taxable, string Tax)? standard, (string Taxable, string Tax) reduced, string total)
    {
        await page.GotoAsync("/supplier-invoices/new");
        await SelectAsync(page, "#supplier", supplier);
        await Expect(page.Locator("#closing-date")).ToHaveValueAsync(closingDate);
        await page.FillAsync("#supplier-invoice-number", number);
        if (standard is { } s)
        {
            await page.FillAsync("#taxable-0", s.Taxable);
            await page.FillAsync("#tax-0", s.Tax);
        }
        await page.FillAsync("#taxable-1", reduced.Taxable);
        await page.FillAsync("#tax-1", reduced.Tax);
        await page.GetByRole(AriaRole.Button, new() { Name = "登録して照合する" }).ClickAsync();
        await WaitForPageAsync(page, new Regex(@"/supplier-invoices/\d+$"));
        await Expect(page.Locator("dd.status")).ToHaveTextAsync("照合済");
        await Expect(page.Locator("dd.amount")).ToHaveTextAsync(total);
    }

    private static async Task PaySupplierAsync(IPage page, string supplier, string paidOn, string amount)
    {
        await page.GotoAsync("/payments/new");
        await SelectAsync(page, "#supplier", supplier);
        await Expect(page.Locator("table.unpaid-invoices")).ToBeVisibleAsync();
        await page.FillAsync("#paid-on", paidOn);
        await page.FillAsync("#amount", amount);
        await page.GetByRole(AriaRole.Button, new() { Name = "登録" }).ClickAsync();
        await WaitForPageAsync(page, new Regex(@"/payments/\d+$"));
        await Expect(page.Locator("dd.amount")).ToHaveTextAsync(amount);
    }

    // 次に締める月を締め、月の画面で、この実行の請求先(本社)と仕入先の行を確かめる(ほかのテストの請求先の行もある)
    private async Task ClosePayablesAsync(IPage page, int year, int month, string supplier, string[] receivable, string[] payable)
    {
        await page.GotoAsync("/monthly-closings");
        var next = await page.Locator(".next-month").InnerTextAsync();
        // 段階3のテストが途中で落ちると、締め残した月(2025年)が次になる。原因がこのテストに無いことを、落ちた理由で分かるようにする
        Assert.True(next == $"{year}年{month}月", $"次に締める月が {year}年{month}月 でなく {next}。2025年の月なら、段階3のテスト(見積から月次締めまで)が締め終わっていない。先にそちらの失敗を見る。");
        await page.ClickAsync("button.close-month");
        await WaitForPageAsync(page, new Regex($"/monthly-closings/{year}/{month}$"));
        await Expect(page.Locator("table.balances tbody tr", new() { HasText = _data.HeadOffice }).Locator("td"))
            .ToHaveTextAsync([_data.HeadOffice, "E2E 本社", .. receivable]);
        await Expect(page.Locator("table.payables tbody tr", new() { HasText = supplier }).Locator("td"))
            .ToHaveTextAsync([supplier, "E2E 部品メーカー", .. payable]);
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

    private async Task CloseInvoiceAsync(IPage page, string closingDate, string previous, string received, string carriedOver, string salesAmount, string tax, string total)
    {
        await page.GotoAsync("/invoices/new");
        await SelectAsync(page, "#billing-customer", _data.HeadOffice);
        await Expect(page.Locator("#closing-date")).ToHaveValueAsync(closingDate); // 初期値は、時計の今日以前で最近の締め日(今日が締め日)
        await page.GetByRole(AriaRole.Button, new() { Name = "締める" }).ClickAsync();
        await WaitForPageAsync(page, new Regex(@"/invoices/\d+$"));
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
        await WaitForPageAsync(page, new Regex(@"/receipts/\d+$"));
    }

    // 次に締める月を締め、移った先の月の画面で、請求先(本社)の行と合計を確かめる
    private async Task CloseMonthAsync(IPage page, int year, int month, string opening, string salesAmount, string tax, string received, string closing)
    {
        await page.GotoAsync("/monthly-closings");
        await Expect(page.Locator(".next-month")).ToHaveTextAsync($"{year}年{month}月");
        await page.ClickAsync("button.close-month");
        await WaitForPageAsync(page, new Regex($"/monthly-closings/{year}/{month}$"));
        var amounts = new[] { opening, salesAmount, tax, received, closing };
        await Expect(page.Locator("table.balances tbody td")).ToHaveTextAsync([_data.HeadOffice, "E2E 本社", .. amounts]); // 支店の売上も本社の1行に入る
        await Expect(page.Locator("table.balances tfoot td")).ToHaveTextAsync(amounts);
    }
}

/// <summary>クラスの中でテストを流す順(小さい番号が先)。付けていないテストは最後。</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class OrderAttribute(int number) : Attribute
{
    public int Number { get; } = number;
}

/// <summary>
/// クラスの中のテストを <see cref="OrderAttribute"/> の番号の順に流す。月次締めは DB に1つなので、締める月の早いテストを先にする(<see cref="SalesToClosingE2ETests"/>)。
/// </summary>
public sealed class NumberedOrderer : ITestCaseOrderer
{
    public IEnumerable<TTestCase> OrderTestCases<TTestCase>(IEnumerable<TTestCase> testCases) where TTestCase : ITestCase =>
        testCases.OrderBy(t => t.TestMethod.Method.GetCustomAttributes(typeof(OrderAttribute)).SingleOrDefault()?.GetNamedArgument<int>(nameof(OrderAttribute.Number)) ?? int.MaxValue);
}
