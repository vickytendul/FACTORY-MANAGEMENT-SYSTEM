using FactoryManagementSystem.Entities;
using FactoryManagementSystem.Services;
using FactoryManagementSystem.Services.Departments;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace FactoryManagementSystem.Controllers
{
    /// Everybody who came in and did not stand on a sewing line.
    ///
    /// Cutting, the stores, quality, packing, HR, the gate, the
    /// canteen - whatever departments the factory lays out. They are
    /// in the factory and their day costs the same four hundred and
    /// eighty minutes as anybody else's, but they make no pieces, so
    /// no line's OWE has ever had anything to say about them. The
    /// sheet simply did not mention them.
    ///
    /// This counts them. It does NOT change OWE: the figures come back
    /// as their own block and the report prints them under the factory
    /// total rather than inside it. What the floor reads today it goes
    /// on reading.
    ///
    /// The sheet calls this block INDIRECT, in the trade's own sense:
    /// the operators on the lines are the direct labour, and everybody
    /// whose day is not spent making a piece is indirect. One block,
    /// not two. Splitting it into the work a line needs done for it
    /// and the work that keeps the factory open was tried and taken
    /// out: it drew a line the floor does not draw, and it invited
    /// reading one half as the real figure and losing the other.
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

        // Training and sampling used to be left out of this count,
        // because trainees also print in the UPSKILLING row above and
        // one person should not appear on a sheet twice. They are back
        // in. The block's job changed: it is no longer only a list of
        // who is off the lines, it is one side of a sum that has to
        // come to the factory's own headcount. Leave four trainees out
        // and the sum is short by four, which reads as a fault in the
        // figures rather than as a rule nobody can see.
        //
        // So UPSKILLING is now a view of some of the people counted
        // here, not a block beside them, and it says so.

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

        private static string Label(string? name)
        {
            var text = (name ?? string.Empty).Trim();
            return text.Length == 0 ? "(NO DEPARTMENT)" : text.ToUpperInvariant();
        }

        /// Indirect labour over a range, by department.
        ///
        /// Counted from the department layouts: everybody allocated to
        /// a department that is not a sewing line, who came in. Not by
        /// subtracting the lines from payroll, which was tried first
        /// and was wrong by three hundred and forty-eight people - see
        /// the roster comment below for why.
        ///
        /// A department with nobody in its layout does not appear.
        /// That is the right way round here: the layout is the
        /// factory's own list, and somebody missing from it is a
        /// question for the layout, not a figure to invent.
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
                // operator look indirect, which is a far worse answer
                // than none. Said in the response.
                return Ok(new
                {
                    success = false,
                    message = "The line layout could not be read, so indirect "
                        + "labour cannot be told apart from the lines.",
                });
            }

            // Who is laid out in which department, by employee code.
            //
            // This, and not payroll, is the roster. Payroll's company
            // code reaches past this unit - it had eight hundred and
            // ninety-two people present on a day the factory's own
            // strength summary counted five hundred and forty-four -
            // so subtracting the lines from payroll left three hundred
            // and forty-eight people over, filed under department
            // names like TAILOR that this factory does not have. The
            // department layout is the factory's own list of who works
            // where, kept by the people who allocate them, and it is
            // the list the strength summary already reads.
            if (_departments == null)
            {
                return Ok(new
                {
                    success = false,
                    message = "The department layouts are not available, so "
                        + "indirect labour cannot be counted.",
                });
            }

            Dictionary<string, (string Department, string WorkDetail)> placements;
            try
            {
                placements = await _departments.GetPlacementsByCodeAsync();
            }
            catch
            {
                return Ok(new
                {
                    success = false,
                    message = "The department layouts could not be read, so "
                        + "indirect labour cannot be counted.",
                });
            }

            // Payroll still answers one question: what somebody is,
            // not where. The tailor split runs off the designation,
            // through the same rule the line rows use, so a tailor in
            // cutting is a tailor by the same test either side of the
            // sheet.
            var byCode = new Dictionary<string, CompanyApiEmployee>(
                StringComparer.OrdinalIgnoreCase);
            foreach (var employee in roster)
            {
                var code = (employee.Tno ?? string.Empty).Trim();
                if (code.Length > 0) byCode[code] = employee;
            }

            // Per department: person-days, and the same tailor split
            // every other headcount on the sheet uses.
            var present = new Dictionary<string, (string Label, int Total, int Tailors)>(
                StringComparer.OrdinalIgnoreCase);

            // And within each department, what payroll calls them.
            //
            // The tailor column says how many tailors are off the
            // lines; it does not say what the other nine in cutting
            // are, and "others" is not an answer anybody can act on. A
            // tailor in cutting is a sewing operator not sewing, a
            // checker is a checker, and a helper is neither - the
            // floor needs the designation to know which of those it is
            // looking at and whether anybody can be moved.
            //
            // Payroll's own designation, uppercased, grouped as it
            // comes. Not mapped onto a tidier list: a name nobody
            // recognises is a question for payroll, and inventing a
            // category to hide it in would bury the one thing worth
            // seeing.
            var roles = new Dictionary<string, Dictionary<string, int>>(
                StringComparer.OrdinalIgnoreCase);
            var people = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var days = 0;

            // Everybody on a line who came in, counted here too.
            //
            // Not because the sheet needs the figure - it has its own,
            // out of the OWE rows - but so the two can be added up and
            // checked against the factory. Two numbers that are meant
            // to account for everybody, and no line that says so, is
            // how three hundred and forty-eight people went missing
            // without anybody noticing for two days.
            var onLinePresent = 0;

            for (var day = from; day <= to; day = day.AddDays(1))
            {
                var codes = await _attendance.GetCodesForDateAsync(day);
                if (codes.Count == 0) continue;
                days++;

                foreach (var code in onLine)
                {
                    if (!codes.TryGetValue(code, out var lineCode)) continue;
                    if (CompanyAttendanceService.IsPresent(lineCode)) onLinePresent++;
                }

                foreach (var (code, placement) in placements)
                {
                    // Nobody should be on a line and in a department
                    // layout at once, and the strength summary's own
                    // balance of nought says nobody is. Checked anyway:
                    // if it ever happens, the line is the answer that
                    // feeds OWE, so the line wins - and counting the
                    // person in both would break the very tally this
                    // block exists to let the floor run.
                    if (onLine.Contains(code)) continue;

                    if (!codes.TryGetValue(code, out var payrollCode)) continue;
                    if (!CompanyAttendanceService.IsPresent(payrollCode)) continue;

                    var label = Label(placement.Department);
                    byCode.TryGetValue(code, out var employee);
                    var isTailor = SummaryService.CategoryFor(
                        employee?.DeptName, employee?.DesignationName) == "Tailor";

                    present.TryGetValue(label, out var row);
                    present[label] = (
                        label,
                        row.Total + 1,
                        row.Tailors + (isTailor ? 1 : 0));

                    var role = (employee?.DesignationName ?? string.Empty).Trim();
                    role = role.Length == 0
                        ? "(NO DESIGNATION)"
                        : role.ToUpperInvariant();
                    if (!roles.TryGetValue(label, out var within))
                    {
                        within = new Dictionary<string, int>(
                            StringComparer.OrdinalIgnoreCase);
                        roles[label] = within;
                    }
                    within[role] = within.GetValueOrDefault(role) + 1;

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
                    // Biggest first: the department's own shape, read
                    // left to right.
                    roles = roles.GetValueOrDefault(r.Label)
                        ?.OrderByDescending(x => x.Value)
                        .ThenBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
                        .Select(x => new { role = x.Key, present = x.Value })
                        .ToList()
                        ?? [],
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
                // The three figures that have to add up: everybody on
                // a line who came in, everybody off one who came in,
                // and the factory. The sheet prints all three so the
                // floor can run the sum by eye.
                onLinePresent,
                factoryPresent = onLinePresent + total,
                rows,
            });
        }
    }
}
