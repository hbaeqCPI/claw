using System;
using System.Collections.Generic;
using System.Data;
using System.Data.OleDb;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;

namespace LawPortal.Mdb;

// 32-bit Access database generator. Reads from SQL Server, writes per-system MDBs.
// Usage: LawPortal.Mdb.exe generate <configJsonPath>
// Config JSON: { "SqlConnectionString", "TemplatePath", "OutputFolder", "Systems",
//                "GeneratePatent", "GenerateTrademark", "ReleaseName" }
internal static class Generator
{
    public static async Task<int> Run(string[] args)
    {
        if (args.Length < 1)
        {
            Console.Error.WriteLine("Usage: LawPortal.Mdb.exe generate <configJsonPath>");
            return 1;
        }

        var configPath = args[0];
        if (!File.Exists(configPath))
        {
            Console.Error.WriteLine($"Config file not found: {configPath}");
            return 1;
        }

        try
        {
            var configJson = File.ReadAllText(configPath);
            var config = JsonSerializer.Deserialize<GeneratorConfig>(configJson);
            if (config == null)
            {
                Console.Error.WriteLine("Failed to parse config JSON.");
                return 1;
            }

            var generator = new MdbGenerator(config);
            var files = await generator.GenerateAsync();

            // Output generated file paths (one per line) for the calling process to read
            foreach (var f in files)
                Console.WriteLine(f);

            // Write success marker so caller can detect success even if ACE provider crashes during cleanup
            Console.WriteLine("__MDB_SUCCESS__");
            Console.Out.Flush();

            // Force GC to clean up OleDb COM objects before process exit (avoids ACE provider crash)
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            Console.Error.WriteLine(ex.StackTrace);
            return 1;
        }
    }
}

public class GeneratorConfig
{
    public string SqlConnectionString { get; set; } = "";
    public string TemplatePath { get; set; } = "";
    public string OutputFolder { get; set; } = "";
    public string Systems { get; set; } = "";
    public bool GeneratePatent { get; set; }
    public bool GenerateTrademark { get; set; }
    public string ReleaseName { get; set; } = "";
    public int Year { get; set; }
    public string Quarter { get; set; } = "";
}

public class ColumnInfo
{
    public string Name { get; set; } = "";
    public string DataType { get; set; } = "";
    public int? MaxLength { get; set; }
    public bool IsNullable { get; set; }
    public int? NumericPrecision { get; set; }
    public int? NumericScale { get; set; }
}

public class MdbGenerator
{
    private readonly GeneratorConfig _config;

    // Author-stamp columns whose value is replaced with LawUpdateAlias when a row
    // is exported to the MDB, so shipped MDBs never expose individual editor aliases.
    private const string LawUpdateAlias = "LawUpdate";
    private static readonly HashSet<string> AliasColumns =
        new(StringComparer.OrdinalIgnoreCase) { "UserID", "CreatedBy", "UpdatedBy" };

    // Audit-date columns shipped as a plain date (time stripped) in every MDB table.
    private static readonly HashSet<string> DateOnlyColumns =
        new(StringComparer.OrdinalIgnoreCase) { "LastUpdate", "DateCreated" };

    // tblPatCountryLawUpdate / tblTmkCountryLawUpdate carry the law update's Year + Quarter.
    // The SQL table holds one hand-maintained row, so the MDB always got whatever quarter that
    // row last said; the generated MDB is now stamped with the current year and quarter
    // (taken from the clock at generation time - nothing is hardcoded or read from that row).
    private static bool IsCountryLawUpdateTable(string tableName) =>
        tableName.EndsWith("CountryLawUpdate", StringComparison.OrdinalIgnoreCase);

    // ActionType / ActionParameter are intentionally NOT exported to the MDB.
    // They are "Manual Updates" — applied by hand at the customer site, never
    // auto-imported — and their quarterly change history is tracked via the
    // quarter snapshot (hist_* tables) that drives the law-update report, not the
    // MDB. Shipping them also risked customers auto-loading them and orphaning the
    // ActionParameter FK (see the report's snapshot-identity notes).

    // Full patent tables (used by 97, PatR5-7, PatR8-10)
    private static readonly string[] PatentTablesFull = new[]
    {
        "tblPatArea", "tblPatAreaCountry", "tblPatAreaCountryDelete", "tblPatAreaDelete",
        "tblPatCaseType", "tblPatCountry", "tblPatCountryDue", "tblPatCountryExp",
        "tblPatCountryExpDelete", "tblPatCountryLaw", "tblPatCountryLaw_Ext", "tblPatCountryLawUpdate",
        "tblPatDesCaseType", "tblPatDesCaseType_Ext", "tblPatDesCaseTypeDelete", "tblPatDesCaseTypeDelete_Ext",
        "tblPatDesCaseTypeFields", "tblPatDesCaseTypeFields_Ext", "tblPatDesCaseTypeFieldsDelete", "tblPatDesCaseTypeFieldsDelete_Ext"
    };

    // Full trademark tables (used by 97, TmkR5-8, TmkR9-10)
    private static readonly string[] TrademarkTablesFull = new[]
    {
        // tblTmkActionType / tblTmkActionParameter excluded — see note above PatentTablesFull.
        "tblTmkArea", "tblTmkAreaCountry", "tblTmkAreaCountryDelete", "tblTmkAreaDelete",
        "tblTmkCaseType", "tblTmkCountry", "tblTmkCountryDue", "tblTmkCountryLaw",
        "tblTmkCountryLawUpdate", "tblTmkDesCaseType", "tblTmkDesCaseType_Ext",
        "tblTmkDesCaseTypeDelete", "tblTmkDesCaseTypeDelete_Ext",
        "tblTmkDesCaseTypeFields", "tblTmkDesCaseTypeFields_Ext",
        "tblTmkDesCaseTypeFieldsDelete", "tblTmkDesCaseTypeFieldsDelete_Ext"
        // tblTmkStandardGood excluded from the MDB — its Standard Goods report
        // section now diffs the live table vs the quarter snapshot (like ActionType).
    };

    // R4 patent tables (no _Ext tables)
    private static readonly string[] PatentTables2000 = new[]
    {
        // tblPatActionType / tblPatActionParameter excluded — see note above PatentTablesFull.
        "tblPatArea", "tblPatAreaCountry", "tblPatAreaCountryDelete", "tblPatAreaDelete",
        "tblPatCaseType", "tblPatCountry", "tblPatCountryDue", "tblPatCountryExp",
        "tblPatCountryExpDelete", "tblPatCountryLaw", "tblPatCountryLawUpdate",
        "tblPatDesCaseType", "tblPatDesCaseTypeDelete",
        "tblPatDesCaseTypeFields", "tblPatDesCaseTypeFieldsDelete"
    };

    // R4 trademark tables (no _Ext tables)
    private static readonly string[] TrademarkTables2000 = new[]
    {
        // tblTmkActionType / tblTmkActionParameter excluded — see note above PatentTablesFull.
        "tblTmkArea", "tblTmkAreaCountry", "tblTmkAreaCountryDelete", "tblTmkAreaDelete",
        "tblTmkCaseType", "tblTmkCountry", "tblTmkCountryDue", "tblTmkCountryLaw",
        "tblTmkCountryLawUpdate", "tblTmkDesCaseType", "tblTmkDesCaseTypeDelete",
        "tblTmkDesCaseTypeFields", "tblTmkDesCaseTypeFieldsDelete"
        // tblTmkStandardGood excluded from the MDB — see note in TrademarkTablesFull.
    };

    private static string[] GetPatentTables(string systemType) =>
        systemType.Equals("R4", StringComparison.OrdinalIgnoreCase) ? PatentTables2000 : PatentTablesFull;

    private static string[] GetTrademarkTables(string systemType) =>
        systemType.Equals("R4", StringComparison.OrdinalIgnoreCase) ? TrademarkTables2000 : TrademarkTablesFull;

    // Per-table column whitelist: only export these columns for the specified tables.
    // tblTmkCaseType ships its audit columns in every Trademark MDB (matches the Q3
    // TmkLaw9 / R5_TmkLaw9 / R9_TmkLaw10 layouts). SQL has no CreatedBy on
    // tblTmkCaseType; DateCreated is its creation stamp. Names not present in SQL are skipped.
    private static readonly Dictionary<string, HashSet<string>> TableColumnWhitelist = new(StringComparer.OrdinalIgnoreCase)
    {
        ["tblTmkCaseType"] = new(StringComparer.OrdinalIgnoreCase)
            { "CaseType", "Description", "LockTmkRecord", "UserID", "CreatedBy", "DateCreated", "LastUpdate" }
    };

    // Columns the R4 MDBs don't have (matches the R4 patlaw9.mdb layout)
    private static readonly Dictionary<string, HashSet<string>> R4ExcludedColumns = new(StringComparer.OrdinalIgnoreCase)
    {
        ["tblPatCountryExp"] = new(StringComparer.OrdinalIgnoreCase) { "Dy" },
        ["tblPatCountryExpDelete"] = new(StringComparer.OrdinalIgnoreCase) { "Dy" }
    };

    // Columns that only exist for PatR10v2.2 — excluded from all other systems
    private static readonly Dictionary<string, HashSet<string>> PatR10OnlyColumns = new(StringComparer.OrdinalIgnoreCase)
    {
        ["tblPatCountryLaw"] = new(StringComparer.OrdinalIgnoreCase) { "LabelTaxSched" },
        ["tblPatCountryDue"] = new(StringComparer.OrdinalIgnoreCase) { "MultipleBasedOn" }
    };

    private static bool IsPatR10System(string systemType) =>
        systemType.Equals("PatR10v2.2", StringComparison.OrdinalIgnoreCase);

    // Every MDB is filled into an empty copy of the MDB shipped for that system and
    // area (templates\layouts, next to the blank template; built from the 2026 Q3
    // DevFS files) instead of tables created from SQL, so tables, column names, types,
    // field sizes, AutoNumber IDs, keys, indexes, required flags, defaults and
    // date/Yes-No formats match the shipped files exactly. Those files use Access
    // user-level security, so they are opened with the System.mdw workgroup.
    private static readonly Dictionary<string, (string Patent, string Trademark)> LayoutTemplates = new(StringComparer.OrdinalIgnoreCase)
    {
        ["R4"] = ("R4_patlaw9.mdb", "R4_TmkLaw9.mdb"),
        ["PatR5-7"] = ("PatR5-7_patlaw9.mdb", ""),
        ["TmkR5-8"] = ("", "TmkR5-8_TmkLaw9.mdb"),
        ["PatR8-10"] = ("PatR8-10_patlaw10.mdb", ""),
        ["TmkR9-10v2.2"] = ("", "TmkR9-10_TmkLaw10.mdb"),
    };

    // Layout template for a system and area, or null for a system without one
    // (those still get tables created from SQL's column list).
    private string? GetLayoutTemplate(string systemType, bool patent)
    {
        if (!LayoutTemplates.TryGetValue(systemType, out var names)) return null;
        var name = patent ? names.Patent : names.Trademark;
        if (string.IsNullOrEmpty(name)) return null;
        var path = Path.Combine(Path.GetDirectoryName(_config.TemplatePath) ?? "", "layouts", name);
        if (!File.Exists(path))
            throw new FileNotFoundException($"MDB layout template not found at: {path}");
        return path;
    }

    private static bool IsR4(string systemType) =>
        systemType.Equals("R4", StringComparison.OrdinalIgnoreCase);

    private static string GetPatMdbBaseName(string systemType, string prefix)
    {
        if (systemType.Equals("PatR8-10", StringComparison.OrdinalIgnoreCase))
            return $"{prefix}_patlaw10";
        if (systemType.Equals("PatR5-7", StringComparison.OrdinalIgnoreCase))
            return $"{prefix}_patlaw9";
        // R4 (shared Pat/Tmk)
        return $"{prefix}_patlaw9";
    }

    private static string GetTmkMdbBaseName(string systemType, string prefix)
    {
        if (systemType.Equals("TmkR9-10v2.2", StringComparison.OrdinalIgnoreCase))
            return $"{prefix}_TmkLaw10";
        // R4, TmkR5-8 (same name; the push separates them into Ver9and10/ and R5/
        // subfolders on MOVEit so both survive).
        return $"{prefix}_TmkLaw9";
    }

    // This release's quarter as 20264 (2026 Q4): removals are found against the newest
    // hist_ snapshot before it. No year given = compare with the newest snapshot.
    private readonly int _currentQuarterKey;

    public MdbGenerator(GeneratorConfig config)
    {
        _config = config;
        var q = int.TryParse((config.Quarter ?? "").Trim().TrimStart('Q', 'q'), out var qn) ? qn : 1;
        _currentQuarterKey = config.Year > 0 ? config.Year * 10 + q : int.MaxValue;
    }

    public async Task<List<string>> GenerateAsync()
    {
        var generatedFiles = new List<string>();
        var selectedSystems = (_config.Systems ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);

        Directory.CreateDirectory(_config.OutputFolder);

        var systemType = (_config.Systems ?? "").Trim();

        // Quarter number: "Q1" → "1", "Q2" → "2", etc.
        var qNum = (_config.Quarter ?? "").TrimStart('Q');
        if (string.IsNullOrEmpty(qNum)) qNum = "1";
        var yr = _config.Year > 0 ? _config.Year.ToString() : "0000";
        var prefix = $"{yr}_{qNum}";

        // CountryLawUpdate Year/Quarter: the current calendar year and quarter
        var today = DateTime.Today;
        var lawUpdateYear = today.Year.ToString();
        var lawUpdateQuarter = ((today.Month - 1) / 3 + 1).ToString();

        if (_config.GeneratePatent)
        {
            var baseName = GetPatMdbBaseName(systemType, prefix);
            var path = Path.Combine(_config.OutputFolder, $"{baseName}.mdb");
            if (File.Exists(path)) File.Delete(path);
            await GenerateMdb(path, GetPatentTables(systemType), selectedSystems, systemType, lawUpdateYear, lawUpdateQuarter, GetLayoutTemplate(systemType, true));
            generatedFiles.Add(path);
        }

        if (_config.GenerateTrademark)
        {
            var baseName = GetTmkMdbBaseName(systemType, prefix);
            var path = Path.Combine(_config.OutputFolder, $"{baseName}.mdb");
            if (File.Exists(path)) File.Delete(path);
            await GenerateMdb(path, GetTrademarkTables(systemType), selectedSystems, systemType, lawUpdateYear, lawUpdateQuarter, GetLayoutTemplate(systemType, false));
            generatedFiles.Add(path);
        }

        return generatedFiles;
    }

    private async Task GenerateMdb(string mdbPath, string[] tables, HashSet<string> selectedSystems, string systemType, string year, string qNum, string? layoutTemplate = null)
    {
        if (!File.Exists(_config.TemplatePath))
            throw new FileNotFoundException($"Blank Access template not found at: {_config.TemplatePath}");

        File.Copy(layoutTemplate ?? _config.TemplatePath, mdbPath, true);

        var oleConnString = $"Provider=Microsoft.Jet.OLEDB.4.0;Data Source={mdbPath};";
        if (layoutTemplate != null)
        {
            var systemMdw = Reader.ResolveSystemMdw();
            if (systemMdw == "")
                throw new FileNotFoundException("System.mdw not found next to LawPortal.Mdb.exe; it is needed to fill the secured MDB layout templates.");
            oleConnString += $"Jet OLEDB:System database={systemMdw};User Id=Admin;Password=;";
        }

        using var sqlConn = new SqlConnection(_config.SqlConnectionString);
        await sqlConn.OpenAsync();

        using var oleConn = new OleDbConnection(oleConnString);
        oleConn.Open();

        // Tables the layout template already defines: name -> column -> (nullable, OLE DB type)
        var layoutColumns = layoutTemplate != null
            ? ReadMdbColumns(oleConn)
            : new Dictionary<string, Dictionary<string, (bool Nullable, int OleType)>>(StringComparer.OrdinalIgnoreCase);

        if (layoutTemplate != null)
        {
            var notExported = layoutColumns.Keys.Where(t => !tables.Contains(t, StringComparer.OrdinalIgnoreCase)).ToList();
            if (notExported.Any())
                Console.Error.WriteLine($"Layout template tables with no export (left empty): {string.Join(", ", notExported)}");
        }

        foreach (var tableName in tables)
        {
            // The layout template decides which tables the MDB has
            if (layoutTemplate != null && !layoutColumns.ContainsKey(tableName))
            {
                Console.Error.WriteLine($"Table {tableName}: not in the layout template, not exported.");
                continue;
            }

            try
            {
                // Check if table exists in SQL Server
                using var checkCmd = new SqlCommand(
                    "SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_NAME = @t", sqlConn);
                checkCmd.Parameters.AddWithValue("@t", tableName);
                var exists = (int)await checkCmd.ExecuteScalarAsync()! > 0;
                if (!exists)
                {
                    Console.Error.WriteLine($"Warning: Table {tableName} not found, skipping.");
                    continue;
                }

                // Get column info
                var columns = await GetTableColumns(sqlConn, tableName);
                if (!columns.Any()) continue;

                bool hasSystemsColumn = columns.Any(c =>
                    c.Name.Equals("Systems", StringComparison.OrdinalIgnoreCase));

                // Filter out timestamp/rowversion columns, the Systems column itself,
                // and InternalRemarks (which is author-time notes persisted to SQL only).
                var exportColumns = columns.Where(c =>
                    !c.DataType.Equals("timestamp", StringComparison.OrdinalIgnoreCase) &&
                    !c.DataType.Equals("rowversion", StringComparison.OrdinalIgnoreCase) &&
                    !c.Name.Equals("Systems", StringComparison.OrdinalIgnoreCase) &&
                    !c.Name.Equals("InternalRemarks", StringComparison.OrdinalIgnoreCase)).ToList();

                // Without a layout template, these lists decide the columns; with one,
                // the template's own columns do.
                layoutColumns.TryGetValue(tableName, out var targetColumns);

                // Apply per-table column whitelist if defined
                if (targetColumns == null && TableColumnWhitelist.TryGetValue(tableName, out var whitelist))
                    exportColumns = exportColumns.Where(c => whitelist.Contains(c.Name)).ToList();

                // Drop columns the R4 layout doesn't have
                if (targetColumns == null && IsR4(systemType) && R4ExcludedColumns.TryGetValue(tableName, out var r4Excluded))
                    exportColumns = exportColumns.Where(c => !r4Excluded.Contains(c.Name)).ToList();

                // Exclude PatR10v2.2-only columns for all other systems
                if (targetColumns == null && !IsPatR10System(systemType) && PatR10OnlyColumns.TryGetValue(tableName, out var r10Only))
                    exportColumns = exportColumns.Where(c => !r10Only.Contains(c.Name)).ToList();

                // Use the template's own table when it has one; otherwise create it from SQL
                if (targetColumns != null)
                {
                    var missing = exportColumns.Where(c => !targetColumns.ContainsKey(c.Name)).Select(c => c.Name).ToList();
                    if (missing.Any())
                        Console.Error.WriteLine($"Table {tableName}: not in the layout template, not exported: {string.Join(", ", missing)}");
                    exportColumns = exportColumns.Where(c => targetColumns.ContainsKey(c.Name)).ToList();
                }
                else
                {
                    var createSql = BuildCreateTableSql(tableName, exportColumns);
                    using var oleCmd = new OleDbCommand(createSql, oleConn);
                    oleCmd.ExecuteNonQuery();
                }

                // Read and insert data
                int rowCount = 0, rejectedRows = 0, addedRows = 0;
                var isLawUpdateTable = IsCountryLawUpdateTable(tableName);

                // Inserts one SQL row into the MDB table; false when the layout template refuses it.
                bool InsertRow(IDataRecord rec)
                {
                    // Insert row using the same export columns (no timestamp, no Systems)
                    var insertSql = BuildInsertSql(tableName, exportColumns);
                    using var insertCmd = new OleDbCommand(insertSql, oleConn);
                    for (int i = 0; i < exportColumns.Count; i++)
                    {
                        var ordinal = rec.GetOrdinal(exportColumns[i].Name);
                        object value = rec.IsDBNull(ordinal) ? DBNull.Value : rec.GetValue(ordinal);

                        // Attribute every change in the shipped MDB to a single alias
                        // ("LawUpdate") instead of the individual editor. The real editor
                        // is still retained in SQL for the portal's own audit; only the
                        // exported copy is anonymized. Applies to the author-stamp columns.
                        if (value is string && AliasColumns.Contains(exportColumns[i].Name))
                        {
                            value = LawUpdateAlias;
                        }

                        if (isLawUpdateTable)
                            value = LawUpdateValue(exportColumns[i].Name, value, year, qNum);

                        // Fix DateTime millisecond precision - Access doesn't support sub-second precision
                        // and OleDb AddWithValue infers DBTimeStamp which causes "Data type mismatch"
                        if (value is DateTime dt)
                        {
                            value = DateOnlyColumns.Contains(exportColumns[i].Name)
                                ? dt.Date
                                : new DateTime(dt.Year, dt.Month, dt.Day, dt.Hour, dt.Minute, dt.Second);
                        }

                        // Fix boolean values for Access BIT columns
                        if (value is bool boolVal)
                        {
                            value = boolVal ? (short)-1 : (short)0;
                        }

                        // Template columns marked Required take their empty value instead of Null
                        if (value == DBNull.Value && targetColumns != null
                            && targetColumns.TryGetValue(exportColumns[i].Name, out var target) && !target.Nullable)
                        {
                            value = RequiredEmptyValue(target.OleType);
                        }

                        insertCmd.Parameters.AddWithValue($"@p{i}", value ?? DBNull.Value);
                    }

                    // A layout template's keys and required fields can refuse a row; report
                    // that row and keep going instead of losing the rest of the table.
                    if (targetColumns != null)
                    {
                        try { insertCmd.ExecuteNonQuery(); }
                        catch (OleDbException rowEx)
                        {
                            var rowText = string.Join(", ", exportColumns.Select((c, i) => $"{c.Name}={insertCmd.Parameters[i].Value}"));
                            Console.Error.WriteLine($"Row not exported from {tableName} ({rowText}): {rowEx.Message}");
                            rejectedRows++;
                            return false;
                        }
                    }
                    else
                    {
                        insertCmd.ExecuteNonQuery();
                    }
                    return true;
                }

                using (var dataCmd = new SqlCommand($"SELECT * FROM [{tableName}]", sqlConn))
                using (var reader = await dataCmd.ExecuteReaderAsync())
                {
                    var systemsOrdinal = hasSystemsColumn ? reader.GetOrdinal("Systems") : -1;

                    while (await reader.ReadAsync())
                    {
                        // CountryLawUpdate: exactly one row (whatever system it was tagged with),
                        // stamped with this release's Year/Quarter below.
                        if (isLawUpdateTable && rowCount > 0)
                            break;

                        // Strict system filtering: only include records whose Systems field
                        // contains at least one of the selected systems
                        if (!isLawUpdateTable && hasSystemsColumn && selectedSystems.Any())
                        {
                            var rowSystems = reader.IsDBNull(systemsOrdinal) ? "" : reader.GetString(systemsOrdinal);
                            if (string.IsNullOrWhiteSpace(rowSystems))
                                continue; // Skip records with no system assigned

                            var rowIndividualSystems = rowSystems.Split(',', StringSplitOptions.RemoveEmptyEntries)
                                .Select(s => s.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);

                            if (!selectedSystems.Any(s => rowIndividualSystems.Contains(s)))
                                continue; // Skip records that don't match any selected system
                        }

                        if (InsertRow(reader)) rowCount++;
                    }
                }

                // Rows the clients need that the table's own Systems-tagged rows don't carry
                // (see BuildSupplementCommand): base rows missing from the _Ext tables the R5+
                // clients read, CountryLaws other shipped rows refer to, and deletes for rows
                // removed since the last locked quarter.
                if (hasSystemsColumn && selectedSystems.Any())
                {
                    using var supplementCmd = await BuildSupplementCommand(sqlConn, tableName, systemType, selectedSystems, exportColumns);
                    if (supplementCmd != null)
                    {
                        using var supplement = await supplementCmd.ExecuteReaderAsync();
                        while (await supplement.ReadAsync())
                        {
                            if (!InsertRow(supplement)) continue;
                            rowCount++;
                            addedRows++;
                            Console.Error.WriteLine($"Added to {tableName}: " + string.Join(", ",
                                exportColumns.Where(c => KeyColumnNames.Contains(c.Name))
                                    .Select(c => $"{c.Name}={supplement[c.Name]}")));
                        }
                    }
                }

                // No row in SQL at all - still ship the Year/Quarter marker row
                if (isLawUpdateTable && rowCount == 0)
                {
                    var insertSql = BuildInsertSql(tableName, exportColumns);
                    using var insertCmd = new OleDbCommand(insertSql, oleConn);
                    for (int i = 0; i < exportColumns.Count; i++)
                    {
                        var col = exportColumns[i].Name;
                        object value = AliasColumns.Contains(col) ? LawUpdateAlias : LawUpdateValue(col, DBNull.Value, year, qNum);
                        insertCmd.Parameters.AddWithValue($"@p{i}", value);
                    }
                    insertCmd.ExecuteNonQuery();
                    rowCount++;
                }

                Console.Error.WriteLine($"Table {tableName}: {rowCount} rows exported."
                    + (addedRows > 0 ? $" {addedRows} of them added for the clients (listed above)." : "")
                    + (rejectedRows > 0 ? $" {rejectedRows} rows refused by the layout template's keys (listed above)." : ""));
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Error exporting table {tableName}: {ex.Message}");
            }
        }
    }

    // ── Supplemental rows ────────────────────────────────────────────────────────
    // The clients' law-update procedures apply the shipped tables like this:
    //   * R5 and later read only the _Ext designation tables (DesCaseType_Ext,
    //     DesCaseTypeDelete_Ext, DesCaseTypeFields_Ext, DesCaseTypeFieldsDelete_Ext), and
    //     insert a Patent CountryLaw only when it also has a CountryLaw_Ext row.
    //   * Any Due / Exp / designation row whose Country + CaseType has no shipped CountryLaw
    //     makes the client create a blank CountryLaw with "<Country> <CaseType>" in UserRemarks.
    //   * Rows are removed only when a Delete table lists them (Due rows excepted: those are
    //     replaced wholesale).
    // So a designation or CountryLaw added in the base table only, or a row deleted without a
    // Delete entry, never reached the clients. The supplement adds, per table, the rows that
    // close those gaps; rows the table already ships for this system are never duplicated.

    // Key columns of the tables the supplement adds rows to (used for the log lines).
    private static readonly HashSet<string> KeyColumnNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Country", "CaseType", "Area", "IntlCode", "DesCountry", "DesCaseType", "FromField", "ToField",
        "Type", "BasedOn", "Yr", "Mo", "EffBasedOn", "EffStartDate", "EffEndDate"
    };

    private enum KeyKind { Text, NullableText, NullableDate }

    private static readonly (string Col, KeyKind Kind)[] ExpKey =
    {
        ("Country", KeyKind.Text), ("CaseType", KeyKind.Text), ("Type", KeyKind.Text), ("BasedOn", KeyKind.NullableText),
        ("Yr", KeyKind.Text), ("Mo", KeyKind.Text), ("EffBasedOn", KeyKind.NullableText),
        ("EffStartDate", KeyKind.NullableDate), ("EffEndDate", KeyKind.NullableDate)
    };
    private static readonly (string Col, KeyKind Kind)[] DesKey =
        { ("IntlCode", KeyKind.Text), ("CaseType", KeyKind.Text), ("DesCountry", KeyKind.Text), ("DesCaseType", KeyKind.Text) };
    private static readonly (string Col, KeyKind Kind)[] FieldsKey =
        { ("DesCaseType", KeyKind.Text), ("FromField", KeyKind.Text), ("ToField", KeyKind.Text) };
    private static readonly (string Col, KeyKind Kind)[] AreaKey = { ("Area", KeyKind.Text) };
    private static readonly (string Col, KeyKind Kind)[] AreaCountryKey = { ("Area", KeyKind.Text), ("Country", KeyKind.Text) };
    private static readonly (string Col, KeyKind Kind)[] LawKey = { ("Country", KeyKind.Text), ("CaseType", KeyKind.Text) };

    // a.key = b.key for every key column (Null matches Null where the client's own match does).
    private static string KeyMatch((string Col, KeyKind Kind)[] key, string a, string b) =>
        string.Join(" AND ", key.Select(k => k.Kind switch
        {
            KeyKind.NullableText => $"ISNULL({a}.[{k.Col}], '') = ISNULL({b}.[{k.Col}], '')",
            KeyKind.NullableDate => $"({a}.[{k.Col}] = {b}.[{k.Col}] OR ({a}.[{k.Col}] IS NULL AND {b}.[{k.Col}] IS NULL))",
            _ => $"{a}.[{k.Col}] = {b}.[{k.Col}]"
        }));

    private static string KeyList((string Col, KeyKind Kind)[] key, string alias) =>
        string.Join(", ", key.Select(k => $"{alias}.[{k.Col}]"));

    // Snapshot order key of a hist_ row: 2026 Q3 -> 20263.
    private static string SnapshotKey(string alias) =>
        $"({alias}.SnapshotYear * 10 + TRY_CAST(RIGHT({alias}.SnapshotQuarter, 1) AS int))";

    // Builds the query returning the rows to add to tableName for this system, or null when the
    // table gets none. Every column of exportColumns is returned under its own name.
    private async Task<SqlCommand?> BuildSupplementCommand(SqlConnection conn, string tableName, string systemType,
        HashSet<string> tags, List<ColumnInfo> exportColumns)
    {
        string side;
        if (tableName.StartsWith("tblPat", StringComparison.OrdinalIgnoreCase)) side = "Pat";
        else if (tableName.StartsWith("tblTmk", StringComparison.OrdinalIgnoreCase)) side = "Tmk";
        else return null;
        var name = tableName.Substring(6);
        var ext = !IsR4(systemType);
        var tagList = tags.ToList();

        // Row of alias carries one of this release's system tags
        string T(string alias) => "(" + string.Join(" OR ", tagList.Select((_, i) =>
            $"',' + REPLACE(ISNULL({alias}.Systems, ''), ' ', '') + ',' LIKE @tag{i}")) + ")";

        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var tcmd = new SqlCommand("SELECT name FROM sys.tables", conn))
        using (var tr = await tcmd.ExecuteReaderAsync())
            while (await tr.ReadAsync()) existing.Add(tr.GetString(0));
        var columnCache = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        async Task<HashSet<string>> Cols(string table)
        {
            if (!columnCache.TryGetValue(table, out var set))
                columnCache[table] = set = (await GetTableColumns(conn, table)).Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return set;
        }

        // SELECT list over exportColumns: expr(col) or a default (audit stamps get today / the
        // LawUpdate alias, a "...New" column of a Delete table repeats its key column).
        async Task<string> SelectList(string alias, string? sourceTable, Func<string, string?>? expr = null)
        {
            var src = sourceTable != null ? await Cols(sourceTable) : new HashSet<string>();
            return string.Join(", ", exportColumns.Select(c =>
            {
                var e = expr?.Invoke(c.Name);
                if (e == null && src.Contains(c.Name)) e = $"{alias}.[{c.Name}]";
                if (e == null && c.Name.EndsWith("New", StringComparison.OrdinalIgnoreCase)
                    && src.Contains(c.Name[..^3])) e = $"{alias}.[{c.Name[..^3]}]";
                if (e == null && DateOnlyColumns.Contains(c.Name)) e = "CAST(GETDATE() AS date)";
                if (e == null && AliasColumns.Contains(c.Name)) e = $"'{LawUpdateAlias}'";
                return $"{e ?? "NULL"} AS [{c.Name}]";
            }));
        }

        // Country + CaseType pairs the shipped Due / Exp / designation rows refer to
        string RefsCte()
        {
            var parts = new List<string> { $"SELECT Country, CaseType FROM tbl{side}CountryDue x WHERE {T("x")}" };
            if (side == "Pat") parts.Add($"SELECT Country, CaseType FROM tblPatCountryExp x WHERE {T("x")}");
            foreach (var des in ext ? new[] { $"tbl{side}DesCaseType_Ext", $"tbl{side}DesCaseType" } : new[] { $"tbl{side}DesCaseType" })
            {
                parts.Add($"SELECT IntlCode, CaseType FROM {des} x WHERE {T("x")}");
                parts.Add($"SELECT DesCountry, DesCaseType FROM {des} x WHERE {T("x")}");
            }
            return $"refs (Country, CaseType) AS ({string.Join(" UNION ", parts)})";
        }

        // Rows removed since the last locked quarter (hist_ snapshot before this release's
        // quarter) that are not in the table's Delete counterpart: (now tables, hist tables, key).
        async Task<List<string>> RemovedRows((string Col, KeyKind Kind)[] key, string[] nowTables, string[] histSources)
        {
            var parts = new List<string>();
            foreach (var src in histSources)
            {
                var hist = "hist_" + src;
                if (!existing.Contains(hist)) continue;
                var notNow = string.Join(" ", nowTables.Select(n => $"AND NOT EXISTS (SELECT 1 FROM {n} s WHERE {KeyMatch(key, "s", "h")} AND {T("s")})"));
                parts.Add($@"SELECT {await SelectList("h", hist, c => c.Equals("CExpId", StringComparison.OrdinalIgnoreCase) ? "NULL" : null)}
                    FROM {hist} h
                    WHERE {T("h")} {notNow}
                      AND {SnapshotKey("h")} = (SELECT MAX({SnapshotKey("p")}) FROM {hist} p WHERE {SnapshotKey("p")} < @cur)");
            }
            return parts;
        }

        // Union of candidate rows, one per key, none the table already ships for this system
        async Task<string?> Distinct((string Col, KeyKind Kind)[] key, List<string> parts, string? numberColumn = null)
        {
            if (parts.Count == 0) return null;
            var outer = await SelectList("z", tableName, c =>
                numberColumn != null && c.Equals(numberColumn, StringComparison.OrdinalIgnoreCase)
                    ? $"(SELECT ISNULL(MAX([{numberColumn}]), 0) FROM {tableName}) + ROW_NUMBER() OVER (ORDER BY {KeyList(key, "z")})"
                    : null);
            return $@"SELECT {outer} FROM (
                    SELECT u.*, ROW_NUMBER() OVER (PARTITION BY {KeyList(key, "u")} ORDER BY (SELECT NULL)) AS rn
                    FROM ({string.Join(" UNION ALL ", parts)}) u) z
                WHERE z.rn = 1 AND NOT EXISTS (SELECT 1 FROM {tableName} m WHERE {KeyMatch(key, "m", "z")} AND {T("m")})";
        }

        string? sql = null;
        switch (name)
        {
            // The real CountryLaw for every Country + CaseType another shipped row refers to,
            // so the client never makes a blank one with the pair in UserRemarks.
            case "CountryLaw":
                sql = $@"WITH {RefsCte()}
                    SELECT {await SelectList("c", tableName)} FROM (
                        SELECT c0.*, ROW_NUMBER() OVER (PARTITION BY c0.Country, c0.CaseType ORDER BY c0.Systems) AS rn
                        FROM {tableName} c0
                        WHERE EXISTS (SELECT 1 FROM refs r WHERE r.Country = c0.Country AND r.CaseType = c0.CaseType)
                          AND NOT EXISTS (SELECT 1 FROM {tableName} m WHERE {KeyMatch(LawKey, "m", "c0")} AND {T("m")})) c
                    WHERE c.rn = 1";
                break;

            // R5+ Patent clients insert a CountryLaw only with its CountryLaw_Ext row: one for
            // every shipped CountryLaw (Label Tax Sched from another _Ext row of the pair, else
            // the CountryLaw's own, else the clients' default).
            case "CountryLaw_Ext" when side == "Pat" && ext:
                sql = $@"WITH {RefsCte()},
                    k (Country, CaseType) AS (
                        SELECT Country, CaseType FROM tblPatCountryLaw m WHERE {T("m")}
                        UNION SELECT r.Country, r.CaseType FROM refs r
                              WHERE EXISTS (SELECT 1 FROM tblPatCountryLaw c WHERE c.Country = r.Country AND c.CaseType = r.CaseType))
                    SELECT {await SelectList("k", null, c => c.ToLowerInvariant() switch
                    {
                        "country" => "k.Country",
                        "casetype" => "k.CaseType",
                        "labeltaxsched" => $@"COALESCE(
                            (SELECT TOP 1 e.LabelTaxSched FROM tblPatCountryLaw_Ext e WHERE {KeyMatch(LawKey, "e", "k")} AND NULLIF(e.LabelTaxSched, '') IS NOT NULL),
                            (SELECT TOP 1 c.LabelTaxSched FROM tblPatCountryLaw c WHERE {KeyMatch(LawKey, "c", "k")} AND NULLIF(c.LabelTaxSched, '') IS NOT NULL ORDER BY CASE WHEN {T("c")} THEN 0 ELSE 1 END),
                            'Tax Schedule')",
                        _ => null
                    })}
                    FROM k WHERE NOT EXISTS (SELECT 1 FROM tblPatCountryLaw_Ext e WHERE {KeyMatch(LawKey, "e", "k")} AND {T("e")})";
                break;

            // R5+ clients read designations from _Ext only: ship the base designations too.
            case "DesCaseType_Ext" when ext:
                sql = await Distinct(DesKey, new List<string>
                {
                    $"SELECT {await SelectList("b", $"tbl{side}DesCaseType", c => c.Equals("GenApp", StringComparison.OrdinalIgnoreCase) ? "CAST(1 AS bit)" : null)} FROM tbl{side}DesCaseType b WHERE {T("b")}"
                });
                break;

            // Base designation deletes and designations removed since the last locked quarter
            case "DesCaseTypeDelete_Ext" when ext:
            {
                var parts = new List<string> { $"SELECT {await SelectList("d", $"tbl{side}DesCaseTypeDelete")} FROM tbl{side}DesCaseTypeDelete d WHERE {T("d")}" };
                parts.AddRange(await RemovedRows(DesKey,
                    new[] { $"tbl{side}DesCaseType_Ext", $"tbl{side}DesCaseType" },
                    new[] { $"tbl{side}DesCaseType_Ext", $"tbl{side}DesCaseType" }));
                sql = await Distinct(DesKey, parts);
                break;
            }
            case "DesCaseTypeDelete" when !ext:
                sql = await Distinct(DesKey, await RemovedRows(DesKey, new[] { $"tbl{side}DesCaseType" }, new[] { $"tbl{side}DesCaseType" }));
                break;
            case "DesCaseTypeFieldsDelete_Ext" when ext:
                sql = await Distinct(FieldsKey, await RemovedRows(FieldsKey, new[] { $"tbl{side}DesCaseTypeFields_Ext" }, new[] { $"tbl{side}DesCaseTypeFields_Ext" }));
                break;
            case "DesCaseTypeFieldsDelete" when !ext:
                sql = await Distinct(FieldsKey, await RemovedRows(FieldsKey, new[] { $"tbl{side}DesCaseTypeFields" }, new[] { $"tbl{side}DesCaseTypeFields" }));
                break;
            case "AreaDelete":
                sql = await Distinct(AreaKey, await RemovedRows(AreaKey, new[] { $"tbl{side}Area" }, new[] { $"tbl{side}Area" }));
                break;
            case "AreaCountryDelete":
                sql = await Distinct(AreaCountryKey, await RemovedRows(AreaCountryKey, new[] { $"tbl{side}AreaCountry" }, new[] { $"tbl{side}AreaCountry" }));
                break;
            case "CountryExpDelete" when side == "Pat":
                sql = await Distinct(ExpKey, await RemovedRows(ExpKey, new[] { "tblPatCountryExp" }, new[] { "tblPatCountryExp" }), "CExpId");
                break;
        }
        if (sql == null) return null;

        var cmd = new SqlCommand(sql, conn) { CommandTimeout = 300 };
        for (int i = 0; i < tagList.Count; i++)
            cmd.Parameters.AddWithValue($"@tag{i}", $"%,{tagList[i]},%");
        cmd.Parameters.AddWithValue("@cur", _currentQuarterKey);
        return cmd;
    }

    // Columns of every user table in an open MDB: table -> column -> (nullable, OLE DB type)
    private static Dictionary<string, Dictionary<string, (bool Nullable, int OleType)>> ReadMdbColumns(OleDbConnection conn)
    {
        var result = new Dictionary<string, Dictionary<string, (bool Nullable, int OleType)>>(StringComparer.OrdinalIgnoreCase);
        // Tables only: saved queries also list columns but are not export targets
        var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var tableSchema = conn.GetOleDbSchemaTable(OleDbSchemaGuid.Tables, new object[] { null!, null!, null!, "TABLE" });
        if (tableSchema != null)
            foreach (DataRow row in tableSchema.Rows) tables.Add((string)row["TABLE_NAME"]);

        var schema = conn.GetOleDbSchemaTable(OleDbSchemaGuid.Columns, null);
        if (schema == null) return result;
        foreach (DataRow row in schema.Rows)
        {
            var table = (string)row["TABLE_NAME"];
            if (!tables.Contains(table) || table.StartsWith("MSys", StringComparison.OrdinalIgnoreCase)) continue;
            if (!result.TryGetValue(table, out var cols))
                result[table] = cols = new Dictionary<string, (bool, int)>(StringComparer.OrdinalIgnoreCase);
            cols[(string)row["COLUMN_NAME"]] = ((bool)row["IS_NULLABLE"], Convert.ToInt32(row["DATA_TYPE"]));
        }
        return result;
    }

    // Empty value for a Required column: "" for text, No for Yes/No, 0 for numbers.
    // Anything else (dates) stays Null and the insert reports it.
    private static object RequiredEmptyValue(int oleType) => (OleDbType)oleType switch
    {
        OleDbType.WChar or OleDbType.VarWChar or OleDbType.LongVarWChar
            or OleDbType.Char or OleDbType.VarChar or OleDbType.LongVarChar => "",
        OleDbType.Boolean => (short)0,
        OleDbType.TinyInt or OleDbType.UnsignedTinyInt or OleDbType.SmallInt or OleDbType.Integer
            or OleDbType.BigInt or OleDbType.Single or OleDbType.Double or OleDbType.Currency
            or OleDbType.Decimal or OleDbType.Numeric => 0,
        _ => DBNull.Value
    };

    // Year/Quarter of the CountryLawUpdate row: the current year and quarter (see GenerateAsync).
    private static object LawUpdateValue(string column, object value, string year, string qNum)
    {
        if (column.Equals("Year", StringComparison.OrdinalIgnoreCase)) return year;
        if (column.Equals("Quarter", StringComparison.OrdinalIgnoreCase)) return qNum;
        return value;
    }

    private async Task<List<ColumnInfo>> GetTableColumns(SqlConnection conn, string tableName)
    {
        var columns = new List<ColumnInfo>();
        var sql = @"SELECT COLUMN_NAME, DATA_TYPE, CHARACTER_MAXIMUM_LENGTH, IS_NULLABLE, NUMERIC_PRECISION, NUMERIC_SCALE
                    FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = @t ORDER BY ORDINAL_POSITION";
        using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@t", tableName);
        using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            columns.Add(new ColumnInfo
            {
                Name = reader.GetString(0),
                DataType = reader.GetString(1),
                MaxLength = reader.IsDBNull(2) ? null : (int?)reader.GetInt32(2),
                IsNullable = reader.GetString(3) == "YES",
                NumericPrecision = reader.IsDBNull(4) ? null : (int?)Convert.ToInt32(reader.GetValue(4)),
                NumericScale = reader.IsDBNull(5) ? null : (int?)Convert.ToInt32(reader.GetValue(5))
            });
        }
        return columns;
    }

    private string BuildCreateTableSql(string tableName, List<ColumnInfo> columns)
    {
        var colDefs = columns.Select(c => $"[{c.Name}] {MapSqlTypeToOleDb(c)}");
        return $"CREATE TABLE [{tableName}] ({string.Join(", ", colDefs)})";
    }

    private string BuildInsertSql(string tableName, List<ColumnInfo> columns)
    {
        var colNames = string.Join(", ", columns.Select(c => $"[{c.Name}]"));
        var paramNames = string.Join(", ", columns.Select((c, i) => $"@p{i}"));
        return $"INSERT INTO [{tableName}] ({colNames}) VALUES ({paramNames})";
    }

    private string MapSqlTypeToOleDb(ColumnInfo col)
    {
        switch (col.DataType.ToLower())
        {
            case "nvarchar":
            case "varchar":
                var len = col.MaxLength ?? 255;
                if (len < 0 || len > 255) return "MEMO";
                return $"TEXT({len})";
            case "nchar":
            case "char":
                return $"TEXT({col.MaxLength ?? 50})";
            case "int":
                return "LONG";
            case "smallint":
                return "SHORT";
            case "tinyint":
                return "BYTE";
            case "bigint":
                return "LONG";
            case "bit":
                return "BIT";
            case "decimal":
            case "numeric":
            case "money":
            case "smallmoney":
                return "CURRENCY";
            case "float":
            case "real":
                return "DOUBLE";
            case "datetime":
            case "datetime2":
            case "date":
            case "smalldatetime":
                return "DATETIME";
            case "uniqueidentifier":
                return "TEXT(36)";
            case "varbinary":
            case "binary":
            case "image":
                return "OLEOBJECT";
            case "text":
            case "ntext":
                return "MEMO";
            case "timestamp":
            case "rowversion":
                return "OLEOBJECT";
            default:
                return "TEXT(255)";
        }
    }
}
