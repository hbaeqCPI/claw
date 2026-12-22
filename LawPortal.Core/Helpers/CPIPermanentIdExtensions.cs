using System;
using System.Collections.Generic;
using System.Data;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace LawPortal.Core.Helpers
{
    /// <summary>
    /// Names of the never-reuse ID counters in tblIdCounter (see dbupdates.sql).
    /// </summary>
    public static class IdCounters
    {
        public const string PatCPIPermanentID = "PatCPIPermanentID";
        public const string TmkCPIPermanentID = "TmkCPIPermanentID";
        public const string PatCDueId = "PatCDueId";
        public const string TmkCDueId = "TmkCDueId";
        public const string PatCExpId = "PatCExpId";
        public const string PatCExpDeleteId = "PatCExpDeleteId";

        // Counter -> the table and column it numbers. Only these names reach the SQL.
        internal static readonly Dictionary<string, (string Table, string Column)> Targets = new()
        {
            [PatCPIPermanentID] = ("tblPatCountryDue", "CPIPermanentID"),
            [TmkCPIPermanentID] = ("tblTmkCountryDue", "CPIPermanentID"),
            [PatCDueId] = ("tblPatCountryDue", "CDueId"),
            [TmkCDueId] = ("tblTmkCountryDue", "CDueId"),
            [PatCExpId] = ("tblPatCountryExp", "CExpId"),
            [PatCExpDeleteId] = ("tblPatCountryExpDelete", "CExpId"),
        };
    }

    /// <summary>
    /// Hands out IDs for new Country Law rows: the row IDs (CDueId, CExpId) and the
    /// CPI Permanent ID of actions. Clients match law actions across releases by
    /// these numbers, so a number must never be handed out twice: "MAX + 1" would
    /// re-issue the number of a row that was deleted after being published.
    ///
    /// The last number issued per counter is kept in tblIdCounter (see dbupdates.sql).
    /// Each reservation also stays above every ID already in the table, so rows added
    /// another way (imports, scripts) can never be collided with. Runs on the
    /// context's connection, so it joins an ambient TransactionScope or the current
    /// EF transaction.
    /// </summary>
    public static class CPIPermanentIdExtensions
    {
        /// <summary>
        /// Reserves <paramref name="count"/> consecutive CPI Permanent IDs for
        /// <paramref name="side"/> ("Pat" or "Tmk") and returns the first one.
        /// </summary>
        public static Task<int> ReserveCPIPermanentIdsAsync(this DatabaseFacade database, string side, int count = 1) =>
            database.ReserveIdsAsync(side switch
            {
                "Pat" => IdCounters.PatCPIPermanentID,
                "Tmk" => IdCounters.TmkCPIPermanentID,
                _ => throw new ArgumentException("Side must be \"Pat\" or \"Tmk\".", nameof(side))
            }, count);

        /// <summary>
        /// Reserves <paramref name="count"/> consecutive IDs from the counter
        /// <paramref name="counter"/> (one of <see cref="IdCounters"/>) and returns the first one.
        /// </summary>
        public static async Task<int> ReserveIdsAsync(this DatabaseFacade database, string counter, int count = 1)
        {
            if (count < 1) throw new ArgumentOutOfRangeException(nameof(count));
            if (!IdCounters.Targets.TryGetValue(counter, out var target))
                throw new ArgumentException($"Unknown ID counter \"{counter}\".", nameof(counter));
            var (table, column) = target;

            // Table and column come from the whitelist above, never from input.
            var sql = $@"
IF OBJECT_ID(N'dbo.tblIdCounter', N'U') IS NULL
BEGIN
    -- dbupdates.sql not applied yet: fall back to the old behaviour.
    SELECT ISNULL(MAX({column}), 0) + @count FROM dbo.{table} WITH (UPDLOCK, HOLDLOCK);
END
ELSE
BEGIN
    IF NOT EXISTS (SELECT 1 FROM dbo.tblIdCounter WITH (UPDLOCK, HOLDLOCK) WHERE Name = @name)
        INSERT dbo.tblIdCounter (Name, LastId) VALUES (@name, 0);

    UPDATE c
       SET c.LastId = x.NewLast
    OUTPUT inserted.LastId
      FROM dbo.tblIdCounter c WITH (UPDLOCK, HOLDLOCK)
     CROSS APPLY (SELECT (SELECT MAX(v) FROM (VALUES (c.LastId),
                         ((SELECT ISNULL(MAX({column}), 0) FROM dbo.{table}))) t(v)) + @count AS NewLast) x
     WHERE c.Name = @name;
END";

            var conn = database.GetDbConnection();
            var opened = false;
            if (conn.State != ConnectionState.Open)
            {
                await conn.OpenAsync();
                opened = true;
            }
            try
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = sql;
                cmd.Transaction = database.CurrentTransaction?.GetDbTransaction();

                var pName = cmd.CreateParameter();
                pName.ParameterName = "@name"; pName.DbType = DbType.String; pName.Value = counter;
                cmd.Parameters.Add(pName);
                var pCount = cmd.CreateParameter();
                pCount.ParameterName = "@count"; pCount.DbType = DbType.Int32; pCount.Value = count;
                cmd.Parameters.Add(pCount);

                var last = Convert.ToInt32(await cmd.ExecuteScalarAsync());
                return last - count + 1;
            }
            finally
            {
                // Inside a TransactionScope keep the connection open: EF reuses it, and
                // re-opening a second one would escalate to a distributed transaction.
                if (opened && System.Transactions.Transaction.Current == null)
                    await conn.CloseAsync();
            }
        }
    }
}
