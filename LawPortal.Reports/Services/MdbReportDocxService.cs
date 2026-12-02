using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;

namespace LawPortal.Reports.Services
{
    /// <summary>
    /// Word (.docx) renderer for the Country Law Update report. Mirrors
    /// <see cref="MdbReportPdfService"/> section-for-section, swapping iText
    /// primitives for OpenXML ones so the report can be downloaded as an
    /// editable Word document instead of a PDF.
    /// </summary>
    public class MdbReportDocxService
    {
        // Colors (hex, no leading '#').
        private const string Yellow = "FFFF00";
        private const string Red = "DC3232";
        private const string Green = "008200";
        private const string Blue = "0000FF";
        private const string White = "FFFFFF";
        private const string HdrBg = "EBEBEB";
        private const string LightGray = "D3D3D3";

        private const string FontName = "Arial"; // closest Word match to Helvetica

        // Letter page, margins matching the PDF (top 60, right/left 54, bottom 45 pt).
        private const int PageW = 12240, PageH = 15840;
        private const int MarginL = 1080, MarginR = 1080; // 54pt
        private const int ContentWidth = PageW - MarginL - MarginR; // 10080 twips

        private Dictionary<string, string> _cn = new(), _ctd = new();
        private bool _orphanBreakAdded;
        private bool _isR8Plus;
        private bool _leadingContent;
        private Body _body = null!;

        public byte[] GenerateReport(MdbComparisonResult comp, string name, string year, string qtr,
            Dictionary<string, string>? cn = null, Dictionary<string, string>? ctd = null,
            string? reportNotes = null, bool includeManualUpdates = true)
        {
            _cn = cn ?? new();
            _ctd = ctd ?? new();
            _orphanBreakAdded = false;
            _leadingContent = false;
            _isR8Plus = IsR8PlusName(name);

            using var ms = new MemoryStream();
            using (var word = WordprocessingDocument.Create(ms, WordprocessingDocumentType.Document))
            {
                var mainPart = word.AddMainDocumentPart();
                mainPart.Document = new Document();
                _body = new Body();
                mainPart.Document.With(_body);

                var title = comp.IsPatent ? "Patent Law Update" : "Trademark Law Update";
                var headerRefId = AddRunningHeader(mainPart, title);
                var footerRefId = AddPageNumberFooter(mainPart);

                var pfx = comp.IsPatent ? "tblPat" : "tblTmk";
                var dueT = $"{pfx}CountryDue";
                var clT = $"{pfx}CountryLaw";
                var atT = $"{pfx}ActionType";
                var paramT = $"{pfx}ActionParameter";
                var expT = comp.IsPatent ? "tblPatCountryExp" : null;
                var expDelT = comp.IsPatent ? "tblPatCountryExpDelete" : null;

                WriteTitle(year, qtr);
                WriteReportNotes(reportNotes);
                WriteCountriesDeleted(comp, pfx);

                // The "Include Action Types" toggle suppresses ONLY the Manual
                // Updates (Action Type) section. Every other section — Structural,
                // Standard Goods, and the per-country Country Law blocks (Law
                // Actions / Law Highlights / Expiration) — is driven by unrelated
                // tables and always renders.
                if (comp.IsPatent)
                {
                    if (includeManualUpdates) WriteManualUpdates(comp, atT, dueT, paramT);
                    WriteStructural(comp, pfx);
                }
                else
                {
                    if (includeManualUpdates) WriteManualUpdates(comp, atT, dueT, paramT);
                    WriteStandardGoods(comp);
                    WriteStructural(comp, pfx);
                }

                WriteCountryLawAddedModified(comp, year, qtr, clT, dueT, expT, expDelT);
                WriteCountryLawDeleted(comp, clT);
                WriteOrphanLawActions(comp, clT, dueT, expT, expDelT);
                WriteOrphanExpirations(comp, clT, expT, expDelT);

                // Final section properties (page size / margins / running header).
                _body.With(SectionProperties(headerRefId, footerRefId));
                mainPart.Document.Save();
            }
            return ms.ToArray();
        }

        // ═══════════════════════════════════════════════════════════════
        // SECTION / HEADER
        // ═══════════════════════════════════════════════════════════════
        private static SectionProperties SectionProperties(string headerRefId, string footerRefId)
        {
            var sect = new SectionProperties();
            sect.With(new HeaderReference { Type = HeaderFooterValues.Default, Id = headerRefId });
            sect.With(new FooterReference { Type = HeaderFooterValues.Default, Id = footerRefId });
            sect.With(new PageSize { Width = (uint)PageW, Height = (uint)PageH });
            sect.With(new PageMargin
            {
                Top = 1200,
                Right = (uint)MarginR,
                Bottom = 900,
                Left = (uint)MarginL,
                Header = 720,
                Footer = 720,
                Gutter = 0
            });
            return sect;
        }

        private string AddRunningHeader(MainDocumentPart mainPart, string title)
        {
            var headerPart = mainPart.AddNewPart<HeaderPart>();
            var p = new Paragraph();
            var pp = new ParagraphProperties();
            pp.With(new ParagraphBorders(
                new BottomBorder { Val = BorderValues.Single, Size = 6, Color = "000000", Space = 1 }));
            p.With(pp);
            p.With(Run(title, bold: true, italic: true, size: 11));
            headerPart.Header = new Header(p);
            headerPart.Header.Save();
            return mainPart.GetIdOfPart(headerPart);
        }

        // Centered "Page X of Y" at the bottom of every page (PAGE / NUMPAGES fields,
        // so Word fills in the numbers when the document is opened or printed).
        private static string AddPageNumberFooter(MainDocumentPart mainPart)
        {
            var footerPart = mainPart.AddNewPart<FooterPart>();
            var p = new Paragraph(new ParagraphProperties(new Justification { Val = JustificationValues.Center }));
            // Every run (field markers included) carries the same small black formatting;
            // Word re-renders the field result from the field-code run's properties, so
            // leaving those bare made the numbers come out large.
            const float FooterSize = 8;
            const string FooterColor = "000000";
            Run Styled(OpenXmlElement child)
            {
                var r = Run("", size: FooterSize, color: FooterColor);
                r.RemoveAllChildren<Text>();
                r.With(child);
                return r;
            }
            void Field(string instr, string placeholder)
            {
                p.With(Styled(new FieldChar { FieldCharType = FieldCharValues.Begin }));
                p.With(Styled(new FieldCode($" {instr} ") { Space = SpaceProcessingModeValues.Preserve }));
                p.With(Styled(new FieldChar { FieldCharType = FieldCharValues.Separate }));
                p.With(Run(placeholder, size: FooterSize, color: FooterColor));
                p.With(Styled(new FieldChar { FieldCharType = FieldCharValues.End }));
            }
            p.With(Run("Page ", size: FooterSize, color: FooterColor));
            Field("PAGE", "1");
            p.With(Run(" of ", size: FooterSize, color: FooterColor));
            Field("NUMPAGES", "1");
            footerPart.Footer = new Footer(p);
            footerPart.Footer.Save();
            return mainPart.GetIdOfPart(footerPart);
        }

        // ═══════════════════════════════════════════════════════════════
        // REPORT NOTES
        // ═══════════════════════════════════════════════════════════════
        private void WriteReportNotes(string? notes)
        {
            if (string.IsNullOrWhiteSpace(notes)) return;
            _leadingContent = true;

            var p = Para(spaceBeforePt: 10, boxBorder: true, shadeFill: "FCFCF0");
            var lines = notes.Replace("\r\n", "\n").Replace("\r", "\n").Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                p.With(Run(lines[i], size: 10));
                if (i < lines.Length - 1) p.With(new Run(new Break()));
            }
            _body.With(p);
        }

        // ═══════════════════════════════════════════════════════════════
        // STANDARD GOODS (trademark only) — green underline for new/mod, red strike for del
        // ═══════════════════════════════════════════════════════════════
        private void WriteStandardGoods(MdbComparisonResult comp)
        {
            const string sgT = "tblTmkStandardGood";
            if (!H(comp, sgT)) return;
            var diff = comp.TableDiffs[sgT];
            if (!diff.AddedRows.Any() && !diff.ModifiedRows.Any() && !diff.DeletedRows.Any()) return;
            _leadingContent = true;

            _body.With(Para(spaceBeforePt: 10, jc: JustificationValues.Center)
                .With(Run("Nice Classification – Standard Goods Update", size: 16)));
            _body.With(Para(spaceBeforePt: 10)
                .With(Run("Records in the Standard Goods table under the Auxiliary Menu in your system are not added automatically. They will need to be adjusted by a person responsible for data entry.", size: 10)));

            _body.With(Para(spaceBeforePt: 8, indentPt: 20)
                .With(Run("1. Under the ", size: 10)).With(Run("Auxiliary", bold: true, size: 10))
                .With(Run(" menu, select ", size: 10)).With(Run("Standard Goods", bold: true, size: 10)));
            _body.With(Para(indentPt: 20).With(Run("2. Search and select each of the Classes below.", size: 10)));
            _body.With(Para(indentPt: 20)
                .With(Run("3. Click Edit, then paste the new description into the ", size: 10))
                .With(Run("Goods", bold: true, size: 10)).With(Run(" field.", size: 10)));
            _body.With(Para(indentPt: 20).With(Run("4. Click ", size: 10)).With(Run("Save.", bold: true, size: 10)));

            var tbl = NewTable(new float[] { 10, 90 }, 0, black: false, LightGray, spaceBeforePt: 10);
            tbl.Add(Cell(HdrBg, null, CellPara(Run("Class", bold: true, size: 9))));
            tbl.Add(Cell(HdrBg, null, CellPara(Run("Standard Goods", bold: true, size: 9))));

            var rows = diff.AddedRows.Select(r => (row: r, mode: "new"))
                .Concat(diff.ModifiedRows.Select(r => (row: r, mode: "mod")))
                .Concat(diff.DeletedRows.Select(r => (row: r, mode: "del")))
                .OrderBy(x => G(x.row, "Class")).ThenBy(x => G(x.row, "ClassType"))
                .ToList();

            foreach (var (row, mode) in rows)
            {
                var cls = G(row, "Class");
                var goods = G(row, "StandardGoods");

                tbl.Add(Cell(null, TableVerticalAlignmentValues.Top, CellPara(StyleChange(cls, mode))));

                var goodsPara = new Paragraph();
                if (mode == "new" || mode == "del")
                    goodsPara.With(StyleChange(goods, mode));
                else if (row.OldValues != null && row.ChangedColumns.Contains("StandardGoods"))
                {
                    var old = row.OldValues.ContainsKey("StandardGoods") ? row.OldValues["StandardGoods"]?.ToString() ?? "" : "";
                    AppendGreenLineDiff(goodsPara, old, goods);
                }
                else
                    goodsPara.With(Run(goods, size: 9));
                tbl.Add(Cell(null, TableVerticalAlignmentValues.Top, goodsPara));
            }
            AddTbl(tbl);
        }

        private Run StyleChange(string s, string mode) => mode switch
        {
            "new" or "mod" => Run(s, size: 9, color: Green, underline: true),
            "del" => Run(s, size: 9, color: Red, strike: true),
            _ => Run(s, size: 9)
        };

        private void AppendGreenLineDiff(Paragraph p, string oldText, string newText)
        {
            foreach (var seg in WordDiffSegments(oldText, newText))
                p.With(seg.changed ? Run(seg.text, size: 9, color: Green, underline: true) : Run(seg.text, size: 9));
        }

        // ═══════════════════════════════════════════════════════════════
        // TITLE
        // ═══════════════════════════════════════════════════════════════
        private void WriteTitle(string year, string qtr)
        {
            var tbl = NewTable(new float[] { 60, 40 }, 0, black: false, null, spaceBeforePt: 8);
            tbl.Add(Cell(null, null, CellPara(Run("Country Law Updates", bold: true, size: 22))));
            tbl.Add(Cell(null, null, new Paragraph(
                new ParagraphProperties(new Justification { Val = JustificationValues.Right }),
                Run($"{year} – {qtr}", size: 18))));
            AddTbl(tbl);
        }

        // ═══════════════════════════════════════════════════════════════
        // MANUAL UPDATES
        // ═══════════════════════════════════════════════════════════════
        private void WriteManualUpdates(MdbComparisonResult comp, string atT, string dueT, string paramT)
        {
            if (!H(comp, atT)) return;
            var diff = comp.TableDiffs[atT];
            if (!diff.AddedRows.Any() && !diff.ModifiedRows.Any() && !diff.DeletedRows.Any()) return;
            _leadingContent = true;

            _body.With(Para(spaceBeforePt: 20, jc: JustificationValues.Center).With(Run("Manual Updates", size: 18)));
            _body.With(Para(spaceBeforePt: 14).With(Run("Records in the Action Type table under the Auxiliary or Maintenance Menu in your system are not automatically modified. They will need to be adjusted by a person responsible for data entry.", size: 10)));
            _body.With(Para(spaceBeforePt: 6).With(Run("Go to the Auxiliary or Maintenance Menu in your system and make the changes to the Action Types below if you do not already have them.", size: 10)));
            _body.With(Para(spaceBeforePt: 6)
                .With(Run("Please contact CPi at ", size: 10))
                .With(Run("countrylaw@computerpackages.com", size: 10, color: Blue, underline: true))
                .With(Run(" with any questions.", size: 10)));

            if (diff.AddedRows.Any())
            {
                _body.With(Para(spaceBeforePt: 14).With(Run("New Actions", bold: true, size: 11, underline: true)));
                foreach (var at in diff.AddedRows.OrderBy(r => G(r, "ActionType")))
                    WriteActionTypeBlock(at, comp, dueT, paramT, "new");
            }
            if (diff.ModifiedRows.Any())
            {
                _body.With(Para(spaceBeforePt: 14).With(Run("Modified Actions", bold: true, size: 11, underline: true)));
                foreach (var at in diff.ModifiedRows.OrderBy(r => G(r, "ActionType")))
                    WriteActionTypeBlock(at, comp, dueT, paramT, "mod");
            }
            if (diff.DeletedRows.Any())
            {
                _body.With(Para(spaceBeforePt: 14).With(Run("Deleted Actions:", bold: true, size: 11, underline: true)));
                foreach (var at in diff.DeletedRows.OrderBy(r => G(r, "ActionType")))
                    WriteActionTypeBlock(at, comp, dueT, paramT, "del");
            }
        }

        private void WriteActionTypeBlock(RowDiff at, MdbComparisonResult comp, string dueT, string paramT, string mode)
        {
            bool isNew = mode == "new", isDel = mode == "del";
            var name = G(at, "ActionType");
            var country = G(at, "Country");
            var isOA = G(at, "IsOfficeAction");
            var oaText = (isOA == "True" || isOA == "true" || isOA == "1" || isOA == "-1") ? "Yes" : "No";

            var ap = Para(spaceBeforePt: 10, indentPt: 30).With(Run("Action Type: ", size: 10));
            if (isDel) ap.With(Run($"{name} - DELETE", bold: true, size: 10, color: White, shadeFill: Red));
            else ap.With(Run(name, bold: true, size: 10, hl: isNew));
            ap.With(Run($"          Office Action: {oaText}", size: 10));
            _body.With(ap);

            if (!string.IsNullOrEmpty(country))
            {
                var cp = Para(spaceBeforePt: 2, indentPt: 50).With(Run("Country: ", size: 10));
                var label = $"{CN(country)} ({country})";
                cp.With(Run(label, size: 10, hl: isNew));
                _body.With(cp);
            }

            WriteActionParameterSubTable(at, comp, paramT, mode);

            var remarks = G(at, "Remarks");
            if (!string.IsNullOrWhiteSpace(remarks))
            {
                var rt = NewTable(new float[] { 12, 88 }, 50, black: false, null, spaceBeforePt: 6);
                rt.Add(Cell(null, null, new Paragraph(
                    new ParagraphProperties(new Justification { Val = JustificationValues.Right }),
                    Run("Remarks:", size: 9))));
                Paragraph remCell;
                if (isNew)
                    remCell = CellPara(Run(remarks, size: 9, hl: true, underline: true));
                else if (isDel)
                    remCell = CellPara(Run(remarks, size: 9, strike: true));
                else if (at.OldValues != null && at.ChangedColumns.Contains("Remarks"))
                {
                    var old = at.OldValues.ContainsKey("Remarks") ? at.OldValues["Remarks"]?.ToString() ?? "" : "";
                    remCell = InlineDiff(old, remarks);
                }
                else
                    remCell = CellPara(Run(remarks, size: 9));
                rt.Add(Cell(null, null, remCell));
                AddTbl(rt);
            }

            var fuMsg = G(at, "FollowUpMsg");
            var fuMo = G(at, "FollowUpMonth");
            var fuDy = G(at, "FollowUpDay");
            var fuGen = G(at, "FollowUpGen");
            if (!string.IsNullOrWhiteSpace(fuMsg) || !string.IsNullOrEmpty(fuMo) || !string.IsNullOrEmpty(fuGen))
            {
                if (!string.IsNullOrWhiteSpace(fuMsg))
                    _body.With(Para(spaceBeforePt: 4, indentPt: 50).With(Run($"Follow Up Action: {fuMsg}", size: 9)));
                _body.With(Para(indentPt: 50).With(Run($"Follow Up Term: {fuMo} Month(s) / {fuDy} Day(s)", size: 9)));
                _body.With(Para(indentPt: 50).With(Run($"Follow Up Based On: {FollowUpGenLabel(fuGen)}", size: 9)));
            }

            HL();
        }

        private void WriteActionParameterSubTable(RowDiff at, MdbComparisonResult comp, string paramT, string parentMode)
        {
            if (!H(comp, paramT)) return;
            var atId = G(at, "ActionTypeID");
            if (string.IsNullOrEmpty(atId)) return;

            var pd = comp.TableDiffs[paramT];
            bool Matches(RowDiff r) => G(r, "ActionTypeID") == atId;

            var displayCols = new[] { "ActionDue", "Yr", "Mo", "Dy", "Indicator" };
            var added = pd.AddedRows.Where(Matches).ToList();
            var modified = pd.ModifiedRows.Where(Matches)
                .Where(r => displayCols.Any(c => r.ChangedColumns.Contains(c))).ToList();
            var deleted = pd.DeletedRows.Where(Matches).ToList();

            // A parameter's deadline term (ActionDue/Yr/Mo/Dy) is part of the
            // ActionParameter key, so editing it splits one edited row into a
            // deleted row + an added row. For a MODIFIED parent action type, pair
            // those back into a single modified row — matched on the ActionDue
            // label, which stays stable across a term edit — so the report shows
            // the change on one highlighted row instead of a struck-through
            // duplicate followed by a brand-new row.
            if (parentMode == "mod" && added.Any() && deleted.Any())
            {
                string Lbl(RowDiff r) => G(r, "ActionDue").Trim().ToLowerInvariant();
                foreach (var del in deleted.ToList())
                {
                    var match = added.FirstOrDefault(a => Lbl(a) == Lbl(del));
                    if (match == null) continue;
                    var changed = new HashSet<string>(
                        displayCols.Where(c => G(match, c).Trim() != G(del, c).Trim()));
                    modified.Add(new RowDiff
                    {
                        Values = match.Values,
                        OldValues = del.Values,
                        ChangedColumns = changed
                    });
                    added.Remove(match);
                    deleted.Remove(del);
                }
            }

            if (!added.Any() && !modified.Any() && !deleted.Any()) return;

            _body.With(Para(spaceBeforePt: 6, indentPt: 50).With(Run("Action Parameters", bold: true, size: 9)));

            var tbl = NewTable(new float[] { 40, 12, 12, 12, 24 }, 50, black: false, LightGray, spaceBeforePt: 3);
            foreach (var h in new[] { "Action Due", "Yr", "Mo", "Dy", "Indicator" })
                tbl.Add(Cell(HdrBg, null, CellPara(Run(h, bold: true, size: 8))));

            void Row(RowDiff r, string rowMode)
            {
                bool allYellow = rowMode == "add";
                bool allStrike = rowMode == "del";
                bool Ch(string col) => allYellow || (rowMode == "mod" && r.ChangedColumns.Contains(col));
                void C(string v, bool highlight, bool strike)
                {
                    var run = strike ? Run(v ?? "", size: 8, strike: true, color: Red) : Run(v ?? "", size: 8);
                    tbl.Add(Cell(highlight && !strike ? Yellow : null, null, CellPara(run)));
                }
                C(G(r, "ActionDue"), Ch("ActionDue"), allStrike);
                C(G(r, "Yr"), Ch("Yr"), allStrike);
                C(G(r, "Mo"), Ch("Mo"), allStrike);
                C(G(r, "Dy"), Ch("Dy"), allStrike);
                C(G(r, "Indicator"), Ch("Indicator"), allStrike);
            }

            string EffectiveMode(RowDiff r)
            {
                if (parentMode == "new") return "add";
                if (parentMode == "del") return "del";
                return r.OldValues == null ? "add" : "mod";
            }

            foreach (var r in added.OrderBy(r => G(r, "ActionDue"))) Row(r, EffectiveMode(r));
            foreach (var r in modified.OrderBy(r => G(r, "ActionDue"))) Row(r, EffectiveMode(r));
            foreach (var r in deleted.OrderBy(r => G(r, "ActionDue"))) Row(r, parentMode == "new" ? "add" : "del");

            AddTbl(tbl);
        }

        // Action Due table (shared by Manual Updates + Country Law).
        private void WriteActionDueTable(List<RowDiff> rows, bool treatAllAsNew = false,
            bool treatAllAsDeleted = false, float marginLeft = 20, bool includeCountry = false)
        {
            float[] cols = includeCountry
                ? new float[] { 14, 18, 5, 5, 5, 10, 10, 11, 11, 11 }
                : new float[] { 20, 5, 5, 5, 11, 11, 13, 13, 17 };
            var tbl = NewTable(cols, marginLeft, black: false, LightGray, spaceBeforePt: 6);
            if (includeCountry) tbl.Add(HCell("Country"));
            foreach (var h in new[] { "Action Due", "Yr", "Mo", "Dy", "Indicator", "Based On", "Effective From", "To", "Effective Based On" })
                tbl.Add(HCell(h));

            foreach (var row in rows
                .OrderBy(r => includeCountry ? CN(G(r, "Country")) : "")
                .ThenBy(r => G(r, "ActionDue")))
            {
                bool isAdd = row.OldValues == null;
                string countryLabel = includeCountry ? $"{CN(G(row, "Country"))} ({G(row, "Country")})" : "";
                string effFrom = FD(row, "EffStartDate");
                string effTo = FD(row, "EffEndDate");
                if (treatAllAsDeleted)
                {
                    if (includeCountry) DC(tbl, countryLabel);
                    DC(tbl, G(row, "ActionDue")); DC(tbl, G(row, "Yr")); DC(tbl, G(row, "Mo"));
                    DC(tbl, G(row, "Dy")); DC(tbl, G(row, "Indicator"));
                    DC(tbl, G(row, "BasedOn")); DC(tbl, effFrom); DC(tbl, effTo); DC(tbl, G(row, "EffBasedOn"));
                }
                else if (treatAllAsNew || isAdd)
                {
                    if (includeCountry) YC(tbl, countryLabel);
                    YC(tbl, G(row, "ActionDue")); YC(tbl, G(row, "Yr")); YC(tbl, G(row, "Mo"));
                    YC(tbl, G(row, "Dy")); YC(tbl, G(row, "Indicator"));
                    YC(tbl, G(row, "BasedOn")); YC(tbl, effFrom); YC(tbl, effTo); YC(tbl, G(row, "EffBasedOn"));
                }
                else
                {
                    if (includeCountry) PC(tbl, countryLabel);
                    MC(tbl, row, "ActionDue"); MC(tbl, row, "Yr"); MC(tbl, row, "Mo");
                    MC(tbl, row, "Dy"); MC(tbl, row, "Indicator"); MC(tbl, row, "BasedOn");
                    MCDate(tbl, row, "EffStartDate"); MCDate(tbl, row, "EffEndDate");
                    MC(tbl, row, "EffBasedOn");
                }
            }
            AddTbl(tbl);
        }

        private void MCDate(Tbl t, RowDiff row, string col)
        {
            var v = FD(row, col);
            if (row.ChangedColumns.Contains(col)) YC(t, v); else PC(t, v);
        }

        private static string FollowUpGenLabel(string v) => v switch
        {
            "0" => "Don't Generate",
            "1" => "Response Sent Date",
            "2" => "Reminder Date",
            _ => string.IsNullOrEmpty(v) ? "" : v
        };

        // ═══════════════════════════════════════════════════════════════
        // COUNTRIES DELETED
        // ═══════════════════════════════════════════════════════════════
        private void WriteCountriesDeleted(MdbComparisonResult comp, string pfx)
        {
            var cTbl = $"{pfx}Country";
            if (!H(comp, cTbl) || !comp.TableDiffs[cTbl].DeletedRows.Any()) return;

            SectionHeader("Countries Deleted");
            foreach (var r in comp.TableDiffs[cTbl].DeletedRows.OrderBy(r => CN(G(r, "Country"))))
                _body.With(Para(indentPt: 30)
                    .With(Run($"{CN(G(r, "Country"))} ({G(r, "Country")})", size: 9, strike: true, color: Red)));
        }

        // ═══════════════════════════════════════════════════════════════
        // STRUCTURAL: Areas, Case Types, Designations
        // ═══════════════════════════════════════════════════════════════
        private void WriteStructural(MdbComparisonResult c, string pfx)
        {
            var acTbl = $"{pfx}AreaCountry";
            var acDelTbl = $"{pfx}AreaCountryDelete";
            var ctTbl = $"{pfx}CaseType";
            var desTbl = $"{pfx}DesCaseType";
            var desDelTbl = $"{pfx}DesCaseTypeDelete";

            var acDel = new List<RowDiff>();
            if (H(c, acTbl)) acDel.AddRange(c.TableDiffs[acTbl].DeletedRows);
            if (H(c, acDelTbl)) acDel.AddRange(c.TableDiffs[acDelTbl].AddedRows);
            acDel = acDel.GroupBy(r => (G(r, "Area"), G(r, "Country"))).Select(g => g.First()).ToList();
            if (acDel.Any())
            {
                SectionHeader("Area Countries Deleted");
                foreach (var g in acDel.GroupBy(r => G(r, "Area")).OrderBy(g => g.Key))
                {
                    _body.With(Para(spaceBeforePt: 4).With(Run(g.Key, bold: true, size: 10)));
                    foreach (var r in g.OrderBy(r => CN(G(r, "Country"))))
                        _body.With(Para(indentPt: 30)
                            .With(Run($"{CN(G(r, "Country"))} ({G(r, "Country")})", size: 9, strike: true, color: Red)));
                }
            }

            if (H(c, acTbl) && c.TableDiffs[acTbl].AddedRows.Any())
            {
                SectionHeader("Area Countries Added");
                foreach (var g in c.TableDiffs[acTbl].AddedRows.GroupBy(r => G(r, "Area")).OrderBy(g => g.Key))
                {
                    _body.With(Para(spaceBeforePt: 4).With(Run(g.Key, bold: true, size: 10)));
                    foreach (var r in g.OrderBy(r => CN(G(r, "Country"))))
                        _body.With(Para(indentPt: 30)
                            .With(Run($"{CN(G(r, "Country"))} ({G(r, "Country")})", size: 9, hl: true)));
                }
            }

            if (H(c, ctTbl) && c.TableDiffs[ctTbl].AddedRows.Any())
            {
                if (c.IsPatent) PageBreak();
                SectionHeader("Case Types Added");
                foreach (var r in c.TableDiffs[ctTbl].AddedRows.OrderBy(r => G(r, "CaseType")))
                {
                    var t = NewTable(new float[] { 15, 85 }, 0, black: false, null);
                    t.Add(Cell(null, null, new Paragraph(
                        new ParagraphProperties(new Indentation { Left = "300" }),
                        Run(G(r, "CaseType"), size: 9, hl: true))));
                    t.Add(Cell(null, null, CellPara(Run(G(r, "Description"), size: 9, hl: true))));
                    AddTbl(t);
                }
            }

            if (H(c, ctTbl) && c.TableDiffs[ctTbl].DeletedRows.Any())
            {
                SectionHeader("Case Types Deleted");
                foreach (var r in c.TableDiffs[ctTbl].DeletedRows.OrderBy(r => G(r, "CaseType")))
                {
                    var t = NewTable(new float[] { 15, 85 }, 0, black: false, null);
                    t.Add(Cell(null, null, new Paragraph(
                        new ParagraphProperties(new Indentation { Left = "300" }),
                        Run(G(r, "CaseType"), size: 9, strike: true, color: Red))));
                    t.Add(Cell(null, null, CellPara(Run(G(r, "Description"), size: 9, strike: true, color: Red))));
                    AddTbl(t);
                }
            }

            var desDel = new List<RowDiff>();
            if (H(c, desTbl)) desDel.AddRange(c.TableDiffs[desTbl].DeletedRows);
            if (H(c, desDelTbl)) desDel.AddRange(c.TableDiffs[desDelTbl].AddedRows);
            desDel = desDel
                .GroupBy(r => (G(r, "IntlCode"), G(r, "CaseType"), G(r, "DesCountry"), G(r, "DesCaseType")))
                .Select(g => g.First()).ToList();
            if (desDel.Any())
            {
                SectionHeader("Designation Deleted");
                WriteDesignations(desDel, added: false);
            }

            if (H(c, desTbl) && c.TableDiffs[desTbl].AddedRows.Any())
            {
                SectionHeader("Designation Added");
                WriteDesignations(c.TableDiffs[desTbl].AddedRows, added: true);
            }
        }

        private void WriteDesignations(List<RowDiff> rows, bool added)
        {
            Run Style(string s, bool bold) => added
                ? Run(s, bold: bold, size: 9, hl: true)
                : Run(s, bold: bold, size: 9, strike: true, color: Red);

            var tbl = NewTable(new float[] { 50, 50 }, 0, black: false, null, spaceBeforePt: 4);
            tbl.Add(Cell(null, null, CellPara(Run("Organization/Union", bold: true, size: 9))));
            tbl.Add(Cell(null, null, CellPara(Run("Type of filing (Case Type)", bold: true, size: 9))));

            foreach (var ioGrp in rows.GroupBy(r => G(r, "IntlCode")).OrderBy(g => CN(g.Key)))
            {
                foreach (var ctGrp in ioGrp.GroupBy(r => G(r, "CaseType")).OrderBy(g => g.Key))
                {
                    var ct = ctGrp.Key;
                    tbl.Add(Cell(null, null, Para(spaceBeforePt: 4).With(Style($"{CN(ioGrp.Key)} ({ioGrp.Key})", true))));
                    tbl.Add(Cell(null, null, Para(spaceBeforePt: 4).With(Style($"{ct} - {CD(ct)}", true))));
                    tbl.Add(Cell(null, null, CellPara(Run(added ? "Can be designated in" : "designated in", size: 9))));
                    tbl.Add(Cell(null, null, CellPara(Run("as", size: 9))));
                    foreach (var r in ctGrp.OrderBy(r => CN(G(r, "DesCountry"))))
                    {
                        tbl.Add(Cell(null, null, CellPara(Style($"{CN(G(r, "DesCountry"))} ({G(r, "DesCountry")})", false))));
                        tbl.Add(Cell(null, null, CellPara(Style(G(r, "DesCaseType"), false))));
                    }
                }
            }
            AddTbl(tbl);
        }

        private void SectionHeader(string text)
        {
            _leadingContent = true;
            _body.With(Para(spaceBeforePt: 14).With(Run(text, bold: true, size: 11, underline: true)));
        }

        // ═══════════════════════════════════════════════════════════════
        // COUNTRY LAW ADDED/MODIFIED
        // ═══════════════════════════════════════════════════════════════
        private void WriteCountryLawAddedModified(MdbComparisonResult comp, string year, string qtr,
            string clT, string dueT, string? expT, string? expDelT)
        {
            var fullBlockKeys = CountryLawBlockKeys(comp, clT, expT, expDelT);
            if (!fullBlockKeys.Any()) return;

            if (_leadingContent)
            {
                PageBreak();
                WriteTitle(year, qtr);
            }
            _body.With(Para(spaceBeforePt: 6).With(Run("Country Law Added/Modified", bold: true, size: 11, underline: true)));

            var newClKeys = new HashSet<(string, string)>();
            if (H(comp, clT))
                foreach (var r in comp.TableDiffs[clT].AddedRows)
                    newClKeys.Add((G(r, "Country"), G(r, "CaseType")));

            bool first = true;
            foreach (var (country, caseType) in fullBlockKeys.OrderBy(k => CN(k.Item1)).ThenBy(k => k.Item2))
            {
                if (!first) PageBreak();
                first = false;
                bool isNewBlock = newClKeys.Contains((country, caseType));
                WriteCountryBlock(comp, country, caseType, isNewBlock, clT, dueT, expT, expDelT);
            }
        }

        private static HashSet<(string, string)> CountryLawBlockKeys(MdbComparisonResult comp,
            string clT, string? expT, string? expDelT)
        {
            var keys = new HashSet<(string, string)>();
            void Add(IEnumerable<RowDiff>? rows)
            {
                if (rows == null) return;
                foreach (var r in rows) keys.Add((G(r, "Country"), G(r, "CaseType")));
            }
            if (H(comp, clT)) { Add(comp.TableDiffs[clT].AddedRows); Add(comp.TableDiffs[clT].ModifiedRows); }
            return keys;
        }

        private void WriteCountryBlock(MdbComparisonResult comp, string country, string caseType,
            bool isNewBlock, string clT, string dueT, string? expT, string? expDelT)
        {
            var hdr = NewTable(new float[] { 55, 45 }, 0, black: false, null, spaceBeforePt: 12);
            hdr.Add(Cell(null, null, CellPara(Run($"Country: {CN(country)} ({country})", bold: true, italic: true, size: 11, hl: isNewBlock))));
            hdr.Add(Cell(null, null, new Paragraph(
                new ParagraphProperties(new Justification { Val = JustificationValues.Right }),
                Run($"{caseType} - {CD(caseType)}", bold: true, italic: true, size: 11, hl: isNewBlock))));
            AddTbl(hdr);

            // Settings first, right under the Country / Case Type header: Country Law
            // columns the block doesn't otherwise show (flags, labels). Without this a
            // block whose only change is e.g. Calc Exp Before Issue has nothing highlighted.
            if (!isNewBlock && H(comp, clT))
            {
                var clMod = comp.TableDiffs[clT].ModifiedRows
                    .FirstOrDefault(r => G(r, "Country") == country && G(r, "CaseType") == caseType);
                if (clMod?.OldValues != null)
                {
                    var settingChanges = clMod.ChangedColumns
                        .Where(c => !string.Equals(c, "Remarks", StringComparison.OrdinalIgnoreCase))
                        .OrderBy(c => c)
                        .Select(c => $"{CountryLawLabel(c)}: {YesNo(clMod.OldValues.TryGetValue(c, out var o) ? o?.ToString() : "")} → {YesNo(G(clMod, c))}")
                        .ToList();
                    if (settingChanges.Any())
                    {
                        _body.With(Para(spaceBeforePt: 6).With(Run("Settings Changed", bold: true, size: 10, underline: true)));
                        foreach (var s in settingChanges)
                            _body.With(Para(spaceBeforePt: 2, indentPt: 20).With(Run(s, size: 9, hl: true)));
                    }
                }
            }

            if (expT != null && H(comp, expT))
            {
                var ed = comp.TableDiffs[expT];
                var added = ed.AddedRows.Where(r => G(r, "Country") == country && G(r, "CaseType") == caseType).ToList();
                var modified = ed.ModifiedRows.Where(r => G(r, "Country") == country && G(r, "CaseType") == caseType).ToList();
                var hdrPrefix = _isR8Plus ? "Expiration Terms" : "Expiration and Tax Terms";
                if (added.Any())
                {
                    _body.With(Para(spaceBeforePt: 6).With(Run($"{hdrPrefix} Added", bold: true, size: 10, underline: true)));
                    WriteExpTable(added, mode: "add");
                }
                if (modified.Any())
                {
                    _body.With(Para(spaceBeforePt: 6).With(Run($"{hdrPrefix} Modified", bold: true, size: 10, underline: true)));
                    WriteExpTable(modified, mode: "mod");
                }
            }
            if (expDelT != null && H(comp, expDelT))
            {
                var del = comp.TableDiffs[expDelT].AddedRows
                    .Where(r => G(r, "Country") == country && G(r, "CaseType") == caseType).ToList();
                if (del.Any())
                {
                    var hdrPrefix = _isR8Plus ? "Expiration Terms" : "Expiration and Tax Terms";
                    _body.With(Para(spaceBeforePt: 6).With(Run($"{hdrPrefix} Deleted", bold: true, size: 10, underline: true)));
                    WriteExpTable(del, mode: "del");
                }
            }

            if (H(comp, dueT))
            {
                var dd = comp.TableDiffs[dueT];
                bool Matches(RowDiff r) => G(r, "Country") == country && G(r, "CaseType") == caseType;
                var addMod = dd.AddedRows.Where(Matches).Concat(dd.ModifiedRows.Where(Matches)).ToList();
                var deleted = dd.DeletedRows.Where(Matches).ToList();

                if (addMod.Any() || deleted.Any())
                    _body.With(Para(spaceBeforePt: 6).With(Run("Law Actions", bold: true, size: 10, underline: true)));
                if (addMod.Any())
                    WriteActionDueTable(addMod, treatAllAsNew: isNewBlock, marginLeft: 10);
                if (deleted.Any())
                {
                    _body.With(Para(spaceBeforePt: 4, indentPt: 10).With(Run("Deleted:", italic: true, size: 9)));
                    WriteActionDueTable(deleted, treatAllAsDeleted: true, marginLeft: 10);
                }
            }

            if (H(comp, clT))
            {
                var cd = comp.TableDiffs[clT];
                var clRow = cd.AddedRows.Concat(cd.ModifiedRows)
                    .FirstOrDefault(r => G(r, "Country") == country && G(r, "CaseType") == caseType);

                if (clRow != null && !string.IsNullOrWhiteSpace(G(clRow, "Remarks")))
                {
                    _body.With(Para(spaceBeforePt: 8).With(Run("Law Highlights", bold: true, size: 10, underline: true)));
                    var remarks = G(clRow, "Remarks");
                    if (isNewBlock || clRow.OldValues == null || !clRow.ChangedColumns.Contains("Remarks"))
                    {
                        var rP = Para(spaceBeforePt: 3, indentPt: 20);
                        rP.With(isNewBlock ? Run(remarks, size: 9, hl: true, underline: true) : Run(remarks, size: 9));
                        _body.With(rP);
                    }
                    else
                    {
                        var old = clRow.OldValues.ContainsKey("Remarks") ? clRow.OldValues["Remarks"]?.ToString() ?? "" : "";
                        var p = InlineDiff(old, remarks);
                        p.ParagraphProperties ??= new ParagraphProperties();
                        p.ParagraphProperties.With(new SpacingBetweenLines { Before = "60" });
                        p.ParagraphProperties.With(new Indentation { Left = "400" });
                        _body.With(p);
                    }
                }
            }
        }

        private static string CountryLawLabel(string col) => col switch
        {
            "CalcExpirBeforeIssue" => "Calculate Expiration Before Issue",
            "AutoGenDesCtry" => "Auto Generate Designated Country",
            "AutoUpdtDesPatRecs" => "Auto Update Designated Patent Records",
            "AutoUpdtDesTmkRecs" => "Auto Update Designated Trademark Records",
            "LabelTaxSched" => "Label Tax Schedule",
            "Agent" => "Agent",
            _ => System.Text.RegularExpressions.Regex.Replace(col, "(?<=[a-z])(?=[A-Z])", " ")
        };

        // Yr / Mo / Dy of an expiration or tax term, spaced apart so the three
        // numbers read as separate values ("25    6    0", not "25 6 0").
        private static string Terms(RowDiff r) => $"{G(r, "Yr")}     {G(r, "Mo")}     {G(r, "Dy")}";

        private static string YesNo(string? v) => v switch
        {
            null or "" => "(blank)",
            _ when bool.TryParse(v, out var b) => b ? "Yes" : "No",
            _ => v
        };

        // Expiration & Tax Terms table (headers aligned to the data columns:
        // Type, Based On, Terms (y-m), Effective For, from, to).
        private void WriteExpTable(List<RowDiff> rows, string mode)
        {
            bool isMod = mode == "mod", isDel = mode == "del";
            var tbl = NewTable(new float[] { 12, 20, 16, 20, 16, 16 }, 10, black: false, null, spaceBeforePt: 3);

            foreach (var h in new[] { "Type", "Based On", "Terms (y-m-d)", "Effective For", "from", "to" })
                tbl.Add(Cell(null, null, CellPara(Run(h, bold: true, size: 9))));

            foreach (var row in rows.OrderBy(r => G(r, "Type")))
            {
                var typ = G(row, "Type");
                var bon = G(row, "BasedOn");
                // Include Dy in the term. It's a non-key body column, so a
                // day-only change registers as "Modified"; leaving it off the
                // display (previously "y-m") rendered that row with no highlighted
                // cell, making a real change look like an unchanged row.
                var terms = Terms(row);
                var eff = G(row, "EffBasedOn");
                var from = FD(row, "EffStartDate");
                var to = FD(row, "EffEndDate");

                if (isDel)
                {
                    NBCellDel(tbl, typ); NBCellDel(tbl, bon); NBCellDel(tbl, terms);
                    NBCellDel(tbl, eff); NBCellDel(tbl, from); NBCellDel(tbl, to);
                }
                else if (isMod)
                {
                    bool Ch(params string[] c) => c.Any(x => row.ChangedColumns.Contains(x));
                    void Cell2(string v, bool y) { if (y) NBCellY(tbl, v); else NBCell(tbl, v); }
                    Cell2(typ, Ch("Type"));
                    Cell2(bon, Ch("BasedOn"));
                    Cell2(terms, Ch("Yr", "Mo", "Dy"));
                    Cell2(eff, Ch("EffBasedOn"));
                    Cell2(from, Ch("EffStartDate"));
                    Cell2(to, Ch("EffEndDate"));
                }
                else
                {
                    NBCellY(tbl, typ); NBCellY(tbl, bon); NBCellY(tbl, terms);
                    NBCellY(tbl, eff); NBCellY(tbl, from); NBCellY(tbl, to);
                }
            }
            AddTbl(tbl);
        }

        // ═══════════════════════════════════════════════════════════════
        // ORPHAN LAW ACTIONS
        // ═══════════════════════════════════════════════════════════════
        private void WriteOrphanLawActions(MdbComparisonResult comp, string clT, string dueT, string? expT, string? expDelT)
        {
            if (!H(comp, dueT)) return;
            var dd = comp.TableDiffs[dueT];
            var fullBlockKeys = CountryLawBlockKeys(comp, clT, expT, expDelT);

            bool IsOrphan(RowDiff r) => !fullBlockKeys.Contains((G(r, "Country"), G(r, "CaseType")));
            var orphanAdd = dd.AddedRows.Where(IsOrphan).ToList();
            // Only surface a modified row when a column this compact table actually
            // shows changed. CountryDue also carries columns this table doesn't
            // display (EffBasedOn, Recurring, CPIAction, Calculate, MultipleBasedOn);
            // a change confined to those would otherwise render a row with nothing
            // highlighted — indistinguishable from an unchanged row.
            var orphanDisplayCols = new[] { "ActionDue", "Indicator", "BasedOn", "Yr", "Mo", "Dy" };
            var orphanMod = dd.ModifiedRows.Where(IsOrphan)
                .Where(r => orphanDisplayCols.Any(c => r.ChangedColumns.Contains(c))).ToList();
            var orphanDel = dd.DeletedRows.Where(IsOrphan).ToList();
            if (!orphanAdd.Any() && !orphanMod.Any() && !orphanDel.Any()) return;

            EnsureOrphanBreak();
            _body.With(Para(spaceBeforePt: 6).With(Run("Other Law Action Changes", bold: true, size: 12, underline: true)));
            _body.With(Para(spaceBeforePt: 4).With(Run("The following law action changes have no corresponding Law Highlights changes.", size: 9)));

            var tbl = NewTable(new float[] { 17, 9, 27, 14, 8, 8, 8 }, 0, black: false, LightGray, spaceBeforePt: 6);
            foreach (var h in new[] { "Country", "Case", "Action Due (Indicator)", "Based On", "Yr", "Mo", "Dy" })
                tbl.Add(Cell(HdrBg, null, CellPara(Run(h, bold: true, size: 8))));

            void Row(RowDiff r, string mode)
            {
                bool isMod = mode == "mod", isDel = mode == "del", isAdd = mode == "add";
                bool Ch(params string[] cols) => isAdd || (isMod && cols.Any(c => r.ChangedColumns.Contains(c)));
                void C(string v, bool highlight)
                {
                    var run = isDel ? Run(v ?? "", size: 8, strike: true, color: Red) : Run(v ?? "", size: 8);
                    tbl.Add(Cell(highlight && !isDel ? Yellow : null, null, CellPara(run)));
                }
                C($"{CN(G(r, "Country"))} ({G(r, "Country")})", false);
                C(G(r, "CaseType"), false);
                C($"{G(r, "ActionDue")} ({G(r, "Indicator")})", Ch("ActionDue", "Indicator"));
                C(G(r, "BasedOn"), Ch("BasedOn"));
                C(G(r, "Yr"), Ch("Yr"));
                C(G(r, "Mo"), Ch("Mo"));
                C(G(r, "Dy"), Ch("Dy"));
            }

            foreach (var r in orphanAdd.OrderBy(r => CN(G(r, "Country"))).ThenBy(r => G(r, "CaseType")).ThenBy(r => G(r, "ActionDue"))) Row(r, "add");
            foreach (var r in orphanMod.OrderBy(r => CN(G(r, "Country"))).ThenBy(r => G(r, "CaseType")).ThenBy(r => G(r, "ActionDue"))) Row(r, "mod");
            foreach (var r in orphanDel.OrderBy(r => CN(G(r, "Country"))).ThenBy(r => G(r, "CaseType")).ThenBy(r => G(r, "ActionDue"))) Row(r, "del");

            AddTbl(tbl);
        }

        // ═══════════════════════════════════════════════════════════════
        // ORPHAN EXPIRATION / TAX TERMS
        // Expiration changes for a Country/Case Type that has no Country Law block
        // (its Country Law row didn't change) — otherwise they'd appear nowhere.
        // ═══════════════════════════════════════════════════════════════
        private void WriteOrphanExpirations(MdbComparisonResult comp, string clT, string? expT, string? expDelT)
        {
            var fullBlockKeys = CountryLawBlockKeys(comp, clT, expT, expDelT);
            bool IsOrphan(RowDiff r) => !fullBlockKeys.Contains((G(r, "Country"), G(r, "CaseType")));

            var expCols = new[] { "Type", "BasedOn", "Yr", "Mo", "Dy", "EffBasedOn", "EffStartDate", "EffEndDate" };
            var add = expT != null && H(comp, expT) ? comp.TableDiffs[expT].AddedRows.Where(IsOrphan).ToList() : new();
            var mod = expT != null && H(comp, expT)
                ? comp.TableDiffs[expT].ModifiedRows.Where(IsOrphan).Where(r => expCols.Any(c => r.ChangedColumns.Contains(c))).ToList()
                : new();
            // Deleted terms are rows added to the ExpDelete table (same as inside a block)
            var del = expDelT != null && H(comp, expDelT) ? comp.TableDiffs[expDelT].AddedRows.Where(IsOrphan).ToList() : new();
            if (!add.Any() && !mod.Any() && !del.Any()) return;

            EnsureOrphanBreak();
            var title = _isR8Plus ? "Other Expiration Term Changes" : "Other Expiration and Tax Term Changes";
            _body.With(Para(spaceBeforePt: 12).With(Run(title, bold: true, size: 12, underline: true)));
            _body.With(Para(spaceBeforePt: 4).With(Run("The following expiration changes have no corresponding Law Highlights changes.", size: 9)));

            var tbl = NewTable(new float[] { 17, 7, 11, 14, 11, 14, 13, 13 }, 0, black: false, LightGray, spaceBeforePt: 6);
            foreach (var h in new[] { "Country", "Case", "Type", "Based On", "Terms (y-m-d)", "Effective For", "from", "to" })
                tbl.Add(Cell(HdrBg, null, CellPara(Run(h, bold: true, size: 8))));

            void Row(RowDiff r, string mode)
            {
                bool isDel = mode == "del", isAdd = mode == "add";
                bool Ch(params string[] cols) => isAdd || (mode == "mod" && cols.Any(c => r.ChangedColumns.Contains(c)));
                void C(string v, bool highlight)
                {
                    var run = isDel ? Run(v ?? "", size: 8, strike: true, color: Red) : Run(v ?? "", size: 8);
                    tbl.Add(Cell(highlight && !isDel ? Yellow : null, null, CellPara(run)));
                }
                C($"{CN(G(r, "Country"))} ({G(r, "Country")})", false);
                C(G(r, "CaseType"), false);
                C(G(r, "Type"), Ch("Type"));
                C(G(r, "BasedOn"), Ch("BasedOn"));
                C(Terms(r), Ch("Yr", "Mo", "Dy"));
                C(G(r, "EffBasedOn"), Ch("EffBasedOn"));
                C(FD(r, "EffStartDate"), Ch("EffStartDate"));
                C(FD(r, "EffEndDate"), Ch("EffEndDate"));
            }

            IEnumerable<RowDiff> Sort(List<RowDiff> rows) => rows.OrderBy(r => CN(G(r, "Country"))).ThenBy(r => G(r, "CaseType")).ThenBy(r => G(r, "Type"));
            foreach (var r in Sort(add)) Row(r, "add");
            foreach (var r in Sort(mod)) Row(r, "mod");
            foreach (var r in Sort(del)) Row(r, "del");
            AddTbl(tbl);
        }

        private void EnsureOrphanBreak()
        {
            if (_orphanBreakAdded) return;
            PageBreak();
            _orphanBreakAdded = true;
        }

        // ═══════════════════════════════════════════════════════════════
        // COUNTRY LAW DELETED
        // ═══════════════════════════════════════════════════════════════
        private void WriteCountryLawDeleted(MdbComparisonResult comp, string clT)
        {
            if (!H(comp, clT) || !comp.TableDiffs[clT].DeletedRows.Any()) return;
            _body.With(Para(spaceBeforePt: 16).With(Run("Country Law Deleted", bold: true, size: 12, underline: true)));
            foreach (var r in comp.TableDiffs[clT].DeletedRows.OrderBy(r => CN(G(r, "Country"))).ThenBy(r => G(r, "CaseType")))
                _body.With(Para(indentPt: 10)
                    .With(Run($"Country: {CN(G(r, "Country"))} ({G(r, "Country")})     {G(r, "CaseType")} - {CD(G(r, "CaseType"))}", size: 10)));
        }

        // ═══════════════════════════════════════════════════════════════
        // INLINE REMARKS DIFF (word-level, same algorithm as the PDF service)
        // ═══════════════════════════════════════════════════════════════
        // Added words: yellow + underline. Removed words: red strikethrough, placed
        // where they used to be — otherwise a deletion-only edit renders as plain text.
        private Paragraph InlineDiff(string oldText, string newText)
        {
            var p = new Paragraph();
            foreach (var (text, kind) in WordDiffWithDeletions(oldText, newText))
                p.With(kind switch
                {
                    1 => Run(text, size: 9, hl: true, underline: true),
                    2 => Run(text, size: 9, strike: true, color: Red),
                    _ => Run(text, size: 9)
                });
            return p;
        }

        // kind: 0 = unchanged, 1 = added, 2 = removed.
        //
        // Move-aware word diff. Text that is still anywhere in the new remark is never
        // shown as deleted — even if it moved to another paragraph, or lines were
        // merged/split (e.g. "Opposition:" + "Within 3 months…" becoming one line).
        //  1. Phrases of 5+ words common to both sides are matched wherever they are
        //     (longest first), ignoring line breaks.
        //  2. Whole old lines of 1-3 words ("Use:", "Duration:") are matched to the same
        //     words anywhere in the new text.
        //  3. Between in-order matches, the remaining words are aligned with an LCS
        //     (picks up small edits inside a sentence). Isolated common words ("the",
        //     "of") only count when the two stretches are mostly alike, so unrelated
        //     sentences don't get sprinkled with matches.
        // The new text is rendered in its own layout: matched words plain, unmatched
        // words highlighted, and each run of removed old words struck through as one
        // block just before the added text that replaces it.
        internal static List<(string text, int kind)> WordDiffWithDeletions(string? oldText, string? newText)
        {
            var result = new List<(string text, int kind)>();
            void Add(string t, int kind)
            {
                if (t.Length == 0) return;
                if (result.Count > 0 && result[^1].kind == kind) result[^1] = (result[^1].text + t, kind);
                else result.Add((t, kind));
            }
            static string Clean(string? s) => (s ?? "").Replace("\r\n", "\n").Replace("\r", "\n");
            static string CollapseBlank(string s) => System.Text.RegularExpressions.Regex.Replace(s, @"\s*\n\s*", "\n");

            var oTok = Tokenize(Clean(oldText));
            var nTok = Tokenize(Clean(newText));
            var oW = Enumerable.Range(0, oTok.Count).Where(i => !string.IsNullOrWhiteSpace(oTok[i])).ToList();
            var nW = Enumerable.Range(0, nTok.Count).Where(i => !string.IsNullOrWhiteSpace(nTok[i])).ToList();
            var o = oW.Select(i => oTok[i]).ToList();
            var n = nW.Select(i => nTok[i]).ToList();

            if (n.Count == 0) { Add(CollapseBlank(string.Concat(oTok)).Trim(), 2); return result; }
            if (o.Count == 0) { Add(string.Concat(nTok), 1); return result; }

            var oMatch = Enumerable.Repeat(-1, o.Count).ToArray(); // old word -> new word
            var nMatch = Enumerable.Repeat(-1, n.Count).ToArray(); // new word -> old word
            void Link(int oi, int ni) { oMatch[oi] = ni; nMatch[ni] = oi; }
            static int[] LineIds(List<string> tok, List<int> words)
            {
                var ids = new int[words.Count];
                for (int k = 1; k < words.Count; k++)
                    ids[k] = ids[k - 1] + (LineBreakBetween(tok, words[k - 1], words[k]) ? 1 : 0);
                return ids;
            }
            var oLine = LineIds(oTok, oW);
            var nLine = LineIds(nTok, nW);

            // ── 1) longest common phrases, anywhere ────────────────────────
            const int MinPhrase = 5;
            while (true)
            {
                int best = 0, bestO = -1, bestN = -1;
                var prev = new int[n.Count + 1];
                var cur = new int[n.Count + 1];
                for (int i = 0; i < o.Count; i++)
                {
                    for (int j = 0; j < n.Count; j++)
                    {
                        // A phrase never crosses a line break on either side, so a long
                        // tail ("…registration. / Renewal Requirements: …") can't steal
                        // the last word of a line that belongs with a different line.
                        bool same = oMatch[i] < 0 && nMatch[j] < 0 && o[i] == n[j];
                        bool cont = i > 0 && j > 0 && oLine[i] == oLine[i - 1] && nLine[j] == nLine[j - 1];
                        cur[j + 1] = same ? (cont ? prev[j] + 1 : 1) : 0;
                        if (cur[j + 1] > best) { best = cur[j + 1]; bestO = i; bestN = j; }
                    }
                    (prev, cur) = (cur, prev);
                }
                if (best < MinPhrase) break;
                for (int k = 0; k < best; k++) Link(bestO - k, bestN - k);
            }

            // ── 2) short whole old lines (headings like "Use:") ────────────
            {
                int start = 0;
                for (int w = 0; w <= o.Count; w++)
                {
                    bool lineEnd = w == o.Count || (w > 0 && LineBreakBetween(oTok, oW[w - 1], oW[w]));
                    if (!lineEnd || w == 0) continue;
                    int len = w - start;
                    if (len <= 3 && Enumerable.Range(start, len).All(k => oMatch[k] < 0))
                    {
                        for (int j = 0; j + len <= n.Count; j++)
                        {
                            if (Enumerable.Range(0, len).All(k => nMatch[j + k] < 0 && n[j + k] == o[start + k]))
                            {
                                for (int k = 0; k < len; k++) Link(start + k, j + k);
                                break;
                            }
                        }
                    }
                    start = w;
                }
            }

            // ── 3) fill gaps between in-order matches with an LCS ──────────
            {
                var anchors = Enumerable.Range(0, n.Count).Where(j => nMatch[j] >= 0)
                    .Select(j => (oi: nMatch[j], ni: j)).ToList();
                var bounds = new List<(int oi, int ni)> { (-1, -1) };
                foreach (var a in anchors) if (a.oi > bounds[^1].oi) bounds.Add(a);
                bounds.Add((o.Count, n.Count));
                for (int b = 0; b + 1 < bounds.Count; b++)
                {
                    var (o1, n1) = bounds[b];
                    var (o2, n2) = bounds[b + 1];
                    var go = Enumerable.Range(o1 + 1, Math.Max(0, o2 - o1 - 1)).Where(i => oMatch[i] < 0).ToList();
                    var gn = Enumerable.Range(n1 + 1, Math.Max(0, n2 - n1 - 1)).Where(j => nMatch[j] < 0).ToList();
                    if (go.Count == 0 || gn.Count == 0) continue;
                    // Align on words with trailing punctuation ignored ("years" ~ "years."),
                    // but only link words that are identical — a punctuation change still
                    // shows as an edit, it just no longer breaks the alignment.
                    static string Loose(string w) => w.TrimEnd('.', ',', ';', ':', ')');
                    var m = LcsMatch(go.Select(i => Loose(o[i])).ToList(), gn.Select(j => Loose(n[j])).ToList());
                    int common = m.Count(x => x >= 0);
                    bool alike = (double)common / Math.Max(go.Count, gn.Count) >= 0.5;
                    for (int j = 0; j < m.Length; j++)
                    {
                        if (m[j] < 0) continue;
                        if (!alike)
                        {
                            // keep only runs of 3+ consecutive matches
                            int s = j, e = j;
                            while (s > 0 && m[s - 1] >= 0 && m[s - 1] == m[s] - 1) s--;
                            while (e < m.Length - 1 && m[e + 1] >= 0 && m[e + 1] == m[e] + 1) e++;
                            if (e - s + 1 < 3) continue;
                        }
                        if (o[go[m[j]]] == n[gn[j]]) Link(go[m[j]], gn[j]);
                    }
                }
            }

            // ── place each run of removed old words ────────────────────────
            var delAt = new SortedDictionary<int, List<(int from, int to)>>(); // new-word index -> old runs
            for (int i = 0; i < o.Count;)
            {
                if (oMatch[i] >= 0) { i++; continue; }
                int a = i;
                while (i < o.Count && oMatch[i] < 0) i++;
                int b = i - 1;

                int at;
                int next = Enumerable.Range(b + 1, o.Count - b - 1).FirstOrDefault(k => oMatch[k] >= 0, -1);
                int prevM = a > 0 ? Enumerable.Range(0, a).LastOrDefault(k => oMatch[k] >= 0, -1) : -1;
                if (next >= 0)
                {
                    // before the added text that leads up to the next surviving word
                    at = oMatch[next];
                    while (at > 0 && nMatch[at - 1] < 0) at--;
                }
                else if (prevM >= 0) at = oMatch[prevM] + 1;
                else at = 0;
                if (!delAt.TryGetValue(at, out var list)) delAt[at] = list = new List<(int, int)>();
                list.Add((a, b));
            }

            string OldRunText(int a, int b) =>
                CollapseBlank(string.Concat(oTok.Skip(oW[a]).Take(oW[b] - oW[a] + 1)));
            bool OldRunStartsLine(int a) => a == 0 || LineBreakBetween(oTok, oW[a - 1], oW[a]);

            void EmitDeleted(int at, bool atLineStart)
            {
                if (!delAt.TryGetValue(at, out var runs)) return;
                foreach (var (a, b) in runs.OrderBy(r => r.from))
                {
                    if (at == n.Count && result.Count > 0)
                    {
                        // trailing deletion: own line if it was its own line before
                        bool endsWithNl = result[^1].text.EndsWith("\n");
                        if (!endsWithNl) Add(OldRunStartsLine(a) ? "\n" : " ", 0);
                        Add(OldRunText(a, b), 2);
                    }
                    else
                    {
                        Add(OldRunText(a, b), 2);
                        // Own line only when the removed words were a whole line's tail
                        // ("The state union" → "The State Union …" stays inline).
                        bool endedLine = b == o.Count - 1 || LineBreakBetween(oTok, oW[b], oW[b + 1]);
                        Add(atLineStart && endedLine ? "\n" : " ", 0);
                    }
                }
            }

            // ── render the new text ───────────────────────────────────────
            int wIdx = 0;
            for (int t = 0; t < nTok.Count; t++)
            {
                var tok = nTok[t];
                if (string.IsNullOrWhiteSpace(tok))
                {
                    bool prevAdded = wIdx > 0 && nMatch[wIdx - 1] < 0;
                    bool nextAdded = wIdx < n.Count && nMatch[wIdx] < 0 && !delAt.ContainsKey(wIdx);
                    Add(tok, prevAdded && nextAdded && !tok.Contains('\n') ? 1 : 0);
                    continue;
                }
                bool lineStart = t == 0 || nTok[t - 1].Contains('\n');
                EmitDeleted(wIdx, lineStart);
                Add(tok, nMatch[wIdx] < 0 ? 1 : 0);
                wIdx++;
            }
            EmitDeleted(n.Count, false);
            return result;
        }

        private static bool LineBreakBetween(List<string> tokens, int fromTok, int toTok)
        {
            for (int t = fromTok + 1; t < toTok; t++)
                if (tokens[t].Contains('\n')) return true;
            return false;
        }

        // LCS alignment: for each b index, the matched a index (-1 = unmatched).
        private static int[] LcsMatch(List<string> a, List<string> b)
        {
            int n = a.Count, m = b.Count;
            var match = Enumerable.Repeat(-1, m).ToArray();
            if (n == 0 || m == 0) return match;
            var dp = new int[n + 1, m + 1];
            for (int i = n - 1; i >= 0; i--)
                for (int j = m - 1; j >= 0; j--)
                    dp[i, j] = a[i] == b[j] ? dp[i + 1, j + 1] + 1 : Math.Max(dp[i + 1, j], dp[i, j + 1]);
            for (int i = 0, j = 0; i < n && j < m;)
            {
                if (a[i] == b[j]) { match[j] = i; i++; j++; }
                else if (dp[i + 1, j] >= dp[i, j + 1]) i++;
                else j++;
            }
            return match;
        }

        private static List<(string text, bool changed)> WordDiffSegments(string? oldText, string? newText)
        {
            var oldTokens = Tokenize(oldText);
            var newTokens = Tokenize(newText);
            if (newTokens.Count == 0) return new List<(string, bool)>();

            var inLcs = LongestCommonSubsequence(oldTokens, newTokens);
            var changed = new bool[newTokens.Count];

            int totalNonWs = 0, matchedNonWs = 0;
            for (int i = 0; i < newTokens.Count; i++)
            {
                if (string.IsNullOrWhiteSpace(newTokens[i])) continue;
                totalNonWs++;
                if (inLcs[i]) matchedNonWs++;
            }
            bool mostlyRewritten = oldTokens.Count == 0 || (totalNonWs > 0 && matchedNonWs * 2 < totalNonWs);

            if (mostlyRewritten)
            {
                for (int i = 0; i < newTokens.Count; i++) changed[i] = true;
            }
            else
            {
                for (int i = 0; i < newTokens.Count; i++) changed[i] = !inLcs[i];

                const int MAX_GAP_NON_WS = 5;
                int k = 0;
                while (k < newTokens.Count)
                {
                    if (changed[k]) { k++; continue; }
                    int start = k, nonWs = 0;
                    while (k < newTokens.Count && !changed[k])
                    {
                        if (!string.IsNullOrWhiteSpace(newTokens[k])) nonWs++;
                        k++;
                    }
                    int end = k;
                    bool sandwiched = start > 0 && end < newTokens.Count;
                    if (sandwiched && nonWs > 0 && nonWs <= MAX_GAP_NON_WS)
                        for (int j = start; j < end; j++) changed[j] = true;
                }
            }

            for (int i = 0; i < newTokens.Count; i++)
            {
                if (!changed[i] || !string.IsNullOrWhiteSpace(newTokens[i])) continue;
                bool leftHl = i > 0 && changed[i - 1] && !string.IsNullOrWhiteSpace(newTokens[i - 1]);
                bool rightHl = i < newTokens.Count - 1 && changed[i + 1] && !string.IsNullOrWhiteSpace(newTokens[i + 1]);
                if (!(leftHl && rightHl)) changed[i] = false;
            }

            var segments = new List<(string, bool)>();
            var sb = new System.Text.StringBuilder();
            bool? state = null;
            for (int i = 0; i < newTokens.Count; i++)
            {
                if (state != changed[i])
                {
                    if (sb.Length > 0) { segments.Add((sb.ToString(), state == true)); sb.Clear(); }
                    state = changed[i];
                }
                sb.Append(newTokens[i]);
            }
            if (sb.Length > 0) segments.Add((sb.ToString(), state == true));
            return segments;
        }

        private static bool IsR8PlusName(string? name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            var matches = System.Text.RegularExpressions.Regex.Matches(name, @"R(\d+)");
            if (matches.Count == 0) return false;
            foreach (System.Text.RegularExpressions.Match m in matches)
                if (!int.TryParse(m.Groups[1].Value, out var n) || n < 8) return false;
            return true;
        }

        private static List<string> Tokenize(string? s) =>
            string.IsNullOrEmpty(s)
                ? new List<string>()
                : System.Text.RegularExpressions.Regex.Matches(s, @"\s+|\S+")
                    .Cast<System.Text.RegularExpressions.Match>().Select(m => m.Value).ToList();

        private static bool[] LongestCommonSubsequence(List<string> oldTokens, List<string> newTokens)
        {
            int n = oldTokens.Count, m = newTokens.Count;
            var inLcs = new bool[m];
            if (n == 0 || m == 0) return inLcs;
            var dp = new int[n + 1, m + 1];
            for (int i = 1; i <= n; i++)
                for (int j = 1; j <= m; j++)
                    dp[i, j] = oldTokens[i - 1] == newTokens[j - 1]
                        ? dp[i - 1, j - 1] + 1
                        : Math.Max(dp[i - 1, j], dp[i, j - 1]);
            int ii = n, jj = m;
            while (ii > 0 && jj > 0)
            {
                if (oldTokens[ii - 1] == newTokens[jj - 1]) { inLcs[jj - 1] = true; ii--; jj--; }
                else if (dp[ii - 1, jj] >= dp[ii, jj - 1]) ii--;
                else jj--;
            }
            return inLcs;
        }

        // ═══════════════════════════════════════════════════════════════
        // DATA HELPERS
        // ═══════════════════════════════════════════════════════════════
        private static string G(RowDiff r, string c) => r.Values.ContainsKey(c) ? r.Values[c]?.ToString() ?? "" : "";
        private string CN(string c) => _cn.ContainsKey(c) ? _cn[c] : c;
        private string CD(string c) => _ctd.ContainsKey(c) ? _ctd[c] : c;
        private static string FD(RowDiff r, string c)
        {
            var v = G(r, c);
            return DateTime.TryParse(v, out var d) ? d.ToString("M/d/yyyy") : v;
        }
        private static bool H(MdbComparisonResult c, string t) => c.TableDiffs.ContainsKey(t);

        // ═══════════════════════════════════════════════════════════════
        // OPENXML PRIMITIVES
        // ═══════════════════════════════════════════════════════════════
        private static Run Run(string s, bool bold = false, bool italic = false, float size = 9,
            string? color = null, bool underline = false, bool strike = false, bool hl = false, string? shadeFill = null)
        {
            var rp = new RunProperties();
            rp.With(new RunFonts { Ascii = FontName, HighAnsi = FontName });
            if (bold) rp.With(new Bold());
            if (italic) rp.With(new Italic());
            if (strike) rp.With(new Strike());
            if (color != null) rp.With(new Color { Val = color });
            rp.With(new FontSize { Val = ((int)(size * 2)).ToString() });
            if (hl) rp.With(new Highlight { Val = HighlightColorValues.Yellow });
            if (underline) rp.With(new Underline { Val = UnderlineValues.Single });
            if (shadeFill != null) rp.With(new Shading { Val = ShadingPatternValues.Clear, Color = "auto", Fill = shadeFill });

            var run = new Run(rp);
            // Preserve the original formatting of multi-line / tabbed text (e.g.
            // Remarks and Law Highlights): a bare <w:t> collapses newlines and tabs,
            // so emit <w:br/> per line break and <w:tab/> per tab. Single-line values
            // produce exactly one <w:t>, unchanged from before.
            var text = (s ?? "").Replace("\r\n", "\n").Replace("\r", "\n");
            bool firstLine = true;
            foreach (var line in text.Split('\n'))
            {
                if (!firstLine) run.With(new Break());
                firstLine = false;
                bool firstTab = true;
                foreach (var seg in line.Split('\t'))
                {
                    if (!firstTab) run.With(new TabChar());
                    firstTab = false;
                    run.With(new Text(seg) { Space = SpaceProcessingModeValues.Preserve });
                }
            }
            return run;
        }

        private static Paragraph Para(float spaceBeforePt = 0, float indentPt = 0, JustificationValues? jc = null,
            bool boxBorder = false, string? shadeFill = null)
        {
            var p = new Paragraph();
            var pp = new ParagraphProperties();
            if (boxBorder)
                pp.With(new ParagraphBorders(
                    new TopBorder { Val = BorderValues.Single, Size = 4, Color = "808080", Space = 4 },
                    new LeftBorder { Val = BorderValues.Single, Size = 4, Color = "808080", Space = 4 },
                    new BottomBorder { Val = BorderValues.Single, Size = 4, Color = "808080", Space = 4 },
                    new RightBorder { Val = BorderValues.Single, Size = 4, Color = "808080", Space = 4 }));
            if (shadeFill != null) pp.With(new Shading { Val = ShadingPatternValues.Clear, Color = "auto", Fill = shadeFill });
            if (spaceBeforePt > 0) pp.With(new SpacingBetweenLines { Before = ((int)(spaceBeforePt * 20)).ToString() });
            if (indentPt > 0) pp.With(new Indentation { Left = ((int)(indentPt * 20)).ToString() });
            if (jc != null) pp.With(new Justification { Val = jc.Value });
            if (pp.HasChildren) p.With(pp);
            return p;
        }

        private static Paragraph CellPara(params Run[] runs)
        {
            var p = new Paragraph();
            foreach (var r in runs) p.With(r);
            return p;
        }

        private void PageBreak() => _body.With(new Paragraph(new Run(new Break { Type = BreakValues.Page })));

        private void HL() =>
            _body.With(new Paragraph(new ParagraphProperties(
                new ParagraphBorders(new BottomBorder { Val = BorderValues.Single, Size = 4, Color = LightGray, Space = 1 }),
                new SpacingBetweenLines { Before = "80", After = "80" })));

        // ── Tables ──────────────────────────────────────────────────────
        private sealed class Tbl
        {
            public readonly Table Table;
            private readonly int[] _w;
            private int _i;
            private TableRow? _row;
            public Tbl(Table t, int[] w) { Table = t; _w = w; }
            public void Add(TableCell cell)
            {
                if (_row == null || _i >= _w.Length) { _row = new TableRow(); Table.With(_row); _i = 0; }
                var pr = cell.GetFirstChild<TableCellProperties>();
                if (pr == null) { pr = new TableCellProperties(); cell.InsertAt(pr, 0); }
                pr.InsertAt(new TableCellWidth { Type = TableWidthUnitValues.Dxa, Width = _w[_i].ToString() }, 0);
                _row.With(cell);
                _i++;
            }
        }

        private static Tbl NewTable(float[] pct, float marginLeftPt, bool black, string? borderColor, float spaceBeforePt = 0)
        {
            int indent = (int)(marginLeftPt * 20);
            int usable = ContentWidth - indent;
            var widths = new int[pct.Length];
            for (int i = 0; i < pct.Length; i++) widths[i] = (int)(pct[i] / 100f * usable);

            var t = new Table();
            var tp = new TableProperties();
            tp.With(new TableWidth { Type = TableWidthUnitValues.Dxa, Width = widths.Sum().ToString() });
            if (indent > 0) tp.With(new TableIndentation { Type = TableWidthUnitValues.Dxa, Width = indent });
            if (borderColor != null) tp.With(Borders(borderColor, 4));
            tp.With(new TableLayout { Type = TableLayoutValues.Fixed });
            t.With(tp);

            var grid = new TableGrid();
            foreach (var w in widths) grid.With(new GridColumn { Width = ((uint)w).ToString() });
            t.With(grid);

            var tbl = new Tbl(t, widths);
            // spacing handled by an empty paragraph before the table if requested
            if (spaceBeforePt > 0) { /* spacing added by caller context via AddTbl's leading paragraph */ }
            return tbl;
        }

        private static TableBorders Borders(string color, uint size) => new TableBorders(
            new TopBorder { Val = BorderValues.Single, Size = size, Color = color, Space = 0 },
            new LeftBorder { Val = BorderValues.Single, Size = size, Color = color, Space = 0 },
            new BottomBorder { Val = BorderValues.Single, Size = size, Color = color, Space = 0 },
            new RightBorder { Val = BorderValues.Single, Size = size, Color = color, Space = 0 },
            new InsideHorizontalBorder { Val = BorderValues.Single, Size = size, Color = color, Space = 0 },
            new InsideVerticalBorder { Val = BorderValues.Single, Size = size, Color = color, Space = 0 });

        // Append a table to the body, wrapped by empty paragraphs so consecutive
        // tables don't merge (Word merges adjacent tables with no paragraph between).
        private void AddTbl(Tbl tbl)
        {
            _body.With(tbl.Table);
            _body.With(new Paragraph());
        }

        private static TableCell Cell(string? shadeFill, TableVerticalAlignmentValues? valign, params OpenXmlElement[] content)
        {
            var c = new TableCell();
            var pr = new TableCellProperties();
            if (shadeFill != null) pr.With(new Shading { Val = ShadingPatternValues.Clear, Color = "auto", Fill = shadeFill });
            if (valign != null) pr.With(new TableCellVerticalAlignment { Val = valign.Value });
            c.With(pr);
            if (content.Length == 0) c.With(new Paragraph());
            else foreach (var el in content) c.With(el);
            return c;
        }

        // Header / data cell helpers for the bordered tables (mirror the PDF service).
        private static TableCell HCell(string t) => Cell(HdrBg, null, CellPara(Run(t, bold: true, size: 8)));
        private static void PC(Tbl t, string v) => t.Add(Cell(null, null, CellPara(Run(v ?? "", size: 8))));
        private static void YC(Tbl t, string v) => t.Add(Cell(Yellow, null, CellPara(Run(v ?? "", size: 8))));
        private static void DC(Tbl t, string v) => t.Add(Cell(null, null, CellPara(Run(v ?? "", size: 8, strike: true, color: Red))));
        private static void MC(Tbl t, RowDiff row, string col)
        {
            var v = G(row, col);
            if (row.ChangedColumns.Contains(col)) YC(t, v); else PC(t, v);
        }

        // No-border cell helpers (Expiration table).
        private static void NBCell(Tbl t, string v) => t.Add(Cell(null, null, CellPara(Run(v ?? "", size: 9))));
        private static void NBCellY(Tbl t, string v) => t.Add(Cell(Yellow, null, CellPara(Run(v ?? "", size: 9))));
        private static void NBCellDel(Tbl t, string v) => t.Add(Cell(null, null, CellPara(Run(v ?? "", size: 9, strike: true, color: Red))));
    }

    // OpenXML's Append(...) returns void; this fluent variant appends children
    // and returns the element so paragraph/run building can be chained.
    internal static class OoxmlFluent
    {
        public static T With<T>(this T element, params OpenXmlElement[] children) where T : OpenXmlElement
        {
            foreach (var c in children) element.Append(c);
            return element;
        }
    }
}
