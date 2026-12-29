using FactoryManagementSystem.Entities;
using FactoryManagementSystem.Services.Layouts;
using FactoryManagementSystem.Services;
using Google.Cloud.Firestore;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace FactoryManagementSystem.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    public class LayoutMasterController : ControllerBase
    {
        private readonly LineAllocationSummaryRebuildQueue _summaryRebuilds;
        private readonly ILayoutRepository _layouts;

        /// OperationIds and LayoutMaster ids. Separate from the repository
        /// because the allocator is Firestore-backed in every mode - see
        /// ILayoutIdAllocator for why that is deliberate.
        private readonly ILayoutIdAllocator _ids;

        public LayoutMasterController(
            LineAllocationSummaryRebuildQueue summaryRebuilds,
            ILayoutRepository layouts,
            ILayoutIdAllocator ids)
        {
            _layouts = layouts;
            _ids = ids;
            _summaryRebuilds = summaryRebuilds;
        }

        [HttpGet]
        public async Task<IActionResult> GetLayoutMaster(int ccId, int? layoutNo = null)

        {
           
            var records = await _layouts.GetActiveLayoutMastersByCcAsync(ccId);

            var layout = records
                .Where(x => !layoutNo.HasValue || NormalizeLayoutNo(x.LayoutNo) == layoutNo.Value)
                .OrderBy(x => x.DisplayOrder)
                .ToList();

            return Ok(layout);
        }

        /// Industrial engineering and production as well as the three
        /// who answer for the factory.
        ///
        /// A layout is the operation breakdown of a garment, which is
        /// IE's work and production's to adjust at the line. Admin was
        /// the only tier allowed to save, and Admin is GM-OPERATIONS,
        /// FACTORY MANAGER and AGM and nobody else - so the people whose
        /// job this is could open the page, change a row and find the
        /// save refused, with the page's GET left unguarded and giving
        /// no hint that it would be.
        ///
        /// Copying a layout is a save of the same kind: it writes the
        /// rows of one onto another, so it takes the same three tiers.
        /// Deleting a whole layout does not - see there.
        [Authorize(Roles = "Admin,IE,Production")]
        [HttpPost("copy")]
        public async Task<IActionResult> CopyLayout(int ccId, int sourceLayoutNo, int targetLayoutNo)
        {
            if (ccId <= 0 || sourceLayoutNo <= 0 || targetLayoutNo <= 0)
                return BadRequest(new { Success = false, Message = "Valid CC and layout numbers are required." });
            if (sourceLayoutNo == targetLayoutNo)
                return BadRequest(new { Success = false, Message = "Source and target layouts must be different." });

            // Validation, id allocation and the write are one unit inside
            // the repository now: they were always meant to be, and keeping
            // them together is what lets the fresh "does the target already
            // exist" check run against whichever store is authoritative.
            var result = await _layouts.CopyLayoutAsync(ccId, sourceLayoutNo, targetLayoutNo);

            if (result.Status == LayoutWriteStatus.TargetLayoutExists)
                return BadRequest(new { Success = false, Message = "The target layout number already exists." });
            if (result.Status == LayoutWriteStatus.SourceLayoutNotFound)
                return NotFound(new { Success = false, Message = "Source layout was not found." });

            // Source write already committed successfully above, so the
            // summary rebuild is queued rather than awaited: it must never
            // fail this response, and it must never delay one either.
            _summaryRebuilds.Request();
            return Ok(new { Success = true, LayoutNo = targetLayoutNo });
        }

        /// The same three tiers as the save, asked for separately.
        ///
        /// This one removes a whole layout rather than editing it, so it
        /// was left at Admin when the save was widened and handed over
        /// only when the factory said to. The guard inside the operation
        /// still refuses a layout that has allocations standing on it,
        /// which is what stops a delete here from taking people off the
        /// floor by surprise.
        [Authorize(Roles = "Admin,IE,Production")]
        [HttpDelete]
        public async Task<IActionResult> DeleteLayout(int ccId, int layoutNo)
        {
            if (ccId <= 0 || layoutNo <= 0)
                return BadRequest(new { Success = false, Message = "Valid CC and layout number are required." });
            // The allocations-exist guard runs inside the operation, on a
            // FRESH read, in the same transaction as the delete. It used to
            // be a separate query here, which left a window where an
            // allocation could be saved between the check and the delete.
            var result = await _layouts.DeleteLayoutAsync(ccId, layoutNo);

            if (result.Status == LayoutWriteStatus.AllocationsExist)
                return BadRequest(new { Success = false, Message = "This layout cannot be deleted because allocations exist." });

            // Source write already committed successfully above, so the
            // summary rebuild is queued rather than awaited: it must never
            // fail this response, and it must never delay one either.
            _summaryRebuilds.Request();
            return Ok(new { Success = true });
        }

        [HttpGet("by-cc/{ccId}/operations")]
        public async Task<IActionResult> GetOperationsByCc(int ccId)
        {
            try
            {
                var records = await _layouts.GetActiveLayoutMastersByCcAsync(ccId);

                var ops = records
                    .GroupBy(x => new { x.OperationId, x.OperationName, x.MachineType, x.OperationGrade, x.Section })
                    .Select(g => g.First())
                    .Select(x => new
                    {
                        operationId = x.OperationId,
                        operationName = x.OperationName,
                        machineType = x.MachineType,
                        operationGrade = x.OperationGrade,
                        section = x.Section
                    })
                    .ToList();

                return Ok(new { operations = ops });
            }
            catch (Exception ex)
            {
                return BadRequest(new { Success = false, Message = ex.Message });
            }
        }

        /// <summary>
        /// One-time repair for LayoutMaster documents created before operation
        /// IDs were generated. Existing valid IDs are never changed.
        /// </summary>
        /// <remarks>
        /// Deliberately does NOT trigger a LineAllocationSummary rebuild:
        /// this action only ever writes OperationId (confirmed by re-reading
        /// the batch.Update call below before making this decision).
        /// requiredCount's grouping key is (CCId, LayoutNo) filtered by
        /// IsActive/Section=="MAIN" - OperationId is not part of that
        /// filter or grouping, so no summary field can possibly change.
        /// </remarks>
        [Authorize(Roles = "Admin")]
        [HttpPost("migrate-operation-ids")]
        public async Task<IActionResult> MigrateMissingOperationIds()
        {
            try
            {
                var missing = (await _layouts.GetAllMastersFreshAsync())
                    .Where(x => x.Record.OperationId <= 0)
                    .ToList();

                if (missing.Count == 0)
                {
                    return Ok(new
                    {
                        Success = true,
                        Updated = 0,
                        Message = "All layout master records already have an OperationId."
                    });
                }

                var identityKeys = missing
                    .Select(x => (
                        x.Record.CCId,
                        x.Record.OperationName ?? string.Empty,
                        x.Record.MachineType ?? string.Empty,
                        x.Record.OperationGrade ?? string.Empty,
                        string.IsNullOrWhiteSpace(x.Record.Section) ? "MAIN" : x.Record.Section))
                    .ToList();

                var operationIds = await _ids.GetOrCreateOperationIdsAsync(identityKeys);

                await _layouts.AssignOperationIdsAsync(
                    missing.Select((row, index) => (row.DocumentId, operationIds[index])).ToList());

                return Ok(new
                {
                    Success = true,
                    Updated = missing.Count,
                    Message = $"OperationId added to {missing.Count} layout master record(s)."
                });
            }
            catch (Exception ex)
            {
                return BadRequest(new { Success = false, Message = ex.Message });
            }
        }

        /// The save itself - see the note on CopyLayout for who and why.
        [Authorize(Roles = "Admin,IE,Production")]
        [HttpPut("batch")]
        public async Task<IActionResult> BatchSave(int ccId, int layoutNo = 1, [FromBody] List<LayoutMasterSaveRequest>? items = null)
        {
            try
            {
                layoutNo = NormalizeLayoutNo(layoutNo);
                if (ccId <= 0)
                    return BadRequest(new { Success = false, Message = "A valid CC is required." });

                if (items == null || items.Count == 0)
                    return BadRequest(new { Success = false, Message = "No layout operations were provided." });

                var invalidItem = items.FirstOrDefault(x => string.IsNullOrWhiteSpace(x.OperationName));
                if (invalidItem != null)
                    return BadRequest(new { Success = false, Message = "Every layout row must have an operation name." });

                // FRESH and store-agnostic. DisplayOrder is used only to
                // keep the rendered order; operation identity is matched
                // below by OperationId so deleting or reordering a row does
                // not transfer its LayoutMaster id to another operation.
                var existingDocs = (await _layouts.GetAllMastersByCcFreshAsync(ccId))
                .Where(x => NormalizeLayoutNo(x.Record.LayoutNo) == layoutNo)
                .OrderBy(x => x.Record.DisplayOrder)
                .ToList();

            // Match saved operations by their stable OperationId, not by
            // their position. A positional save after deleting a middle row
            // used to put the next operation's fields on the deleted row's
            // LayoutMaster id; its employee stayed allocated to the wrong
            // station, while the last row's employee became an invisible
            // orphan. Unmatched master ids are the operations truly removed.
            var availableDocs = existingDocs.ToList();
            var matchedRows = new List<(LayoutMasterSaveRequest Item, IdentifiedMaster? Existing)>();
            foreach (var item in items)
            {
                var existing = item.OperationId > 0
                    ? availableDocs.FirstOrDefault(x => x.Record.OperationId == item.OperationId)
                    : null;
                existing ??= availableDocs.FirstOrDefault(x => x.Record.OperationId <= 0);
                if (existing != null) availableDocs.Remove(existing);
                matchedRows.Add((item, existing));
            }

            var identityKeys = matchedRows
                .Where(x => x.Item.OperationId <= 0 &&
                    (x.Existing == null || x.Existing.Record.OperationId <= 0))
                .Select(x => (
                    ccId,
                    x.Item.OperationName,
                    x.Item.MachineType ?? string.Empty,
                    x.Item.OperationGrade ?? string.Empty,
                    x.Item.Section ?? "MAIN"))
                .ToList();
            var operationIds = await _ids.GetOrCreateOperationIdsAsync(identityKeys);
            var operationIdIndex = 0;
            var newRecordCount = matchedRows.Count(x => x.Existing == null);
            var maxExistingId = existingDocs.Select(x => x.Record.Id).DefaultIfEmpty(0).Max();
            var nextId = newRecordCount > 0
                ? await _ids.ReserveLayoutMasterIdsAsync(newRecordCount, maxExistingId)
                : 0;

            var writes = new List<ResolvedMasterRow>(matchedRows.Count);
            for (var i = 0; i < matchedRows.Count; i++)
            {
                var (item, existing) = matchedRows[i];
                int operationId;
                if (item.OperationId > 0)
                    operationId = item.OperationId;
                else if (existing != null && existing.Record.OperationId > 0)
                    operationId = existing.Record.OperationId;
                else
                    operationId = operationIds[operationIdIndex++];
                writes.Add(new ResolvedMasterRow(
                    existing?.DocumentId ?? _ids.NewDocumentId(nameof(LayoutMaster)),
                    existing?.Record.Id ?? nextId++,
                    ccId,
                    layoutNo,
                    i + 1,
                    operationId,
                    item.OperationName,
                    item.OperationGrade ?? string.Empty,
                    item.MachineType ?? string.Empty,
                    i + 1,
                    string.IsNullOrWhiteSpace(item.Section) ? "MAIN" : item.Section,
                    true,
                    item.IsRequired));
            }

            // These are the master ids actually removed by the edit. Release
            // their active allocations so the employees return to Balance to
            // Allocate and do not remain counted against an orphaned row.
            var removedMasterIds = availableDocs.Select(x => x.Record.Id).ToList();
            var deletes = availableDocs.Select(x => x.DocumentId).ToList();

            await _layouts.ApplyMasterBatchAsync(
                new MasterBatchPlan(ccId, layoutNo, writes, deletes));
            if (removedMasterIds.Count > 0)
                await _layouts.ReleaseActiveAllocationsForLayoutMastersAsync(removedMasterIds);
                // Source write already committed successfully above, so the
                // summary rebuild is queued rather than awaited: it must never
                // fail this response, and it must never delay one either. Six
                // whole-collection reads inside the request were what made a
                // Layout Master save time out as "Failed to fetch".
                _summaryRebuilds.Request();

                return Ok(new { Success = true, Message = "Layout saved successfully." });
            }
            catch (Exception ex)
            {
                // Match the allocation API behaviour: return a usable API error
                // rather than letting Firestore failures become an opaque 500/CORS error.
                return BadRequest(new { Success = false, Message = ex.Message });
            }
        }

        private static int NormalizeLayoutNo(int layoutNo) => layoutNo <= 0 ? 1 : layoutNo;
    }
}
