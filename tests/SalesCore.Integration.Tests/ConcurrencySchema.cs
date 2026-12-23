using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace SalesCore.Integration.Tests;

/// <summary>
/// データを確定するテスト(別々の接続を重ねるもの)のための、使い捨てのスキーマ。テスト用 DB の中に同じ表をマイグレーションから作り、終わったら捨てる。
/// 接続の search_path で先に見るので、製品の SQL とトリガーはそのままこのスキーマの表を使い、共有の表(public)には何も残らない。
/// </summary>
public sealed class ConcurrencySchema : IAsyncLifetime
{
    private const string Schema = "closing_concurrency";
    private readonly DatabaseFixture _database = new();

    /// <summary>接続の名前(application_name)で、どちらがロックを待っているかを見分ける。</summary>
    public string ConnectionString(string name) =>
        new NpgsqlConnectionStringBuilder(_database.ConnectionString) { SearchPath = $"{Schema},public", ApplicationName = name }.ConnectionString;

    public async Task InitializeAsync()
    {
        await ExecuteAsync($"DROP SCHEMA IF EXISTS {Schema} CASCADE; CREATE SCHEMA {Schema}"); // 前の実行が途中で止まって残っていれば捨てる
        await using var db = _database.CreateContext();
        await ExecuteAsync(db.GetService<IMigrator>().GenerateScript());
    }

    /// <summary>
    /// マイグレーションが入れる税区分・税率のほかを空にする。このスキーマの名前を付けて消すので、共有の表には触らない
    /// (表がこのスキーマに無ければ、空にするところで落ちる)。
    /// </summary>
    public Task ClearAsync() => ExecuteAsync($"""
        DO $$ BEGIN
            EXECUTE (SELECT 'TRUNCATE ' || string_agg(format('%I.%I', schemaname, tablename), ', ') FROM pg_tables
                     WHERE schemaname = '{Schema}' AND tablename NOT IN ('tax_categories', 'tax_rates', '__EFMigrationsHistory'));
        END $$
        """);

    public Task DisposeAsync() => ExecuteAsync($"DROP SCHEMA {Schema} CASCADE");

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(ConnectionString("schema"));
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
