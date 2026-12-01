namespace SalesCore.Architecture.Tests;

/// <summary>
/// 利用者と役割を作る処理(権限の検査が無い)を呼べるのは、画面の起動時の処理(Program)だけ(2026-12-01 本人の決定)。
/// internal にしても、起動時に呼ぶ画面のアセンブリに見せれば画面の部品からも呼べるので、呼ぶ場所をコンパイル済みのコードで確かめる。
/// </summary>
public class UserCreationTests
{
    [Theory]
    [InlineData("EnsureUserAsync")]
    [InlineData("EnsureRolesAsync")]
    public void 利用者と役割を作る処理を呼ぶのは_画面の起動時の処理だけ(string method)
    {
        var member = $"SalesCore.Application.AccountUseCases.{method}";

        Assert.Equal(["Program"], AssemblyMetadata.CallersOf("SalesCore.Web", member));
        Assert.Empty(AssemblyMetadata.CallersOf("SalesCore.Api", member)); // API は利用者を作らない
        Assert.Empty(AssemblyMetadata.CallersOf("SalesCore.Application", member)); // 別のユースケースを通して呼ばせない
    }

    // 調べる仕組みそのものが働いていることの確認(画面の部品と、Program の外の型からの呼び出しが見える)
    [Fact]
    public void 調べ方の確認_画面の部品からの呼び出しは見える()
    {
        Assert.Equal(["SalesCore.Web.Components.Pages.Account.Login"],
            AssemblyMetadata.CallersOf("SalesCore.Web", "SalesCore.Application.AccountUseCases.SignInAsync"));
        Assert.Equal(["Program"], AssemblyMetadata.CallersOf("SalesCore.Api", "SalesCore.Application.AccountUseCases.SignInAsync"));
        Assert.Equal(["SalesCore.Application.AccountUseCases"], AssemblyMetadata.CallersOf("SalesCore.Application", "SalesCore.Application.AccountUseCases.CreateUserAsync"));
    }
}
