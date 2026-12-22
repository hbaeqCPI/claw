using System;
using System.Data;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace LawPortal.Core.Helpers
{
    /// <summary>
    /// Hands out CPI Permanent IDs for new Country Law actions (tblPatCountryDue /
    /// tblTmkCountryDue). Clients match law actions across releases by this ID, so a
    /// number must never be handed out twice: "MAX + 1" would re-issue the number of
    /// an action that was deleted after being published.
    ///
    /// The last number issued per side is kept in tblCPIPermanentIDCounter (see
    /// dbupdates.sql). Each reservation also stays above every ID already in the
    /// table, so rows added another way (imports, scripts) can never be collided with.
    /// Runs on the context's connection, so it joins an ambient TransactionScope or
    /// the current EF transaction.
    /// </summary>
    public static class CPIPermanentIdExtensions
    {
        /// <summary>
        /// Reserves <paramref name="count"/> consecutive IDs for <paramref name="side"/>
        /// ("Pat" or "Tmk") and returns the first one.
        /// </summary>
        public static async Task<int> ReserveCPIPermanentIdsAsync(this DatabaseFacade database, string side, int count = 1)
        {
            if (count < 1) throw new ArgumentOutOfRangeException(nameof(count));
            var table = side switch
            {
                "Pat" => "tblPatCountryDue",
                "Tmk" => "tblTmkCountryDue",
                _ => throw new ArgumentException("Side must be \"Pat\" or \"Tmk\".", nameof(side))
            };

            // Table name comes from the whitelist above, never from input.
            var sql = $@"
IF OBJECT_ID(N'dbo.tblCPIPermanentIDCounter', N'U') IS NULL
BEGIN
    -- dbupdates.sql not applied yet: fall back to the old behaviour.
    SELECT ISNULL(MAX(CPIPermanentID), 0) + @count FROM dbo.{table} WITH (UPDLOCK, HOLDLOCK);
END
ELSE
BEGIN
    IF NOT EXISTS (SELECT 1 FROM dbo.tblCPIPermanentIDCounter WITH (UPDLOCK, HOLDLOCK) WHERE Side = @side)
        INSERT dbo.tblCPIPermanentIDCounter (Side, LastId) VALUES (@side, 0);

    UPDATE c
       SET c.LastId = x.NewLast
    OUTPUT inserted.LastId
      FROM dbo.tblCPIPermanentIDCounter c WITH (UPDLOCK, HOLDLOCK)
     CROSS APPLY (SELECT (SELECT MAX(v) FROM (VALUES (c.LastId),
                         ((SELECT ISNULL(MAX(CPIPermanentID), 0) FROM dbo.{table}))) t(v)) + @count AS NewLast) x
     WHERE c.Side = @side;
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

                var pSide = cmd.CreateParameter();
                pSide.ParameterName = "@side"; pSide.DbType = DbType.String; pSide.Value = side;
                cmd.Parameters.Add(pSide);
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
