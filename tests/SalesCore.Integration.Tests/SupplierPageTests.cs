using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using SalesCore.Application;
using SalesCore.Web.Components.Pages.Masters;

namespace SalesCore.Integration.Tests;

/// <summary>
/// 仕入先と仕入単価の画面(bUnit)。一覧は全員、登録と無効化は管理者だけ(業務ルール集「役割」2026-12-03・12-04 本人の決定)。
/// 完了条件(Day65): 管理者が画面で仕入先と仕入単価を登録でき、ほかの3つの役割では登録の口が出ない(操作が拒まれることは PermissionTests)。
/// ユースケースは本物で、DB はテストのトランザクションを使う。日付は 2030 年。
/// </summary>
public class SupplierPageTests(DatabaseFixture fixture) : DatabaseTest(fixture), IDisposable
{
    private readonly BunitContext _screen = new();
    private bool _servicesAdded;

    [Fact]
    public async Task 管理者が支払条件を選んで仕入先を登録すると_一覧に出る()
    {
        await SeedAsync();
        var page = Open<Suppliers>(Roles.Admin);
        page.WaitForAssertion(() => Assert.Single(page.FindAll("tbody tr")), Wait); // 一覧を読み終えてから送る(重なると同じ接続で落ちる)

        Type(page, "#supplier-code", "S010");
        Type(page, "#supplier-name", "資材商社");
        Type(page, "#closing-day", "20");
        Type(page, "#payment-months", "2");
        Type(page, "#payment-day", "10");
        SubmitForm(page);

        page.WaitForAssertion(() => Assert.Contains("仕入先 S010 を登録しました。", page.Find("[role=status]").TextContent), Wait);
        Assert.Equal("S010 資材商社 20日 翌々月10日 有効", Rows(page, 5)[1]); // コードの順。1行目は用意した S001
        Assert.Empty(page.FindAll("[role=alert]"));
    }

    [Fact]
    public async Task 当月払いで支払日が締め日以前なら_理由が出て登録しない()
    {
        await SeedAsync();
        var page = Open<Suppliers>(Roles.Admin);
        page.WaitForAssertion(() => Assert.Single(page.FindAll("tbody tr")), Wait); // 一覧を読み終えてから送る(重なると同じ接続で落ちる)

        Type(page, "#supplier-code", "S010");
        Type(page, "#supplier-name", "資材商社");
        Type(page, "#closing-day", "20");
        Type(page, "#payment-months", "0");
        Type(page, "#payment-day", "20");
        SubmitForm(page);

        page.WaitForAssertion(() => Assert.Contains("当月の支払日は、締め日より後の日にする", page.Find("[role=alert]").TextContent), Wait);
        Assert.Equal("S001", Assert.Single(await Masters(Roles.Admin).ListSuppliersAsync()).Code); // 用意した仕入先だけ
    }

    [Fact]
    public async Task 管理者が仕入単価を改定すると_前の単価に末日が入り_両方が一覧に出る()
    {
        await SeedAsync();
        await Masters(Roles.Admin).RegisterSupplierPriceAsync(new RegisterSupplierPrice("S001", "P001", 70m, new DateOnly(2030, 4, 1), null));
        var page = Open<SupplierPrices>(Roles.Admin);
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll("#price-product option[value=P001]")), Wait);

        Type(page, "#price-supplier", "S001");
        Type(page, "#price-product", "P001");
        Type(page, "#unit-cost", "65");
        Type(page, "#valid-from", "2030-10-01");
        SubmitForm(page);

        page.WaitForAssertion(() => Assert.Contains("仕入単価を登録しました", page.Find("[role=status]").TextContent), Wait);
        Assert.Contains("2030-04-01 からの単価の末日を 2030-09-30 にしました", page.Find("[role=status]").TextContent);
        Assert.Equal(["S001 P001 70 2030-04-01 2030-09-30 有効", "S001 P001 65 2030-10-01 無期限 有効"], Rows(page, 6));
    }

    [Fact]
    public async Task 期間が重なると_理由が出る()
    {
        await SeedAsync();
        await Masters(Roles.Admin).RegisterSupplierPriceAsync(new RegisterSupplierPrice("S001", "P001", 70m, new DateOnly(2030, 4, 1), new DateOnly(2030, 9, 30)));
        var page = Open<SupplierPrices>(Roles.Admin);
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll("#price-product option[value=P001]")), Wait);

        Type(page, "#price-supplier", "S001");
        Type(page, "#price-product", "P001");
        Type(page, "#unit-cost", "65");
        Type(page, "#valid-from", "2030-09-30");
        SubmitForm(page);

        page.WaitForAssertion(() => Assert.Contains("2030-04-01〜2030-09-30 の単価と期間が重なる", page.Find("[role=alert]").TextContent), Wait);
        Assert.Single(page.FindAll("tbody tr"));
    }

    [Fact]
    public async Task 管理者が仕入単価を無効にすると_一覧で無効になり_発注は明細で単価を入れると出る()
    {
        await SeedAsync();
        await Masters(Roles.Admin).RegisterSupplierPriceAsync(new RegisterSupplierPrice("S001", "P001", 700m, new DateOnly(2030, 4, 1), null));
        var page = Open<SupplierPrices>(Roles.Admin);
        // 画面は単価 → 仕入先 → 商品の順に読む。最後の商品まで読み終えてから DB を使う(得意先別単価の 2026-11-25 の CI と同じ)
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll("#price-product option[value=P001]")), Wait);

        Press(page, "button.invalidate");
        Assert.True((await Masters(Roles.Admin).ListSupplierPricesAsync()).Single().IsActive); // 1回目は確かめるだけ
        Press(page, "button.confirm-invalidate");

        page.WaitForAssertion(() => Assert.Equal("無効", page.FindAll("tbody tr td")[5].TextContent), Wait);
        Assert.Empty(page.FindAll("button.invalidate, button.confirm-invalidate"));
        Assert.Contains("2030-04-01〜無期限 の発注は、明細で単価を入れます", page.Find("[role=status]").TextContent);
        Assert.False((await Masters(Roles.Admin).ListSupplierPricesAsync()).Single().IsActive);
    }

    // 隠すのは使い勝手のため。管理者でない役割がユースケースを呼んでも入口で拒むことは PermissionTests が確かめる
    [Theory]
    [InlineData(Roles.Sales)]
    [InlineData(Roles.Accounting)]
    [InlineData(Roles.Purchasing)]
    public async Task 管理者でなければ_一覧は見えて_登録の欄と無効のボタンは出ない(string role)
    {
        await SeedAsync();
        await Masters(Roles.Admin).RegisterSupplierPriceAsync(new RegisterSupplierPrice("S001", "P001", 70m, new DateOnly(2030, 4, 1), null));

        var suppliers = Open<Suppliers>(role);
        suppliers.WaitForAssertion(() => Assert.Single(suppliers.FindAll("tbody tr")), Wait);
        var prices = Open<SupplierPrices>(role);
        prices.WaitForAssertion(() => Assert.Single(prices.FindAll("tbody tr")), Wait);

        Assert.Empty(suppliers.FindAll("form"));
        Assert.Empty(prices.FindAll("form"));
        Assert.Empty(prices.FindAll("button.invalidate"));
    }

    public void Dispose() => _screen.Dispose();

    private async Task SeedAsync()
    {
        await new TestScenario(Db).SeedMastersAsync();
        await Masters(Roles.Admin).RegisterSupplierAsync(new RegisterSupplier("S001", "部品メーカー", 31));
    }

    // 利用者とユースケースは最初に開く時だけ置く(描いた後は bUnit が足させない)。1つのテストで2つの画面を同じ利用者で開ける
    private IRenderedComponent<TPage> Open<TPage>(params string[] roles) where TPage : IComponent
    {
        if (!_servicesAdded)
        {
            _screen.Services.AddSingleton<ICurrentUser>(TestUser.With(roles));
            _screen.Services.AddSingleton(Masters(roles));
            _servicesAdded = true;
        }
        return _screen.Render<TPage>();
    }

    private static string[] Rows<TPage>(IRenderedComponent<TPage> page, int columns) where TPage : IComponent =>
        [.. page.FindAll("tbody tr").Select(r => string.Join(" ", r.QuerySelectorAll("td").Take(columns).Select(c => c.TextContent.Trim())))];

    private MasterUseCases Masters(params string[] roles) => new(Sessions(TestUser.With(roles)), TestUser.With(roles));
}
