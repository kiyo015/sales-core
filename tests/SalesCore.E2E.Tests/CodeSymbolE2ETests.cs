using Microsoft.Playwright;
using SalesCore.Domain;
using Xunit.Abstractions;
using static Microsoft.Playwright.Assertions;
using static SalesCore.E2E.Tests.E2EScreens;

namespace SalesCore.E2E.Tests;

/// <summary>
/// 記号を含むコードの画面を、本物のサーバーと本物のブラウザで開く(PR #41 の AIレビューからの持ち越し。2026-12-22)。コードは URL のパスに入り、
/// / # ? % はそのままだと別の URL になる。画面のテスト(bUnit)は、リンクの文字列までしか見えない。
/// 「%2F」の3文字を含むコードは「/」と読み違えて開けない(画面も API も同じ。2026-12-22 本人の決定)。
/// </summary>
[Collection(WebCollection.Name)]
public sealed class CodeSymbolE2ETests(WebAppFixture app, ITestOutputHelper output)
{
    [Fact]
    public async Task 記号を含むコードの_入出庫の履歴と残高の推移を開ける()
    {
        var data = await E2EData.SeedAsync(app);
        var code = $"/ #?%+&{data.Warehouse[1..]}"; // 20文字
        await using (var db = app.CreateContext())
        {
            var warehouse = new Warehouse(code, "記号の倉庫");
            var product = new Product(code, "記号の商品", "箱", db.TaxCategories.Single(t => t.Code == "STD"), 1m);
            var stocktake = Stocktake.Start(warehouse, new DateOnly(2000, 1, 1), [], inProgress: null);
            stocktake.Count(product, 5m);
            var stocked = stocktake.Confirm([]);
            db.AddRange(warehouse, product, stocktake, new Customer(code, "記号の得意先", 31), new Supplier(code, "記号の仕入先", 31));
            db.AddRange(stocked.Created);
            db.AddRange(stocked.Movements);
            await db.SaveChangesAsync();
        }

        await using var context = await app.Browser.NewContextAsync(new() { BaseURL = app.BaseUrl });
        var page = await context.NewPageAsync();
        var failures = new RequestFailures();
        failures.Watch(page);
        try
        {
            await LogInAsync(page, data.Sales);

            // 在庫の一覧の行のリンクから
            await page.GotoAsync("/inventory/stocks");
            await page.Locator("tbody tr", new() { HasText = "記号の商品" }).Locator("a").ClickAsync();
            await ExpectHistoryAsync();

            // URL を直接開く(読み直した時も同じ)
            await page.ReloadAsync();
            await ExpectHistoryAsync();
            await page.GotoAsync($"/receivable-balances/{Uri.EscapeDataString(code)}");
            await Expect(page.Locator("h1")).ToHaveTextAsync($"{code} 記号の得意先 の売掛金の残高");
            await page.GotoAsync($"/payable-balances/{Uri.EscapeDataString(code)}");
            await Expect(page.Locator("h1")).ToHaveTextAsync($"{code} 記号の仕入先 の買掛金の残高");

            failures.AssertNone();
        }
        catch
        {
            await SaveScreenshotsAsync("code-symbol", page);
            throw;
        }
        finally
        {
            output.WriteLine(app.WebLog);
        }

        async Task ExpectHistoryAsync()
        {
            await Expect(page.Locator("h1")).ToHaveTextAsync($"入出庫の履歴（{code}・{code}）");
            await Expect(page.Locator("tbody tr")).ToHaveCountAsync(1); // 棚卸の5箱
            await Expect(page.Locator(".operation-error")).ToHaveCountAsync(0);
        }
    }
}
