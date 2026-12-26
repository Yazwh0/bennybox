using Dapper;
using BitMagic.BennyBox.Core.Models;
using BitMagic.BennyBox.Core.Services;
using Microsoft.Data.Sqlite;

namespace BitMagic.BennyBox.Data.Sqlite;

public class SqliteEpgRepository : IEpgRepository
{
    private const int BatchSize = 500;

    private readonly SqliteConnectionFactory _connectionFactory;

    public SqliteEpgRepository(SqliteConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory;
    }

    // The outer method stays async because it interleaves with a genuinely-async IAsyncEnumerable
    // (streamed over HTTP), but every individual SQLite operation - which Microsoft.Data.Sqlite runs
    // fully synchronously regardless of the "Async" name - is pushed onto a background thread.
    public async Task ReplaceProgrammesAsync(Guid profileId, IAsyncEnumerable<EpgProgramme> programmes, CancellationToken cancellationToken = default)
    {
        using var connection = await Task.Run(() => _connectionFactory.CreateConnection(), cancellationToken);

        await Task.Run(() =>
        {
            using var deleteTransaction = connection.BeginTransaction();
            connection.Execute("DELETE FROM EpgProgramme WHERE ProfileId = @profileId", new { profileId }, deleteTransaction);
            deleteTransaction.Commit();
        }, cancellationToken);

        var batch = new List<EpgProgramme>(BatchSize);
        await foreach (var programme in programmes.WithCancellation(cancellationToken))
        {
            batch.Add(programme);
            if (batch.Count >= BatchSize)
            {
                var batchToInsert = batch;
                batch = new List<EpgProgramme>(BatchSize);
                await Task.Run(() => InsertBatch(connection, batchToInsert), cancellationToken);
            }
        }

        if (batch.Count > 0)
        {
            await Task.Run(() => InsertBatch(connection, batch), cancellationToken);
        }
    }

    private static void InsertBatch(SqliteConnection connection, List<EpgProgramme> batch)
    {
        using var transaction = connection.BeginTransaction();
        connection.Execute(
            """
            INSERT INTO EpgProgramme (Id, ProfileId, ChannelTvgId, Title, Description, IconUrl, StartUtc, EndUtc)
            VALUES (@Id, @ProfileId, @ChannelTvgId, @Title, @Description, @IconUrl, @StartUtc, @EndUtc)
            """, batch, transaction);
        transaction.Commit();
    }

    public Task<IReadOnlyDictionary<string, EpgNowNext>> GetNowNextAsync(Guid profileId, DateTime nowUtc, CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            using var connection = _connectionFactory.CreateConnection();
            var rows = connection.Query<EpgProgramme>(
                """
                SELECT Id, ProfileId, ChannelTvgId, Title, Description, IconUrl, StartUtc, EndUtc FROM (
                    SELECT *, ROW_NUMBER() OVER (PARTITION BY ChannelTvgId ORDER BY StartUtc) AS Rn
                    FROM EpgProgramme
                    WHERE ProfileId = @profileId AND EndUtc > @nowUtc
                )
                WHERE Rn <= 2
                """, new { profileId, nowUtc });

            var result = new Dictionary<string, EpgNowNext>();
            foreach (var group in rows.GroupBy(r => r.ChannelTvgId))
            {
                var ordered = group.OrderBy(p => p.StartUtc).ToList();
                var now = ordered.FirstOrDefault(p => p.StartUtc <= nowUtc && p.EndUtc > nowUtc);
                var next = ordered.FirstOrDefault(p => p.StartUtc > nowUtc);
                result[group.Key] = new EpgNowNext(now, next);
            }

            return (IReadOnlyDictionary<string, EpgNowNext>)result;
        }, cancellationToken);

    public Task<IReadOnlyList<EpgProgramme>> GetProgrammesInRangeAsync(Guid profileId, DateTime startUtc, DateTime endUtc, CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            using var connection = _connectionFactory.CreateConnection();
            var rows = connection.Query<EpgProgramme>(
                "SELECT * FROM EpgProgramme WHERE ProfileId = @profileId AND StartUtc < @endUtc AND EndUtc > @startUtc",
                new { profileId, startUtc, endUtc });
            return (IReadOnlyList<EpgProgramme>)rows.ToList();
        }, cancellationToken);

    // "+ProfileId" stops SQLite using IX_EpgProgramme_ProfileId, which it otherwise prefers (no
    // ANALYZE stats) and which walks every programme in the profile - for one category on a large
    // provider that's ~370ms against ~0ms through IX_EpgProgramme_Channel (ChannelTvgId, StartUtc).
    public Task<IReadOnlyList<EpgProgramme>> GetProgrammesForChannelsInRangeAsync(Guid profileId, IReadOnlyCollection<string> channelTvgIds, DateTime startUtc, DateTime endUtc, CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            var result = new List<EpgProgramme>();
            if (channelTvgIds.Count == 0)
            {
                return (IReadOnlyList<EpgProgramme>)result;
            }

            using var connection = _connectionFactory.CreateConnection();
            foreach (var chunk in channelTvgIds.Distinct().Chunk(BatchSize))
            {
                cancellationToken.ThrowIfCancellationRequested();
                result.AddRange(connection.Query<EpgProgramme>(
                    "SELECT * FROM EpgProgramme WHERE +ProfileId = @profileId AND ChannelTvgId IN @ids AND StartUtc < @endUtc AND EndUtc > @startUtc",
                    new { profileId, ids = chunk, startUtc, endUtc }));
            }

            return (IReadOnlyList<EpgProgramme>)result;
        }, cancellationToken);

    public Task<IReadOnlyList<EpgProgramme>> GetChannelProgrammesAsync(Guid profileId, string channelTvgId, DateTime startUtc, DateTime endUtc, CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            using var connection = _connectionFactory.CreateConnection();
            var rows = connection.Query<EpgProgramme>(
                "SELECT * FROM EpgProgramme WHERE ProfileId = @profileId AND ChannelTvgId = @channelTvgId AND StartUtc < @endUtc AND EndUtc > @startUtc ORDER BY StartUtc",
                new { profileId, channelTvgId, startUtc, endUtc });
            return (IReadOnlyList<EpgProgramme>)rows.ToList();
        }, cancellationToken);

    public Task<DateTime?> GetLatestProgrammeEndAsync(Guid profileId, CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            using var connection = _connectionFactory.CreateConnection();
            return connection.ExecuteScalar<DateTime?>("SELECT MAX(EndUtc) FROM EpgProgramme WHERE ProfileId = @profileId", new { profileId });
        }, cancellationToken);
}
