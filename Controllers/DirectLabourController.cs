using FactoryManagementSystem.Services;
using FactoryManagementSystem.Services.Departments;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace FactoryManagementSystem.Controllers
{
    /// Everybody who came in and did not stand on a sewing line.
    ///
    /// Cutting, the fabric and trims stores, the FG warehouse, and
    /// whatever else payroll files people under. They are in the
    /// factory and their day costs the same four hundred and eighty
    /// minutes as anybody else's, but they make no pieces, so no line's
    /// OWE has ever had anything to say about them. The sheet simply
    /// did not mention them.
    ///
    /// This counts them. It does NOT change OWE: the figures come back
    /// as their own block and the report prints them under the factory
    /// total rather than inside it. What the floor reads today it goes
    /// on reading.
    [ApiController]
    [Route("api/direct")]
    public class DirectLabourController : ControllerBase
    {
        private readonly CompanyApiClient _companyApi;
        private readonly CompanyAttendanceService _attendance;
        private readonly FirestoreService _firestore;
        private readonly DepartmentLayoutRepository? _departments;

        private const int CompCode = 17;
        private const int WorkingMinutesPerDay = 480;

        /// Departments whose people are deliberately NOT direct labour.
        ///
        /// Both are already counted somewhere else on the sheet -
        /// trainees in the UPSKILLING row, and for the same stated
        /// reason: they are learning rather than producing, and a
        /// learner's minutes in with the floor's would say the factory
        /// was slower than it was. Compared with punctuation and case
        /// removed, because payroll spells a department however the
        /// person typing it spelled it that day.
        private static readonly string[] NotDirect =
        {
            "TRAININGANDDEVELOPMENT",
            "SAMPLING",
        };

        public DirectLabourController(
            CompanyApiClient companyApi,
            CompanyAttendanceService attendance,
            FirestoreService firestore,
            DepartmentLayoutRepository? departments = null)
        {
            _companyApi = companyApi;
            _attendance = attendance;
            _firestore = firestore;
            _departments = departments;
        }

        private static string Key(string? name)
        {
            var text = (name ?? string.Empty).Trim().ToUpperInvariant();
            return new string(text.Where(char.IsLetterOrDigit).ToArray());
        }

        private static string Label(string? name)
        {
            var text = (name ?? string.Empty).Trim();
            return text.Length == 0 ? "(NO DEPARTMENT)" : text.ToUpperInvariant();
        }

        /// Direct labour over a range, by department.
        ///
        /// Counted by subtraction rather than from a list of department
        /// names. A list is the one way to get this wrong twice over -
        /// a department left off it loses its people silently, and a
        /// department named that also appears on a line counts the same
        /// person in two places. So: everybody payroll has present,
        /// less everybody standing on a sewing line, less the two
        /// departments the sheet counts elsewhere. Whatever is left is
        /// direct, grouped under the department payroll files it under.
        /// A department nobody has thought of yet appears on its own.
        [Authorize]
        [HttpGet("summary")]
        public async Task<IActionResult> Summary(
            DateTime? fromDate, DateTime? toDate)
        {
            var from = (fromDate ?? DateTime.Now).Date;
            var to = (toDate ?? fromDate ?? DateTime.Now).Date;
            if (to < from) (from, to) = (to, from);

            // The roster for the range: who exists and what payroll
            // files them under. Department membership does not change
            // by the day, so this is read once rather than per day -
            // only attendance is a daily question.
            var roster = await _companyApi.FetchEmployeesAsync(CompCode, from, to);

            // Everybody standing on a sewing line, as the layout has it
            // now. The same snapshot the OWE rows above are built from,
            // which is what matters here: direct is defined as "not in
            // those rows", so it has to be the same reading of who is
            // in them. For a range in the past this means somebody who
            // has since moved onto a line is treated as being on it
            // then too.
            var onLine = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (var transaction in
                    await _firestore.GetActiveLayoutTransactionsAsync())
                {
                    if (!transaction.IsActive) continue;
                    var code = (transaction.EmployeeCode ?? string.Empty).Trim();
                    if (code.Length > 0) onLine.Add(code);
                }
            }
            catch
            {
                // A layout that cannot be read would make every line
                // operator look like direct labour, which is a far
                // worse answer than none. Said in the response.
                return Ok(new
                {
                    success = false,
                    message = "The line layout could not be read, so direct "
                        + "labour cannot be told apart from the lines.",
                    rows = Array.Empty<object>(),
                });
            }

            // The department layouts for the two that are counted
            // elsewhere. Read as well as the payroll department,
            // because a trainee is usually still filed under whatever
            // payroll had them as - that gap is the whole reason the
            // department is laid out at all.
            var countedElsewhere = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (_departments != null)
            {
                try
                {
                    foreach (var department in
                        await _departments.GetDepartmentsWithLayoutsAsync())
                    {
                        if (!NotDirect.Contains(Key(department))) continue;
                        foreach (var allocation in
                            await _departments.GetActiveAllocationsAsync(department))
                        {
                            var code = (allocation.EmployeeCode ?? string.Empty).Trim();
                            if (code.Length > 0) countedElsewhere.Add(code);
                        }
                    }
                }
                catch
                {
                    // Leaves trainees counted as direct for this read
                    // rather than taking the block down.
                }
            }

            // Per department: person-days, and the same tailor split
            // every other headcount on the sheet uses.
            var present = new Dictionary<string, (string Label, int Total, int Tailors)>(
                StringComparer.OrdinalIgnoreCase);
            var people = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var days = 0;

            for (var day = from; day <= to; day = day.AddDays(1))
            {
                var codes = await _attendance.GetCodesForDateAsync(day);
                if (codes.Count == 0) continue;
                days++;

                foreach (var employee in roster)
                {
                    var code = (employee.Tno ?? string.Empty).Trim();
                    if (code.Length == 0) continue;
                    if (onLine.Contains(code)) continue;
                    if (countedElsewhere.Contains(code)) continue;
                    if (NotDirect.Contains(Key(employee.DeptName))) continue;

                    if (!codes.TryGetValue(code, out var payrollCode)) continue;
                    if (!CompanyAttendanceService.IsPresent(payrollCode)) continue;

                    var label = Label(employee.DeptName);
                    var isTailor = SummaryService.CategoryFor(
                        employee.DeptName, employee.DesignationName) == "Tailor";

                    present.TryGetValue(label, out var row);
                    present[label] = (
                        label,
                        row.Total + 1,
                        row.Tailors + (isTailor ? 1 : 0));
                    people.Add(code);
                }
            }

            var rows = present.Values
                .OrderByDescending(r => r.Total)
                .ThenBy(r => r.Label, StringComparer.OrdinalIgnoreCase)
                .Select(r => new
                {
                    department = r.Label,
                    // Person-days over a range, people over one day -
                    // the same thing the factory row's manpower is, and
                    // divided by the same working minutes.
                    present = r.Total,
                    tailors = r.Tailors,
                    others = r.Total - r.Tailors,
                    availableMinutes = (double)r.Total * WorkingMinutesPerDay,
                })
                .ToList();

            var total = rows.Sum(r => r.present);

            return Ok(new
            {
                success = true,
                fromDate = from.ToString("yyyy-MM-dd"),
                toDate = to.ToString("yyyy-MM-dd"),
                days,
                // How many different people, as against person-days.
                headcount = people.Count,
                present = total,
                tailors = rows.Sum(r => r.tailors),
                others = rows.Sum(r => r.others),
                availableMinutes = (double)total * WorkingMinutesPerDay,
                rows,
            });
        }
    }
}
