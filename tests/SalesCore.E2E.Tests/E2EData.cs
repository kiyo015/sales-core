using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SalesCore.Application;
using SalesCore.Domain;

namespace SalesCore.E2E.Tests;

/// <summary>画面にログインする利用者。パスワードは実行ごとに作り、どこにも書き出さない。</summary>
public sealed record E2EUser(string UserName, string Password);

/// <summary>
/// 端から端までのテストで使うマスタと利用者。段階1の API のテスト(InvoiceApiTests)と同じ形:
/// 本社(月末締め)・支店(請求先は本社)、ボルト(105円・10%)とお茶(33.33円・8%)、倉庫1件。
/// 倉庫にはボルトとお茶を 100 ずつ入れる(出荷の指示は在庫を引き当てる。2026-12-09)。棚卸日は 2000-01-01 で、どの出荷日もこの後になる。
/// <para>
/// 端から端まで用のDBは実行の始めに作り直すが(<see cref="WebAppFixture"/>)、1回の実行の中ではテストが書いたデータが残るので、
/// コードと利用者名はテストごとに変える(前のテストのデータと混ざらない)。
/// </para>
/// </summary>
public sealed record E2EData(string HeadOffice, string Branch, string Bolt, string Tea, string Warehouse, E2EUser Sales, E2EUser Accounting, E2EUser Purchasing, E2EUser Admin)
{
    public static async Task<E2EData> SeedAsync(WebAppFixture fixture)
    {
        await fixture.SetClockAsync(null); // 前のテストが動かした時計を、戻し忘れても引き継がない(どの順で動いても、本当の今日から始める)
        var run = DateTime.UtcNow.ToString("MMddHHmmssfff"); // 13文字。コードは20文字まで
        var data = new E2EData($"H{run}", $"B{run}", $"P{run}A", $"P{run}B", $"W{run}",
            new E2EUser($"sales-{run}", NewPassword()), new E2EUser($"accounting-{run}", NewPassword()), new E2EUser($"purchasing-{run}", NewPassword()), new E2EUser($"admin-{run}", NewPassword()));

        await using (var db = fixture.CreateContext())
        {
            // 税区分と税率(標準10%・軽減8%)はマイグレーションで入っている(本人の決定 2026-11-02)
            var standard = await db.TaxCategories.SingleAsync(t => t.Code == "STD");
            var reduced = await db.TaxCategories.SingleAsync(t => t.Code == "RED");
            var headOffice = new Customer(data.HeadOffice, "E2E 本社", 31);
            var bolt = new Product(data.Bolt, "E2E ボルト", "箱", standard, 105m);
            var tea = new Product(data.Tea, "E2E お茶", "本", reduced, 33.33m);
            var warehouse = new Warehouse(data.Warehouse, "E2E 倉庫");
            var stocktake = Stocktake.Start(warehouse, new DateOnly(2000, 1, 1), [], inProgress: null);
            stocktake.Count(bolt, 100m);
            stocktake.Count(tea, 100m);
            var stocked = stocktake.Confirm([]);
            db.AddRange(new Customer(data.Branch, "E2E 大阪支店", 31, billingCustomer: headOffice), bolt, tea, warehouse, stocktake);
            db.AddRange(stocked.Created);
            db.AddRange(stocked.Movements);
            await db.SaveChangesAsync();
        }

        // 利用者は画面と同じ登録(AddSalesCoreIdentity)で作る。役割は画面が起動の時に用意している
        await using var provider = IdentityServices(fixture);
        await using var scope = provider.CreateAsyncScope();
        var account = scope.ServiceProvider.GetRequiredService<AccountUseCases>();
        await account.EnsureRolesAsync();
        await account.EnsureUserAsync(data.Sales.UserName, "E2E 営業", data.Sales.Password, [Roles.Sales]);
        await account.EnsureUserAsync(data.Accounting.UserName, "E2E 経理", data.Accounting.Password, [Roles.Accounting]);
        await account.EnsureUserAsync(data.Purchasing.UserName, "E2E 購買", data.Purchasing.Password, [Roles.Purchasing]);
        await account.EnsureUserAsync(data.Admin.UserName, "E2E 管理者", data.Admin.Password, [Roles.Admin]);
        return data;
    }

    /// <summary>画面と同じ登録の利用者と役割(UserManager・AccountUseCases)。テストが利用者を作り、役割を外し、無効にするのに使う。</summary>
    public static ServiceProvider IdentityServices(WebAppFixture fixture)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSalesCore(fixture.ConnectionString);
        services.AddSalesCoreIdentity("/account/login");
        return services.BuildServiceProvider();
    }

    public E2EUser UserOf(string role) => role switch
    {
        Roles.Sales => Sales,
        Roles.Accounting => Accounting,
        Roles.Purchasing => Purchasing,
        Roles.Admin => Admin,
        _ => throw new ArgumentOutOfRangeException(nameof(role), role, "役割が無い。"),
    };

    // 12文字以上(業務ルール集「8. 利用者とログイン」)。乱数で作る
    private static string NewPassword() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(18));
}
