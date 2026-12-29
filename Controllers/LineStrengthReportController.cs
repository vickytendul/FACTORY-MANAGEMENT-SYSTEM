using FactoryManagementSystem.Services;
using Microsoft.AspNetCore.Mvc;

namespace FactoryManagementSystem.Controllers;

[ApiController]
[Route("api/[controller]")]
public class LineStrengthReportController : ControllerBase
{
    private readonly LineStrengthReportService _reportService;

    public LineStrengthReportController(LineStrengthReportService reportService)
    {
        _reportService = reportService;
    }

    [HttpGet]
    public async Task<IActionResult> Get([FromQuery] DateTime date)
    {
        try
        {
            var result = await _reportService.GetReportAsync(date);
            return Ok(result);
        }
        catch (Exception ex)
        {
            return BadRequest(new
            {
                Success = false,
                Message = ex.Message
            });
        }
    }

    // GET: api/LineStrengthReport/open-stations?lineId=23
    //
    // Which machines on a line nobody is working today, and why. The
    // card says four are short; this says which four, who left them
    // and where that person went.
    //
    // Counted from the same walk the card's figures are counted from,
    // so the list and the number that opened it cannot disagree.
    //
    // Everything is included - covered absences too - and the client
    // decides what to show: a supervisor reading a line wants its whole
    // state, not only its gaps. Without lineId it answers for every
    // line, which is what a floor-wide view would ask for.
    [HttpGet("open-stations")]
    public async Task<IActionResult> GetOpenStations([FromQuery] int? lineId = null)
    {
        try
        {
            var all = await _reportService.BuildStationsAsync();
            var rows = lineId is > 0
                ? all.Where(s => s.LineId == lineId.Value)
                : all;

            return Ok(rows
                .OrderBy(s => s.LineId)
                .ThenByDescending(s => s.Main)
                .ThenBy(s => s.OperationName, StringComparer.OrdinalIgnoreCase)
                .Select(s => new
                {
                    s.LineId,
                    section = s.Main ? "MAIN" : "OTHERS",
                    s.OperationName,
                    s.MachineType,
                    s.EmployeeCode,
                    s.EmployeeName,
                    s.Reason,
                    s.PayrollStatus,
                    s.CoveredByCode,
                    s.CoveredByName,
                    s.StandingOnCode,
                    s.StandingOnName,
                    s.StandingOnOperation,
                    s.StandingOnLineId,
                }));
        }
        catch (Exception ex)
        {
            return BadRequest(new { Success = false, Message = ex.Message });
        }
    }

    // GET: api/LineStrengthReport/allocated-lines
    //
    // Home Screen "Allocated Lines" summary - one small, purpose-specific
    // row per active Line (required/allocated/percentage/status only, no
    // per-department breakdown, no employee data).
    //
    // Computed live, from Supabase, on every request.
    //
    // It used to be read from a single Firestore document that every
    // layout write rebuilt in the background. That document was a cache
    // built when the live calculation meant 581 Firestore reads; the
    // layouts now live in Supabase, where the same calculation is a
    // handful of indexed queries, so the cache bought nothing and cost
    // correctness: anything that changed the layouts without going
    // through this backend left the card showing figures that no longer
    // matched the data underneath, with nothing to say so. Line 5 read
    // 25 of 24 while its layout held 26 stations with 26 people on them.
    //
    // Response shape is unchanged - the same DTO the rebuild wrote.
    [HttpGet("allocated-lines")]
    public async Task<IActionResult> GetAllocatedLines()
    {
        try
        {
            var result = await _reportService.GetAllocationSummaryAsync();
            return Ok(result);
        }
        catch (Exception ex)
        {
            return BadRequest(new
            {
                Success = false,
                Message = ex.Message
            });
        }
    }
}
