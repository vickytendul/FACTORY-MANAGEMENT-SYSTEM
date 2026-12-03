using FactoryManagementSystem.Entities;
using FactoryManagementSystem.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace FactoryManagementSystem.Controllers
{
    /// Which colours belong to which CC.
    ///
    /// Read by the CC & Color Master page. Kept out of CCsController and
    /// out of the CC document on purpose - see CcColorAssignment - so it
    /// needs no Postgres migration and no change to the CC payload every
    /// other screen already reads.
    [ApiController]
    [Route("api/cc-colors")]
    public class CcColorsController : ControllerBase
    {
        private readonly FirestoreService _firestore;

        public CcColorsController(FirestoreService firestore)
        {
            _firestore = firestore;
        }

        [HttpGet]
        public async Task<IActionResult> GetAll()
        {
            var snapshot = await _firestore.CCColors.GetSnapshotAsync();

            var rows = snapshot.Documents
                .Where(d => d.Exists)
                .Select(d => d.ConvertTo<CcColorAssignment>())
                .Where(a => a.CcId > 0)
                .OrderBy(a => a.CcId)
                .Select(a => new
                {
                    ccId = a.CcId,
                    colors = a.Colors ?? new List<string>(),
                })
                .ToList();

            return Ok(rows);
        }

        // The same people who run a line already choose its CC; naming the
        // colours on that CC is the same act, so it is not narrowed to
        // Admin the way the CC & SAM master is.
        [Authorize(Roles = "Admin,Manager,Production,IE")]
        [HttpPut("{ccId:int}")]
        public async Task<IActionResult> SetColors(int ccId, [FromBody] CcColorsRequest request)
        {
            if (ccId <= 0)
                return BadRequest(new { success = false, message = "A CC id is required." });

            var colors = (request.Colors ?? new List<string>())
                .Select(c => (c ?? string.Empty).Trim())
                .Where(c => c.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            // One document per CC, replaced whole: the page always sends
            // the complete list it is showing, so there is no merge rule
            // to get wrong and a removed colour is really removed. An
            // empty list removes the document rather than keeping an
            // empty one, so "no colours" has exactly one representation.
            var document = _firestore.CCColors.Document(ccId.ToString());
            if (colors.Count == 0)
            {
                await document.DeleteAsync();
                return Ok(new { success = true, ccId, colors });
            }

            await document.SetAsync(new Dictionary<string, object>
            {
                { nameof(CcColorAssignment.CcId), ccId },
                { nameof(CcColorAssignment.Colors), colors },
            });

            return Ok(new { success = true, ccId, colors });
        }
    }

    public class CcColorsRequest
    {
        public List<string>? Colors { get; set; }
    }
}
