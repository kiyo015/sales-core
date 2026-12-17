using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SalesCore.Application;
using SalesCore.Domain;
using SalesCore.Web.Components.Pages.Purchasing;

namespace SalesCore.Integration.Tests;

/// <summary>
/// 仕入先の請求書の画面(bUnit)。参照は全員、登録・照合し直し・取消は経理と管理者(業務ルール集「役割」)。
/// 登録の画面の税率の行は 10% と 8% の2行で額は空、額を入れた行だけ送る(2026-12-16 本人の決定)。
/// 締め日は、仕入先を選ぶとその仕入先の締め日のうち今日以前で最も近い日を入れる(販売の締めの画面と同じ)。
/// 日本時間の今日は 2030-07-01。仕入 A(6/28 ボルト10・お茶1 = 833)と B(6/29 お茶1 = 34)。6/30 締めは 10% 800・80、8% 67・5。
/// </summary>
public class SupplierInvoicePageTests(DatabaseFixture fixture) : DatabaseTest(fixture), IDisposable
{
    private readonly BunitContext _screen = new();
    private bool _servicesAdded;

    private readonly FixedClock _clock = new(new DateTimeOffset(2030, 7, 1, 0, 30, 0, TimeSpan.FromHours(9)));

    private static readonly DateOnly June30 = new(2030, 6, 30);

    // 完了条件(画面): 仕入ごとに消費税を丸めた請求書(8% が 6円)は不一致で、差額が理由に出る。取り消して正しい請求書を登録すると照合済
    [Fact]
    public async Task 経理が請求書を登録すると_一致しなければ不一致で差額が出て_取り消して登録し直すと照合済になる()
    {
        var (a, b) = await SeedAsync();
        var form = Open<NewSupplierInvoice>(Roles.Accounting);
        form.WaitForAssertion(() => Assert.NotEmpty(form.FindAll("#supplier option[value=S001]")), Wait);
        Assert.Equal(("10", "8"), (form.Find("#rate-0").GetAttribute("value"), form.Find("#rate-1").GetAttribute("value")));
        Assert.All(form.FindAll("#taxable-0, #tax-0, #taxable-1, #tax-1, #closing-date"), input => Assert.Equal("", input.GetAttribute("value") ?? ""));

        Type(form, "#supplier", "S001");
        form.WaitForAssertion(() => Assert.Equal("2030-06-30", form.Find("#closing-date").GetAttribute("value")), Wait);
        Fill(form, "INV-0630", ("800", "80"), ("67", "6"));
        SubmitForm(form);

        form.WaitForAssertion(() => Assert.Single(Db.SupplierInvoices.AsNoTracking()), Wait);
        var id = (await Db.SupplierInvoices.AsNoTracking().SingleAsync()).Id;
        form.WaitForAssertion(() => Assert.EndsWith($"/supplier-invoices/{id}", Navigation.Uri), Wait);
        var detail = Detail(id);
        Assert.Equal("不一致", detail.Find(".status").TextContent.Trim());
        Assert.Equal("2030-06-30 締めの仕入と合わない: 8% の消費税は請求書 6 円・仕入 5 円(差 1 円)。", detail.Find(".reason").TextContent.Trim());
        Assert.Equal(["8% 67 67 0 6 5 1"], Rows(detail, "table.differences", 7));
        Assert.Equal(["10% 800 80", "8% 67 6"], Rows(detail, "table.tax-lines", 3));
        Assert.Equal([a, b], Purchases(detail));

        Press(detail, "button.cancel");
        detail.WaitForAssertion(() => Assert.Equal("取消", detail.Find(".status").TextContent.Trim()), Wait);
        Assert.Contains("を取り消しました", detail.Find("[role=status]").TextContent);
        Assert.Empty(detail.FindAll("button.rematch, button.cancel"));

        var again = _screen.Render<NewSupplierInvoice>();
        again.WaitForAssertion(() => Assert.NotEmpty(again.FindAll("#supplier option[value=S001]")), Wait);
        Type(again, "#supplier", "S001");
        again.WaitForAssertion(() => Assert.Equal("2030-06-30", again.Find("#closing-date").GetAttribute("value")), Wait);
        Fill(again, "INV-0630-2", ("800", "80"), ("67", "5"));
        SubmitForm(again);

        again.WaitForAssertion(() => Assert.Equal(2, Db.SupplierInvoices.AsNoTracking().Count()), Wait);
        var matchedId = (await Db.SupplierInvoices.AsNoTracking().OrderBy(i => i.Id).LastAsync()).Id;
        var matched = Detail(matchedId);
        Assert.Equal("照合済", matched.Find(".status").TextContent.Trim());
        Assert.Equal(("2030-07-31", "952"), (matched.Find(".due-date").TextContent.Trim(), matched.Find(".unpaid").TextContent.Trim())); // 月末締め翌月末払い(2026-12-17)
        Assert.Empty(matched.FindAll(".reason, table.differences tbody tr, button.rematch, button.cancel"));
        Assert.Equal([a, b], Purchases(matched));

        var list = _screen.Render<SupplierInvoices>();
        list.WaitForAssertion(() => Assert.Equal(2, list.FindAll("table tbody tr").Count), Wait);
        // 支払期限と未払(未払は照合済だけ。2026-12-17 本人の決定)
        Assert.Equal(["S001 INV-0630-2 2030-06-30 2030-07-31 照合済 952 952", "S001 INV-0630 2030-06-30 2030-07-31 取消 953"],
            list.FindAll("table tbody tr").Select(r => string.Join(" ", r.QuerySelectorAll("td").Skip(1).Select(c => c.TextContent.Trim()).Where(t => t.Length > 0))));
        Assert.Single(list.FindAll("a.new-supplier-invoice"));
    }

    // 自社の仕入が誤っていたら、購買が仕入を取り消し、経理が照合し直す(赤伝は元の仕入日で数える。2026-12-16 本人の決定)
    [Fact]
    public async Task 仕入を取り消した後に照合し直すと照合済になる()
    {
        var (a, b) = await SeedAsync();
        var invoice = await Uses(Roles.Accounting).RegisterAsync(new RegisterSupplierInvoice("S001", "INV-0630", June30, [new(10m, 800m, 80m), new(8m, 33m, 3m)]));
        var detail = Detail(invoice.Id, Roles.Accounting);
        Assert.Equal(["8% 33 67 -34 3 5 -2"], Rows(detail, "table.differences", 7));
        Assert.Empty(detail.FindAll(".will-match"));

        var bId = (await Db.PurchaseRecords.AsNoTracking().SingleAsync(r => EF.Property<string>(r, "Number") == b)).Id;
        var reversal = await new PurchaseOrderUseCases(Sessions(TestUser.With(Roles.Purchasing)), TestUser.With(Roles.Purchasing), _clock).CancelPurchaseRecordAsync(bId);
        var preview = Detail(invoice.Id);
        Assert.Single(preview.FindAll(".will-match")); // 今照合し直すと一致する
        Assert.Empty(preview.FindAll("table.differences tbody tr"));
        Press(preview, "button.rematch");

        preview.WaitForAssertion(() => Assert.Equal("照合済", preview.Find(".status").TextContent.Trim()), Wait);
        Assert.Contains("を照合し直しました", preview.Find("[role=status]").TextContent);
        Assert.Equal([a, b, reversal.Number], Purchases(preview));
        Assert.Empty(preview.FindAll("button.rematch, button.cancel"));
    }

    // 省いた入力は送って、ユースケースの理由を出す。額を入れていない行は送らない(2026-12-16 本人の決定)
    [Theory]
    [InlineData("#supplier", "仕入先を選ぶ。")]
    [InlineData("#supplier-invoice-number", "仕入先の請求書番号を入れる。")]
    [InlineData("#closing-date", "締め日を入れる。")]
    [InlineData("#rate-0", "税率を入れる。")]
    [InlineData("#tax-0", "消費税を入れる。")]
    [InlineData("#taxable-0", "税抜額を入れる。")]
    public async Task 省いた入力は理由が出て登録しない(string omitted, string reason)
    {
        await SeedAsync();
        var form = Open<NewSupplierInvoice>(Roles.Accounting);
        form.WaitForAssertion(() => Assert.NotEmpty(form.FindAll("#supplier option[value=S001]")), Wait);
        Type(form, "#supplier", "S001");
        form.WaitForAssertion(() => Assert.Equal("2030-06-30", form.Find("#closing-date").GetAttribute("value")), Wait);
        Fill(form, "INV-0630", ("800", "80"), ("", ""));

        Type(form, omitted, "");
        SubmitForm(form);

        form.WaitForAssertion(() => Assert.Equal(reason, form.Find("[role=alert] p").TextContent.Trim()), Wait);
        Assert.Empty(Db.SupplierInvoices.AsNoTracking());
    }

    [Fact]
    public async Task 額を1行も入れなければ理由が出て登録しない()
    {
        await SeedAsync();
        var form = Open<NewSupplierInvoice>(Roles.Accounting);
        form.WaitForAssertion(() => Assert.NotEmpty(form.FindAll("#supplier option[value=S001]")), Wait);
        Type(form, "#supplier", "S001");
        form.WaitForAssertion(() => Assert.Equal("2030-06-30", form.Find("#closing-date").GetAttribute("value")), Wait);
        Type(form, "#supplier-invoice-number", "INV-0630");
        SubmitForm(form);

        form.WaitForAssertion(() => Assert.Equal("税率ごとの額を1行以上入れる。", form.Find("[role=alert] p").TextContent.Trim()), Wait);
        Assert.Empty(Db.SupplierInvoices.AsNoTracking());
    }

    // 営業と購買には請求書が見えるが、登録・照合し直し・取消の口は出ない。経理と管理者には不一致の請求書に口が出る
    [Theory]
    [InlineData(Roles.Sales, false)]
    [InlineData(Roles.Purchasing, false)]
    [InlineData(Roles.Accounting, true)]
    [InlineData(Roles.Admin, true)]
    public async Task 登録と照合し直しと取消の口は経理と管理者にだけ出る(string role, bool allowed)
    {
        await SeedAsync();
        var invoice = await Uses(Roles.Accounting).RegisterAsync(new RegisterSupplierInvoice("S001", "INV-0630", June30, [new(10m, 800m, 80m), new(8m, 67m, 6m)]));

        var list = Open<SupplierInvoices>(role);
        list.WaitForAssertion(() => Assert.Single(list.FindAll("table tbody tr")), Wait);
        var detail = Detail(invoice.Id);

        Assert.Equal(allowed, list.FindAll("a.new-supplier-invoice").Count == 1);
        Assert.Equal(allowed ? 2 : 0, detail.FindAll("button.rematch, button.cancel").Count);
        Assert.Equal("不一致", detail.Find(".status").TextContent.Trim());
    }

    [Fact]
    public void 状態の表示名()
    {
        Assert.Equal(["照合済", "不一致", "取消"], new[] { "Matched", "Unmatched", "Cancelled" }.Select(SupplierInvoiceStatusText.Of));
    }

    public void Dispose() => _screen.Dispose();

    // 仕入先 S001(月末締め)・S020(20日締め)。6/28 にボルト10・お茶1、6/29 にお茶1 を入荷して全数合格で検収した仕入の番号
    private async Task<(string A, string B)> SeedAsync()
    {
        var scenario = new TestScenario(Db);
        await scenario.SeedMastersAsync(withStock: false);
        Db.Add(new Supplier("S001", "部品メーカー", 31));
        Db.Add(new Supplier("S020", "20日締め", 20));
        await scenario.EndRequestAsync();

        var purchasing = new PurchaseOrderUseCases(Sessions(TestUser.With(Roles.Purchasing)), TestUser.With(Roles.Purchasing), _clock);
        var order = await purchasing.CreateAsync(new CreatePurchaseOrder("S001", "W01", new DateOnly(2030, 6, 1), [new("P001", 10m, 80m), new("P002", 3m, 33.33m)]));
        async Task<string> Purchase(DateOnly on, params ReceiveGoodsLine[] lines)
        {
            var receipt = await purchasing.ReceiveAsync(order.Id, new ReceiveGoods(on, lines));
            var inspected = await purchasing.InspectAsync(receipt.Id, new InspectGoods(on, receipt.Lines.Select(l => new InspectGoodsLine(l.Id, l.Quantity)).ToList()));
            return (await purchasing.GetPurchaseRecordAsync(inspected.PurchaseRecordId!.Value)).Number;
        }
        var a = await Purchase(new DateOnly(2030, 6, 28), new(order.Lines[0].Id, 10m), new(order.Lines[1].Id, 1m));
        var b = await Purchase(new DateOnly(2030, 6, 29), new ReceiveGoodsLine(order.Lines[1].Id, 1m));
        return (a, b);
    }

    // 仕入先の請求書番号と、10% と 8% の行の税抜額・消費税
    private static void Fill(IRenderedComponent<NewSupplierInvoice> form, string number, (string Taxable, string Tax) ten, (string Taxable, string Tax) eight)
    {
        Type(form, "#supplier-invoice-number", number);
        Type(form, "#taxable-0", ten.Taxable);
        Type(form, "#tax-0", ten.Tax);
        Type(form, "#taxable-1", eight.Taxable);
        Type(form, "#tax-1", eight.Tax);
    }

    private static string[] Purchases(IRenderedComponent<SupplierInvoiceDetail> detail) => [.. detail.FindAll("ul.purchases li").Select(li => li.TextContent.Trim())];

    private IRenderedComponent<SupplierInvoiceDetail> Detail(long id, params string[] roles)
    {
        if (roles.Length > 0) Register(roles);
        var page = _screen.Render<SupplierInvoiceDetail>(p => p.Add(d => d.Id, id));
        page.WaitForAssertion(() => Assert.Single(page.FindAll(".status")), Wait);
        return page;
    }

    private IRenderedComponent<TPage> Open<TPage>(params string[] roles) where TPage : IComponent
    {
        Register(roles);
        return _screen.Render<TPage>();
    }

    private void Register(string[] roles)
    {
        if (_servicesAdded) return;
        var user = TestUser.With(roles);
        _screen.Services.AddSingleton<ICurrentUser>(user);
        _screen.Services.AddSingleton<TimeProvider>(_clock);
        _screen.Services.AddSingleton(Uses(roles));
        _screen.Services.AddSingleton(new MasterUseCases(Sessions(user), user));
        _servicesAdded = true;
    }

    private SupplierInvoiceUseCases Uses(params string[] roles) => new(Sessions(TestUser.With(roles)), TestUser.With(roles), _clock);

    private NavigationManager Navigation => _screen.Services.GetRequiredService<NavigationManager>();

    // 空の欄は飛ばす
    private static string[] Rows<TPage>(IRenderedComponent<TPage> page, string table, int columns) where TPage : IComponent =>
        [.. page.FindAll($"{table} tbody tr").Select(r => string.Join(" ", r.QuerySelectorAll("td").Take(columns).Select(c => c.TextContent.Trim()).Where(t => t.Length > 0)))];
}
