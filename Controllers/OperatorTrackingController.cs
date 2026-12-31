using FactoryManagementSystem.Services.Attendance;
using FactoryManagementSystem.Services.Layouts;
using FactoryManagementSystem.Entities;
using FactoryManagementSystem.Services;
using FactoryManagementSystem.Services.Employees;
using Google.Cloud.Firestore;
using Microsoft.AspNetCore.Mvc;

namespace FactoryManagementSystem.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    public class OperatorTrackingController : ControllerBase
    {
        private readonly FirestoreService _firestore;
        private readonly CompanyAttendanceService _companyAttendance;
        private readonly ILayoutRepository _layouts;
        private readonly IAttendanceRepository _attendance;

        public OperatorTrackingController(
            FirestoreService firestore,
            CompanyAttendanceService companyAttendance,
            ILayoutRepository layouts,
            IAttendanceRepository attendance,
            IEmployeeRepository employees)
        {
            _layouts = layouts;
            _attendance = attendance;
            _firestore = firestore;
            _employees = employees;
            _companyAttendance = companyAttendance;
        }

        /// So the roster follows Employees__Source like the rest of the app.
        private readonly IEmployeeRepository _employees;

        [HttpGet]
        public async Task<IActionResult> Get(DateTime date)
        {
            try
            {
                var utcDate = DateTime.SpecifyKind(date.Date, DateTimeKind.Utc);

                // All active employees (needed for complete list) - cached, shared
                // with the Dashboard/Skill Update Operators tab.
                var employees = (await _employees.GetAllAsync())
                    .Where(x => x.IsActive)
                    .ToList();

                // Cached, shared with the Attendance backup-suggestion flow.
                var layoutTransactions = await _layouts.GetActiveLayoutTransactionsAsync();

                // Status comes from payroll (real for everyone, every day);
                // AttendanceTransactions is still read, but only for the one
                // thing payroll does not know - who is covering for whom.
                var payrollAttendance = await _companyAttendance.GetCodesForDateAsync(date);

                // The cover rows, which is all the comment above says
                // this read is for. It had been asking for the whole
                // day - twenty-three columns of every attendance row,
                // uncached - to use two fields of the seventy-odd rows
                // in five hundred that name a replacement.
                var attendanceTransactions =
                    await _attendance.GetCoverRowsForDatesAsync(new[] { utcDate });

                // Build lookup by employee code
                var layoutByEmployee = layoutTransactions
                    .GroupBy(x => x.EmployeeCode)
                    .ToDictionary(g => g.Key, g => g.First());

                var attendanceByEmployee = attendanceTransactions
                    .GroupBy(x => x.EmployeeCode)
                    .ToDictionary(g => g.Key, g => g.First());

                var result = employees.Select(emp =>
                {
                    var hasAllocation = layoutByEmployee.TryGetValue(emp.EmployeeCode, out var layout);
                    attendanceByEmployee.TryGetValue(emp.EmployeeCode, out var attendance);

                    return new
                    {
                        EmployeeCode = emp.EmployeeCode,
                        EmployeeBarcode = emp.EmployeeBarcode,
                        EmployeeName = emp.EmployeeName,
                        Grade = emp.Grade,
                        Zone = hasAllocation ? layout!.ZoneName : "-",
                        Line = hasAllocation ? layout!.LineName : "-",
                        CC = hasAllocation ? layout!.CCNo : "-",
                        Operation = hasAllocation ? layout!.OperationName : "Not Allocated",
                        // The vendor's own code ("P" / "AB" / "LV" / ...).
                        // "-" when payroll reported nothing for them, rather
                        // than the old blanket default of Present.
                        AttendanceStatus = payrollAttendance.GetValueOrDefault(emp.EmployeeCode) is { Length: > 0 } code
                            ? code
                            : "-",
                        // Null where nobody is standing in, where before
                        // an employee with an attendance row and no
                        // cover came back as an empty string. The page
                        // tests these for null, so that row drew an
                        // empty cell instead of its fallback.
                        ReplacementEmployeeCode = attendance?.ReplacementCode,
                        ReplacementEmployeeName = attendance?.ReplacementName
                    };
                }).OrderBy(x => x.EmployeeCode).ToList();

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
}
