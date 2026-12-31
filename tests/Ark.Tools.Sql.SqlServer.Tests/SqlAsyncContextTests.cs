// Copyright (C) 2024 Ark Energy S.r.l. All rights reserved.
// Licensed under the MIT License. See LICENSE file for license information.
using Ark.Tools.Compliance;

using AwesomeAssertions;

using Dapper;

using Microsoft.Data.SqlClient;

using System.Data;
using System.Data.Common;

[assembly: DoNotParallelize]

namespace Ark.Tools.Sql.SqlServer.Tests;

/// <summary>
/// The transaction of an async SQL context.
/// </summary>
[TestClass]
public sealed class SqlAsyncContextTests
{
    // Local test container of docker-compose.yml.
    [Secret]
    private const string _connectionString = "Server=localhost,1433;Database=tempdb;User Id=sa;Password=IntegrationTestsDbPassword85!;TrustServerCertificate=true";

    public TestContext TestContext { get; set; } = null!;

    private CancellationToken _ctk => TestContext.CancellationToken;

    [TestInitialize]
    public async Task CreateTable()
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.ExecuteAsync(new CommandDefinition("DROP TABLE IF EXISTS dbo.ContextTest; CREATE TABLE dbo.ContextTest (Id INT PRIMARY KEY);", cancellationToken: _ctk)).ConfigureAwait(false);
    }

    [TestMethod]
    public async Task Transaction_ended_by_the_server_refuses_the_next_command()
    {
        await using var ctx = await new TestFactory().CreateAsync(_ctk).ConfigureAwait(false);
        await ctx.ExecuteAsync("INSERT dbo.ContextTest VALUES (1);", _ctk).ConfigureAwait(false);
        await ctx.Invoking(c => c.ExecuteAsync("SET XACT_ABORT ON; THROW 500001, 'ends the transaction', 1;", _ctk)).Should().ThrowAsync<SqlException>().ConfigureAwait(false);

        await ctx.Invoking(c => c.ExecuteAsync("INSERT dbo.ContextTest VALUES (2);", _ctk)).Should().ThrowAsync<InvalidOperationException>().ConfigureAwait(false);
        (await _countCommittedAsync().ConfigureAwait(false)).Should().Be(0);
    }

    [TestMethod]
    public async Task Error_that_keeps_the_transaction_open_does_not_end_the_context()
    {
        await using var ctx = await new TestFactory().CreateAsync(_ctk).ConfigureAwait(false);
        await ctx.Invoking(c => c.ExecuteAsync("THROW 500000, 'keeps the transaction', 1;", _ctk)).Should().ThrowAsync<SqlException>().ConfigureAwait(false);

        await ctx.ExecuteAsync("INSERT dbo.ContextTest VALUES (1);", _ctk).ConfigureAwait(false);
        await ctx.CommitAsync(_ctk).ConfigureAwait(false);

        (await _countCommittedAsync().ConfigureAwait(false)).Should().Be(1);
    }

    private async Task<int> _countCommittedAsync()
    {
        using var connection = new SqlConnection(_connectionString);
        return await connection.ExecuteScalarAsync<int>(new CommandDefinition("SELECT COUNT(*) FROM dbo.ContextTest WITH (READPAST);", cancellationToken: _ctk)).ConfigureAwait(false);
    }

    private sealed class Tag;

    private sealed record Config : ISqlContextConfig
    {
        public string ConnectionString => _connectionString;
        public IsolationLevel? IsolationLevel => null;
    }

    private sealed class TestSqlContext(DbTransaction transaction) : AbstractSqlAsyncContext<Tag>(transaction)
    {
        public async Task ExecuteAsync(string sql, CancellationToken ctk)
        {
            await Connection.ExecuteAsync(new CommandDefinition(sql, transaction: Transaction, cancellationToken: ctk)).ConfigureAwait(false);
        }
    }

    private sealed class TestFactory() : AbstractSqlAsyncContextFactory<TestSqlContext, Tag>(new SqlConnectionManager(), new Config())
    {
        protected override TestSqlContext CreateContext(DbTransaction transaction)
        {
            return new TestSqlContext(transaction);
        }
    }
}
