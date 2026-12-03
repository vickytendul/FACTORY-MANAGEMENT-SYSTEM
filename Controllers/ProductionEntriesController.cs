using FactoryManagementSystem.Entities;
using FactoryManagementSystem.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace FactoryManagementSystem.Controllers
{
    /// The colour split of a line's daily production.
    ///
    /// One page, one line, one day: the colours assigned to the line's CC,
    /// and how much of the line's OK/REJ figure came from each. The
    /// vendor's Sewing Production Report stays the source of truth for the
    /// line total; these rows are the split, and the GET hands both back
    /// together so the screen can show whether they agree.
    [ApiController]
    [Route("api/production-entries")]
    public class ProductionEntriesController : ControllerBase
    {
        private readonly FirestoreService _firestore;
        private readonly ProductionLineService _production;

        public ProductionEntriesController(
            FirestoreService firestore, ProductionLineService production)
        {
            _firestore = firestore;
            _production = production;
        }

        private static string DayKey(DateTime? date) =>
            (date ?? DateTime.Now).Date.ToString("yyyy-MM-dd");

        /// A colour name squeezed into a Firestore document id: the id
        /// must not contain '/', and matching is case-insensitive so
        /// "Navy" and "navy" can never become two rows for one colour.
        private static string ColourKey(string color) =>
            (color ?? string.Empty).Trim().ToUpperInvariant()
                .Replace("/", "-")
                .Replace("\\", "-");

        private static string DocumentId(string dayKey, int lineId, int ccId, string color) =>
            $"{dayKey}_{lineId}_{ccId}_{ColourKey(color)}";

        private string CallerCode()
        {
            var name = User.Identity?.Name?.Trim();
            if (string.IsNullOrEmpty(name)) return string.Empty;
            return string.Equals(name, "open-access", StringComparison.OrdinalIgnoreCase)
                ? string.Empty
                : name;
        }

        /// One line's colour split and the vendor's line total for the day.
        ///
        /// GET: api/production-entries?date=2026-12-03&lineId=12&ccId=8
        [HttpGet]
        public async Task<IActionResult> Get(
            [FromQuery] DateTime? date = null,
            [FromQuery] int lineId = 0,
            [FromQuery] int ccId = 0)
        {
            if (lineId <= 0 || ccId <= 0)
                return BadRequest(new { success = false, message = "Pick a line and its CC." });

            var day = (date ?? DateTime.Now).Date;
            var dayKey = day.ToString("yyyy-MM-dd");

            var snapshot = await _firestore.ProductionEntries
                .WhereEqualTo(nameof(ProductionEntry.EntryDate), dayKey)
                .WhereEqualTo(nameof(ProductionEntry.LineId), lineId)
                .WhereEqualTo(nameof(ProductionEntry.CcId), ccId)
                .GetSnapshotAsync();

            var entries = snapshot.Documents
                .Select(d => d.ConvertTo<ProductionEntry>())
                .Where(e => !string.IsNullOrWhiteSpace(e.Color))
                .OrderBy(e => e.Color, StringComparer.OrdinalIgnoreCase)
                .Select(e => new
                {
                    color = e.Color,
                    okQty = e.OkQty,
                    rejQty = e.RejQty,
                    enteredBy = e.EnteredBy,
                    updatedAt = e.UpdatedAt,
                })
                .ToList();

            // Never throws - a vendor outage yields nought and the page
            // still opens with what the floor wrote down.
            double vendorOutput = 0, vendorRejects = 0;
            var production = await _production.GetProductionAsync(day);
            if (production.TryGetValue(lineId, out var line))
            {
                vendorOutput = line.Output;
                vendorRejects = line.Rejects;
            }

            var totalOk = entries.Sum(e => e.okQty);
            var totalRej = entries.Sum(e => e.rejQty);

            return Ok(new
            {
                date = dayKey,
                lineId,
                ccId,
                vendorOutput,
                vendorRejects,
                totalOk,
                totalRej,
                matchesVendor = Math.Abs(totalOk - vendorOutput) < 0.001 &&
                                Math.Abs(totalRej - vendorRejects) < 0.001,
                entries,
            });
        }

        /// The whole column, saved once - the same shape LineTargets uses,
        /// because the person filling it in types down a list and presses
        /// Save once, not once per colour.
        ///
        /// A colour sent with nought and nought removes its row, so
        /// "nothing was made" has one representation and a test or a
        /// correction leaves no ghost behind.
        [Authorize(Roles = "Admin,IE,Production")]
        [HttpPost]
        public async Task<IActionResult> Save([FromBody] ProductionEntriesSave body)
        {
            if (body.LineId <= 0 || body.CcId <= 0)
                return BadRequest(new { success = false, message = "Pick a line and its CC." });

            var rows = body.Entries ?? new List<ProductionEntryInput>();
            if (rows.Count == 0)
                return BadRequest(new { success = false, message = "Nothing to save." });

            var normalized = new List<(string Color, double Ok, double Rej)>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var row in rows)
            {
                var color = (row.Color ?? string.Empty).Trim();
                if (color.Length == 0)
                    return BadRequest(new { success = false, message = "Every row needs a colour." });

                if (!seen.Add(color))
                    return BadRequest(new { success = false, message = $"\"{color}\" is on the sheet twice." });

                if (row.OkQty < 0 || row.RejQty < 0)
                    return BadRequest(new { success = false, message = $"\"{color}\" has a negative quantity." });

                normalized.Add((color, row.OkQty, row.RejQty));
            }

            var day = (body.Date ?? DateTime.Now).Date;
            var dayKey = day.ToString("yyyy-MM-dd");
            var enteredBy = CallerCode();

            // One commit for the whole column: a half-saved sheet is worse
            // than a sheet that was not saved, because nobody can tell
            // which half.
            var batch = _firestore.Db.StartBatch();
            var now = DateTime.UtcNow;
            var lineName = (body.LineName ?? string.Empty).Trim();
            var ccNo = (body.CcNo ?? string.Empty).Trim();

            foreach (var (color, ok, rej) in normalized)
            {
                var document = _firestore.ProductionEntries
                    .Document(DocumentId(dayKey, body.LineId, body.CcId, color));

                if (ok <= 0 && rej <= 0)
                {
                    batch.Delete(document);
                    continue;
                }

                batch.Set(document, new Dictionary<string, object>
                {
                    { nameof(ProductionEntry.EntryDate), dayKey },
                    { nameof(ProductionEntry.LineId), body.LineId },
                    { nameof(ProductionEntry.LineName), lineName },
                    { nameof(ProductionEntry.CcId), body.CcId },
                    { nameof(ProductionEntry.CcNo), ccNo },
                    { nameof(ProductionEntry.Color), color },
                    { nameof(ProductionEntry.OkQty), ok },
                    { nameof(ProductionEntry.RejQty), rej },
                    { nameof(ProductionEntry.EnteredBy), enteredBy },
                    { nameof(ProductionEntry.UpdatedAt), now },
                });
            }

            await batch.CommitAsync();

            double vendorOutput = 0, vendorRejects = 0;
            var production = await _production.GetProductionAsync(day);
            if (production.TryGetValue(body.LineId, out var line))
            {
                vendorOutput = line.Output;
                vendorRejects = line.Rejects;
            }

            var totalOk = normalized.Sum(e => e.Ok);
            var totalRej = normalized.Sum(e => e.Rej);

            return Ok(new
            {
                success = true,
                date = dayKey,
                body.LineId,
                body.CcId,
                totalOk,
                totalRej,
                vendorOutput,
                vendorRejects,
                matchesVendor = Math.Abs(totalOk - vendorOutput) < 0.001 &&
                                Math.Abs(totalRej - vendorRejects) < 0.001,
            });
        }
    }

    public class ProductionEntriesSave
    {
        public DateTime? Date { get; set; }
        public int LineId { get; set; }
        public string? LineName { get; set; }
        public int CcId { get; set; }
        public string? CcNo { get; set; }
        public List<ProductionEntryInput>? Entries { get; set; }
    }

    public class ProductionEntryInput
    {
        public string? Color { get; set; }
        public double OkQty { get; set; }
        public double RejQty { get; set; }
    }
}
