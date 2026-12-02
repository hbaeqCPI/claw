using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Kendo.Mvc.Extensions;
using Kendo.Mvc.UI;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using LawPortal.Core.Entities.Trademark;
using LawPortal.Core.Helpers;
using LawPortal.Core.Interfaces;
using LawPortal.Web.Extensions;
using LawPortal.Web.Extensions.ActionResults;
using LawPortal.Web.Helpers;
using LawPortal.Web.Models;
using LawPortal.Web.Areas.Shared.ViewModels;
using LawPortal.Web.Models.PageViewModels;
using LawPortal.Web.Security;
using LawPortal.Web.Areas.Patent.Controllers;

namespace LawPortal.Web.Areas.Trademark.Controllers
{
    [Area("Trademark"), Authorize(Policy = TrademarkAuthorizationPolicy.CanAccessAuxiliary)]
    public class DesCaseTypeFieldsExtController : BaseController
    {
        private readonly IAuthorizationService _authService;
        private readonly IApplicationDbContext _repository;
        private readonly IStringLocalizer<SharedResource> _localizer;
        private readonly string _dataContainer = "tmkDesCaseTypeFieldsExtDetail";

        public DesCaseTypeFieldsExtController(IAuthorizationService authService, IApplicationDbContext repository, IStringLocalizer<SharedResource> localizer)
        {
            _authService = authService;
            _repository = repository;
            _localizer = localizer;
        }

        private async Task<DetailPagePermission> GetPermission()
        {
            var p = new DetailPagePermission();
            p.CanEditRecord = (await _authService.AuthorizeAsync(User, TrademarkAuthorizationPolicy.AuxiliaryModify)).Succeeded;
            p.CanDeleteRecord = (await _authService.AuthorizeAsync(User, TrademarkAuthorizationPolicy.AuxiliaryCanDelete)).Succeeded;
            p.CanAddRecord = p.CanEditRecord;
            p.CanCopyRecord = p.CanEditRecord;
            return p;
        }

        // Redirect to unified DesCaseTypeFields search screen.
        public IActionResult Index() => RedirectToAction("Index", "DesCaseTypeFields");

        [HttpPost, ValidateAntiForgeryToken]
        public IActionResult Search([FromBody] List<QueryFilterViewModel> mainSearchFilters) =>
            RedirectToAction("Index", "DesCaseTypeFields");

        [HttpGet]
        public IActionResult Search() => RedirectToAction("Index", "DesCaseTypeFields");

        public async Task<IActionResult> PageRead([DataSourceRequest] DataSourceRequest request, List<QueryFilterViewModel> mainSearchFilters)
        {
            var entities = _repository.TmkDesCaseTypeFieldsExts.AsNoTracking().AsQueryable();

            if (mainSearchFilters != null && mainSearchFilters.Count > 0)
            {
                {
                    entities = Helpers.QueryHelper.ApplySystemsFilter(entities, mainSearchFilters, a => a.Systems);
                }
            }
            entities = entities.BuildCriteria(mainSearchFilters);
            var data = await entities.ToListAsync();
            var navResult = data.ToNavigableDataSourceResult(request, "desCaseType:DesCaseType", "fromField:FromField", "toField:ToField", "systems:Systems");
            // Must match the Detail RecordKey, which carries isExt so base and _Ext rows with identical values stay distinct
            navResult.Keys = navResult.Keys?.Select(k => k + "&isExt=True").ToArray();
            return Json(navResult);
        }

        [Authorize(Policy = TrademarkAuthorizationPolicy.AuxiliaryModify)]
        public async Task<IActionResult> Add(bool fromSearch = false, string copyDesCaseType = "", string copyFromField = "", string copyToField = "", string copySystems = "", bool copyInUse = false)
        {
            var entity = new TmkDesCaseTypeFieldsExt { IsNewRecord = true };

            if (!string.IsNullOrEmpty(copyDesCaseType))
            {
                entity.DesCaseType = copyDesCaseType;
                entity.FromField = copyFromField;
                entity.ToField = copyToField;
                entity.InUse = copyInUse;
                entity.Systems = copySystems ?? "";
            }

            if (!string.IsNullOrEmpty(copyDesCaseType))
            {
                // Copy takes the whole Fields tab (every _Ext row of the source Des Case Type + Systems);
                // the copy screen lists them with checkboxes, all ticked by default.
                entity.CopyFromDesCaseType = copyDesCaseType;
                entity.CopyFromSystems = copySystems ?? "";
                ViewData["CopyFields"] = await _repository.TmkDesCaseTypeFieldsExts.AsNoTracking()
                    .Where(f => f.DesCaseType == copyDesCaseType && f.Systems == (copySystems ?? ""))
                    .OrderBy(f => f.FromField)
                    .ToListAsync();
            }

            var model = new PageViewModel
            {
                Page = fromSearch ? PageType.Detail : PageType.DetailContent,
                PageId = _dataContainer,
                Title = _localizer["New Des Case Type Fields Ext"].ToString(),
                Data = entity,
                PagePermission = await GetPermission(),
                AfterCancelledInsert = $"function() {{ window.location.href = '{Url.Action("Index")}'; }}"
            };
            ModelState.Clear();
            return Request.IsAjax() ? PartialView("Index", model) : View("Index", model);
        }

        public async Task<IActionResult> Detail(string desCaseType, string fromField, string toField, string systems = "", bool singleRecord = false, bool fromSearch = false, bool isExt = true)
        {
            // Record navigator stepped onto a base (non-_Ext) row - hand it to the base screen.
            if (!isExt)
                return RedirectToAction("Detail", "DesCaseTypeFields", new { desCaseType, fromField, toField, systems, singleRecord, fromSearch, isExt });

            var detail = await _repository.TmkDesCaseTypeFieldsExts.AsNoTracking()
                .FirstOrDefaultAsync(e => e.DesCaseType == desCaseType && e.FromField == fromField && e.ToField == toField && e.Systems == systems);

            if (detail == null)
            {
                if (Request.IsAjax()) return new RecordDoesNotExistResult();
                return RedirectToAction("Index");
            }

            var perm = await GetPermission();
            perm.AddScreenUrl = perm.CanAddRecord ? Url.Action("Add", new { fromSearch = true }) : "";
            perm.DeleteScreenUrl = perm.CanDeleteRecord
                ? Url.Action("Delete", new { desCaseType = detail.DesCaseType, fromField = detail.FromField, toField = detail.ToField, systems = detail.Systems })
                : "";
            perm.CopyScreenUrl = perm.CanCopyRecord
                ? Url.Action("Add", new { fromSearch = true, copyDesCaseType = detail.DesCaseType, copyFromField = detail.FromField, copyToField = detail.ToField, copySystems = detail.Systems, copyInUse = detail.InUse })
                : "";
            perm.IsCopyScreenPopup = false;

            var model = new PageViewModel
            {
                Page = PageType.Detail,
                PageId = _dataContainer,
                Title = _localizer["Des Case Type Fields Ext Detail"].ToString(),
                RecordId = 1,
                RecordKey = RecordNavigationKey.Build(("desCaseType", desCaseType), ("fromField", fromField), ("toField", toField), ("systems", systems), ("isExt", true)),
                SingleRecord = singleRecord || !Request.IsAjax(),
                Data = detail,
                PagePermission = perm
            };
            if (Request.IsAjax() && !singleRecord && !fromSearch) model.Page = PageType.DetailContent;
            return Request.IsAjax() ? PartialView("Index", model) : View("Index", model);
        }

        [HttpPost, Authorize(Policy = TrademarkAuthorizationPolicy.AuxiliaryModify), ValidateAntiForgeryToken]
        public async Task<IActionResult> Save([FromBody] TmkDesCaseTypeFieldsExt entity)
        {
            if (!ModelState.IsValid) return new JsonBadRequest(new { errors = ModelState.Errors() });

            entity.Systems ??= "";

            var userName = User.GetUserName();
            var now = DateTime.Now;
            entity.UpdatedBy = userName;
            entity.LastUpdate = now;
            if (entity.CreatedBy == null) entity.CreatedBy = userName;
            if (entity.DateCreated == default) entity.DateCreated = now;

            // Require at least one system
            if (string.IsNullOrWhiteSpace(entity.Systems))
                return new JsonBadRequest("At least one system must be selected.");

            // Deduplicate and sort systems
            var newSystems = entity.Systems.Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToList();
            entity.Systems = string.Join(",", newSystems);

            var isNewRecord = entity.IsNewRecord || entity.OriginalSystems == "__NEW__" || entity.OriginalSystems == null;

            if (isNewRecord && !string.IsNullOrEmpty(entity.CopyFromDesCaseType))
            {
                // Group copy: copy the ticked Fields-tab rows (From, To, In Use) to the new Des Case Type + Systems
                var sourceRows = await _repository.TmkDesCaseTypeFieldsExts.AsNoTracking()
                    .Where(f => f.DesCaseType == entity.CopyFromDesCaseType && f.Systems == (entity.CopyFromSystems ?? ""))
                    .ToListAsync();
                if (entity.CopySelectedFields != null)
                {
                    var selected = Newtonsoft.Json.JsonConvert.DeserializeObject<List<ExtFieldsReplaceAllRow>>(entity.CopySelectedFields) ?? new List<ExtFieldsReplaceAllRow>();
                    var selectedKeys = selected.Select(s => (s.FromField ?? "") + "" + (s.ToField ?? "")).ToHashSet();
                    sourceRows = sourceRows.Where(f => selectedKeys.Contains((f.FromField ?? "") + "" + (f.ToField ?? ""))).ToList();
                }
                if (!sourceRows.Any())
                    return new JsonBadRequest("Select at least one field to copy.");

                // Same rule as a single save: a (DesCaseType, From, To) may not repeat a system
                var targetRows = await _repository.TmkDesCaseTypeFieldsExts.AsNoTracking()
                    .Where(f => f.DesCaseType == entity.DesCaseType && f.Systems != null && f.Systems != "")
                    .Select(f => new { f.FromField, f.ToField, f.Systems })
                    .ToListAsync();
                var conflicts = sourceRows
                    .Where(src => targetRows.Any(t => t.FromField == src.FromField && t.ToField == src.ToField
                        && t.Systems.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim())
                            .Any(s => newSystems.Contains(s, StringComparer.OrdinalIgnoreCase))))
                    .Select(src => $"{src.FromField} / {src.ToField}")
                    .ToList();
                if (conflicts.Any())
                    return new JsonBadRequest($"These fields already exist for Des Case Type '{entity.DesCaseType}' with one of the selected systems: {string.Join(", ", conflicts)}");

                foreach (var src in sourceRows)
                {
                    await _repository.Database.ExecuteSqlRawAsync(
                        @"INSERT INTO tblTmkDesCaseTypeFields_Ext (DesCaseType, FromField, ToField, InUse, Systems, CreatedBy, UpdatedBy, DateCreated, LastUpdate)
                          VALUES (@p0, @p1, @p2, @p3, @p4, @p5, @p6, @p7, @p8)",
                        entity.DesCaseType ?? "", src.FromField ?? "", src.ToField ?? "", src.InUse, entity.Systems,
                        userName ?? "", userName ?? "", now, now);
                }

                var first = sourceRows.OrderBy(f => f.FromField).First();
                return Json(new { redirectUrl = Url.Action("Detail", new { desCaseType = entity.DesCaseType, fromField = first.FromField, toField = first.ToField, systems = entity.Systems, singleRecord = true }) });
            }
            var originalSystemsValue = entity.OriginalSystems == "__EMPTY__" ? "" : (entity.OriginalSystems ?? "");

            // Find existing record on update
            TmkDesCaseTypeFieldsExt existing = null;
            if (!isNewRecord)
            {
                existing = await _repository.TmkDesCaseTypeFieldsExts.AsNoTracking()
                    .FirstOrDefaultAsync(c => c.DesCaseType == entity.DesCaseType && c.FromField == entity.FromField
                        && c.ToField == entity.ToField && c.Systems == originalSystemsValue);
            }

            // Check for duplicate systems across other records with the same key fields
            var allRecords = await _repository.TmkDesCaseTypeFieldsExts.AsNoTracking()
                .Where(c => c.DesCaseType == entity.DesCaseType && c.FromField == entity.FromField
                    && c.ToField == entity.ToField
                    && c.Systems != null && c.Systems != "")
                .Select(c => c.Systems)
                .ToListAsync();

            // Exclude existing record's systems from the check
            if (existing != null && !string.IsNullOrEmpty(existing.Systems))
                allRecords.Remove(existing.Systems);

            var usedSystems = allRecords
                .Where(s => !string.IsNullOrEmpty(s))
                .SelectMany(s => s.Split(',', StringSplitOptions.RemoveEmptyEntries))
                .Select(s => s.Trim())
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var duplicates = newSystems.Where(s => usedSystems.Contains(s)).ToList();
            if (duplicates.Any())
                return new JsonBadRequest($"The following systems are already assigned to this Des Case Type Fields Ext record: {string.Join(", ", duplicates)}");

            if (existing != null)
            {
                // Use raw SQL to avoid EF composite key tracking issues
                await _repository.Database.ExecuteSqlRawAsync(
                    @"UPDATE tblTmkDesCaseTypeFields_Ext SET DesCaseType=@p0, FromField=@p1, ToField=@p2, InUse=@p3, Systems=@p4, CreatedBy=@p5, UpdatedBy=@p6, DateCreated=@p7, LastUpdate=@p8
                      WHERE DesCaseType=@p9 AND FromField=@p10 AND ToField=@p11 AND Systems=@p12",
                    entity.DesCaseType ?? "", entity.FromField ?? "", entity.ToField ?? "", entity.InUse, entity.Systems,
                    entity.CreatedBy ?? "", entity.UpdatedBy ?? "", entity.DateCreated, entity.LastUpdate,
                    existing.DesCaseType ?? "", existing.FromField ?? "", existing.ToField ?? "", existing.Systems ?? "");
            }
            else
            {
                await _repository.Database.ExecuteSqlRawAsync(
                    @"INSERT INTO tblTmkDesCaseTypeFields_Ext (DesCaseType, FromField, ToField, InUse, Systems, CreatedBy, UpdatedBy, DateCreated, LastUpdate)
                      VALUES (@p0, @p1, @p2, @p3, @p4, @p5, @p6, @p7, @p8)",
                    entity.DesCaseType ?? "", entity.FromField ?? "", entity.ToField ?? "", entity.InUse, entity.Systems,
                    entity.CreatedBy ?? "", entity.UpdatedBy ?? "", entity.DateCreated, entity.LastUpdate);
            }

            return Json(new { redirectUrl = Url.Action("Detail", new { desCaseType = entity.DesCaseType, fromField = entity.FromField, toField = entity.ToField, systems = entity.Systems, singleRecord = true }) });
        }

        [HttpPost, Authorize(Policy = TrademarkAuthorizationPolicy.AuxiliaryCanDelete)]
        public async Task<IActionResult> Delete(string desCaseType = "", string fromField = "", string toField = "", string systems = "")
        {
            var count = await _repository.Database.ExecuteSqlRawAsync(
                "DELETE FROM tblTmkDesCaseTypeFields_Ext WHERE DesCaseType=@p0 AND FromField=@p1 AND ToField=@p2 AND Systems=@p3",
                desCaseType ?? "", fromField ?? "", toField ?? "", systems ?? "");

            if (count == 0)
                return new RecordDoesNotExistResult();

            return Ok();
        }

        [HttpGet]
        public async Task<IActionResult> Copy(string desCaseType = "", string fromField = "", string toField = "", string systems = "")
        {
            var entity = await _repository.TmkDesCaseTypeFieldsExts.AsNoTracking()
                .FirstOrDefaultAsync(c => c.DesCaseType == desCaseType && c.FromField == fromField && c.ToField == toField && c.Systems == systems);
            if (entity == null) return new RecordDoesNotExistResult();

            return RedirectToAction("Add", new { fromSearch = true, copyDesCaseType = entity.DesCaseType, copyFromField = entity.FromField, copyToField = entity.ToField, copySystems = entity.Systems, copyInUse = entity.InUse });
        }

        // ---- Fields tab: every _Ext row sharing this record's DesCaseType + Systems ----

        public async Task<IActionResult> FieldsRead([DataSourceRequest] DataSourceRequest request, string desCaseType, string systems = "")
        {
            var data = await _repository.TmkDesCaseTypeFieldsExts.AsNoTracking()
                .Where(f => f.DesCaseType == desCaseType && f.Systems == (systems ?? ""))
                .OrderBy(f => f.FromField)
                .ToListAsync();
            return Json(data.ToDataSourceResult(request));
        }

        // The grid's beforeSubmit already wrote every row through FieldsReplaceAll; this only acknowledges the batch.
        [HttpPost, Authorize(Policy = TrademarkAuthorizationPolicy.AuxiliaryModify)]
        public IActionResult FieldsUpdate([DataSourceRequest] DataSourceRequest request) =>
            Ok(new { success = "Record has been saved successfully." });

        [HttpPost, Authorize(Policy = TrademarkAuthorizationPolicy.AuxiliaryCanDelete)]
        public async Task<IActionResult> FieldsDestroy([DataSourceRequest] DataSourceRequest request, [Bind(Prefix = "deleted")] TmkDesCaseTypeFieldsExt deleted)
        {
            if (deleted != null && !string.IsNullOrEmpty(deleted.FromField))
            {
                await _repository.Database.ExecuteSqlRawAsync(
                    "DELETE FROM tblTmkDesCaseTypeFields_Ext WHERE DesCaseType=@p0 AND FromField=@p1 AND ToField=@p2 AND Systems=@p3",
                    deleted.DesCaseType ?? "", deleted.FromField ?? "", deleted.ToField ?? "", deleted.Systems ?? "");
            }
            return Ok(new { success = "Record deleted successfully." });
        }

        [HttpPost, Authorize(Policy = TrademarkAuthorizationPolicy.AuxiliaryModify)]
        public async Task<IActionResult> FieldsReplaceAll([FromBody] ExtFieldsReplaceAllRequest model)
        {
            if (model == null || string.IsNullOrEmpty(model.DesCaseType))
                return BadRequest("Invalid request.");
            var rows = model.AllRows ?? new List<ExtFieldsReplaceAllRow>();
            if (rows.Any(r => string.IsNullOrWhiteSpace(r.FromField) || string.IsNullOrWhiteSpace(r.ToField)))
                return BadRequest("From Field and To Field are both required.");
            var dupe = rows.GroupBy(r => (r.FromField.Trim().ToUpper(), r.ToField.Trim().ToUpper())).FirstOrDefault(g => g.Count() > 1);
            if (dupe != null)
                return BadRequest($"From Field '{dupe.First().FromField}' / To Field '{dupe.First().ToField}' is listed more than once.");

            var systems = model.Systems ?? "";
            // Keep the audit stamps of rows that survive the replace; only new or changed rows get a fresh update stamp.
            var existing = await _repository.TmkDesCaseTypeFieldsExts.AsNoTracking()
                .Where(f => f.DesCaseType == model.DesCaseType && f.Systems == systems)
                .ToListAsync();
            var byKey = existing
                .GroupBy(f => ((f.FromField ?? "").ToUpper(), (f.ToField ?? "").ToUpper()))
                .ToDictionary(g => g.Key, g => g.First());

            var userName = User.GetUserName();
            var now = DateTime.Now;

            await _repository.Database.ExecuteSqlRawAsync(
                "DELETE FROM tblTmkDesCaseTypeFields_Ext WHERE DesCaseType=@p0 AND Systems=@p1",
                model.DesCaseType, systems);

            foreach (var row in rows)
            {
                var from = row.FromField.Trim();
                var to = row.ToField.Trim();
                byKey.TryGetValue((from.ToUpper(), to.ToUpper()), out var old);
                var changed = old == null || old.InUse != row.InUse;
                await _repository.Database.ExecuteSqlRawAsync(
                    @"INSERT INTO tblTmkDesCaseTypeFields_Ext (DesCaseType, FromField, ToField, InUse, Systems, CreatedBy, UpdatedBy, DateCreated, LastUpdate)
                      VALUES (@p0, @p1, @p2, @p3, @p4, @p5, @p6, @p7, @p8)",
                    model.DesCaseType, from, to, row.InUse, systems,
                    old?.CreatedBy ?? userName ?? "",
                    changed ? (userName ?? "") : (old.UpdatedBy ?? ""),
                    old?.DateCreated ?? now,
                    changed ? now : (old.LastUpdate ?? now));
            }

            return Ok();
        }

        public IActionResult GetSystemList()
        {
            return Json(Helpers.SystemsHelper.ForTrademark);
        }

        public async Task<IActionResult> GetRecordStamps(string desCaseType = "", string fromField = "", string toField = "", string systems = "")
        {
            return ViewComponent("RecordStamps", new { createdBy = "", dateCreated = (DateTime?)null, updatedBy = "", lastUpdate = (DateTime?)null });
        }

        public async Task<IActionResult> GetPicklistData([DataSourceRequest] DataSourceRequest request, string property, string text, FilterType filterType, string requiredRelation = "")
        {
            return await GetPicklistData(_repository.TmkDesCaseTypeFieldsExts.AsQueryable(), request, property, text, filterType, requiredRelation);
        }

        [HttpGet]
        public IActionResult DetailLink(string desCaseType = "", string fromField = "", string toField = "", string systems = "")
        {
            if (!string.IsNullOrEmpty(desCaseType))
                return RedirectToAction(nameof(Detail), new { desCaseType = desCaseType, fromField = fromField, toField = toField, systems = systems, singleRecord = true, fromSearch = true });
            return RedirectToAction(nameof(Add), new { fromSearch = true });
        }

        [HttpPost]
        public IActionResult ExcelExportSave(string contentType, string base64, string fileName)
        {
            return File(Convert.FromBase64String(base64), contentType, fileName);
        }
    }
}
