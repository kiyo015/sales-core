using System.Data.Common;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using SalesCore.Application;
using SalesCore.Domain;
using SalesCore.Web.Components.Pages.MonthlyClosings;

namespace SalesCore.Integration.Tests;

/// <summary>
/// 月次締めの画面と売掛金の残高の一覧(bUnit)。ユースケースは本物で、DB はテストのトランザクションを使う。
/// 完了条件(Day59): 画面で月次締めができ、残高の一覧が出る。一覧は締めた月だけ、月を選んで請求先ごと、
/// 請求先を選んで月ごとの推移(2026-11-27 本人の決定)。
/// 今日は日本時間の 2030-12-01 0:30(UTC ではまだ 11/30)。11月が終わったかを UTC で決める誤りが見えるように。
/// 本社 C001: 10月 1,050 ＋ 税105 ＝ 1,155。11月 1,155 ＋ 2,100 ＋ 税210 − 1,000 ＝ 2,465。
/// 別の会社 C003: 11月に請求書の無い入金 300 だけ → −300(前受)。11月の合計は 2,165。
/// </summary>
public class MonthlyClosingPageTests(DatabaseFixture fixture) : DatabaseTest(fixture), IDisposable
{
    private readonly List<BunitContext> _screens = [];
    private readonly TimeProvider _clock = new FixedClock(new DateTimeOffset(2030, 12, 1, 0, 30, 0, TimeSpan.FromHours(9)));

    // 次に締める月を出し、締めると詳細の画面に移る。締めた月は一覧に出て、次は翌月。終わっていない月はボタンを押せない
    [Fact]
    public async Task 経理が次に締める月を締めると_詳細に移り_一覧に出て_終わっていない月は締められない()
    {
        await AddTransactionsAsync();
        var page = Open<MonthlyClosingList>(Roles.Accounting);
        page.WaitForAssertion(() => Assert.Equal("2030年10月", page.Find(".next-month").TextContent), Wait); // 取引の一番古い月

        Press(page, "button.close-month");

        page.WaitForAssertion(() => Assert.EndsWith("/monthly-closings/2030/10", Navigation.Uri), Wait);
        var list = Open<MonthlyClosingList>(Roles.Accounting);
        list.WaitForAssertion(() => Assert.Equal("2030年11月", list.Find(".next-month").TextContent), Wait);
        Assert.Equal(["2030年10月 1,155 0"], list.FindAll("table.monthly-closings tbody tr").Select(Text)); // 売掛金と買掛金の期末の合計
        Assert.False(list.Find("button.close-month").HasAttribute("disabled")); // 日本時間では11月は終わっている

        Press(list, "button.close-month");

        list.WaitForAssertion(() => Assert.EndsWith("/monthly-closings/2030/11", Navigation.Uri), Wait); // 締め終わってから次の画面で DB を使う
        page = Open<MonthlyClosingList>(Roles.Accounting);
        page.WaitForAssertion(() => Assert.Equal("2030年12月", page.Find(".next-month").TextContent), Wait);
        Assert.True(page.Find("button.close-month").HasAttribute("disabled"));
        Assert.Contains("月末を過ぎてから", page.Find(".not-ended").TextContent);
        Assert.Equal(["2030年11月 2,165 0", "2030年10月 1,155 0"], page.FindAll("table.monthly-closings tbody tr").Select(Text)); // 新しい順
    }

    // 締められない理由(締め忘れなど)は、画面に出して移らない
    [Fact]
    public async Task 締められない時は理由を出して移らない()
    {
        var scenario = new TestScenario(Db);
        var m = await scenario.SeedMastersAsync();
        await scenario.AddInvoiceAsync(m, new DateOnly(2030, 10, 31), 10m);
        // 11月の売上を、11/30 締めの請求書を作らずに残す
        var order = scenario.AddOrder(m.HeadOffice, new DateOnly(2030, 11, 1), (m.StandardProduct, 1m, TaxRate.Of(10m)));
        order.Approve();
        var shipment = scenario.AddShipment(order.InstructShipment([new(order.Lines[0], 1m)]), m.Warehouse);
        await Db.SaveChangesAsync();
        scenario.AddSalesRecord(shipment.Confirm(new DateOnly(2030, 11, 10)));
        await scenario.EndRequestAsync();
        await Months(Roles.Accounting).CloseAsync(2030, 10);
        var page = Open<MonthlyClosingList>(Roles.Accounting);
        page.WaitForAssertion(() => Assert.Equal("2030年11月", page.Find(".next-month").TextContent), Wait);

        Press(page, "button.close-month");

        page.WaitForAssertion(() => Assert.Contains("C001(2030-11-30 締め)", page.Find(".operation-error").TextContent), Wait);
        Assert.EndsWith("/", Navigation.Uri);
    }

    // 取引がまだ無ければ、締める月は無いと出してボタンを出さない(PR #32 の AIレビュー)
    [Fact]
    public async Task 取引が無ければ_締める月は無いと出してボタンを出さない()
    {
        await new TestScenario(Db).SeedMastersAsync();

        var page = Open<MonthlyClosingList>(Roles.Accounting);

        page.WaitForAssertion(() => Assert.Contains("締める取引（売上・入金・仕入・支払）がありません", page.Find("section.close").TextContent), Wait);
        Assert.Empty(page.FindAll("button.close-month"));
        Assert.Empty(page.FindAll("table.monthly-closings tbody tr"));
    }

    // 次に締める月の問い合わせが失敗しても、参照の一覧は出す(締めの欄は出さずに理由を出す。PR #32 の AIレビュー2回目)
    [Fact]
    public async Task 次に締める月を読めなくても_締めた月の一覧は出して理由を出す()
    {
        await AddTransactionsAsync();
        await Months(Roles.Accounting).CloseAsync(2030, 10);
        // 一番新しい月次締めの問い合わせ(LIMIT)は次に締める月だけが使う
        var months = new MonthlyClosingUseCases(new TestSessions(() => CreateAnotherSession(new FailQuery("LIMIT"))), _clock, TestUser.With(Roles.Accounting));

        var page = Screen([Roles.Accounting], months).Render<MonthlyClosingList>();

        page.WaitForAssertion(() => Assert.Contains("サーバーで問題が起きた", page.Find(".operation-error").TextContent), Wait);
        Assert.Equal(["2030年10月 1,155 0"], page.FindAll("table.monthly-closings tbody tr").Select(Text));
        Assert.Empty(page.FindAll("section.close"));
    }

    // 一覧を読めない時は、理由を出す(後の問い合わせの成功で消さない)
    [Fact]
    public async Task 締めた月の一覧を読めない時は_理由を出して締めの欄を出さない()
    {
        await AddTransactionsAsync();
        await Months(Roles.Accounting).CloseAsync(2030, 10); // 締めた月が無いと、残高の表は読まれない(月とは別の SQL で読む)
        // 残高の表は一覧だけが読む
        var months = new MonthlyClosingUseCases(new TestSessions(() => CreateAnotherSession(new FailQuery("receivable_balances"))), _clock, TestUser.With(Roles.Accounting));

        var page = Screen([Roles.Accounting], months).Render<MonthlyClosingList>();

        page.WaitForAssertion(() => Assert.Contains("サーバーで問題が起きた", page.Find(".operation-error").TextContent), Wait);
        Assert.Empty(page.FindAll("table.monthly-closings"));
        Assert.Empty(page.FindAll("section.close"));
    }

    // 参照は全員。営業には締めの欄を出さない(次に締める月の問い合わせは経理と管理者の行なので、呼ばない)
    [Fact]
    public async Task 営業には締めの欄を出さず_締めた月の一覧だけを出す()
    {
        await AddTransactionsAsync();
        await Months(Roles.Accounting).CloseAsync(2030, 10);

        var page = Open<MonthlyClosingList>(Roles.Sales);

        page.WaitForAssertion(() => Assert.Equal(["2030年10月 1,155 0"], page.FindAll("table.monthly-closings tbody tr").Select(Text)), Wait);
        Assert.Empty(page.FindAll("button.close-month"));
        Assert.Empty(page.FindAll(".operation-error"));
    }

    // 月を選ぶと請求先ごとの残高と合計。前受は負の額。請求先を選ぶと、その請求先の月ごとの推移(古い順)
    [Fact]
    public async Task 月の詳細に請求先ごとの残高と合計を出し_請求先の推移に移れる()
    {
        await AddTransactionsAsync();
        await Months(Roles.Accounting).CloseAsync(2030, 10);
        await Months(Roles.Accounting).CloseAsync(2030, 11);

        var detail = Screen([Roles.Sales]).Render<MonthlyClosingDetail>(p => p.Add(d => d.Year, 2030).Add(d => d.Month, 11));

        detail.WaitForAssertion(() => Assert.Equal(
            ["C001 本社 1,155 2,100 210 1,000 2,465", "C003 別の会社 0 0 0 300 -300"],
            detail.FindAll("table.balances tbody tr").Select(Text)), Wait);
        Assert.Equal("合計 1,155 2,100 210 1,300 2,165", Text(detail.Find("table.balances tfoot tr")));
        Assert.Equal("receivable-balances/C001", detail.Find("table.balances tbody a").GetAttribute("href"));

        var history = Screen([Roles.Sales]).Render<ReceivableHistory>(p => p.Add(h => h.Code, "C001"));

        history.WaitForAssertion(() => Assert.Contains("C001 本社", history.Find("h1").TextContent), Wait);
        Assert.Equal(
            ["2030年10月 0 1,050 105 0 1,155", "2030年11月 1,155 2,100 210 1,000 2,465"],
            history.FindAll("table.history tbody tr").Select(Text));
    }

    // 月の詳細に、仕入先ごとの買掛金の残高と合計も出し、仕入先を選ぶと推移に移れる(2026-12-18 本人の決定。売掛金と同じ形)。
    // 部品メーカー S001: 10月 800 ＋ 税80 ＝ 880。11月 880 ＋ 1,600 ＋ 税160 − 11/15 の500 ＝ 2,140。一覧の買掛金の期末の合計も
    [Fact]
    public async Task 月の詳細に仕入先ごとの買掛金の残高と合計を出し_仕入先の推移に移れる()
    {
        await AddTransactionsAsync();
        await AddPurchasesAsync();
        await Months(Roles.Accounting).CloseAsync(2030, 10);
        await Months(Roles.Accounting).CloseAsync(2030, 11);

        var detail = Screen([Roles.Sales]).Render<MonthlyClosingDetail>(p => p.Add(d => d.Year, 2030).Add(d => d.Month, 11));

        detail.WaitForAssertion(() => Assert.Equal(["S001 部品メーカー 880 1,600 160 500 2,140"], detail.FindAll("table.payables tbody tr").Select(Text)), Wait);
        Assert.Equal("合計 880 1,600 160 500 2,140", Text(detail.Find("table.payables tfoot tr")));
        Assert.Equal("payable-balances/S001", detail.Find("table.payables tbody a").GetAttribute("href"));
        Assert.Equal(2, detail.FindAll("table.balances tbody tr").Count); // 売掛金の表はそのまま

        var history = Screen([Roles.Sales]).Render<PayableHistory>(p => p.Add(h => h.Code, "S001"));

        history.WaitForAssertion(() => Assert.Contains("S001 部品メーカー", history.Find("h1").TextContent), Wait);
        Assert.Equal(
            ["2030年10月 0 800 80 0 880", "2030年11月 880 1,600 160 500 2,140"],
            history.FindAll("table.history tbody tr").Select(Text));
        var list = Open<MonthlyClosingList>(Roles.Sales);
        list.WaitForAssertion(() => Assert.Equal(["2030年11月 2,165 2,140", "2030年10月 1,155 880"], list.FindAll("table.monthly-closings tbody tr").Select(Text)), Wait);
    }

    // コードには / # ? % も使えるので、推移へのリンクはエスケープする(開けることは端から端までの CodeSymbolE2ETests)
    [Fact]
    public async Task 記号を含むコードの推移へのリンクは_エスケープする()
    {
        const string code = "/ #?%+&";
        await AddTransactionsAsync();
        var supplier = new Supplier(code, "記号の仕入先", 31);
        Db.AddRange(new Customer(code, "記号の得意先", 31), supplier);
        await new TestScenario(Db).AddSupplierInvoiceAsync(supplier, await Db.Warehouses.SingleAsync(w => w.Code == "W01"), await Db.Products.SingleAsync(p => p.Code == "P001"), new DateOnly(2030, 10, 31), 10m);
        await Receipts(Roles.Accounting).RegisterAsync(new RegisterReceipt(code, new DateOnly(2030, 10, 5), 300m));
        await Months(Roles.Accounting).CloseAsync(2030, 10);

        var detail = Screen([Roles.Sales]).Render<MonthlyClosingDetail>(p => p.Add(d => d.Year, 2030).Add(d => d.Month, 10));

        detail.WaitForAssertion(() => Assert.Contains(detail.FindAll("table.balances tbody a"), a => a.TextContent == code), Wait);
        Assert.Contains("receivable-balances/%2F%20%23%3F%25%2B%26", detail.FindAll("table.balances tbody a").Select(a => a.GetAttribute("href")));
        Assert.Equal("payable-balances/%2F%20%23%3F%25%2B%26", detail.Find("table.payables tbody a").GetAttribute("href"));
    }

    // 締めていない月を URL で開いても、残高は出さずに理由を出す(2026-11-27 本人の決定)
    [Fact]
    public async Task 締めていない月を開くと_理由を出す()
    {
        await AddTransactionsAsync();

        var detail = Screen([Roles.Sales]).Render<MonthlyClosingDetail>(p => p.Add(d => d.Year, 2030).Add(d => d.Month, 11));

        detail.WaitForAssertion(() => Assert.Contains("2030年11月は月次締めしていない", detail.Find(".operation-error").TextContent), Wait);
        Assert.Empty(detail.FindAll("table.balances"));
    }

    public void Dispose() => _screens.ForEach(s => s.Dispose());

    private NavigationManager Navigation => _screens[^1].Services.GetRequiredService<NavigationManager>();

    private async Task AddTransactionsAsync()
    {
        var scenario = new TestScenario(Db);
        var m = await scenario.SeedMastersAsync();
        await scenario.AddInvoiceAsync(m, new DateOnly(2030, 10, 31), 10m);
        await scenario.AddInvoiceAsync(m, new DateOnly(2030, 11, 30), 20m);
        await scenario.EndRequestAsync();
        await Receipts(Roles.Accounting).RegisterAsync(new RegisterReceipt("C001", new DateOnly(2030, 11, 5), 1000m));
        await Receipts(Roles.Accounting).RegisterAsync(new RegisterReceipt("C003", new DateOnly(2030, 11, 10), 300m));
    }

    // 部品メーカー S001 の 10/31 締め(10/21 にボルト10)と 11/30 締め(11/20 にボルト20)を照合し、11/15 に500円を払う
    private async Task AddPurchasesAsync()
    {
        var scenario = new TestScenario(Db);
        var supplier = new Supplier("S001", "部品メーカー", 31);
        Db.Add(supplier);
        var warehouse = await Db.Warehouses.SingleAsync(w => w.Code == "W01");
        var bolt = await Db.Products.SingleAsync(p => p.Code == "P001");
        await scenario.AddSupplierInvoiceAsync(supplier, warehouse, bolt, new DateOnly(2030, 10, 31), 10m);
        await scenario.AddSupplierInvoiceAsync(supplier, warehouse, bolt, new DateOnly(2030, 11, 30), 20m);
        await scenario.EndRequestAsync();
        await new PaymentUseCases(Sessions(TestUser.With(Roles.Accounting)), TestUser.With(Roles.Accounting), _clock)
            .RegisterAsync(new RegisterPayment("S001", new DateOnly(2030, 11, 15), 500m));
    }

    private IRenderedComponent<TPage> Open<TPage>(params string[] roles) where TPage : IComponent => Screen(roles).Render<TPage>();

    private BunitContext Screen(string[] roles, MonthlyClosingUseCases? months = null)
    {
        var screen = new BunitContext();
        _screens.Add(screen);
        screen.Services.AddSingleton<ICurrentUser>(TestUser.With(roles));
        screen.Services.AddSingleton(_clock);
        screen.Services.AddSingleton(months ?? Months(roles));
        return screen;
    }

    private MonthlyClosingUseCases Months(params string[] roles) => new(Sessions(TestUser.With(roles)), _clock, TestUser.With(roles));

    private ReceiptUseCases Receipts(params string[] roles) => new(Sessions(TestUser.With(roles)), TestUser.With(roles), _clock);

    /// <summary>この文字を含む問い合わせを、DB に送る前に失敗させる(送ってから失敗させると、テストのトランザクションごと使えなくなる)。</summary>
    private sealed class FailQuery(string text) : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default) =>
            command.CommandText.Contains(text) ? throw new InvalidOperationException("テストの失敗") : ValueTask.FromResult(result);
    }

    private static string Text(AngleSharp.Dom.IElement row) =>
        string.Join(' ', row.QuerySelectorAll("td, th").Select(td => td.TextContent.Trim()).Where(t => t != ""));
}
