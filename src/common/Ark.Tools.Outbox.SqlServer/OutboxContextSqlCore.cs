using Dapper;

using MoreLinq;

using System.Data;

namespace Ark.Tools.Outbox.SqlServer;


internal abstract class OutboxContextSqlCore
{
    private readonly IOutboxContextSqlConfig _config;
    private readonly Statements _statements;

    private static readonly HeaderSerializer _headerSerializer = new();

    // 2 parameters per row keeps a full chunk under the SQL Server 2100-parameter limit.
    private const int _maxRowsPerInsert = 1000;
    // The VALUES list of a full chunk is the same for every send, so build it once.
    private static readonly string _fullChunkValues = _values(_maxRowsPerInsert);

    private static string _values(int messageCount)
    {
        return string.Join(", ", Enumerable.Range(0, messageCount).Select(static i => string.Create(CultureInfo.InvariantCulture, $"(@h{i}, @b{i}, {i})")));
    }

    private protected OutboxContextSqlCore(IOutboxContextSqlConfig config)
    {
        _config = config;
        _statements = new Statements(config);
    }

    private protected abstract IDbTransaction _transaction { get; }
    private protected abstract IDbConnection _connection { get; }

    sealed class Statements
    {
        internal Statements(IOutboxContextSqlConfig config)
        {
            var schema = config.SchemaName ?? "dbo";
            var table = config.TableName;
            var full = $"[{schema}].[{table}]";
            // A multi-row VALUES alone does not fix IDENTITY order; INSERT ... SELECT ... ORDER BY does.
            Insert = (int messageCount) => $@"
                INSERT INTO {full}
                (
                      [Headers]
                    , [Body]
                )
                SELECT [Headers], [Body]
                FROM (VALUES {(messageCount == _maxRowsPerInsert ? _fullChunkValues : _values(messageCount))})
                    AS v([Headers], [Body], [Ord])
                ORDER BY [Ord]
                ";

            string peekLock(int messageCount, string hints)
            {
                return $@"
                ;WITH batch AS (
                    SELECT TOP ({messageCount}) *
                    FROM {full}
                    ORDER BY Id ASC)
                DELETE FROM batch
                WITH ({hints})
                OUTPUT
                      DELETED.[Headers]
                    , DELETED.[Body]
                    , DELETED.[Id]
                ";
            }

            PeekLock = (int messageCount) => $@"
                -- otel-query-label: outbox.peek-lock
                SAVE TRANSACTION ark_outbox_peek;{peekLock(messageCount, "READPAST, ROWLOCK, READCOMMITTEDLOCK")}";

            // READPAST skips the rows of another processor or of an open transaction, so it can break the order. This
            // statement gives the rows back and reads again as the only processor, without READPAST. The lock lasts as long
            // as the transaction. -1 means that another processor has it: the outbox then looks empty.
            PeekLockInOrder = (int messageCount) => $@"
                -- otel-query-label: outbox.peek-lock
                ROLLBACK TRANSACTION ark_outbox_peek;
                DECLARE @resource nvarchar(255) = N'ark-tools-outbox:' + CONVERT(nvarchar(11), OBJECT_ID(@table)), @result int;
                EXEC @result = sys.sp_getapplock
                      @Resource = @resource
                    , @LockMode = 'Exclusive'
                    , @LockOwner = 'Transaction'
                    , @LockTimeout = 0;
                IF @result IS NULL OR @result < -1
                BEGIN
                    DECLARE @message nvarchar(200) = CONCAT(N'The outbox processor lock failed with code ', @result, N'.');
                    THROW 50000, @message, 1;
                END
                IF @result = -1
                    RETURN;{peekLock(messageCount, "ROWLOCK, READCOMMITTEDLOCK")}";
            Table = full;

            Count = $@"
                SELECT COUNT(*) as [Count] 
                FROM {full}
                ";

            Clear = $@"
                DELETE FROM {full}
                ";

            CreateTable = $@"
                IF NOT EXISTS (SELECT 1 FROM sys.schemas WHERE name = '{schema}')
                BEGIN
                    EXEC('CREATE SCHEMA {schema}')
                END

                IF NOT EXISTS (SELECT 1 FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_SCHEMA = '{schema}' AND TABLE_NAME = '{table}')
                    CREATE TABLE {full} (
                        [Id] [bigint] IDENTITY(1,1) NOT NULL,
                        [Headers] [nvarchar](MAX) NOT NULL,
                        [Body] [varbinary](MAX) NOT NULL,
                        CONSTRAINT [PK_{table}] PRIMARY KEY CLUSTERED 
                        (
                            [Id] ASC
                        )
                    )
  
                ";

        }

        public Func<int, string> Insert { get; }
        public Func<int, string> PeekLock { get; }
        public Func<int, string> PeekLockInOrder { get; }
        public string Table { get; }
        public string Count { get; }
        public string Clear { get; }
        public string CreateTable { get; }
    }

    public async Task SendAsync(IEnumerable<OutboxMessage> messages, CancellationToken ctk = default)
    {
        // One statement per chunk.
        foreach (var b in messages.Batch(_maxRowsPerInsert))
        {
            var parameters = new DynamicParameters();
            for (var i = 0; i < b.Length; i++)
            {
                parameters.Add(string.Create(CultureInfo.InvariantCulture, $"h{i}"), _headerSerializer.SerializeToString(b[i].Headers), DbType.String, size: -1);
                parameters.Add(string.Create(CultureInfo.InvariantCulture, $"b{i}"), b[i].Body, DbType.Binary, size: -1);
            }

            var cmd = new CommandDefinition(_statements.Insert(b.Length), parameters, transaction: _transaction, cancellationToken: ctk);

            _ = await _connection.ExecuteAsync(cmd).ConfigureAwait(false);
        }
    }

    public async Task<IEnumerable<OutboxMessage>> PeekLockMessagesAsync(int messageCount = 10, CancellationToken ctk = default)
    {
        var messages = await _peekLockAsync(_statements.PeekLock(messageCount), null, ctk).ConfigureAwait(false);
        return messages.Exists(static message => message._hasOrderingKey)
            ? await _peekLockAsync(_statements.PeekLockInOrder(messageCount), new { table = _statements.Table }, ctk).ConfigureAwait(false)
            : messages;
    }

    private async Task<List<OutboxMessage>> _peekLockAsync(string statement, object? parameters, CancellationToken ctk)
    {
        var cmd = new CommandDefinition(statement, parameters, transaction: _transaction, cancellationToken: ctk);

        var res = await _connection.QueryAsync<(string Headers, byte[] Body, long Id)>(cmd).ConfigureAwait(false);

        // OUTPUT row order is not guaranteed: sort on the client to keep insertion order
        return res.OrderBy(static x => x.Id).Select(static x => new OutboxMessage
        {
            Body = x.Body,
            Headers = _headerSerializer.DeserializeFromString(x.Headers)
        }).ToList();
    }

    public async Task<int> CountAsync(CancellationToken ctk = default)
    {
        var cmd = new CommandDefinition(_statements.Count, transaction: _transaction, cancellationToken: ctk);

        return await _connection.QuerySingleAsync<int>(cmd).ConfigureAwait(false);
    }

    public async Task ClearAsync(CancellationToken ctk = default)
    {
        var cmd = new CommandDefinition(_statements.Clear, transaction: _transaction, cancellationToken: ctk);

        await _connection.ExecuteAsync(cmd).ConfigureAwait(false);
    }

    public async Task EnsureTableAreCreated(CancellationToken ctk = default)
    {
        var cmd = new CommandDefinition(_statements.CreateTable, transaction: _transaction, cancellationToken: ctk);

        await _connection.ExecuteAsync(cmd).ConfigureAwait(false);
    }

}