using System.Globalization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

[assembly: HostingStartup(typeof(SalesCore.E2E.Tests.ClockStartup))]

namespace SalesCore.E2E.Tests
{
    /// <summary>
    /// 画面のプロセスの中で動く(テストのプロセスではない)。ASP.NET Core の hosting startup で、画面の起動の前に時計(TimeProvider)を登録し、
    /// 時計を動かす入口(<see cref="Path"/>)を足す。製品の登録(AddSalesCore)は「既にあれば足さない」ので、こちらが使われる。
    /// 入口は、このアセンブリを環境変数で読み込ませた時だけある(製品のコードと発行した成果物には無い。2026-11-30 本人の決定)。
    /// </summary>
    public sealed class ClockStartup : IHostingStartup
    {
        public const string Path = "/e2e/clock";

        public void Configure(IWebHostBuilder builder) => builder.ConfigureServices(services =>
        {
            var clock = new MovableClock();
            services.AddSingleton<TimeProvider>(clock);
            services.AddSingleton<IStartupFilter>(new ClockEndpoint(clock));
        });

        private sealed class MovableClock : TimeProvider
        {
            private DateTimeOffset? _now;
            private readonly object _lock = new();

            public void Set(DateTimeOffset? now)
            {
                lock (_lock) _now = now;
            }

            public override DateTimeOffset GetUtcNow()
            {
                lock (_lock) return _now ?? base.GetUtcNow();
            }
        }

        private sealed class ClockEndpoint(MovableClock clock) : IStartupFilter
        {
            public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
            {
                app.Map(Path, branch => branch.Run(async context =>
                {
                    var body = await new StreamReader(context.Request.Body).ReadToEndAsync();
                    clock.Set(body == "" ? null : DateTimeOffset.Parse(body, CultureInfo.InvariantCulture).ToUniversalTime());
                }));
                next(app);
            };
        }
    }
}

/// <summary>
/// DOTNET_STARTUP_HOOKS で、画面のプロセスがこのアセンブリを読み込む入口(名前と形は .NET が決めている。名前空間に入れない)。
/// 読み込むだけでよい(読み込んであれば、hosting startup が名前で見つける)。
/// </summary>
internal static class StartupHook
{
    public static void Initialize()
    {
    }
}
