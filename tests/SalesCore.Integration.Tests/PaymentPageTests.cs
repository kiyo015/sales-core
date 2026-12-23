using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SalesCore.Application;
using SalesCore.Domain;
using SalesCore.Web.Components.Pages.Purchasing;

namespace SalesCore.Integration.Tests;

/// <summary>
/// 支払の画面(bUnit)。参照は全員、登録・取消は経理と管理者(業務ルール集「役割」)。
/// 完了条件(Day73): 経理が画面で支払を登録・取消でき、照合済みでない請求書には充てられない。
/// 仕入先を選ぶと、照合済で未払の請求書を充てる順(負の請求書が先、次に締め日の古い順)に出す(入金の画面と同じ。2026-12-17 本人の決定)。
/// 日本時間の今日は 2030-08-10。仕入先 S001(月末締め翌月末払い)の 6/30 締め 952円は照合済、7/31 締めは仕入が無く不一致。
/// </summary>
public class PaymentPageTests(DatabaseFixture fixture) : DatabaseTest(fixture), IDisposable
{
    private readonly BunitContext _screen = new();
    private bool _servicesAdded;

    private readonly FixedClock _clock = new(new DateTimeOffset(2030, 8, 10, 0, 30, 0, TimeSpan.FromHours(9)));

    // 完了条件(画面)。不一致の請求書は充てる先に出ず、支払は照合済の請求書にだけ充たる。取り消すと打ち消しの支払に移り、請求書は未払に戻る
    [Fact]
    public async Task 経理が支払を登録すると照合済の請求書にだけ充たり_取り消すと打ち消しの支払に移る()
    {
        var (june, unmatched) = await SeedAsync();
        var form = Open<NewPayment>(Roles.Accounting);
        form.WaitForAssertion(() => Assert.NotEmpty(form.FindAll("#supplier option[value=S001]")), Wait);
        Assert.Equal("2030-08-10", form.Find("#paid-on").GetAttribute("value")); // 日本時間の今日

        Type(form, "#supplier", "S001");

        form.WaitForAssertion(() => Assert.Equal([$"{june.Number} INV-0630 2030-06-30 2030-07-31 952"], Rows(form, "table.unpaid-invoices")), Wait);
        Type(form, "#amount", "952");
        SubmitForm(form);

        form.WaitForAssertion(() => Assert.Matches(@"/payments/\d+$", Navigation.Uri), Wait);
        var id = long.Parse(Navigation.Uri.Split('/')[^1]);
        var detail = Detail(id);
        Assert.Equal(("有効", "S001", "2030-08-10", "952"),
            (detail.Find(".status").TextContent.Trim(), detail.Find(".supplier").TextContent.Trim(), detail.Find(".paid-on").TextContent.Trim(), detail.Find(".amount").TextContent.Trim()));
        Assert.Equal([$"{june.Number} INV-0630 2030-06-30 952"], Rows(detail, "table.allocations"));
        Assert.Equal<(decimal?, decimal?)>((0m, null), await UnpaidAsync(june.Id, unmatched.Id)); // 不一致の請求書には充てない(未払は照合済だけ。PR #47 の Minor 4)

        Press(detail, "button.cancel");
        detail.WaitForAssertion(() => Assert.Single(detail.FindAll("button.confirm-cancel")), Wait);
        Press(detail, "button.confirm-cancel");

        detail.WaitForAssertion(() => Assert.Matches(@"/payments/\d+$", Navigation.Uri), Wait);
        var reversalId = long.Parse(Navigation.Uri.Split('/')[^1]);
        Assert.NotEqual(id, reversalId);
        var reversal = Detail(reversalId);
        Assert.Equal(("打ち消し", "-952"), (reversal.Find(".status").TextContent.Trim(), reversal.Find(".amount").TextContent.Trim()));
        Assert.Single(reversal.FindAll("a.reverses"));
        Assert.Empty(reversal.FindAll("button.cancel"));
        Assert.Equal<(decimal?, decimal?)>((952m, null), await UnpaidAsync(june.Id, unmatched.Id));

        var list = _screen.Render<Payments>();
        list.WaitForAssertion(() => Assert.Equal(2, list.FindAll("table.payments tbody tr").Count), Wait);
        Assert.Equal([$"S001 2030-08-10 -952 {Number(id)} の取消", "S001 2030-08-10 952 取消済"],
            list.FindAll("table.payments tbody tr").Select(r => string.Join(" ", r.QuerySelectorAll("td").Skip(1).Select(c => c.TextContent.Trim()))));
        Assert.Single(list.FindAll("a.new-payment"));
    }

    // 照合済で未払の請求書が無い仕入先には、払えないと先に知らせ、送っても理由が出て登録しない
    [Fact]
    public async Task 照合済で未払の請求書が無い仕入先は_払えないと出て登録しない()
    {
        await SeedAsync();
        var form = Open<NewPayment>(Roles.Accounting);
        form.WaitForAssertion(() => Assert.NotEmpty(form.FindAll("#supplier option[value=S002]")), Wait);

        Type(form, "#supplier", "S002");

        form.WaitForAssertion(() => Assert.Contains("照合済で未払の請求書はありません", form.Find(".no-unpaid").TextContent), Wait);
        Assert.Empty(form.FindAll("table.unpaid-invoices"));
        Type(form, "#amount", "1");
        SubmitForm(form);

        form.WaitForAssertion(() => Assert.Contains("照合済で未払の額(0 円)まで", form.Find("[role=alert] p").TextContent), Wait);
        Assert.Empty(Db.Payments.AsNoTracking());
    }

    // 省いた入力は送って、ユースケースの理由を出す(0001-01-01・0円にしない)
    [Theory]
    [InlineData("#supplier", "仕入先を選ぶ。")]
    [InlineData("#paid-on", "支払日を入れる。")]
    [InlineData("#amount", "支払額を入れる。")]
    public async Task 省いた入力は理由が出て登録しない(string omitted, string reason)
    {
        await SeedAsync();
        var form = Open<NewPayment>(Roles.Accounting);
        form.WaitForAssertion(() => Assert.NotEmpty(form.FindAll("#supplier option[value=S001]")), Wait);
        Type(form, "#supplier", "S001");
        form.WaitForAssertion(() => Assert.NotEmpty(form.FindAll("table.unpaid-invoices tbody tr")), Wait);
        Type(form, "#amount", "100");

        Type(form, omitted, "");
        SubmitForm(form);

        form.WaitForAssertion(() => Assert.Equal(reason, form.Find("[role=alert] p").TextContent.Trim()), Wait);
        Assert.Empty(Db.Payments.AsNoTracking());
    }

    // 営業と購買には支払が見えるが、登録と取消の口は出ない
    [Theory]
    [InlineData(Roles.Sales, false)]
    [InlineData(Roles.Purchasing, false)]
    [InlineData(Roles.Accounting, true)]
    [InlineData(Roles.Admin, true)]
    public async Task 登録と取消の口は経理と管理者にだけ出る(string role, bool allowed)
    {
        await SeedAsync();
        var payment = await Uses(Roles.Accounting).RegisterAsync(new RegisterPayment("S001", new DateOnly(2030, 8, 1), 100m));

        var list = Open<Payments>(role);
        list.WaitForAssertion(() => Assert.Single(list.FindAll("table.payments tbody tr")), Wait);
        var detail = Detail(payment.Id);

        Assert.Equal(allowed, list.FindAll("a.new-payment").Count == 1);
        Assert.Equal(allowed, detail.FindAll("button.cancel").Count == 1);
        Assert.Equal("有効", detail.Find(".status").TextContent.Trim());
    }

    // 画面の検査だけで拒むこと(2026-12-23 本人の決定)。ユースケースは管理者で通るようにして、入口の検査に頼れなくする
    [Theory]
    [InlineData(Roles.Sales)]
    [InlineData(Roles.Purchasing)]
    public async Task 登録の画面は_入口の検査に頼らずに営業と購買を拒む(string role)
    {
        await SeedAsync();
        _screen.Services.AddSingleton<ICurrentUser>(TestUser.With(role));
        _screen.Services.AddSingleton<TimeProvider>(_clock);
        _screen.Services.AddSingleton(Uses(Roles.Admin));
        var form = _screen.Render<NewPayment>();

        form.WaitForAssertion(() => Assert.Contains("Pay", form.Find("[role=alert]").TextContent), Wait);
        Assert.Empty(form.FindAll("#amount"));
    }

    public void Dispose() => _screen.Dispose();

    // 仕入先 S001(月末締め翌月末払い)と S002。6/28 にボルト10・お茶1、6/29 にお茶1 を仕入れ、6/30 締め 952円は照合済。
    // 7/31 締めは仕入が無いので不一致(−34円・−2円の −36円)
    private async Task<(SupplierInvoiceView June, SupplierInvoiceView Unmatched)> SeedAsync()
    {
        var scenario = new TestScenario(Db);
        await scenario.SeedMastersAsync(withStock: false);
        Db.Add(new Supplier("S001", "部品メーカー", 31));
        Db.Add(new Supplier("S002", "別の仕入先", 31));
        await scenario.EndRequestAsync();

        var purchasing = new PurchaseOrderUseCases(Sessions(TestUser.With(Roles.Purchasing)), TestUser.With(Roles.Purchasing), _clock);
        var order = await purchasing.CreateAsync(new CreatePurchaseOrder("S001", "W01", new DateOnly(2030, 6, 1), [new("P001", 10m, 80m), new("P002", 3m, 33.33m)]));
        async Task Purchase(DateOnly on, params ReceiveGoodsLine[] lines)
        {
            var receipt = await purchasing.ReceiveAsync(order.Id, new ReceiveGoods(on, lines));
            await purchasing.InspectAsync(receipt.Id, new InspectGoods(on, receipt.Lines.Select(l => new InspectGoodsLine(l.Id, l.Quantity)).ToList()));
        }
        await Purchase(new DateOnly(2030, 6, 28), new(order.Lines[0].Id, 10m), new(order.Lines[1].Id, 1m));
        await Purchase(new DateOnly(2030, 6, 29), new ReceiveGoodsLine(order.Lines[1].Id, 1m));
        var invoices = new SupplierInvoiceUseCases(Sessions(TestUser.With(Roles.Accounting)), TestUser.With(Roles.Accounting), _clock);
        var june = await invoices.RegisterAsync(new RegisterSupplierInvoice("S001", "INV-0630", new DateOnly(2030, 6, 30), [new(10m, 800m, 80m), new(8m, 67m, 5m)]));
        var unmatched = await invoices.RegisterAsync(new RegisterSupplierInvoice("S001", "INV-0731", new DateOnly(2030, 7, 31), [new(8m, -34m, -2m)]));
        Assert.Equal(("Matched", "Unmatched"), (june.Status, unmatched.Status));
        return (june, unmatched);
    }

    private async Task<(decimal?, decimal?)> UnpaidAsync(long june, long unmatched)
    {
        var invoices = new SupplierInvoiceUseCases(Sessions(TestUser.With(Roles.Accounting)), TestUser.With(Roles.Accounting), _clock);
        return ((await invoices.GetAsync(june)).UnpaidAmount, (await invoices.GetAsync(unmatched)).UnpaidAmount);
    }

    private string Number(long id) => Db.Payments.AsNoTracking().Where(p => p.Id == id).Select(p => EF.Property<string>(p, "Number")).Single();

    private IRenderedComponent<PaymentDetail> Detail(long id)
    {
        var page = _screen.Render<PaymentDetail>(p => p.Add(d => d.Id, id));
        page.WaitForAssertion(() => Assert.Single(page.FindAll(".status")), Wait);
        return page;
    }

    private IRenderedComponent<TPage> Open<TPage>(params string[] roles) where TPage : IComponent
    {
        if (!_servicesAdded)
        {
            var user = TestUser.With(roles);
            _screen.Services.AddSingleton<ICurrentUser>(user);
            _screen.Services.AddSingleton<TimeProvider>(_clock);
            _screen.Services.AddSingleton(Uses(roles));
            _servicesAdded = true;
        }
        return _screen.Render<TPage>();
    }

    private PaymentUseCases Uses(params string[] roles) => new(Sessions(TestUser.With(roles)), TestUser.With(roles), _clock);

    private NavigationManager Navigation => _screen.Services.GetRequiredService<NavigationManager>();

    private static string[] Rows<TPage>(IRenderedComponent<TPage> page, string table) where TPage : IComponent =>
        [.. page.FindAll($"{table} tbody tr").Select(r => string.Join(" ", r.QuerySelectorAll("td").Select(c => c.TextContent.Trim()).Where(t => t.Length > 0)))];
}
