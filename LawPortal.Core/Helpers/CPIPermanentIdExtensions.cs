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
    /// Names of the Country Law IDs that <see cref="CPIPermanentIdExtensions.ReserveIdsAsync"/> hands out.
    /// </summary>
    public static class IdCounters
    {
        public const string PatCPIPermanentID = "PatCPIPermanentID";
        public const string TmkCPIPermanentID = "TmkCPIPermanentID";
        public const string PatCDueId = "PatCDueId";
        public const string TmkCDueId = "TmkCDueId";
        public const string PatCExpId = "PatCExpId";
        public const string PatCExpDeleteId = "PatCExpDeleteId";

        // ID -> the column, the table it is assigned in, and every existing table that
        // holds numbers already handed out: the quarterly hist_ snapshot (keeps rows
        // deleted since) and the upd tables (what clients were last sent).
        // Only these names reach the SQL.
        internal static readonly Dictionary<string, (string Column, string[] Tables)> Targets = new()
        {
            [PatCPIPermanentID] = ("CPIPermanentID", new[] { "tblPatCountryDue", "hist_tblPatCountryDue", "updPatCountryDue", "upd5PatCountryDue", "upd8PatCountryDue" }),
            [TmkCPIPermanentID] = ("CPIPermanentID", new[] { "tblTmkCountryDue", "hist_tblTmkCountryDue", "updTmkCountryDue", "upd5TmkCountryDue", "upd9TmkCountryDue" }),
            [PatCDueId] = ("CDueId", new[] { "tblPatCountryDue", "hist_tblPatCountryDue", "updPatCountryDue", "upd5PatCountryDue", "upd8PatCountryDue" }),
            [TmkCDueId] = ("CDueId", new[] { "tblTmkCountryDue", "hist_tblTmkCountryDue", "updTmkCountryDue", "upd5TmkCountryDue", "upd9TmkCountryDue" }),
            [PatCExpId] = ("CExpId", new[] { "tblPatCountryExp", "hist_tblPatCountryExp", "updPatCountryExp", "upd5PatCountryExp", "upd8PatCountryExp" }),
            [PatCExpDeleteId] = ("CExpId", new[] { "tblPatCountryExpDelete", "hist_tblPatCountryExpDelete", "updPatCountryExpDelete", "upd5PatCountryExpDelete", "upd8PatCountryExpDelete" }),
        };

        /// <summary>
        /// SQL that sets @next to one above the highest <paramref name="id"/> number in
        /// any of its tables. The first table (where the row is added) is locked until
        /// the transaction ends, so two users adding at once cannot get the same number.
        /// Tables that do not exist in this database are skipped.
        /// </summary>
        public static string NextIdSql(string id)
        {
            if (!Targets.TryGetValue(id, out var target))
                throw new ArgumentException($"Unknown Country Law ID \"{id}\".", nameof(id));
            var (column, tables) = target;
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("DECLARE @max int, @m int;");
            sb.AppendLine($"SELECT @max = ISNULL(MAX({column}), 0) FROM dbo.{tables[0]} WITH (UPDLOCK, HOLDLOCK);");
            foreach (var t in tables[1..])
            {
                sb.AppendLine($"IF OBJECT_ID(N'dbo.{t}', N'U') IS NOT NULL");
                sb.AppendLine("BEGIN");
                sb.AppendLine($"    SELECT @m = MAX({column}) FROM dbo.{t};");
                sb.AppendLine("    IF @m > @max SET @max = @m;");
                sb.AppendLine("END;");
            }
            sb.AppendLine("DECLARE @next int = @max + 1;");
            return sb.ToString();
        }
    }

    /// <summary>
    /// Hands out IDs for new Country Law rows: the row IDs (CDueId, CExpId) and the
    /// CPI Permanent ID of actions. Clients match law actions across releases by
    /// these numbers, so a number already sent out must not be handed out again.
    /// Plain "MAX + 1" over the live table would re-issue the number of a row deleted
    /// after it was published, so the next number is one above the highest found in the
    /// live table, its hist_ snapshots and its upd tables. No extra table is needed.
    /// Runs on the context's connection, so it joins an ambient TransactionScope or the
    /// current EF transaction.
    /// </summary>
    public static class CPIPermanentIdExtensions
    {
        /// <summary>
        /// A transaction to wrap "take the next ID" and the INSERT that uses it in.
        /// The lookup locks the table until the scope ends, so a second user adding
        /// at the same moment waits and then sees the new row. Call Complete() after
        /// the insert.
        /// </summary>
        public static System.Transactions.TransactionScope BeginIdScope() =>
            new System.Transactions.TransactionScope(System.Transactions.TransactionScopeOption.Required,
                new System.Transactions.TransactionOptions { IsolationLevel = System.Transactions.IsolationLevel.ReadCommitted },
                System.Transactions.TransactionScopeAsyncFlowOption.Enabled);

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
        /// Returns the first of <paramref name="count"/> consecutive free numbers for
        /// <paramref name="counter"/> (one of <see cref="IdCounters"/>). Callers that add
        /// several rows number them first, first+1, ... in the same transaction.
        /// </summary>
        public static async Task<int> ReserveIdsAsync(this DatabaseFacade database, string counter, int count = 1)
        {
            if (count < 1) throw new ArgumentOutOfRangeException(nameof(count));
            var sql = IdCounters.NextIdSql(counter) + "SELECT @next;";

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

                return Convert.ToInt32(await cmd.ExecuteScalarAsync());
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
