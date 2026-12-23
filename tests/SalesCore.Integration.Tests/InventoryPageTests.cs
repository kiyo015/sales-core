using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SalesCore.Application;
using SalesCore.Domain;
using SalesCore.Web.Components.Pages.Inventory;

namespace SalesCore.Integration.Tests;

/// <summary>
/// 在庫と棚卸の画面(bUnit)。参照は全員、棚卸の開始・数える・確定・中止は購買と管理者(業務ルール集「役割」)。
/// 完了条件(Day68): 画面で棚卸をして、在庫の一覧に出る。
/// 在庫の一覧に0の行は出さない、履歴は商品 × 倉庫の行から開く、確定の前に棚卸日の注意書きを出す(2026-12-10 本人の決定)。
/// ユースケースは本物で、DB はテストのトランザクションを使う。日付は 2030 年(棚卸日は開始した日の日本時間)。
/// </summary>
public class InventoryPageTests(DatabaseFixture fixture) : DatabaseTest(fixture), IDisposable
{
    private readonly BunitContext _screen = new();
    private bool _servicesAdded;

    // 日本時間の 4/1 0:30(UTC では 3/31)
    private readonly FixedClock _clock = new(new DateTimeOffset(2030, 4, 1, 0, 30, 0, TimeSpan.FromHours(9)));

    // 完了条件。在庫の無い倉庫で始め、帳簿に無い商品を足して数え、確定すると在庫の一覧に出る
    [Fact]
    public async Task 購買が画面で棚卸を始め_帳簿に無い商品を足して数えて確定すると_在庫の一覧に出る()
    {
        await new TestScenario(Db).SeedMastersAsync(withStock: false);
        // 別の倉庫の棚卸。一覧は倉庫の後に読むので、この行が出たら読み終えている(空の一覧では終わりが分からず、途中で送ると同じ接続で落ちる)
        Db.Add(Stocktake.Start(new Warehouse("W02", "別の倉庫"), new DateOnly(2030, 3, 31), [], inProgress: null));
        await Db.SaveChangesAsync();
        var list = Open<StocktakeList>(Roles.Purchasing);
        list.WaitForAssertion(() => Assert.Single(list.FindAll("tbody tr")), Wait);

        Type(list, "#warehouse", "W01");
        SubmitForm(list, "form");

        var id = (await Db.Stocktakes.AsNoTracking().SingleAsync(s => s.Warehouse.Code == "W01")).Id;
        list.WaitForAssertion(() => Assert.EndsWith($"/inventory/stocktakes/{id}", Navigation.Uri), Wait);

        var detail = Detail(id);
        Assert.Equal("確定すると、2030-04-01 以前の出荷日では、倉庫 W01 の出荷を確定できない(出荷日を翌日からにする)。", detail.Find(".confirm-note").TextContent.Trim());
        Type(detail, "#add-product", "P001");
        Type(detail, "#add-quantity", "10");
        SubmitForm(detail, "form#add-line");
        detail.WaitForAssertion(() => Assert.Equal(["P001 ボルト 0 10"], Rows(detail, 4)), Wait);

        Press(detail, "button.confirm");

        detail.WaitForAssertion(() => Assert.Equal("確定", detail.Find(".status").TextContent.Trim()), Wait);
        Assert.Contains("棚卸を確定しました", detail.Find("[role=status]").TextContent);
        Assert.Empty(detail.FindAll("button"));
        Assert.Empty(detail.FindAll(".confirm-note"));
        var stocks = _screen.Render<Stocks>();
        stocks.WaitForAssertion(() => Assert.Equal(["W01 P001 ボルト 10 0 10"], Rows(stocks, 6)), Wait);
    }

    // 帳簿の商品は行の欄に入れて数える。数えていない商品があると、確定は理由付きで止まる
    [Fact]
    public async Task 帳簿の商品を行ごとに数え_数えていない商品があると確定は理由が出て止まる()
    {
        var id = await StartWithStockAsync();
        var detail = Detail(id, Roles.Purchasing);
        detail.WaitForAssertion(() => Assert.Equal(["P001 ボルト 10", "P002 お茶 1"], Rows(detail, 4)), Wait);

        Type(detail, "#counted-P001", "8");
        Press(detail, "#line-P001 button.count");
        detail.WaitForAssertion(() => Assert.Equal(["P001 ボルト 10 8", "P002 お茶 1"], Rows(detail, 4)), Wait);
        Press(detail, "button.confirm");
        detail.WaitForAssertion(() => Assert.Contains("数えていない商品がある(P002)", detail.Find("[role=alert]").TextContent), Wait);
        Type(detail, "#counted-P002", "1");
        Press(detail, "#line-P002 button.count");
        detail.WaitForAssertion(() => Assert.Equal(["P001 ボルト 10 8", "P002 お茶 1 1"], Rows(detail, 4)), Wait);
        Press(detail, "button.confirm");

        detail.WaitForAssertion(() => Assert.Equal("確定", detail.Find(".status").TextContent.Trim()), Wait);
        var stocks = _screen.Render<Stocks>();
        stocks.WaitForAssertion(() => Assert.Equal(["W01 P001 ボルト 8 0 8", "W01 P002 お茶 1 0 1"], Rows(stocks, 6)), Wait);
    }

    // 1行だけ「数える」を押しても、ほかの行に入れてまだ送っていない数は消えない(PR #41 の AIレビューの Minor 1)
    [Fact]
    public async Task 行を1つ数えても_ほかの行に入れて送っていない数は残る()
    {
        var id = await StartWithStockAsync();
        var detail = Detail(id, Roles.Purchasing);
        Type(detail, "#counted-P002", "3");
        Type(detail, "#counted-P001", "8");

        Press(detail, "#line-P001 button.count");

        detail.WaitForAssertion(() => Assert.Equal(["P001 ボルト 10 8", "P002 お茶 1"], Rows(detail, 4)), Wait);
        Assert.Equal("3", detail.Find("#counted-P002").GetAttribute("value"));
        Press(detail, "#line-P002 button.count");
        detail.WaitForAssertion(() => Assert.Equal(["P001 ボルト 10 8", "P002 お茶 1 3"], Rows(detail, 4)), Wait);
    }

    [Fact]
    public async Task 棚卸を中止すると_状態が中止になり_操作の口が消えて_在庫は変わらない()
    {
        var id = await StartWithStockAsync();
        var detail = Detail(id, Roles.Purchasing);
        detail.WaitForAssertion(() => Assert.Equal("実施中", detail.Find(".status").TextContent.Trim()), Wait);

        Press(detail, "button.cancel-stocktake");

        detail.WaitForAssertion(() => Assert.Equal("中止", detail.Find(".status").TextContent.Trim()), Wait);
        Assert.Empty(detail.FindAll("button"));
        Assert.Empty(detail.FindAll("input"));
        Assert.Equal([10m, 1m], await Db.Stocks.AsNoTracking().OrderBy(s => s.Product.Code).Select(s => s.OnHandQuantity).ToListAsync());
    }

    // 参照は全員。開始・数える・確定・中止の口は営業と経理に出さない(守りはユースケースの入口。PermissionTests)。
    // 経理は PR #41 の AIレビューの Minor 5 で足した
    [Theory]
    [InlineData(Roles.Sales)]
    [InlineData(Roles.Accounting)]
    public async Task 営業と経理には棚卸が見え_始める_数える_確定_中止の口は出ない(string role)
    {
        var id = await StartWithStockAsync();
        var list = Open<StocktakeList>(role);
        // 新しい順。2つ目は在庫を入れた棚卸(番号はほかのテストと共有の連番なので見ない)
        list.WaitForAssertion(() => Assert.Equal([$"{id} W01 2030-04-01 実施中", "W01 2000-01-01 確定"], Rows(list, 4).Select((r, i) => i == 0 ? r : r[(r.IndexOf(' ') + 1)..])), Wait);
        Assert.Empty(list.FindAll("form"));

        var detail = _screen.Render<StocktakeDetail>(p => p.Add(d => d.Id, id));
        detail.WaitForAssertion(() => Assert.Equal(["P001 ボルト 10", "P002 お茶 1"], Rows(detail, 4)), Wait);

        Assert.Empty(detail.FindAll("button"));
        Assert.Empty(detail.FindAll("input"));
        Assert.Empty(detail.FindAll(".confirm-note"));
    }

    // 棚卸は購買と管理者(2026-12-04 本人の決定)。管理者にも口が出る(PR #41 の AIレビューの Minor 5)
    [Theory]
    [InlineData(Roles.Purchasing)]
    [InlineData(Roles.Admin)]
    public async Task 購買と管理者には_始める_数える_確定_中止の口が出る(string role)
    {
        var id = await StartWithStockAsync();
        var list = Open<StocktakeList>(role);
        // 一覧の行が読み終わるまで待ってから詳細を開く。テストのセッションは1本の接続を分け合うので、一覧の読み込みと
        // 詳細の読み込みが重なると詳細が読めない(欄は権限だけで先に出る。2026-12-11 の CI で落ちた)
        list.WaitForAssertion(() => Assert.Equal(2, Rows(list, 4).Count()), Wait);
        Assert.Single(list.FindAll("form"));

        var detail = Detail(id);

        Assert.Equal(2, detail.FindAll("button.count").Count);
        Assert.Equal((1, 1, 1), (detail.FindAll("button.confirm").Count, detail.FindAll("button.cancel-stocktake").Count, detail.FindAll(".confirm-note").Count));
        Assert.Single(detail.FindAll("form#add-line"));
    }

    // 0の行は出さない。倉庫で絞れる。行から、その商品 × 倉庫の履歴を開く
    [Fact]
    public async Task 在庫の一覧は倉庫で絞れて_行から入出庫の履歴を開ける()
    {
        var scenario = new TestScenario(Db);
        var m = await scenario.SeedMastersAsync(withStock: false);
        var w02 = new Warehouse("W02", "第二倉庫");
        Db.Add(w02);
        await scenario.AddStockAsync(m.Warehouse, (m.StandardProduct, 10m), (m.ReducedProduct, 0.5m));
        await scenario.AddStockAsync(w02, (m.StandardProduct, 4m));
        var stocks = Open<Stocks>(Roles.Sales);
        stocks.WaitForAssertion(() => Assert.Equal(["W01 P001 ボルト 10 0 10", "W01 P002 お茶 0.5 0 0.5", "W02 P001 ボルト 4 0 4"], Rows(stocks, 6)), Wait);

        Type(stocks, "#warehouse-filter", "W02");

        stocks.WaitForAssertion(() => Assert.Equal(["W02 P001 ボルト 4 0 4"], Rows(stocks, 6)), Wait);
        Assert.Equal("inventory/stocks/W02/P001", stocks.Find("tbody tr a").GetAttribute("href"));
        var history = _screen.Render<StockHistory>(p => p.Add(h => h.WarehouseCode, "W02").Add(h => h.ProductCode, "P001"));
        history.WaitForAssertion(() => Assert.Equal(["2000-01-01 棚卸の調整 4 4"], Rows(history, 4)), Wait);
        Assert.StartsWith("inventory/stocktakes/", history.Find("tbody tr a").GetAttribute("href"));
    }

    // コードに使える記号(/ # ? %。業務ルール集「マスタの登録」は長さと前後の空白しか決めていない)でも、
    // 一覧のリンクを本物の Router で辿ると、その商品 × 倉庫の履歴が開く(PR #41 の AIレビューの Important 2)
    [Fact]
    public async Task 記号を含むコードでも_一覧のリンクからその商品と倉庫の履歴が開く()
    {
        var scenario = new TestScenario(Db);
        var m = await scenario.SeedMastersAsync(withStock: false);
        var warehouse = new Warehouse("W/3", "記号の倉庫");
        var product = new Product("P#1?%", "記号の商品", "個", m.StandardProduct.TaxCategory, 100m);
        Db.AddRange(warehouse, product);
        await scenario.AddStockAsync(warehouse, (product, 7m));
        var stocks = Open<Stocks>(Roles.Sales);
        stocks.WaitForAssertion(() => Assert.Equal(["W/3 P#1?% 記号の商品 7 0 7"], Rows(stocks, 6)), Wait);

        Navigation.NavigateTo(stocks.Find("tbody tr a").GetAttribute("href")!);
        var router = _screen.Render<Router>(p => p
            .Add(r => r.AppAssembly, typeof(Stocks).Assembly)
            .Add(r => r.Found, (RenderFragment<RouteData>)(route => builder =>
            {
                builder.OpenComponent<RouteView>(0);
                builder.AddAttribute(1, nameof(RouteView.RouteData), route);
                builder.CloseComponent();
            }))
            .Add(r => r.NotFound, (RenderFragment)(builder => builder.AddContent(0, "not found"))));

        router.WaitForAssertion(() => Assert.Equal("入出庫の履歴（W/3・P#1?%）", router.Find("h1").TextContent), Wait);
        router.WaitForAssertion(() => Assert.Equal(["2000-01-01 棚卸の調整 7 7"], Rows(router, 4)), Wait);
    }

    public void Dispose() => _screen.Dispose();

    // 倉庫 W01 に P001 10・P002 1(2000-01-01)を入れ、購買が棚卸を始める(棚卸日 2030-04-01)
    private async Task<long> StartWithStockAsync()
    {
        var scenario = new TestScenario(Db);
        var m = await scenario.SeedMastersAsync(withStock: false);
        await scenario.AddStockAsync(m.Warehouse, (m.StandardProduct, 10m), (m.ReducedProduct, 1m));
        return (await Inventory(Roles.Purchasing).StartStocktakeAsync("W01")).Id;
    }

    private IRenderedComponent<StocktakeDetail> Detail(long id, params string[] roles)
    {
        if (roles.Length > 0) Register(roles);
        var page = _screen.Render<StocktakeDetail>(p => p.Add(d => d.Id, id));
        page.WaitForAssertion(() => Assert.Equal("実施中", page.Find(".status").TextContent.Trim()), Wait);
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
        _screen.Services.AddSingleton(Inventory(roles));
        _screen.Services.AddSingleton(new MasterUseCases(Sessions(user), user));
        _servicesAdded = true;
    }

    private InventoryUseCases Inventory(params string[] roles) => new(Sessions(TestUser.With(roles)), _clock, TestUser.With(roles));

    private NavigationManager Navigation => _screen.Services.GetRequiredService<NavigationManager>();

    // 空の欄(まだ数えていない数)は飛ばす
    private static string[] Rows<TPage>(IRenderedComponent<TPage> page, int columns) where TPage : IComponent =>
        [.. page.FindAll("tbody tr").Select(r => string.Join(" ", r.QuerySelectorAll("td").Take(columns).Select(c => c.TextContent.Trim()).Where(t => t.Length > 0)))];
}
