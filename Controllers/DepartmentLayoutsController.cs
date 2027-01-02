using FactoryManagementSystem.Entities;
using FactoryManagementSystem.Services;
using FactoryManagementSystem.Services.Departments;
using FactoryManagementSystem.Services.Layouts;
using Microsoft.AspNetCore.Mvc;

namespace FactoryManagementSystem.Controllers
{
    /// Layouts for the departments, the way LayoutMaster and
    /// LayoutTransaction do it for the sewing lines.
    ///
    /// A department layout is a list of work details - one job, one person,
    /// the way one station is one operator. HR with ten people has ten of
    /// them, and somebody is scanned onto each.
    ///
    /// Why not reuse the sewing layout: it carries a CC, an operation id, a
    /// machine type and a skill grade, none of which mean anything in HR,
    /// and giving departments line numbers would put fake lines into every
    /// line-based report. The shape is borrowed; the table is its own.
    ///
    /// There is no replacement here. Replacement exists because a line
    /// stops when a station is empty and somebody has to stand in; a
    /// department absence is just an absence.
    [ApiController]
    [Route("api/[controller]")]
    public class DepartmentLayoutsController : ControllerBase
    {
        private readonly CompanyApiClient _companyApiClient;
        private readonly DepartmentLayoutRepository _departments;
        private readonly ILayoutRepository _layouts;

        /// Who came in today, from payroll.
        ///
        /// Nobody on a department layout is on a line's layout, so none
        /// of the attendance kept per line says anything about them.
        /// Payroll is where their day is recorded - and it is the same
        /// call the OWE report counts the factory by, so this screen
        /// and that sheet cannot come to disagree about who is in.
        private readonly CompanyAttendanceService _attendance;

        /// Who has been marked as not belonging in the direct block.
        ///
        /// The OWE report's "off the lines" block counts everybody who
        /// came in and did not stand on a sewing line, which is right
        /// for the sum it has to make and wrong about the GM. Only the
        /// people who allocate know which is which, and this screen is
        /// where they already have the name in front of them.
        ///
        /// Null when Supabase is not configured: the switch simply does
        /// not appear, and the block counts everybody as it always did.
        private readonly EmployeeDirectMarkRepository? _marks;

        private const int CompCode = 17;

        public DepartmentLayoutsController(
            CompanyApiClient companyApiClient,
            DepartmentLayoutRepository departments,
            ILayoutRepository layouts,
            CompanyAttendanceService attendance,
            EmployeeDirectMarkRepository? marks = null)
        {
            _companyApiClient = companyApiClient;
            _departments = departments;
            _layouts = layouts;
            _attendance = attendance;
            _marks = marks;
        }

        /// Payroll's word for a day, in a word: Present, Absent, Leave,
        /// Week off, or empty for a code none of the rules cover and for
        /// a day payroll has not posted.
        ///
        /// Classified by CompanyAttendanceService's own rules rather
        /// than a copy written here, so "present" means on this screen
        /// what it means everywhere else.
        private static string StatusWord(string? code)
        {
            if (string.IsNullOrWhiteSpace(code)) return string.Empty;
            if (CompanyAttendanceService.IsPresent(code)) return "Present";
            if (CompanyAttendanceService.IsAbsent(code)) return "Absent";
            if (CompanyAttendanceService.IsOnLeave(code)) return "Leave";
            if (string.Equals(code.Trim(), "WO", StringComparison.OrdinalIgnoreCase))
                return "Week off";
            return string.Empty;
        }

        /// The departments to choose from, as payroll spells them, with how
        /// many people each has and how big its layout already is.
        ///
        /// Every department payroll has, including TAILOR and SEWING. They
        /// are not excluded because somebody may genuinely want to lay out
        /// the sewing office; what stops a double allocation is the check
        /// on the way in, not a missing entry in a dropdown.
        [HttpGet("departments")]
        public async Task<IActionResult> Departments()
        {
            try
            {
                var roster = await FetchRosterAsync();

                var headcount = roster
                    .GroupBy(e => Name(e.DeptName), StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

                // Payroll's departments, plus any that only exist because
                // somebody laid one out. TRAINING AND DEVELOPMENT is real on
                // the floor and absent from payroll - the layout is where
                // that gets recorded, and the dropdown has to offer back
                // what was put into it or the department would vanish the
                // moment it was saved.
                // Counted off the layout, not off payroll. Somebody can be
                // scanned onto a TRAINING AND DEVELOPMENT work detail while
                // payroll still files them under HR - that gap is the whole
                // reason the department is being laid out.
                //
                // One query for every department. This used to ask for one
                // department's work details at a time: fifteen round trips
                // to draw a list of fifteen names.
                var counts = await _departments.GetLayoutCountsAsync();

                var names = new HashSet<string>(headcount.Keys, StringComparer.OrdinalIgnoreCase);
                foreach (var laidOut in counts.Keys) names.Add(laidOut);

                var result = new List<object>();
                foreach (var name in names.OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
                {
                    counts.TryGetValue(name, out var count);
                    result.Add(new
                    {
                        department = name,
                        // 0 for a department payroll does not have. The
                        // layout still says how many jobs it holds.
                        headcount = headcount.TryGetValue(name, out var h) ? h : 0,
                        inPayroll = headcount.ContainsKey(name),
                        workDetails = count.WorkDetails,
                        allocated = count.Allocated,
                    });
                }

                return Ok(new { count = result.Count, departments = result });
            }
            catch (Exception ex)
            {
                return BadRequest(new { Success = false, Message = ex.Message });
            }
        }

        /// Everybody on a work detail, keyed by employee code, across every
        /// department at once.
        ///
        /// The counterpart of LayoutTransaction/all, and for the same
        /// reason: a screen showing where the whole roster is standing
        /// needs one call, not one per department. API Attendance's
        /// Allocated To column reads both - a sewing line from that
        /// endpoint, a work detail from this one - and a person has at
        /// most one of the two.
        ///
        /// Declared BEFORE the {department} route below, which would
        /// otherwise match "placements" as a department name and answer
        /// with an empty layout.
        ///
        /// The department here is the LAYOUT's, not payroll's. The two
        /// differ on purpose: payroll says where somebody is filed and
        /// the layout says what they are actually doing, and somebody
        /// payroll files under HR standing on a TRAINING AND DEVELOPMENT
        /// work detail is doing the latter. Showing payroll's answer
        /// would only repeat the Department column beside it.
        [HttpGet("placements")]
        public async Task<IActionResult> Placements()
        {
            try
            {
                var map = await _departments.GetPlacementsByCodeAsync();
                return Ok(map.Select(e => new
                {
                    employeeCode = e.Key,
                    department = e.Value.Department,
                    workDetail = e.Value.WorkDetail,
                }).ToList());
            }
            catch (Exception ex)
            {
                return BadRequest(new { Success = false, Message = ex.Message });
            }
        }

        /// A department's layout, and whoever is standing in it. One call,
        /// so the work details and their people cannot be fetched a moment
        /// apart and disagree.
        [HttpGet("{department}")]
        public async Task<IActionResult> Get(string department, int layoutNo = 1)
        {
            try
            {
                var details = await _departments.GetWorkDetailsAsync(department, layoutNo);
                var allocations = (await _departments.GetActiveAllocationsAsync(department))
                    .ToDictionary(a => a.WorkDetailId);

                var roster = (await FetchRosterAsync())
                    .ToDictionary(e => (e.Tno ?? string.Empty).Trim(), StringComparer.OrdinalIgnoreCase);

                // One payroll read for the whole layout, cached, and it
                // never throws - a vendor failure leaves every row's
                // attendance empty and the screen still opens.
                var attendance = await _attendance.GetCodesForDateAsync(DateTime.Now.Date);

                // Held in memory and dropped on write, so a supervisor
                // sees their own tap on the next load of the screen.
                //
                // Best effort, for the reason the attendance read above
                // gives: this screen's job is to show a department's
                // layout, and it must open whether or not an extra
                // beside the names can be read. It did not - the table
                // had not been created yet, the read threw, and the
                // whole screen came back "no layout" for a department
                // whose own dropdown said 8 of 9 allocated.
                var marks = new Dictionary<string, string>(
                    StringComparer.OrdinalIgnoreCase);
                if (_marks != null)
                {
                    try { marks = await _marks.GetAllAsync(); }
                    catch { /* no switch on the rows, and the screen opens */ }
                }

                var rows = details.Select(d =>
                {
                    allocations.TryGetValue(d.Id, out var allocation);
                    var code = allocation?.EmployeeCode ?? string.Empty;
                    roster.TryGetValue(code, out var employee);

                    var payrollCode = code.Length == 0
                        ? string.Empty
                        : attendance.GetValueOrDefault(code) ?? string.Empty;

                    return new
                    {
                        id = d.Id,
                        sNo = d.SNo,
                        workDetail = d.WorkDetail,
                        employeeCode = code,
                        // Blank when payroll no longer has them - they left
                        // and nobody released the slot. Saying so beats
                        // showing a code with no name beside it.
                        employeeName = (employee?.Name ?? string.Empty).Trim(),
                        payrollDepartment = (employee?.DeptName ?? string.Empty).Trim(),
                        payrollDesignation = (employee?.DesignationName ?? string.Empty).Trim(),
                        // Payroll's own code, and that code in a word.
                        // Empty on an unallocated slot and on a day
                        // payroll has not posted - which the screen
                        // shows as nothing rather than as absent.
                        attendanceCode = payrollCode,
                        attendanceStatus = StatusWord(payrollCode),
                        onRoster = employee is not null,
                        allocatedOn = allocation?.AllocatedOn,
                        allocatedBy = allocation?.AllocatedBy ?? string.Empty,
                        // "direct", "indirect", or empty for nobody
                        // having said. Empty is counted in the off-the-
                        // lines block, the same as "direct" - the mark
                        // exists to take somebody OUT of it, and the
                        // explicit "direct" is there so a supervisor can
                        // record that they looked and meant to leave
                        // them in.
                        directMark = code.Length == 0
                            ? string.Empty
                            : marks.GetValueOrDefault(code) ?? string.Empty,
                    };
                }).ToList();

                return Ok(new
                {
                    department,
                    layoutNo,
                    count = rows.Count,
                    allocated = rows.Count(r => r.employeeCode.Length > 0),
                    rows,
                });
            }
            catch (Exception ex)
            {
                return BadRequest(new { Success = false, Message = ex.Message });
            }
        }

        public sealed class SaveRequest
        {
            public int LayoutNo { get; set; } = 1;
            public List<WorkDetailItem> WorkDetails { get; set; } = new();
        }

        public sealed class WorkDetailItem
        {
            /// 0 for a new one. An existing id is updated in place, which is
            /// what keeps whoever is allocated to it where they are.
            public long Id { get; set; }
            public string WorkDetail { get; set; } = string.Empty;
        }

        /// Saves a department's whole layout at once - the list on screen
        /// becomes the list in the database.
        ///
        /// A work detail dropped from the list is deactivated rather than
        /// deleted, and whoever stood on it is released. Deleting it would
        /// take its allocation history with it, and leaving the allocation
        /// behind would keep somebody counted as placed in a job that no
        /// longer exists.
        /// Renames a department everywhere it appears.
        ///
        /// A department is a name typed into Layout Master, not a row in a
        /// table of its own, so a typo in it is carried onto every report
        /// that groups by department until somebody retypes it everywhere.
        ///
        /// Renaming onto a name that already exists MERGES the two, which
        /// is wanted: MAINTENENCE and MAINTENANCE were being counted as
        /// two departments because one of them was typed with a letter
        /// missing.
        [HttpPost("rename")]
        public async Task<IActionResult> Rename([FromBody] RenameRequest request)
        {
            try
            {
                var from = (request.From ?? string.Empty).Trim();
                var to = (request.To ?? string.Empty).Trim();

                if (from.Length == 0 || to.Length == 0)
                    return BadRequest(new { Success = false, Message = "Both names are required." });
                if (string.Equals(from, to, StringComparison.Ordinal))
                    return BadRequest(new { Success = false, Message = "The two names are the same." });

                var moved = await _departments.RenameDepartmentAsync(from, to);

                return Ok(new
                {
                    Success = true,
                    From = from,
                    To = to,
                    WorkDetailsMoved = moved,
                    Message = moved == 0
                        ? "Nothing was named that. Check the spelling of From."
                        : $"{moved} work details moved from '{from}' to '{to}'.",
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { Success = false, Message = ex.Message });
            }
        }

        public class RenameRequest
        {
            public string? From { get; set; }
            public string? To { get; set; }
        }

        [HttpPost("{department}")]
        public async Task<IActionResult> Save(string department, [FromBody] SaveRequest request)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(department))
                    return BadRequest(new { Success = false, Message = "Department is required." });

                var details = request.WorkDetails
                    .Where(w => !string.IsNullOrWhiteSpace(w.WorkDetail))
                    .Select(w => new DepartmentWorkDetail
                    {
                        Id = w.Id,
                        Department = department.Trim(),
                        LayoutNo = request.LayoutNo,
                        WorkDetail = w.WorkDetail.Trim(),
                    })
                    .ToList();

                await _departments.SaveWorkDetailsAsync(
                    department.Trim(), request.LayoutNo, details);

                return Ok(new { Success = true, saved = details.Count });
            }
            catch (Exception ex)
            {
                return BadRequest(new { Success = false, Message = ex.Message });
            }
        }

        public sealed class AllocateRequest
        {
            public long WorkDetailId { get; set; }

            /// What the scanner read, or what somebody typed. Resolved
            /// against the roster here rather than trusted.
            public string EmployeeCode { get; set; } = string.Empty;
            public string AllocatedBy { get; set; } = string.Empty;
        }

        public sealed class DirectMarkRequest
        {
            public string EmployeeCode { get; set; } = string.Empty;

            /// "direct", "indirect", or empty to clear it.
            public string Mark { get; set; } = string.Empty;

            public string MarkedBy { get; set; } = string.Empty;
        }

        public sealed class DirectMarksRequest
        {
            public List<DirectMarkItem> Marks { get; set; } = new();
            public string MarkedBy { get; set; } = string.Empty;
        }

        public sealed class DirectMarkItem
        {
            public string EmployeeCode { get; set; } = string.Empty;

            /// "direct", "indirect", or empty to clear it.
            public string Mark { get; set; } = string.Empty;
        }

        /// A page of marks at once.
        ///
        /// The screen saved on every tap and reloaded the whole
        /// department after each, which flashed the list once per
        /// person. It now collects what somebody tapped and sends it
        /// here when they press save.
        [HttpPost("direct-marks")]
        public async Task<IActionResult> SetDirectMarks(
            [FromBody] DirectMarksRequest request)
        {
            if (_marks == null)
            {
                return BadRequest(new
                {
                    Success = false,
                    Message = "Direct marks need the Supabase store.",
                });
            }

            try
            {
                await _marks.SetManyAsync(
                    request.Marks.Select(m => (m.EmployeeCode, (string?)m.Mark)),
                    request.MarkedBy);
                return Ok(new { Success = true, Saved = request.Marks.Count });
            }
            catch (Exception ex)
            {
                return BadRequest(new { Success = false, Message = ex.Message });
            }
        }

        /// Says whether somebody belongs in the OWE report's off-the-
        /// lines block.
        ///
        /// Against the employee, not the work detail they happen to be
        /// standing on: it is a fact about the person's job, and a mark
        /// tied to a slot would be lost the first time they moved.
        ///
        /// Clearing is sending an empty mark, which deletes the row, so
        /// "nobody has said" keeps exactly one representation.
        [HttpPost("direct-mark")]
        public async Task<IActionResult> SetDirectMark(
            [FromBody] DirectMarkRequest request)
        {
            if (_marks == null)
            {
                return BadRequest(new
                {
                    Success = false,
                    Message = "Direct marks need the Supabase store.",
                });
            }

            try
            {
                await _marks.SetAsync(
                    request.EmployeeCode, request.Mark, request.MarkedBy);
                return Ok(new { Success = true });
            }
            catch (ArgumentException ex)
            {
                return BadRequest(new { Success = false, Message = ex.Message });
            }
            catch (Exception ex)
            {
                return BadRequest(new { Success = false, Message = ex.Message });
            }
        }

        /// Puts somebody on a work detail.
        ///
        /// It used to refuse anybody already on a sewing line, on the
        /// grounds that one person stands in one place. The factory wants
        /// its departments listed whole - every checker under QUALITY on
        /// the quality layout, whether or not a line is also holding them
        /// - so that refusal is gone.
        ///
        /// Nothing double-counts as a result, and this was true before the
        /// refusal was lifted rather than arranged for it. Both sheets
        /// that add these up already settle the same way, in the same
        /// words: the line wins. DirectLabourController skips a placement
        /// whose code is on a line that day, because the line is what
        /// feeds OWE; StrengthSummaryController counts inDepartment only
        /// where the code is not in allocatedLineByCode, so its
        /// onLine + inDepartment cannot count one person twice.
        ///
        /// So a person on both is on the layout twice and in the totals
        /// once, which is exactly what was asked for. The reply still says
        /// which line holds them - scanning the wrong badge should not be
        /// silent just because it is now allowed.
        [HttpPost("allocate")]
        public async Task<IActionResult> Allocate([FromBody] AllocateRequest request)
        {
            try
            {
                var code = (request.EmployeeCode ?? string.Empty).Trim();
                if (code.Length == 0)
                    return BadRequest(new { Success = false, Message = "No employee scanned." });

                var roster = (await FetchRosterAsync())
                    .ToDictionary(e => (e.Tno ?? string.Empty).Trim(), StringComparer.OrdinalIgnoreCase);

                if (!roster.TryGetValue(code, out var employee))
                    return BadRequest(new
                    {
                        Success = false,
                        Message = $"{code} is not on the roster.",
                    });

                var onLine = (await _layouts.GetActiveLayoutTransactionsAsync())
                    .FirstOrDefault(t => string.Equals(
                        (t.EmployeeCode ?? string.Empty).Trim(), code,
                        StringComparison.OrdinalIgnoreCase));

                // Where they are now, read before the write, so the reply
                // can say they were moved rather than leaving the
                // supervisor to notice a slot has quietly emptied.
                var existing = await _departments.FindPlacementAsync(code);

                await _departments.AllocateAsync(
                    request.WorkDetailId, code, (request.AllocatedBy ?? string.Empty).Trim());

                return Ok(new
                {
                    Success = true,
                    employeeCode = code,
                    employeeName = (employee.Name ?? string.Empty).Trim(),
                    payrollDepartment = (employee.DeptName ?? string.Empty).Trim(),
                    payrollDesignation = (employee.DesignationName ?? string.Empty).Trim(),
                    movedFrom = existing is null
                        ? null
                        : $"{existing.Value.Department} - {existing.Value.WorkDetail}",
                    // Not a refusal any more, but still worth saying. The
                    // supervisor meant to do this or scanned the wrong
                    // badge, and only one of those is improved by silence.
                    alsoOnLine = onLine?.LineId,
                });
            }
            catch (Exception ex)
            {
                return BadRequest(new { Success = false, Message = ex.Message });
            }
        }

        [HttpPost("deallocate/{workDetailId:long}")]
        public async Task<IActionResult> Deallocate(long workDetailId)
        {
            try
            {
                var removed = await _departments.DeallocateAsync(workDetailId);
                return Ok(new { Success = true, removed });
            }
            catch (Exception ex)
            {
                return BadRequest(new { Success = false, Message = ex.Message });
            }
        }

        private static string Name(string? department)
        {
            var name = (department ?? string.Empty).Trim();
            return name.Length == 0 ? "(NO DEPARTMENT)" : name;
        }

        private async Task<List<CompanyApiEmployee>> FetchRosterAsync()
        {
            // Employee_Att returns the roster only for a range including
            // the current day, so this asks for today both ways.
            var today = DateTime.Now.Date;
            var employees = await _companyApiClient.FetchEmployeesAsync(CompCode, today, today);
            return employees
                .Where(e => !string.IsNullOrWhiteSpace(e.Tno))
                .Where(e => e.IsStillEmployedOn(today))
                .GroupBy(e => e.Tno!.Trim(), StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .ToList();
        }
    }
}
