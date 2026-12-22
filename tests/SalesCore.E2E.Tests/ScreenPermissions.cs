using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using SalesCore.Application;
using SalesCore.Infrastructure.Persistence.Identity;
using Xunit.Abstractions;

namespace SalesCore.E2E.Tests;

/// <summary>
/// 画面の1つの操作。<paramref name="Url"/> を開き、<paramref name="Control"/> が出れば <paramref name="Press"/> を行い、<paramref name="Done"/> か誤りが出るまで待つ。
/// <paramref name="Ready"/> は、役割に関係なく読み込みの終わりに出るもの(無ければ <paramref name="Control"/> か誤りを待つ)。
/// </summary>
internal sealed record ScreenOperation(string Name, bool Allowed, string Url, string Control, string? Ready = null, Func<IPage, Task>? Press = null, string? Done = null, Func<Task<bool>>? Changed = null);

/// <summary>画面での権限の実効性のテスト(段階3 <see cref="Stage3PermissionE2ETests"/>・段階4 <see cref="Stage4PermissionE2ETests"/>)で同じところ。</summary>
internal static class ScreenPermissions
{
    /// <summary>操作ごとに、口(ボタン・入力の欄)が出たか、出ていれば押して DB が変わったか、を期待と比べ、食い違いを返す。</summary>
    public static async Task<List<string>> CheckOperationsAsync(IPage page, string role, IReadOnlyList<ScreenOperation> operations, ITestOutputHelper output)
    {
        var mismatches = new List<string>();
        foreach (var operation in operations)
        {
            await page.GotoAsync(operation.Url);
            await page.Locator($"{operation.Ready ?? operation.Control}, .operation-error").First.WaitForAsync();
            var offered = await AppearsAsync(page.Locator(operation.Control));
            var changed = false;
            string? refused = null;
            if (offered && operation.Press is not null)
            {
                try
                {
                    await operation.Press(page);
                    await page.Locator($"{operation.Done}, .operation-error").First.WaitForAsync();
                }
                catch (Exception e) when (e is PlaywrightException or TimeoutException)
                {
                    // 1つの操作が途中で止まっても、残りの操作を確かめる(どこが壊れたかを1回で読めるように)
                    mismatches.Add($"{role} × {operation.Name}: 途中で止まった: {e.Message.Split('\n')[0]}");
                }
                refused = await page.Locator(".operation-error").CountAsync() > 0 ? await page.Locator(".operation-error").First.InnerTextAsync() : null;
            }
            if (operation.Changed is not null) changed = await operation.Changed();

            output.WriteLine($"{role} × {operation.Name}: 画面に出た={offered}、結果が変わった={(operation.Changed is null ? "押さない" : changed)}(期待 {operation.Allowed}){(refused is null ? "" : $"、画面の理由: {refused}")}");
            if (offered != operation.Allowed) mismatches.Add($"{role} × {operation.Name}: 画面に出た={offered}、期待 {operation.Allowed}" + (operation.Allowed ? "(口が読み込みの終わり(Ready)より後に出る形に変わった可能性もある。AppearsAsync のコメント)" : ""));
            if (operation.Changed is not null && changed != operation.Allowed) mismatches.Add($"{role} × {operation.Name}: 結果が変わった={changed}、期待 {operation.Allowed}{(refused is null ? "" : $"(画面の理由: {refused})")}");
        }
        return mismatches;
    }

    /// <summary>参照は全員。URL を直接開くと、どの役割でも同じものが出る(<paramref name="views"/> の Error は、どの役割でも出る誤りの状態コード)。</summary>
    public static async Task<List<string>> CheckViewsAsync(IPage page, string role, IEnumerable<(string Url, string Ready, string? Error)> views)
    {
        var mismatches = new List<string>();
        foreach (var (url, ready, error) in views)
        {
            await page.GotoAsync(url);
            await page.Locator($"{ready}, .operation-error").First.WaitForAsync();
            var status = await page.Locator(".operation-error").CountAsync() > 0 ? await page.Locator(".operation-error").GetAttributeAsync("data-status") : null;
            if (status != error) mismatches.Add($"{role} × {url} の参照: {status ?? "開けた"}、期待 {error ?? "開ける"}");
        }
        return mismatches;
    }

    // 操作の口が出たか。読み込みの終わり(Ready)を待った後に、待たずに数える。
    // 画面は読み込み(OnInitializedAsync)の途中で描き直さないので、Ready と口は同じ描画で出る(月次締めの欄は一覧の表と同じ描画)。
    // 口が Ready より後に出る形に変わると、口が出るはずの役割(どの操作も管理者はできる)で「出ない」になって落ちる。
    // そのため、待たずに数えても隠し忘れを見逃さない(2026-12-01 までは1秒待っていた。PR #34 の AIレビュー3回目の Minor 1)
    // この確かめは、管理者(と経理)の行も一緒に流した時だけ効く。--filter で営業だけ流すと、口が後から出る形に変わっても気付かない(PR #35 の AIレビュー7回目の Minor 1)
    private static async Task<bool> AppearsAsync(ILocator control) => await control.CountAsync() > 0;

    /// <summary>
    /// 前提: 操作の日付は本当の今日より前で、その月はまだ締めていない(締めたら操作が理由で止まる)。
    /// ほかのテストが締めるのは 2026年3月まで(<see cref="SalesToClosingE2ETests"/>)。崩れたら、ここで理由を示して落ちる。
    /// </summary>
    public static async Task AssertOpenAsync(IServiceProvider services, DateOnly day)
    {
        Assert.True(TimeProvider.System.Today() > day.AddDays(1), $"本当の今日が {day.AddDays(1)} より後であることを前提にしている。");
        var closed = await services.GetRequiredService<MonthlyClosingUseCases>().ListAsync();
        Assert.False(closed.Any(c => c.Year * 12 + c.Month >= day.Year * 12 + day.Month),
            $"{day.Year}年{day.Month}月以後を締めていないことを前提にしている(締めた月: {string.Join("・", closed.Select(c => $"{c.Year}/{c.Month}"))})。");
    }

    /// <summary>
    /// テストの中で管理者としてユースケースを呼ぶ(画面と同じ登録で、利用者だけを差し替える)。用意と、結果の確かめに使う。
    /// 作成者・更新者は、このテストの管理者の利用者の Id(業務ルール集「8.」。2026-12-02 まで "e2e-setup" だった)。
    /// </summary>
    public static async Task<ServiceProvider> AdminServicesAsync(WebAppFixture app, E2EData data)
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
