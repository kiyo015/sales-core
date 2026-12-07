using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using SalesCore.Application;
using SalesCore.Infrastructure.Persistence.Identity;
using Xunit.Abstractions;
using static SalesCore.E2E.Tests.E2EScreens;

namespace SalesCore.E2E.Tests;

/// <summary>
/// 段階3で足した操作の、画面での権限の実効性(Day61 の完了条件)。役割それぞれで(購買は 2026-12-04 に足した)ログインし、操作ごとに
/// (1) 画面に操作の口(ボタン・入力の欄)が出たか(URL を直接開く) (2) 出ていれば押して、DB が変わったか を、役割の表と比べる。
/// 口が出たかだけでは、隠し方と入口の検査の両方を誤った時に操作が通るかが分からない(2026-12-01 本人の決定)。
/// <para>
/// 期待は業務ルール集「役割」の表から、ここに書き写す(製品の <see cref="Permissions"/> から作ると、表の誤りを見逃す)。
/// 用意と結果の確かめは、テストの中でユースケースを管理者として呼ぶ(画面は通さない)。
/// 月次締めは全部の請求先に効くので押さない(締めた結果は SalesToClosingE2ETests)。一覧のリンクは PermissionE2ETests。
/// </para>
/// </summary>
[Collection(WebCollection.Name)]
public sealed class Stage3PermissionE2ETests(WebAppFixture app, ITestOutputHelper output)
{
    private static readonly DateOnly Day = new(2026, 10, 20);

    /// <summary>役割ごとにできること(業務ルール集「役割」の表の行)。</summary>
    private sealed record Expected(bool ManageQuotation, bool HandleReceipt, bool CloseMonth, bool HandleCustomerPrice);

    private static readonly Dictionary<string, Expected> ByRole = new()
    {
        [Roles.Sales] = new(ManageQuotation: true, HandleReceipt: false, CloseMonth: false, HandleCustomerPrice: false),
        [Roles.Accounting] = new(ManageQuotation: false, HandleReceipt: true, CloseMonth: true, HandleCustomerPrice: false),
        [Roles.Purchasing] = new(ManageQuotation: false, HandleReceipt: false, CloseMonth: false, HandleCustomerPrice: false), // 2026-12-04
        [Roles.Admin] = new(ManageQuotation: true, HandleReceipt: true, CloseMonth: true, HandleCustomerPrice: true),
    };

    /// <summary>
    /// 1つの操作。<paramref name="Url"/> を開き、<paramref name="Control"/> が出れば <paramref name="Press"/> を行い、<paramref name="Done"/> か誤りが出るまで待つ。
    /// <paramref name="Ready"/> は、役割に関係なく読み込みの終わりに出るもの(無ければ <paramref name="Control"/> か誤りを待つ)。
    /// </summary>
    private sealed record Operation(string Name, bool Allowed, string Url, string Control, string? Ready = null, Func<IPage, Task>? Press = null, string? Done = null, Func<Task<bool>>? Changed = null);

    [Theory]
    [InlineData(Roles.Sales)]
    [InlineData(Roles.Accounting)]
    [InlineData(Roles.Purchasing)]
    [InlineData(Roles.Admin)]
    public async Task 段階3の操作は_役割の表のとおりに画面に出て_押せば結果が変わり_できない役割では変わらない(string role)
    {
        var data = await E2EData.SeedAsync(app);
        await using var provider = await AdminServicesAsync(data);
        await using var scope = provider.CreateAsyncScope();
        var quotations = scope.ServiceProvider.GetRequiredService<QuotationUseCases>();
        var receipts = scope.ServiceProvider.GetRequiredService<ReceiptUseCases>();
        var masters = scope.ServiceProvider.GetRequiredService<MasterUseCases>();

        // 前提: 操作の日付(2026-10-20・21)は本当の今日より前で、その月はまだ締めていない(締めたら入金・単価の操作が理由で止まる)。
        // ほかのテストが締めるのは 2025年12月まで(CLAUDE.md の端から端までの日付の住み分け)。崩れたら、ここで理由を示して落ちる
        Assert.True(TimeProvider.System.Today() > Day.AddDays(1), $"本当の今日が {Day.AddDays(1)} より後であることを前提にしている。");
        var closed = await scope.ServiceProvider.GetRequiredService<MonthlyClosingUseCases>().ListAsync();
        Assert.False(closed.Any(c => c.Year * 12 + c.Month >= Day.Year * 12 + Day.Month),
            $"{Day.Year}年{Day.Month}月以後を締めていないことを前提にしている(締めた月: {string.Join("・", closed.Select(c => $"{c.Year}/{c.Month}"))})。");
        var operations = await OperationsAsync(ByRole[role], data, quotations, receipts, masters);

        await using var context = await app.Browser.NewContextAsync(new() { BaseURL = app.BaseUrl });
        var page = await context.NewPageAsync();
        var failures = new RequestFailures();
        failures.Watch(page);
        var mismatches = new List<string>();
        try
        {
            await LogInAsync(page, data.UserOf(role));
            foreach (var operation in operations)
            {
                await page.GotoAsync(operation.Url);
                await page.Locator($"{operation.Ready ?? operation.Control}, .operation-error").First.WaitForAsync();
                var offered = await AppearsAsync(page.Locator(operation.Control));
                var changed = false;
                if (offered && operation.Press is not null)
                {
                    await operation.Press(page);
                    await page.Locator($"{operation.Done}, .operation-error").First.WaitForAsync();
                }
                if (operation.Changed is not null) changed = await operation.Changed();

                output.WriteLine($"{role} × {operation.Name}: 画面に出た={offered}、結果が変わった={changed}(期待 {operation.Allowed})");
                if (offered != operation.Allowed) mismatches.Add($"{role} × {operation.Name}: 画面に出た={offered}、期待 {operation.Allowed}" + (operation.Allowed ? "(口が読み込みの終わり(Ready)より後に出る形に変わった可能性もある。AppearsAsync のコメント)" : ""));
                if (operation.Changed is not null && changed != operation.Allowed) mismatches.Add($"{role} × {operation.Name}: 結果が変わった={changed}、期待 {operation.Allowed}");
            }

            // 参照は全員。URL を直接開くと、どの役割でも同じものが出る(締めていない月は、どの役割でも 404)
            foreach (var (url, ready, error) in ViewUrls(data, operations))
            {
                await page.GotoAsync(url);
                await page.Locator($"{ready}, .operation-error").First.WaitForAsync();
                var status = await page.Locator(".operation-error").CountAsync() > 0 ? await page.Locator(".operation-error").GetAttributeAsync("data-status") : null;
                if (status != error) mismatches.Add($"{role} × {url} の参照: {status ?? "開けた"}、期待 {error ?? "開ける"}");
            }

            Assert.Empty(mismatches);
            Assert.Equal(10, operations.Count);
            failures.AssertNone();
        }
        catch
        {
            await SaveScreenshotsAsync($"stage3-permission-{role}", page);
            throw;
        }
        finally
        {
            output.WriteLine(app.WebLog);
        }
    }

    // 段階3の操作。操作ごとに別の見積・入金・単価を使う(前の操作の結果に頼らない)
    private static async Task<IReadOnlyList<Operation>> OperationsAsync(Expected expected, E2EData data, QuotationUseCases quotations, ReceiptUseCases receipts, MasterUseCases masters)
    {
        var toChange = await QuotationAsync();
        var toSubmit = await QuotationAsync();
        var toLose = await QuotationAsync();
        var toOrder = await QuotationAsync();
        await quotations.SubmitAsync(toOrder.Id);
        var toCancel = await receipts.RegisterAsync(new RegisterReceipt(data.HeadOffice, Day, 1000m));
        var toInvalidate = (await masters.RegisterCustomerPriceAsync(new RegisterCustomerPrice(data.HeadOffice, data.Tea, 30m, Day, null))).Registered;
        var line = toChange.Lines[0].Id;

        return
        [
            new("見積の登録", expected.ManageQuotation, "/quotations/new", "#valid-until",
                Press: async page =>
                {
                    await SelectAsync(page, "#customer", data.Branch);
                    await page.FillAsync("#quoted-on", "2026-10-20");
                    await page.FillAsync("#valid-until", "2099-12-31");
                    await SelectAsync(page, "#product-0", data.Bolt);
                    await Assertions.Expect(page.Locator("#unit-price-0")).Not.ToHaveValueAsync("");
                    await page.FillAsync("#quantity-0", "7");
                    await page.GetByRole(AriaRole.Button, new() { Name = "登録" }).ClickAsync();
                },
                Done: "dd.status",
                Changed: async () => (await quotations.ListAsync()).Any(q => q.CustomerCode == data.Branch && q.Amount == 735m)),
            new("見積の明細を直す", expected.ManageQuotation, $"/quotations/{toChange.Id}", $"button.change-line-{line}", Ready: "dd.status",
                Press: async page =>
                {
                    await page.FillAsync($"#quantity-{line}", "3");
                    await page.ClickAsync($"button.change-line-{line}");
                },
                Done: "p[role=status]",
                Changed: async () => (await quotations.GetAsync(toChange.Id)).Lines[0].Quantity == 3m),
            new("見積の提出", expected.ManageQuotation, $"/quotations/{toSubmit.Id}", "button.submit", Ready: "dd.status",
                Press: page => page.ClickAsync("button.submit"), Done: "p[role=status]",
                Changed: async () => (await quotations.GetAsync(toSubmit.Id)).Status == "Submitted"),
            new("見積の失注", expected.ManageQuotation, $"/quotations/{toLose.Id}", "button.lost", Ready: "dd.status",
                Press: page => page.ClickAsync("button.lost"), Done: "p[role=status]",
                Changed: async () => (await quotations.GetAsync(toLose.Id)).Status == "Lost"),
            new("見積の受注化", expected.ManageQuotation, $"/quotations/{toOrder.Id}", "button.order", Ready: "dd.status",
                Press: page => page.ClickAsync("button.order"), Done: "h1:has-text('受注 SO-')",
                Changed: async () => (await quotations.GetAsync(toOrder.Id)).Status == "Ordered"),
            new("入金の登録", expected.HandleReceipt, "/receipts/new", "#amount",
                Press: async page =>
                {
                    await SelectAsync(page, "#billing-customer", data.HeadOffice);
                    await page.FillAsync("#received-on", "2026-10-21");
                    await page.FillAsync("#amount", "321");
                    await page.GetByRole(AriaRole.Button, new() { Name = "登録" }).ClickAsync();
                },
                Done: "dd.unallocated",
                Changed: async () => (await receipts.ListAsync()).Any(r => r.BillingCustomerCode == data.HeadOffice && r.Amount == 321m)),
            new("入金の取消", expected.HandleReceipt, $"/receipts/{toCancel.Id}", "button.cancel", Ready: "dd.unallocated",
                Press: async page =>
                {
                    await page.ClickAsync("button.cancel");
                    await page.ClickAsync("button.confirm-cancel");
                },
                Done: "a.reverses",
                Changed: async () => (await receipts.GetAsync(toCancel.Id)).IsCancelled),
            new("月次締め", expected.CloseMonth, "/monthly-closings", "button.close-month", Ready: "table.monthly-closings"),
            new("得意先別単価の登録", expected.HandleCustomerPrice, "/masters/customer-prices", "#unit-price", Ready: $"tbody tr:has-text('{data.HeadOffice}')",
                Press: async page =>
                {
                    await SelectAsync(page, "#price-customer", data.HeadOffice);
                    await SelectAsync(page, "#price-product", data.Bolt);
                    await page.FillAsync("#unit-price", "99");
                    await page.FillAsync("#valid-from", "2026-10-21");
                    await page.GetByRole(AriaRole.Button, new() { Name = "登録" }).ClickAsync();
                },
                Done: "p[role=status]",
                Changed: async () => (await masters.ListCustomerPricesAsync()).Any(p => p.CustomerCode == data.HeadOffice && p.ProductCode == data.Bolt && p.UnitPrice == 99m)),
            new("得意先別単価の無効化", expected.HandleCustomerPrice, "/masters/customer-prices", $"{PriceRow(data)} button.invalidate", Ready: PriceRow(data),
                Press: async page =>
                {
                    await page.ClickAsync($"{PriceRow(data)} button.invalidate");
                    await page.ClickAsync($"{PriceRow(data)} button.confirm-invalidate");
                },
                Done: "p[role=status]",
                Changed: async () => !(await masters.ListCustomerPricesAsync()).Single(p => p.Id == toInvalidate.Id).IsActive),
        ];

        // 支店の見積(ボルト1箱)。期限切れにならないよう、有効期限は遠い日にする
        Task<QuotationView> QuotationAsync() =>
            quotations.CreateAsync(new CreateQuotation(data.Branch, Day, new DateOnly(2099, 12, 31), [new CreateQuotationLine(data.Bolt, 1m)]));
    }

    // 操作の口が出たか。読み込みの終わり(Ready)を待った後に、待たずに数える。
    // 画面は読み込み(OnInitializedAsync)の途中で描き直さないので、Ready と口は同じ描画で出る(月次締めの欄は一覧の表と同じ描画)。
    // 口が Ready より後に出る形に変わると、口が出るはずの役割(どの操作も管理者はできる)で「出ない」になって落ちる。
    // そのため、待たずに数えても隠し忘れを見逃さない(2026-12-01 までは1秒待っていた。PR #34 の AIレビュー3回目の Minor 1)
    // この確かめは、管理者(と経理)の行も一緒に流した時だけ効く。--filter で営業だけ流すと、口が後から出る形に変わっても気付かない(PR #35 の AIレビュー7回目の Minor 1)
    private static async Task<bool> AppearsAsync(ILocator control) => await control.CountAsync() > 0;

    private static string PriceRow(E2EData data) => $"tbody tr:has-text('{data.HeadOffice}'):has-text('{data.Tea}')";

    private static IEnumerable<(string Url, string Ready, string? Error)> ViewUrls(E2EData data, IReadOnlyList<Operation> operations) =>
    [
        ("/quotations", $"tbody tr:has-text('{data.Branch}')", null),
        ("/receipts", $"table.receipts tr:has-text('{data.HeadOffice}')", null),
        .. operations.Where(o => o.Url.StartsWith("/quotations/", StringComparison.Ordinal) && !o.Url.EndsWith("/new", StringComparison.Ordinal)).Select(o => (o.Url, "dd.status", (string?)null)),
        .. operations.Where(o => o.Url.StartsWith("/receipts/", StringComparison.Ordinal) && !o.Url.EndsWith("/new", StringComparison.Ordinal)).Select(o => (o.Url, "dd.unallocated", (string?)null)),
        ("/monthly-closings", "table.monthly-closings", null),
        ("/monthly-closings/2026/10", "table.balances", "404"), // ほかのテストが締めるのは 2025年12月まで
        ($"/receivable-balances/{data.HeadOffice}", "table.history", null),
        ("/masters/customer-prices", PriceRow(data), null),
    ];

    // テストの中で管理者としてユースケースを呼ぶ(画面と同じ登録で、利用者だけを差し替える)。
    // 作成者・更新者は、このテストの管理者の利用者の Id(業務ルール集「8.」。2026-12-02 まで "e2e-setup" だった)
    private async Task<ServiceProvider> AdminServicesAsync(E2EData data)
    {
        string adminId;
        await using (var identity = E2EData.IdentityServices(app))
        await using (var identityScope = identity.CreateAsyncScope())
        {
            var admin = await identityScope.ServiceProvider.GetRequiredService<UserManager<SalesCoreUser>>().FindByNameAsync(data.Admin.UserName);
            adminId = admin?.Id ?? throw new InvalidOperationException("管理者の利用者がいない。");
        }

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSalesCore(app.ConnectionString);
        services.AddSingleton<ICurrentUser>(new SetupAdmin(adminId));
        return services.BuildServiceProvider();
    }

    private sealed class SetupAdmin(string id) : ICurrentUser
    {
        public string? UserId => id;

        public bool IsAuthenticated => true;

        public bool IsInRole(string role) => role == Roles.Admin;
    }
}
