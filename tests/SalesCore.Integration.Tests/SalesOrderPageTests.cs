using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SalesCore.Application;
using SalesCore.Domain;
using SalesCore.Web.Components.Pages.Orders;

namespace SalesCore.Integration.Tests;

/// <summary>
/// 受注の画面(bUnit)。ユースケースは本物で、DB はテストのトランザクションを使う。
/// 完了条件(Day42): 画面から受注を登録・承認・取消でき、権限の無い操作のボタンは出ず、URL を直接開いても拒否される。
/// </summary>
public class SalesOrderPageTests(DatabaseFixture fixture) : DatabaseTest(fixture), IDisposable
{
    private readonly BunitContext _screen = new();

    // ユースケースは本物の DB を使うので、描き直しを待つ時間を長めにする(MasterPageTests と同じ)
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    private static readonly DateOnly Day = new(2026, 11, 2);

    [Fact]
    public async Task 営業は明細を入れて受注を登録でき_詳細の画面に移る()
    {
        await new TestScenario(Db).SeedMastersAsync();
        var page = Open<NewSalesOrder>(Roles.Sales);
        WaitForOptions(page);

        Type(page, "#customer", "C002");
        Type(page, "#ordered-on", "2026-11-02");
        SelectProduct(page, 0, "P001");
        Type(page, "#quantity-0", "3");
        page.Find("button.add-line").Click();
        SelectProduct(page, 1, "P002");
        Type(page, "#quantity-1", "2");
        page.Find("form").Submit();

        page.WaitForAssertion(() => Assert.Matches(@"/orders/\d+$", Navigation.Uri), Wait);
        var order = await Orders(Roles.Sales).GetAsync(long.Parse(Navigation.Uri.Split('/')[^1]));
        Assert.Equal(("Received", "C002", Day), (order.Status, order.CustomerCode, order.OrderedOn));
        Assert.Equal([("P001", 3m, 105m), ("P002", 2m, 33.33m)], order.Lines.Select(l => (l.ProductCode, l.Quantity, l.UnitPrice)));
    }

    // 単価は、明細で指定しなければ商品の標準単価(業務ルール集「受注の単価と税率」)。画面では選んだ時に入れておき、書き換えられる
    [Fact]
    public async Task 商品を選ぶと標準単価が入り_書き換えた単価で受注する()
    {
        await new TestScenario(Db).SeedMastersAsync();
        var page = Open<NewSalesOrder>(Roles.Sales);
        WaitForOptions(page);

        Type(page, "#customer", "C001");
        SelectProduct(page, 0, "P002");
        page.WaitForAssertion(() => Assert.Equal("33.33", page.Find("#unit-price-0").GetAttribute("value")), Wait);
        Type(page, "#quantity-0", "1");
        Type(page, "#unit-price-0", "30");
        page.Find("form").Submit();

        page.WaitForAssertion(() => Assert.Matches(@"/orders/\d+$", Navigation.Uri), Wait);
        var order = await Orders(Roles.Sales).GetAsync(long.Parse(Navigation.Uri.Split('/')[^1]));
        Assert.Equal(30m, order.Lines.Single().UnitPrice);
    }

    // 単価の初期値は、登録と同じ決め方(得意先別単価 → 標準単価)。支店は本社の単価(業務ルール集「見積と得意先別単価」2026-11-16)
    [Fact]
    public async Task 支店で商品を選ぶと_本社の得意先別単価が入り_その単価で受注する()
    {
        await SeedCustomerPriceAsync();
        var page = Open<NewSalesOrder>(Roles.Sales);
        WaitForOptions(page);

        Type(page, "#customer", "C002");
        Type(page, "#ordered-on", "2030-04-01");
        SelectProduct(page, 0, "P001");
        page.WaitForAssertion(() => Assert.Equal("90.00", page.Find("#unit-price-0").GetAttribute("value")), Wait);
        Type(page, "#quantity-0", "1");
        page.Find("form").Submit();

        page.WaitForAssertion(() => Assert.Matches(@"/orders/\d+$", Navigation.Uri), Wait);
        var order = await Orders(Roles.Sales).GetAsync(long.Parse(Navigation.Uri.Split('/')[^1]));
        Assert.Equal(90m, order.Lines.Single().UnitPrice);
    }

    // 商品を先に選んでから得意先・受注日を選んでも、見えている単価が得意先別単価に合う(合わないまま送ると、その単価で受注してしまう)。
    // テストの DB の文脈は1本の接続を共有し、問い合わせを同時に流せないので、操作ごとに単価が変わるのを待つ(本番は操作ごとに接続が別)
    [Fact]
    public async Task 商品の後で得意先や受注日を変えると_単価を入れ直す()
    {
        await SeedCustomerPriceAsync();
        var page = Open<NewSalesOrder>(Roles.Sales);
        WaitForOptions(page);

        Type(page, "#ordered-on", "2030-04-01");
        SelectProduct(page, 0, "P001");
        Assert.Equal("105.00", page.Find("#unit-price-0").GetAttribute("value")); // 得意先を選ぶ前は標準単価
        Type(page, "#customer", "C001");
        page.WaitForAssertion(() => Assert.Equal("90.00", page.Find("#unit-price-0").GetAttribute("value")), Wait);
        Type(page, "#ordered-on", "2030-03-31");
        page.WaitForAssertion(() => Assert.Equal("105.00", page.Find("#unit-price-0").GetAttribute("value")), Wait); // 期間の前日
        Type(page, "#ordered-on", "2030-04-01");
        page.WaitForAssertion(() => Assert.Equal("90.00", page.Find("#unit-price-0").GetAttribute("value")), Wait); // 初日
    }

    // 単価の問い合わせの途中で登録を押すと、待った後で単価が変わっていれば送らずに、入れ直した単価を見せる
    // (画面で見て確かめた単価で受注する。見ていない単価で送っていた。PR #24 の AIレビュー)。問い合わせはテストで止めておき、順番を決める
    [Fact]
    public async Task 単価の問い合わせ中に登録を押すと_送らずに入れ直した単価を見せ_もう一度押すとその単価で受注する()
    {
        await SeedCustomerPriceAsync();
        var (page, sessions) = OpenNewOrderWithGate();
        WaitForOptions(page);
        Type(page, "#ordered-on", "2030-04-01");
        SelectProduct(page, 0, "P001");
        Type(page, "#quantity-0", "1");

        var gate = sessions.Close();
        Type(page, "#customer", "C001"); // 単価の問い合わせ(90円)は、門を開けるまで止まる
        page.Find("form").Submit(); // 押した時に見えているのは 105円
        gate.SetResult();

        page.WaitForAssertion(() => Assert.Contains("単価を入れ直しました", page.Find(".repriced").TextContent), Wait);
        Assert.Equal("90.00", page.Find("#unit-price-0").GetAttribute("value"));
        Assert.DoesNotMatch(@"/orders/\d+$", Navigation.Uri);

        page.Find("form").Submit();
        page.WaitForAssertion(() => Assert.Matches(@"/orders/\d+$", Navigation.Uri), Wait);
        var order = await Orders(Roles.Sales).GetAsync(long.Parse(Navigation.Uri.Split('/')[^1]));
        Assert.Equal(90m, order.Lines.Single().UnitPrice);
    }

    // 明細が2行の時も、全行の入れ直しを待ってから比べる(1行目だけ待って、2行目を標準単価のまま送っていた。PR #24 の AIレビュー2回目)
    [Fact]
    public async Task 明細が2行で得意先を変えてすぐ登録しても_2行目の入れ直しを待って送らずに見せる()
    {
        await SeedCustomerPriceAsync(); // 得意先別単価は P001 だけ
        var (page, sessions) = OpenNewOrderWithGate();
        WaitForOptions(page);
        Type(page, "#ordered-on", "2030-04-01");
        SelectProduct(page, 0, "P002");
        Type(page, "#quantity-0", "1");
        page.Find("button.add-line").Click();
        SelectProduct(page, 1, "P001");
        Type(page, "#quantity-1", "1");

        var gate = sessions.Close();
        Type(page, "#customer", "C001"); // 1行目(P002)の問い合わせは門で止まり、2行目(P001)はその後に始まる
        page.Find("form").Submit();
        gate.SetResult();

        page.WaitForAssertion(() => Assert.Contains("単価を入れ直しました", page.Find(".repriced").TextContent), Wait);
        Assert.Equal(("33.33", "90.00"), (page.Find("#unit-price-0").GetAttribute("value"), page.Find("#unit-price-1").GetAttribute("value")));

        page.Find("form").Submit();
        page.WaitForAssertion(() => Assert.Matches(@"/orders/\d+$", Navigation.Uri), Wait);
        var order = await Orders(Roles.Sales).GetAsync(long.Parse(Navigation.Uri.Split('/')[^1]));
        Assert.Equal([33.33m, 90m], order.Lines.Select(l => l.UnitPrice));
    }

    // 問い合わせの途中で単価を手で直したら、返ってきた単価で上書きしない(値引きした単価を残す。PR #24 の AIレビュー)
    [Fact]
    public async Task 単価の問い合わせ中に単価を手で直すと_返ってきた単価で上書きしない()
    {
        await SeedCustomerPriceAsync();
        var (page, sessions) = OpenNewOrderWithGate();
        WaitForOptions(page);
        Type(page, "#ordered-on", "2030-04-01");
        SelectProduct(page, 0, "P001");
        Type(page, "#quantity-0", "1");

        var gate = sessions.Close();
        Type(page, "#customer", "C001"); // 単価の問い合わせ(90円)は、門を開けるまで止まる
        Type(page, "#unit-price-0", "30");
        gate.SetResult();
        page.Find("form").Submit();

        page.WaitForAssertion(() => Assert.Matches(@"/orders/\d+$", Navigation.Uri), Wait);
        var order = await Orders(Roles.Sales).GetAsync(long.Parse(Navigation.Uri.Split('/')[^1]));
        Assert.Equal(30m, order.Lines.Single().UnitPrice);
    }

    // 手で直した単価の後で得意先・受注日を変えると、単価を入れ直し、入れ直したことを知らせる(2026-11-17 本人の決定。
    // 得意先や日付が変われば単価の前提も変わる)。手で直していない明細だけなら知らせない
    [Fact]
    public async Task 手で直した単価の後で得意先を変えると_入れ直して知らせる()
    {
        await SeedCustomerPriceAsync();
        var page = Open<NewSalesOrder>(Roles.Sales);
        WaitForOptions(page);
        Type(page, "#ordered-on", "2030-04-01");
        SelectProduct(page, 0, "P001");
        Type(page, "#customer", "C002");
        page.WaitForAssertion(() => Assert.Equal("90.00", page.Find("#unit-price-0").GetAttribute("value")), Wait);
        Assert.Empty(page.FindAll(".hand-repriced")); // 手で直していなければ、入れ直しても知らせない

        Type(page, "#unit-price-0", "80");
        Type(page, "#customer", "C003"); // 本社が別(得意先別単価が無い)ので、標準単価の 105円

        page.WaitForAssertion(() => Assert.Equal("105.00", page.Find("#unit-price-0").GetAttribute("value")), Wait);
        Assert.Contains("手で直した単価を、得意先・日付に合わせて入れ直しました", page.Find(".hand-repriced").TextContent);
    }

    // 画面で見て確かめた単価で受注する。空にすると、見ていない単価(その時点の標準単価)で受注していた(PR #15 の AIレビュー)
    [Fact]
    public async Task 単価を空にして登録すると_登録せずに理由を出す()
    {
        await new TestScenario(Db).SeedMastersAsync();
        var page = Open<NewSalesOrder>(Roles.Sales);
        WaitForOptions(page);

        Type(page, "#customer", "C001");
        SelectProduct(page, 0, "P001");
        Type(page, "#quantity-0", "1");
        Type(page, "#unit-price-0", "");
        page.Find("form").Submit();

        page.WaitForAssertion(() => Assert.Contains("単価を入力してください", page.Markup), Wait);
        Assert.EndsWith("/", Navigation.Uri);
        Assert.Empty(await Orders(Roles.Sales).ListAsync());
    }

    // 理由は、入れ直せば次に送るのを待たずに消える(PR #16 の AIレビュー)
    [Fact]
    public async Task 単価を空にして登録した後で_単価を入れると_理由が消える()
    {
        await new TestScenario(Db).SeedMastersAsync();
        var page = Open<NewSalesOrder>(Roles.Sales);
        WaitForOptions(page);
        Type(page, "#customer", "C001");
        SelectProduct(page, 0, "P001");
        Type(page, "#quantity-0", "1");
        Type(page, "#unit-price-0", "");
        page.Find("form").Submit();
        page.WaitForAssertion(() => Assert.Contains("単価を入力してください", page.Markup), Wait);

        Type(page, "#unit-price-0", "30");

        page.WaitForAssertion(() => Assert.DoesNotContain("単価を入力してください", page.Markup), Wait);
    }

    // 商品を選び直すと、その商品の標準単価に入れ直す(手で直した単価は残さない。別の商品の単価が残る方が誤りに気付きにくい)
    [Fact]
    public async Task 商品を選び直すと_単価は選び直した商品の標準単価になる()
    {
        await new TestScenario(Db).SeedMastersAsync();
        var page = Open<NewSalesOrder>(Roles.Sales);
        WaitForOptions(page);

        SelectProduct(page, 0, "P001");
        Type(page, "#unit-price-0", "30");
        SelectProduct(page, 0, "P002");

        page.WaitForAssertion(() => Assert.Equal("33.33", page.Find("#unit-price-0").GetAttribute("value")), Wait);
    }

    [Fact]
    public async Task 得意先を選ばずに登録すると_理由が出て_登録しない()
    {
        await new TestScenario(Db).SeedMastersAsync();
        var page = Open<NewSalesOrder>(Roles.Sales);
        WaitForOptions(page);

        SelectProduct(page, 0, "P001");
        Type(page, "#quantity-0", "1");
        page.Find("form").Submit();

        page.WaitForAssertion(() => Assert.Contains("得意先を選ぶ", page.Find("[role=alert]").TextContent), Wait);
        Assert.Equal("400", page.Find("[role=alert]").GetAttribute("data-status"));
        Assert.EndsWith("/", Navigation.Uri);
    }

    // 無効にしたマスタでは受注できない(ユースケースも拒む)。選択肢に出さない
    [Fact]
    public async Task 無効にした得意先と商品は_選択肢に出ない()
    {
        var m = await new TestScenario(Db).SeedMastersAsync();
        await Db.Database.ExecuteSqlAsync($"UPDATE customers SET is_active = false WHERE id = {m.OtherCustomer.Id}");
        await Db.Database.ExecuteSqlAsync($"UPDATE products SET is_active = false WHERE id = {m.ReducedProduct.Id}");
        var page = Open<NewSalesOrder>(Roles.Sales);
        WaitForOptions(page);

        Assert.Equal(["", "C001", "C002"], page.FindAll("#customer option").Select(o => o.GetAttribute("value")));
        Assert.Equal(["", "P001"], page.FindAll("#product-0 option").Select(o => o.GetAttribute("value")));
    }

    // 受注日の初期値は日本時間の今日。サーバーが UTC だと、日本時間 0:00〜9:00 に前の日になっていた(PR #15 の AIレビュー)
    [Fact]
    public async Task 受注日の初期値は_サーバーがUTCでも日本時間の今日()
    {
        await new TestScenario(Db).SeedMastersAsync();
        _screen.Services.AddSingleton<TimeProvider>(new FixedClock(new DateTimeOffset(2026, 11, 1, 16, 0, 0, TimeSpan.Zero))); // 日本時間 11/2 1:00
        var page = Open<NewSalesOrder>(Roles.Sales);
        WaitForOptions(page);

        Assert.Equal("2026-11-02", page.Find("#ordered-on").GetAttribute("value"));
    }

    // URL を直接開いても、入口と同じ表で拒む(ボタンを隠すのは使い勝手のため)
    [Fact]
    public async Task 経理が登録の画面を開くと_権限が無い理由が出て_入力欄は出ない()
    {
        await new TestScenario(Db).SeedMastersAsync();
        var page = Open<NewSalesOrder>(Roles.Accounting);

        page.WaitForAssertion(() => Assert.Equal("403", page.Find("[role=alert]").GetAttribute("data-status")), Wait);
        Assert.Empty(page.FindAll("form"));
    }

    [Theory]
    [InlineData(Roles.Sales, true)]
    [InlineData(Roles.Admin, true)]
    [InlineData(Roles.Accounting, false)]
    public async Task 一覧は新しい順で状態が日本語で出て_登録への入口は営業と管理者だけ(string role, bool canRegister)
    {
        var (older, newer) = await SeedTwoOrdersAsync();
        var page = Open<SalesOrders>(role);

        page.WaitForAssertion(() => Assert.Equal(2, page.FindAll("tbody tr").Count), Wait);
        var rows = page.FindAll("tbody tr");
        Assert.Contains($"orders/{newer.Id}", rows[0].InnerHtml);
        Assert.Contains($"orders/{older.Id}", rows[1].InnerHtml);
        Assert.Contains("受付", rows[0].TextContent);
        Assert.Contains("承認済", rows[1].TextContent);
        Assert.Equal(["33", "105"], rows.Select(r => r.QuerySelector(".amount")!.TextContent)); // 税抜合計(33.33円 × 1 → 33円、105円 × 1)
        Assert.Equal(canRegister, page.FindAll("a.new-order").Count == 1);
    }

    [Fact]
    public async Task 営業は受付の受注を承認でき_承認のボタンが消える()
    {
        var order = await SeedOrderAsync(1m);
        var page = OpenDetail(order.Id, Roles.Sales);
        page.WaitForAssertion(() => Assert.Contains("受付", page.Find(".status").TextContent), Wait);

        page.Find("button.approve").Click();

        page.WaitForAssertion(() => Assert.Contains("承認済", page.Find(".status").TextContent), Wait);
        Assert.Contains("承認しました", page.Find("[role=status]").TextContent);
        Assert.Empty(page.FindAll("button.approve"));
        Assert.Equal("Approved", (await Orders(Roles.Sales).GetAsync(order.Id)).Status);
    }

    // 承認待ち(税抜合計100万円以上)を承認できるのは管理者だけ。取り消しは営業もできる(業務ルール集「承認」)
    [Theory]
    [InlineData(Roles.Sales, false)]
    [InlineData(Roles.Admin, true)]
    public async Task 承認待ちの受注の承認のボタンは管理者にだけ出る(string role, bool canApprove)
    {
        var order = await SeedOrderAsync(10_000m); // 105円 × 10,000 = 1,050,000円
        var page = OpenDetail(order.Id, role);
        page.WaitForAssertion(() => Assert.Contains("承認待ち", page.Find(".status").TextContent), Wait);

        Assert.Equal(canApprove, page.FindAll("button.approve").Count == 1);
        Assert.Single(page.FindAll("button.cancel"));
    }

    [Fact]
    public async Task 経理には承認と取消のボタンが出ず_明細は見える()
    {
        var order = await SeedOrderAsync(1m);
        var page = OpenDetail(order.Id, Roles.Accounting);
        page.WaitForAssertion(() => Assert.Contains("P001", page.Find("table").TextContent), Wait);

        Assert.Empty(page.FindAll("button.approve"));
        Assert.Empty(page.FindAll("button.cancel"));
    }

    [Fact]
    public async Task 営業は受注を取り消せ_取り消した受注にはボタンが出ない()
    {
        var order = await SeedOrderAsync(1m);
        var page = OpenDetail(order.Id, Roles.Sales);
        page.WaitForAssertion(() => Assert.Single(page.FindAll("button.cancel")), Wait);

        page.Find("button.cancel").Click();

        page.WaitForAssertion(() => Assert.Contains("取消", page.Find(".status").TextContent), Wait);
        Assert.Empty(page.FindAll("button.approve"));
        Assert.Empty(page.FindAll("button.cancel"));
    }

    // ボタンを出した後に、ほかの人が状態を変えていたら、押しても理由付きで止まる(409)
    [Fact]
    public async Task 開いている間にほかの人が取り消した受注を承認すると_理由が出る()
    {
        var order = await SeedOrderAsync(1m);
        var page = OpenDetail(order.Id, Roles.Sales);
        page.WaitForAssertion(() => Assert.Single(page.FindAll("button.approve")), Wait);
        await Orders(Roles.Sales).CancelAsync(order.Id);

        page.Find("button.approve").Click();

        page.WaitForAssertion(() => Assert.Equal("409", page.Find("[role=alert]").GetAttribute("data-status")), Wait);
        Assert.Contains("取消", page.Find(".status").TextContent); // 読み直した状態を出す
    }

    [Fact]
    public async Task 無い受注を開くと_見つからない理由が出る()
    {
        await new TestScenario(Db).SeedMastersAsync();
        var page = OpenDetail(999_999_999, Roles.Sales);

        page.WaitForAssertion(() => Assert.Equal("404", page.Find("[role=alert]").GetAttribute("data-status")), Wait);
    }

    // 状態を足して表示名を書き忘れると、英語の名前(Received など)がそのまま画面に出る
    [Fact]
    public void すべての状態に表示名がある()
    {
        Assert.Equal(Enum.GetNames<SalesOrderStatus>().Order(), OrderStatusText.Labels.Keys.Order());
    }

    public void Dispose() => _screen.Dispose();

    private NavigationManager Navigation => _screen.Services.GetRequiredService<NavigationManager>();

    // 画面を開く。ユースケースは、その利用者で、このテストのトランザクションを使う
    private IRenderedComponent<TPage> Open<TPage>(params string[] roles) where TPage : IComponent
    {
        Register(roles);
        return _screen.Render<TPage>();
    }

    private IRenderedComponent<SalesOrderDetail> OpenDetail(long id, params string[] roles)
    {
        Register(roles);
        return _screen.Render<SalesOrderDetail>(p => p.Add(d => d.Id, id));
    }

    private void Register(string[] roles)
    {
        var user = TestUser.With(roles);
        _screen.Services.AddSingleton<ICurrentUser>(user);
        _screen.Services.TryAddSingleton(TimeProvider.System); // 時計を決めたテストは、先に登録しておく
        _screen.Services.AddSingleton(Orders(roles));
        _screen.Services.AddSingleton(new MasterUseCases(Sessions(user), user));
    }

    private SalesOrderUseCases Orders(params string[] roles) =>
        new(Sessions(TestUser.With(roles)), TestUser.With(roles), TimeProvider.System, ApprovalThreshold.Default);

    // 得意先 C001 に、標準税率の商品 P001(105円)を quantity 個
    private async Task<SalesOrder> SeedOrderAsync(decimal quantity)
    {
        var scenario = new TestScenario(Db);
        var masters = await scenario.SeedMastersAsync();
        var order = scenario.AddOrder(masters.HeadOffice, Day, (masters.StandardProduct, quantity, TaxRate.Of(10m)));
        await Db.SaveChangesAsync();
        return order;
    }

    private async Task<(SalesOrder Older, SalesOrder Newer)> SeedTwoOrdersAsync()
    {
        var scenario = new TestScenario(Db);
        var masters = await scenario.SeedMastersAsync();
        var older = scenario.AddOrder(masters.HeadOffice, Day, (masters.StandardProduct, 1m, TaxRate.Of(10m)));
        older.Approve();
        var newer = scenario.AddOrder(masters.Branch, Day, (masters.ReducedProduct, 1m, TaxRate.Of(8m)));
        await Db.SaveChangesAsync();
        return (older, newer);
    }

    // 受注のユースケースだけ、DB の文脈を作るのを止めておける形で開く
    private (IRenderedComponent<NewSalesOrder> Page, GatedSessions Sessions) OpenNewOrderWithGate()
    {
        var user = TestUser.With(Roles.Sales);
        var gated = new GatedSessions(Sessions(user));
        _screen.Services.AddSingleton<ICurrentUser>(user);
        _screen.Services.TryAddSingleton(TimeProvider.System);
        _screen.Services.AddSingleton(new SalesOrderUseCases(gated, user, TimeProvider.System, ApprovalThreshold.Default));
        _screen.Services.AddSingleton(new MasterUseCases(Sessions(user), user));
        return (_screen.Render<NewSalesOrder>(), gated);
    }

    /// <summary>次の1回の DbContext の作成を、門を開けるまで止める(問い合わせの途中に利用者が操作した場面を、決まった順で作る)。</summary>
    private sealed class GatedSessions(IDbContextFactory<SalesCore.Infrastructure.Persistence.SalesCoreDbContext> inner)
        : IDbContextFactory<SalesCore.Infrastructure.Persistence.SalesCoreDbContext>
    {
        private TaskCompletionSource? _gate;

        public TaskCompletionSource Close() => _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public SalesCore.Infrastructure.Persistence.SalesCoreDbContext CreateDbContext() => inner.CreateDbContext();

        public async Task<SalesCore.Infrastructure.Persistence.SalesCoreDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _gate, null) is { } gate) await gate.Task;
            return await inner.CreateDbContextAsync(cancellationToken);
        }
    }

    // 本社 C001 の P001 に、2030-04-01 から無期限で 90円(標準単価は 105円)
    private async Task SeedCustomerPriceAsync()
    {
        await new TestScenario(Db).SeedMastersAsync();
        var admin = TestUser.With(Roles.Admin);
        await new MasterUseCases(Sessions(admin), admin)
            .RegisterCustomerPriceAsync(new RegisterCustomerPrice("C001", "P001", 90m, new DateOnly(2030, 4, 1), null));
    }

    // 選択肢が読み込まれてから操作する(最初の読み込みが終わってから)
    private static void WaitForOptions(IRenderedComponent<NewSalesOrder> page) =>
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll("#product-0 option[value=P001]")), Wait);

    // 入力欄と選択肢の両方に使う。入力のたびに描き直されるので、要素は毎回探し直し、値が画面に入ったのを見てから次へ進む(MasterPageTests と同じ)
    // 商品を選ぶと、単価をユースケースに問い合わせて入れる(非同期)。入るまで待ってから次の操作をする(待たずに送ると、空の単価で止まる)
    private static void SelectProduct(IRenderedComponent<NewSalesOrder> page, int index, string productCode)
    {
        Type(page, $"#product-{index}", productCode);
        page.WaitForAssertion(() => Assert.False(string.IsNullOrEmpty(page.Find($"#unit-price-{index}").GetAttribute("value"))), Wait);
    }

    private static void Type<TPage>(IRenderedComponent<TPage> page, string selector, string value) where TPage : IComponent
    {
        page.Find(selector).Change(value);
        page.WaitForAssertion(() => Assert.Equal(value, page.Find(selector).GetAttribute("value") ?? ""), Wait);
    }
}
