using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SalesCore.Application;
using SalesCore.Domain;
using SalesCore.Web.Components.Pages.Inventory;
using SalesCore.Web.Components.Pages.Purchasing;

namespace SalesCore.Integration.Tests;

/// <summary>
/// 発注・入荷・検収の画面(bUnit)。参照は全員、発注の登録・取消と入荷・検収・仕入の取消は購買と管理者(業務ルール集「役割」)。
/// 完了条件(Day71): 購買が画面で発注 → 入荷 → 検収まででき、在庫の一覧に増えた数が出る。
/// 単価の欄には仕入単価を入れて空では送らない、入荷数と合格の数は空で始める、仕入の取消のボタンを置く(2026-12-15 本人の決定)。
/// ユースケースは本物で、DB はテストのトランザクションを使う。日本時間の今日は 2030-07-01(UTC では 6/30)。
/// </summary>
public class PurchasingPageTests(DatabaseFixture fixture) : DatabaseTest(fixture), IDisposable
{
    private readonly BunitContext _screen = new();
    private bool _servicesAdded;

    private readonly FixedClock _clock = new(new DateTimeOffset(2030, 7, 1, 0, 30, 0, TimeSpan.FromHours(9)));

    // 完了条件。手で計算した表(お茶は丸め方で額が変わる数。検収ごとに丸めると2回目は 33 円になる):
    // | 検収 | ボルト(80円) | お茶(33.33円) | 仕入の額 |
    // | 1回目 | 入荷6・合格5 → 400 | 入荷2・合格1 → 33.33 → 33 | 433 |
    // | 2回目 | ― | 入荷1・合格1 → 累計2 は 66.66 → 67、67 − 33 = 34 | 34 |
    // 在庫: ボルト 2 + 5 = 7、お茶 0 + 1 + 1 = 2。発注: ボルト 入荷5・残り5、お茶 入荷2・残り1 で一部入荷
    [Fact]
    public async Task 購買が画面で発注し_入荷して検収すると_仕入が立ち在庫の一覧に増えた数が出る()
    {
        await SeedAsync();
        var form = Open<NewPurchaseOrder>(Roles.Purchasing);
        form.WaitForAssertion(() => Assert.NotEmpty(form.FindAll("#supplier option[value=S001]")), Wait);
        Type(form, "#supplier", "S001");
        Type(form, "#warehouse", "W01");
        Type(form, "#product-0", "P001");
        form.WaitForAssertion(() => Assert.Equal("80.00", form.Find("#unit-cost-0").GetAttribute("value")), Wait);
        Type(form, "#quantity-0", "10");
        Press(form, "button.add-line");
        Type(form, "#product-1", "P002");
        Type(form, "#quantity-1", "3");
        Type(form, "#unit-cost-1", "33.33");
        SubmitForm(form);

        form.WaitForAssertion(() => Assert.Single(Db.PurchaseOrders.AsNoTracking()), Wait);
        var id = (await Db.PurchaseOrders.AsNoTracking().SingleAsync()).Id;
        form.WaitForAssertion(() => Assert.EndsWith($"/purchase-orders/{id}", Navigation.Uri), Wait);

        var detail = Detail(id);
        Assert.Equal(["P001 10 80 0 10", "P002 3 33.33 0 3"], Rows(detail, "table.lines", 5));
        Assert.Equal("発注済", detail.Find(".status").TextContent.Trim());
        Type(detail, "#receive-0", "6");
        Type(detail, "#receive-1", "2");
        Press(detail, "button.receive");
        detail.WaitForAssertion(() => Assert.Equal(["P001 10 80 6 4", "P002 3 33.33 2 1"], Rows(detail, "table.lines", 5)), Wait);
        Assert.Contains("を入荷しました", detail.Find("[role=status]").TextContent);
        Assert.Equal(("一部入荷", "検収待ち"), (detail.Find(".status").TextContent.Trim(), detail.Find("#receipt-0 .receipt-status").TextContent.Trim()));
        Assert.Equal("", detail.Find("#receive-0").GetAttribute("value") ?? ""); // 入荷の後は空に戻す

        Type(detail, "#accept-0-0", "5");
        Type(detail, "#accept-0-1", "1");
        Press(detail, "#receipt-0 button.inspect");
        detail.WaitForAssertion(() => Assert.Equal("検収済", detail.Find("#receipt-0 .receipt-status").TextContent.Trim()), Wait);
        Assert.Equal(["P001 10 80 5 5", "P002 3 33.33 1 2"], Rows(detail, "table.lines", 5));
        Assert.Equal("433", detail.Find("#receipt-0 .purchase-amount").TextContent.Trim());
        Assert.StartsWith("PU-", detail.Find("#receipt-0 .purchase-number").TextContent.Trim());

        Type(detail, "#receive-1", "1");
        Press(detail, "button.receive");
        detail.WaitForAssertion(() => Assert.Equal(2, detail.FindAll("table.receipts tbody tr").Count), Wait);
        Type(detail, "#accept-1-0", "1");
        Press(detail, "#receipt-1 button.inspect");
        detail.WaitForAssertion(() => Assert.Equal("34", detail.Find("#receipt-1 .purchase-amount").TextContent.Trim()), Wait);
        Assert.Equal(["P001 10 80 5 5", "P002 3 33.33 2 1"], Rows(detail, "table.lines", 5));
        Assert.Equal("一部入荷", detail.Find(".status").TextContent.Trim());

        var stocks = _screen.Render<Stocks>();
        stocks.WaitForAssertion(() => Assert.Equal(["W01 P001 ボルト 7 0 7", "W01 P002 お茶 2 0 2"], Rows(stocks, "table", 6)), Wait);
    }

    // 仕入先・発注日・商品で仕入単価を入れ直す。無ければ空で、空のままでは送らない(2026-12-15 本人の決定。受注の登録と同じ)
    [Fact]
    public async Task 単価の欄には発注日の仕入単価が入り_無ければ空で_空のままでは登録しない()
    {
        await SeedAsync();
        var form = Open<NewPurchaseOrder>(Roles.Purchasing);
        form.WaitForAssertion(() => Assert.NotEmpty(form.FindAll("#supplier option[value=S001]")), Wait);
        Assert.Equal("2030-07-01", form.Find("#ordered-on").GetAttribute("value")); // 日本時間の今日

        // 仕入先を先に選ぶ。商品を先に選ぶと、その問い合わせの終わりが画面に出ないまま仕入先の問い合わせが重なり、
        // テストのセッションの1本の接続で衝突する(全体で流した時に1回落ちた。LinePricing は1行ずつ順に問い合わせる)
        Type(form, "#supplier", "S001");
        Type(form, "#product-0", "P001");
        form.WaitForAssertion(() => Assert.Equal("80.00", form.Find("#unit-cost-0").GetAttribute("value")), Wait);
        Type(form, "#ordered-on", "2029-12-31"); // 仕入単価の初日の前日
        form.WaitForAssertion(() => Assert.Equal("", form.Find("#unit-cost-0").GetAttribute("value") ?? ""), Wait);
        Type(form, "#warehouse", "W01");
        Type(form, "#quantity-0", "1");
        SubmitForm(form);

        form.WaitForAssertion(() => Assert.Contains("単価を入力してください。", form.Find(".validation-errors").TextContent), Wait);
        Assert.Empty(Db.PurchaseOrders.AsNoTracking());
        Type(form, "#ordered-on", "2030-01-01"); // 初日
        form.WaitForAssertion(() => Assert.Equal("80.00", form.Find("#unit-cost-0").GetAttribute("value")), Wait);
    }

    // 手で入れた単価も、仕入先・発注日を変えると仕入単価で入れ直して知らせる。仕入単価の無い商品は空に戻る
    // (受注の登録と同じ。業務ルール集「5.」の画面。PR #45 の AIレビューの Minor 3)
    [Fact]
    public async Task 手で入れた単価は発注日を変えると仕入単価で入れ直して知らせ_仕入単価の無い商品は空に戻る()
    {
        await SeedAsync();
        var form = Open<NewPurchaseOrder>(Roles.Purchasing);
        form.WaitForAssertion(() => Assert.NotEmpty(form.FindAll("#supplier option[value=S001]")), Wait);
        Type(form, "#supplier", "S001");
        Type(form, "#product-0", "P001");
        form.WaitForAssertion(() => Assert.Equal("80.00", form.Find("#unit-cost-0").GetAttribute("value")), Wait);
        Type(form, "#unit-cost-0", "70");
        Press(form, "button.add-line");
        // お茶は仕入単価が無い。仮の値を入れてから選び、問い合わせが空に戻すのを待つ(終わる前に次の問い合わせを始めると、テストの1本の接続で衝突する)
        Type(form, "#unit-cost-1", "1");
        Type(form, "#product-1", "P002");
        form.WaitForAssertion(() => Assert.Equal("", form.Find("#unit-cost-1").GetAttribute("value") ?? ""), Wait);
        Type(form, "#unit-cost-1", "33.33");
        Assert.Empty(form.FindAll(".hand-repriced"));

        Type(form, "#ordered-on", "2030-06-30");

        form.WaitForAssertion(() => Assert.Equal(("80.00", ""),
            (form.Find("#unit-cost-0").GetAttribute("value"), form.Find("#unit-cost-1").GetAttribute("value") ?? "")), Wait);
        Assert.Single(form.FindAll(".hand-repriced"));
    }

    // 省いた入力は送って、ユースケースの理由を出す(発注日を 0001-01-01 にしない)
    [Theory]
    [InlineData("#ordered-on", "発注日を入れる。")]
    [InlineData("#supplier", "仕入先を選ぶ。")]
    [InlineData("#warehouse", "倉庫を選ぶ。")]
    [InlineData("#quantity-0", "数量は0より大きくする(0)。")]
    public async Task 発注日_仕入先_倉庫_数量を省くと_理由が出て登録しない(string omitted, string reason)
    {
        await SeedAsync();
        var form = Open<NewPurchaseOrder>(Roles.Purchasing);
        form.WaitForAssertion(() => Assert.NotEmpty(form.FindAll("#supplier option[value=S001]")), Wait);
        Type(form, "#supplier", "S001");
        Type(form, "#warehouse", "W01");
        Type(form, "#product-0", "P001");
        Type(form, "#quantity-0", "1");
        form.WaitForAssertion(() => Assert.Equal("80.00", form.Find("#unit-cost-0").GetAttribute("value")), Wait);

        Type(form, omitted, "");
        if (omitted is "#supplier" or "#ordered-on")
        {
            // 仕入先・発注日を外すと仕入単価が引けず、単価も空になる。空になるのを待ってから入れ直して送る
            form.WaitForAssertion(() => Assert.Equal("", form.Find("#unit-cost-0").GetAttribute("value") ?? ""), Wait);
            Type(form, "#unit-cost-0", "80");
        }
        SubmitForm(form);

        form.WaitForAssertion(() => Assert.Equal(reason, form.Find("[role=alert] p").TextContent.Trim()), Wait);
        Assert.Empty(Db.PurchaseOrders.AsNoTracking());
    }

    // 入荷数は空で始め、入れた行だけ送る。全部空・入荷日を消す・明日は理由が出て入荷しない(2026-12-15 本人の決定)
    [Theory]
    [InlineData("", "", "入荷の明細が1行以上要る。")]
    [InlineData("1", "", "入荷日を入れる。")]
    [InlineData("1", "2030-07-02", "入荷日 2030-07-02 は、今日(2030-07-01)より先にできない。")]
    public async Task 入荷数を全部空のまま_入荷日を消して_明日の入荷日で送ると_理由が出て入荷しない(string quantity, string receivedOn, string reason)
    {
        var id = await OrderAsync();
        var detail = Detail(id, Roles.Purchasing);
        Assert.Equal("2030-07-01", detail.Find("#received-on").GetAttribute("value"));
        Assert.Equal(("", ""), (detail.Find("#receive-0").GetAttribute("value") ?? "", detail.Find("#receive-1").GetAttribute("value") ?? ""));
        if (quantity.Length > 0) Type(detail, "#receive-0", quantity);
        if (quantity.Length > 0) Type(detail, "#received-on", receivedOn);

        Press(detail, "button.receive");

        detail.WaitForAssertion(() => Assert.Equal(reason, detail.Find("[role=alert] p").TextContent.Trim()), Wait);
        Assert.Empty(Db.GoodsReceipts.AsNoTracking());
        Assert.Equal(["P001 10 80 0 10", "P002 3 33.33 0 3"], Rows(detail, "table.lines", 5));
    }

    // 合格の数は空で始め、全行に入れる(2026-12-15 本人の決定)。入れていない行は商品を出して止める。検収日を消しても止める
    [Theory]
    [InlineData("5", "", "2030-07-01", "P002 の合格の数を入れる(全部不合格なら 0)。")]
    [InlineData("5", "1", "", "検収日を入れる。")]
    public async Task 合格の数を入れていない行があるか_検収日を消すと_理由が出て検収しない(string bolt, string tea, string inspectedOn, string reason)
    {
        var id = await OrderAsync();
        var detail = Detail(id, Roles.Purchasing);
        ReceiveAll(detail);
        Assert.Equal(("", ""), (detail.Find("#accept-0-0").GetAttribute("value") ?? "", detail.Find("#accept-0-1").GetAttribute("value") ?? ""));
        Type(detail, "#accept-0-0", bolt);
        if (tea.Length > 0) Type(detail, "#accept-0-1", tea);
        Type(detail, "#inspected-on-0", inspectedOn);

        Press(detail, "#receipt-0 button.inspect");

        detail.WaitForAssertion(() => Assert.Equal(reason, detail.Find("[role=alert] p").TextContent.Trim()), Wait);
        Assert.Equal("検収待ち", detail.Find("#receipt-0 .receipt-status").TextContent.Trim());
        Assert.Empty(Db.PurchaseRecords.AsNoTracking());
    }

    // 全部不合格(0)なら仕入は立たず、発注済に戻って取り消せる(2026-12-14 本人の決定)。取り消すと操作の口が消える
    [Fact]
    public async Task 全部不合格なら仕入は立たず発注済に戻り_取り消すと操作の口が消える()
    {
        var id = await OrderAsync();
        var detail = Detail(id, Roles.Purchasing);
        Assert.Single(detail.FindAll("button.cancel"));
        ReceiveAll(detail);
        Assert.Empty(detail.FindAll("button.cancel")); // 一部入荷は取り消せない
        Type(detail, "#accept-0-0", "0");
        Type(detail, "#accept-0-1", "0");

        Press(detail, "#receipt-0 button.inspect");

        detail.WaitForAssertion(() => Assert.Equal("検収済", detail.Find("#receipt-0 .receipt-status").TextContent.Trim()), Wait);
        Assert.Equal("", detail.Find("#receipt-0 .purchase-number").TextContent.Trim());
        Assert.Equal("発注済", detail.Find(".status").TextContent.Trim());
        Press(detail, "button.cancel");
        detail.WaitForAssertion(() => Assert.Equal("取消", detail.Find(".status").TextContent.Trim()), Wait);
        Assert.Empty(detail.FindAll("button"));
        Assert.Empty(detail.FindAll("input"));
    }

    // 仕入の取消は赤黒。赤伝の番号を出し、取消のボタンは消える。入庫を打ち消し、取り消した数は発注の残りに戻る。
    // 入出庫の履歴には仕入の番号を出す(Day70 からの申し送り)
    [Fact]
    public async Task 仕入を取り消すと赤伝の番号が出て_在庫と発注の残りが戻り_履歴に仕入の番号が出る()
    {
        var id = await OrderAsync();
        var detail = Detail(id, Roles.Purchasing);
        ReceiveAll(detail);
        Type(detail, "#accept-0-0", "10");
        Type(detail, "#accept-0-1", "3");
        Press(detail, "#receipt-0 button.inspect");
        detail.WaitForAssertion(() => Assert.Single(detail.FindAll("#receipt-0 button.cancel-purchase")), Wait);
        var number = detail.Find("#receipt-0 .purchase-number").TextContent.Trim();

        Press(detail, "#receipt-0 button.cancel-purchase");

        detail.WaitForAssertion(() => Assert.StartsWith("PU-", detail.Find("#receipt-0 .reversal-number").TextContent.Trim()), Wait);
        var reversal = detail.Find("#receipt-0 .reversal-number").TextContent.Trim();
        Assert.Contains($"仕入 {number} を取り消しました", detail.Find("[role=status]").TextContent);
        Assert.Equal("-900", detail.Find("#receipt-0 .reversal-amount").TextContent.Trim()); // 800 + 100(33.33 × 3 = 99.99)
        Assert.Empty(detail.FindAll("button.cancel-purchase"));
        Assert.Equal(["P001 10 80 0 10", "P002 3 33.33 0 3"], Rows(detail, "table.lines", 5));
        Assert.Equal("発注済", detail.Find(".status").TextContent.Trim());
        var history = _screen.Render<StockHistory>(p => p.Add(h => h.WarehouseCode, "W01").Add(h => h.ProductCode, "P001"));
        history.WaitForAssertion(() => Assert.Equal(
            [$"2030-07-01 仕入 10 12 {number}", $"2030-07-01 仕入の取消 -10 2 {reversal}"], Rows(history, "table", 5)[1..]), Wait); // 1行目は最初の在庫(棚卸)
    }

    // 参照は全員。登録・取消・入荷・検収・仕入の取消の口は、営業と経理に出さない(守りはユースケースの入口。PermissionTests)。
    // 発注は一部入荷にしておく(入荷済だと状態で入荷の口が消え、役割で絞っているかが分からない。2026-12-15 の対照実験 A2)
    [Theory]
    [InlineData(Roles.Sales)]
    [InlineData(Roles.Accounting)]
    public async Task 営業と経理には発注が見え_登録_取消_入荷_検収_仕入の取消の口は出ない(string role)
    {
        var id = await OrderAsync();
        var purchasing = Uses(Roles.Purchasing);
        var order = await purchasing.GetAsync(id);
        var first = await purchasing.ReceiveAsync(id, new ReceiveGoods(Day, [new(order.Lines[0].Id, 10m)]));
        await purchasing.InspectAsync(first.Id, new InspectGoods(Day, [new(first.Lines[0].Id, 10m)]));
        await purchasing.ReceiveAsync(id, new ReceiveGoods(Day, [new(order.Lines[1].Id, 2m)]));

        var list = Open<PurchaseOrders>(role);
        list.WaitForAssertion(() => Assert.Equal([$"{order.Number} 2030-06-28 S001 W01 一部入荷 900"], Rows(list, "table", 6)), Wait);
        Assert.Empty(list.FindAll("a.new-purchase-order"));
        var detail = _screen.Render<PurchaseOrderDetail>(p => p.Add(d => d.Id, id));
        detail.WaitForAssertion(() => Assert.Equal(2, detail.FindAll("table.receipts tbody tr").Count), Wait);

        Assert.Empty(detail.FindAll("button"));
        Assert.Empty(detail.FindAll("input"));
    }

    // 購買と管理者には口が出る。検収待ちの入荷には検収、検収済の仕入には取消。入荷し切った発注に入荷の口は出ない
    [Theory]
    [InlineData(Roles.Purchasing)]
    [InlineData(Roles.Admin)]
    public async Task 購買と管理者には_状態に合う入荷_検収_仕入の取消の口が出る(string role)
    {
        var id = await OrderAsync();
        var list = Open<PurchaseOrders>(role);
        list.WaitForAssertion(() => Assert.Single(Rows(list, "table", 6)), Wait);
        Assert.Single(list.FindAll("a.new-purchase-order"));
        var purchasing = Uses(role);
        var order = await purchasing.GetAsync(id);
        var first = await purchasing.ReceiveAsync(id, new ReceiveGoods(Day, [new(order.Lines[0].Id, 10m)]));
        await purchasing.InspectAsync(first.Id, new InspectGoods(Day, [new(first.Lines[0].Id, 10m)]));

        var detail = _screen.Render<PurchaseOrderDetail>(p => p.Add(d => d.Id, id));
        detail.WaitForAssertion(() => Assert.Single(detail.FindAll("#receipt-0 button.cancel-purchase")), Wait);
        Assert.Equal((1, 1, 0), (detail.FindAll("button.receive").Count, detail.FindAll("#receive-1").Count, detail.FindAll("#receive-0").Count)); // 入荷し切った行には欄を出さない
        await purchasing.ReceiveAsync(id, new ReceiveGoods(Day, [new(order.Lines[1].Id, 3m)]));
        detail = _screen.Render<PurchaseOrderDetail>(p => p.Add(d => d.Id, id));
        detail.WaitForAssertion(() => Assert.Single(detail.FindAll("#receipt-1 button.inspect")), Wait);
        Assert.Equal((0, 0), (detail.FindAll("button.receive").Count, detail.FindAll("button.cancel").Count)); // 入荷済
    }

    [Fact]
    public void すべての状態に表示名がある()
    {
        Assert.Equal(Enum.GetNames<PurchaseOrderStatus>().Order(), PurchaseOrderStatusText.Labels.Keys.Order());
        Assert.Equal(Enum.GetNames<GoodsReceiptStatus>().Order(), GoodsReceiptStatusText.Labels.Keys.Order());
    }

    // 拒まれた後の読み直しで、ほかの人が入荷し切った行の欄は消える。消えた欄に残った値は送らない(PR #45 の AIレビューの Minor 2)
    [Fact]
    public async Task ほかの人が入荷し切って欄が消えた行の値は_次の入荷で送らない()
    {
        var id = await OrderAsync();
        var detail = Detail(id, Roles.Purchasing);
        Type(detail, "#receive-0", "1");
        Type(detail, "#receive-1", "1");
        var lines = (await Uses(Roles.Purchasing).GetAsync(id)).Lines;
        await Uses(Roles.Purchasing).ReceiveAsync(id, new ReceiveGoods(Day, [new(lines[0].Id, 10m)])); // ほかの人がボルトを入荷し切った

        Type(detail, "#received-on", "");
        Press(detail, "button.receive");
        detail.WaitForAssertion(() => Assert.Equal("入荷日を入れる。", detail.Find("[role=alert] p").TextContent.Trim()), Wait);
        detail.WaitForAssertion(() => Assert.Empty(detail.FindAll("#receive-0")), Wait); // 読み直して、残り0の行の欄が消えた
        Type(detail, "#received-on", "2030-07-01");
        Press(detail, "button.receive");

        detail.WaitForAssertion(() => Assert.Contains("を入荷しました", detail.Find("[role=status]").TextContent), Wait);
        var receipts = await Uses(Roles.Purchasing).ListReceiptsAsync(id);
        Assert.Equal(["P001 10", "P002 1"], receipts.Select(r => string.Join(",", r.Lines.Select(l => $"{l.ProductCode} {l.Quantity:0.###}"))));
    }

    public void Dispose() => _screen.Dispose();

    private static readonly DateOnly Day = new(2030, 7, 1);

    // 倉庫 W01 にボルト(P001)2。仕入先 S001 のボルトの仕入単価 80(2030-01-01 から)。お茶(P002)の仕入単価は無い
    private async Task SeedAsync()
    {
        var scenario = new TestScenario(Db);
        var m = await scenario.SeedMastersAsync(withStock: false);
        await scenario.AddStockAsync(m.Warehouse, (m.StandardProduct, 2m));
        var supplier = new Supplier("S001", "部品メーカー", 31);
        Db.Add(supplier);
        Db.Add(SupplierPrice.Register(supplier, m.StandardProduct, 80m, new DateOnly(2030, 1, 1), null, []).Registered);
        await scenario.EndRequestAsync();
    }

    // ボルト10(80円)とお茶3(33.33円)の発注(6/28)
    private async Task<long> OrderAsync()
    {
        await SeedAsync();
        return (await Uses(Roles.Purchasing).CreateAsync(
            new CreatePurchaseOrder("S001", "W01", new DateOnly(2030, 6, 28), [new("P001", 10m), new("P002", 3m, 33.33m)]))).Id;
    }

    // 全部の残りを今日入荷する
    private static void ReceiveAll(IRenderedComponent<PurchaseOrderDetail> detail)
    {
        Type(detail, "#receive-0", "10");
        Type(detail, "#receive-1", "3");
        Press(detail, "button.receive");
        detail.WaitForAssertion(() => Assert.Single(detail.FindAll("#receipt-0 button.inspect")), Wait);
    }

    private IRenderedComponent<PurchaseOrderDetail> Detail(long id, params string[] roles)
    {
        if (roles.Length > 0) Register(roles);
        var page = _screen.Render<PurchaseOrderDetail>(p => p.Add(d => d.Id, id));
        page.WaitForAssertion(() => Assert.Equal(2, Rows(page, "table.lines", 5).Length), Wait);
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
        _screen.Services.AddSingleton(new InventoryUseCases(Sessions(user), _clock, user));
        _servicesAdded = true;
    }

    private PurchaseOrderUseCases Uses(params string[] roles) => new(Sessions(TestUser.With(roles)), TestUser.With(roles), _clock);

    private NavigationManager Navigation => _screen.Services.GetRequiredService<NavigationManager>();

    // 空の欄は飛ばす
    private static string[] Rows<TPage>(IRenderedComponent<TPage> page, string table, int columns) where TPage : IComponent =>
        [.. page.FindAll($"{table} tbody tr").Select(r => string.Join(" ", r.QuerySelectorAll("td").Take(columns).Select(c => c.TextContent.Trim()).Where(t => t.Length > 0)))];
}
