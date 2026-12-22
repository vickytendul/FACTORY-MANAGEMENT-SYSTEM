using FactoryManagementSystem.Entities;
using FactoryManagementSystem.Services;
using FactoryManagementSystem.Services.Departments;
using FactoryManagementSystem.Services.Employees;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace FactoryManagementSystem.Controllers
{
    /// The trainer's sheet, as a screen.
    ///
    /// One row per trainee learning one operation: who, on which line,
    /// on which CC, learning what, how many days they have been at it,
    /// how many pieces that comes to, and what fraction of a trained
    /// operator's output that is.
    ///
    /// Deliberately independent of the layout. A trainee is not on a
    /// line's layout and is not allocated through it - they sit under
    /// the TRAINING AND DEVELOPMENT department - so nothing here can
    /// reach OWE or the strength counts. That is the point of the
    /// module, not a side effect of it.
    [ApiController]
    [Route("api/training")]
    public class TrainingController : ControllerBase
    {
        private readonly FirestoreService _firestore;
        private readonly IEmployeeRepository _employees;

        /// The department layouts, which is where trainees actually stand.
        ///
        /// Optional on purpose: they live only on Supabase, so a
        /// Firestore-only deployment resolves null here and the sheet
        /// still opens with whoever has been added to it by hand. Same
        /// terms AccessTierService is given the repository on.
        private readonly DepartmentLayoutRepository? _departments;

        /// Payroll, for the names.
        ///
        /// Not EmployeeMaster: somebody is put on a TRAINING AND
        /// DEVELOPMENT work detail the week they join, and the sheet
        /// came back with forty-eight codes and no names because the
        /// master had not heard of any of them yet. The department
        /// layout is read off payroll for exactly this reason, and the
        /// sheet built on top of it has to read off the same roster.
        private readonly CompanyApiClient _companyApi;

        private const int CompCode = 17;

        /// The same working day the OWE report measures the factory's
        /// available minutes by, so a trainee's minutes and a line's
        /// minutes are the same kind of minute.
        ///
        /// Spelled out here because LineSummaryController and
        /// DashboardController each spell it out too - a third copy of
        /// one number is a poor thing, and making it shared would mean
        /// reaching into both of those for a change that is about
        /// neither.
        private const double WorkingMinutesPerDay = 480;

        /// Payroll again, for who was in on the day being shown.
        ///
        /// A trainee is not on a line's layout, so none of the
        /// attendance this backend keeps per line says anything about
        /// them - payroll is the only place their day is recorded. It is
        /// also the place the OWE sheet counts the factory's attendance
        /// from, which is what keeps the two from disagreeing.
        private readonly CompanyAttendanceService _attendance;

        public TrainingController(
            FirestoreService firestore,
            IEmployeeRepository employees,
            CompanyApiClient companyApi,
            CompanyAttendanceService attendance,
            DepartmentLayoutRepository? departments = null)
        {
            _firestore = firestore;
            _employees = employees;
            _companyApi = companyApi;
            _attendance = attendance;
            _departments = departments;
        }

        /// The codes payroll calls tailors, by the factory's own rule.
        ///
        /// SummaryService.CategoryFor and not a test written here: that
        /// is the rule every other headcount on the OWE sheet is split
        /// by, and a second copy would let this row disagree with the
        /// rows above it about who is a tailor while both looked right.
        ///
        /// A trainee sits in TRAINING AND DEVELOPMENT, so it is their
        /// DESIGNATION that answers this, not their department - which
        /// is exactly the case CategoryFor's second test is there for.
        ///
        /// Empty on a vendor failure, so the split reads as nobody
        /// rather than taking the sheet down.
        private async Task<HashSet<string>> TailorCodesAsync()
        {
            var tailors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var today = DateTime.Now.Date;
                foreach (var employee in
                    await _companyApi.FetchEmployeesAsync(CompCode, today, today))
                {
                    var code = (employee.Tno ?? string.Empty).Trim();
                    if (code.Length == 0) continue;
                    if (SummaryService.CategoryFor(
                            employee.DeptName, employee.DesignationName) == "Tailor")
                    {
                        tailors.Add(code);
                    }
                }
            }
            catch
            {
                // See above - the row still prints, the split reads nil.
            }
            return tailors;
        }

        /// Payroll's word for a day, in a word.
        ///
        /// The classification is CompanyAttendanceService's, not this
        /// controller's, so that "present" means the same thing on this
        /// sheet as it does on the OWE report. A code none of the rules
        /// cover comes back empty rather than guessed at - the screen
        /// then says nothing rather than something wrong.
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

        /// Names by employee code: payroll first, the employee master
        /// behind it.
        ///
        /// Both, because neither is complete on its own. Payroll knows
        /// the new starters the master has not caught up with; the
        /// master keeps somebody payroll has released, and a trainee who
        /// left halfway through should still have a name on last month's
        /// sheet.
        private async Task<Dictionary<string, string>> NamesAsync()
        {
            var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            try
            {
                foreach (var employee in await _employees.GetAllAsync())
                {
                    var code = (employee.EmployeeCode ?? string.Empty).Trim();
                    if (code.Length == 0) continue;
                    names[code] = employee.EmployeeName;
                }
            }
            catch
            {
                // The master is the fallback, not the answer - carry on.
            }

            try
            {
                // Employee_Att returns the roster only for a range
                // including the current day, so this asks for today both
                // ways, the same as the department layout does.
                var today = DateTime.Now.Date;
                foreach (var employee in await _companyApi.FetchEmployeesAsync(CompCode, today, today))
                {
                    var code = (employee.Tno ?? string.Empty).Trim();
                    var name = (employee.Name ?? string.Empty).Trim();
                    if (code.Length == 0 || name.Length == 0) continue;
                    names[code] = name;
                }
            }
            catch
            {
                // A payroll outage leaves whatever the master knew.
            }

            return names;
        }

        /// The department trainees are allocated to, as payroll spells it.
        ///
        /// Compared on letters alone, so TRAINING & DEVELOPMENT, a double
        /// space or a difference in case all still match. The name is
        /// typed into Layout Master rather than picked from a table -
        /// TRAING AND DEVELOPMENT was carried for a while before somebody
        /// renamed it - so matching the exact string would be matching a
        /// spelling nobody guaranteed.
        private const string TrainingDepartmentKey = "TRAININGANDDEVELOPMENT";

        private static string DepartmentKey(string? name) =>
            new string((name ?? string.Empty)
                .Where(char.IsLetterOrDigit)
                .Select(char.ToUpperInvariant)
                .ToArray());

        /// Who payroll has standing in the training department today, by
        /// employee code, with the work detail they are on.
        ///
        /// Empty when there is no Supabase, when no training department
        /// has been laid out yet, or when the lookup fails: the sheet is
        /// worth opening without it, and a page that refuses to load
        /// because a second source was unreachable is a page nobody can
        /// use to write down today's pieces.
        private async Task<Dictionary<string, string>> TrainingDepartmentAsync()
        {
            var empty = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (_departments == null) return empty;

            try
            {
                var department = (await _departments.GetDepartmentsWithLayoutsAsync())
                    .FirstOrDefault(d => DepartmentKey(d) == TrainingDepartmentKey);

                if (department == null) return empty;

                var details = (await _departments.GetWorkDetailsAsync(department))
                    .ToDictionary(d => d.Id, d => d.WorkDetail ?? string.Empty);

                var allocations = await _departments.GetActiveAllocationsAsync(department);

                var byCode = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var allocation in allocations)
                {
                    var code = (allocation.EmployeeCode ?? string.Empty).Trim();
                    if (code.Length == 0) continue;
                    byCode[code] = details.GetValueOrDefault(allocation.WorkDetailId) ?? string.Empty;
                }

                return byCode;
            }
            catch
            {
                return empty;
            }
        }

        private static string DayKey(DateTime? date) =>
            (date ?? DateTime.Now).Date.ToString("yyyy-MM-dd");

        private string CallerCode()
        {
            var name = User.Identity?.Name?.Trim();
            if (string.IsNullOrEmpty(name)) return string.Empty;
            return string.Equals(name, "open-access", StringComparison.OrdinalIgnoreCase)
                ? string.Empty
                : name;
        }

        /// The whole sheet.
        ///
        /// Opens with everybody standing in the TRAINING AND DEVELOPMENT
        /// department, not only those somebody has already typed in. A
        /// trainee is put on a work detail there as part of being put in
        /// training at all, and asking a trainer to type the same person
        /// in a second time is asking for a sheet that is quietly short
        /// of whoever they forgot.
        ///
        /// Those extra rows carry no operation and no target yet, and
        /// say so. They are a prompt, not a record: nothing is written
        /// for them until somebody says what they are learning.
        ///
        /// Every figure here is derived from the daily rows rather than
        /// stored: days is how many there are, total is their sum. A
        /// stored total and the rows behind it part company the first
        /// time somebody corrects a day, and only the rows can be
        /// checked afterwards.
        ///
        /// GET: api/training?includeCompleted=false
        [HttpGet]
        public async Task<IActionResult> Get(
            [FromQuery] bool includeCompleted = false,
            [FromQuery] DateTime? date = null)
        {
            var today = DayKey(date);
            var inDepartment = await TrainingDepartmentAsync();

            // One payroll read for the whole sheet, for the day being
            // shown rather than for today: looking back at a Tuesday has
            // to say who was in on the Tuesday. Never throws - a vendor
            // failure leaves every row's attendance empty, and the sheet
            // says nothing about it rather than failing to open.
            var attendance = await _attendance.GetCodesForDateAsync(
                (date ?? DateTime.Now).Date);

            var assignmentDocs = (await _firestore.TrainingAssignments.GetSnapshotAsync())
                .Documents
                .Select(d => (Id: d.Id, Record: d.ConvertTo<TrainingAssignment>()))
                .Where(x => includeCompleted || x.Record.IsActive)
                .ToList();

            // One read of the whole collection rather than one per
            // trainee: a sheet of twenty people would otherwise be
            // twenty queries, and the collection holds one small row per
            // trainee per day.
            var outputsByAssignment = (await _firestore.TrainingDailyOutputs.GetSnapshotAsync())
                .Documents
                .Select(d => d.ConvertTo<TrainingDailyOutput>())
                .GroupBy(o => o.AssignmentId)
                .ToDictionary(g => g.Key, g => g.ToList());

            // Read once for the whole sheet, and used for the stored
            // rows as well as the prompts: a record created while
            // payroll was not answering has no name of its own, and
            // this is what puts one on it as soon as payroll answers
            // again. See Add for how a record comes to be nameless.
            var roster = await NamesAsync();

            var rows = assignmentDocs
                .Select(x =>
                {
                    var days = outputsByAssignment.GetValueOrDefault(x.Id)
                        ?? new List<TrainingDailyOutput>();

                    var dayCount = days.Count;
                    var total = days.Sum(d => d.Qty);

                    // Nothing earned against nothing planned is not nought
                    // per cent, it is unanswerable - and a sheet that
                    // prints 0% against a trainee whose target was never
                    // set is a sheet that gets somebody a talking-to they
                    // did not earn.
                    double? efficiency = x.Record.DailyTarget > 0 && dayCount > 0
                        ? Math.Round(
                            (double)total / (x.Record.DailyTarget * dayCount) * 100, 1)
                        : null;

                    var payrollCode = attendance.GetValueOrDefault(
                        (x.Record.EmployeeCode ?? string.Empty).Trim()) ?? string.Empty;

                    return new TrainingRow
                    {
                        Id = x.Id,
                        EmployeeCode = x.Record.EmployeeCode,
                        // The stored name, or the roster's where there
                        // is none stored - see the roster read above.
                        EmployeeName = string.IsNullOrWhiteSpace(x.Record.EmployeeName)
                            ? roster.GetValueOrDefault(
                                  (x.Record.EmployeeCode ?? string.Empty).Trim())
                              ?? string.Empty
                            : x.Record.EmployeeName,
                        AttendanceCode = payrollCode,
                        AttendanceStatus = StatusWord(payrollCode),
                        LineId = x.Record.LineId,
                        LineName = x.Record.LineName,
                        CcId = x.Record.CcId,
                        CcNo = x.Record.CcNo,
                        OperationName = x.Record.OperationName,
                        DailyTarget = x.Record.DailyTarget,
                        StartDate = x.Record.StartDate,
                        IsActive = x.Record.IsActive,
                        CompletedDate = x.Record.CompletedDate,
                        NoOfDays = dayCount,
                        TotalProduction = total,
                        Efficiency = efficiency,
                        // What this trainee made today, so the screen can
                        // show the box already filled in rather than
                        // inviting a second entry for the same day.
                        TodayQty = days
                            .Where(d => d.EntryDate == today)
                            .Select(d => (int?)d.Qty)
                            .FirstOrDefault(),
                        InDepartment = inDepartment.ContainsKey(x.Record.EmployeeCode),
                        WorkDetail = inDepartment.GetValueOrDefault(x.Record.EmployeeCode) ?? string.Empty,
                    };
                })
                .ToList();

            // Everybody on a training work detail who has no record on
            // this sheet yet. Added only when the live sheet is being
            // shown: a finished-stint view is a look back at what was
            // written down, and the department's people today do not
            // belong in it.
            if (!includeCompleted)
            {
                var alreadyOn = rows
                    .Where(r => r.IsActive)
                    .Select(r => r.EmployeeCode)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                var missing = inDepartment.Keys
                    .Where(code => !alreadyOn.Contains(code))
                    .ToList();

                if (missing.Count > 0)
                {
                    foreach (var code in missing)
                    {
                        rows.Add(new TrainingRow
                        {
                            // No id, because there is nothing stored yet.
                            // The screen reads this as "needs setting up"
                            // and offers the form rather than a box to
                            // type today's pieces into.
                            Id = string.Empty,
                            EmployeeCode = code,
                            EmployeeName = roster.GetValueOrDefault(code) ?? string.Empty,
                            // Said on a prompt row too. Whether somebody
                            // is in today is worth knowing before being
                            // set up, not only after.
                            AttendanceCode =
                                attendance.GetValueOrDefault(code) ?? string.Empty,
                            AttendanceStatus = StatusWord(
                                attendance.GetValueOrDefault(code)),
                            OperationName = string.Empty,
                            IsActive = true,
                            InDepartment = true,
                            WorkDetail = inDepartment[code],
                        });
                    }
                }
            }

            // One list, in name order, and a row stays where it is when it
            // is set up.
            //
            // Sorting the not-yet-set-up rows to the top read well on
            // paper - the rows needing something done, first - and was
            // wrong in the hand. The sheet opens with fifty people the
            // department says are training. Fill in the line, the
            // operation and the target against the first of them, press
            // Set up, and that row stopped being a prompt and went to the
            // bottom of the fifty, out of sight. What the trainer saw was
            // the row they had just filled in going blank again: the work
            // looked like it had not been saved at all.
            //
            // What says how many are still waiting is the count in the
            // toolbar, which is read without moving anything.
            var ordered = rows
                .OrderBy(r => r.EmployeeName, StringComparer.OrdinalIgnoreCase)
                // Somebody payroll has no name for still has a code, and
                // two of them must not come out in an order that changes
                // between one reading and the next.
                .ThenBy(r => r.EmployeeCode, StringComparer.OrdinalIgnoreCase)
                .ToList();

            return Ok(new
            {
                success = true,
                date = today,
                departmentKnown = _departments != null,
                rows = ordered,
            });
        }

        /// The whole training section in one row, for the day given.
        ///
        /// The OWE report prints a line per line and totals the factory
        /// underneath. Upskilling belongs on that sheet - the people are
        /// in the building and making garments - but NOT inside the
        /// factory's own figures: a trainee is not on a line's layout,
        /// their output is not a line's output, and folding them in
        /// would move every OWE percentage on the sheet. So this is its
        /// own row, read from its own endpoint, and nothing here touches
        /// what the factory rows say.
        ///
        /// ── what is counted, and what is deliberately not ──────────────
        ///
        /// Minutes are available the same way the factory's are: present
        /// people times a working day. Present means payroll's own
        /// present, read from the same call the OWE sheet counts the
        /// factory by.
        ///
        /// There are NO earned minutes and NO OWE percentage. Earning
        /// minutes needs a SAM for the work done, and nothing on a
        /// training record carries one - not the assignment, not the
        /// layout's operation. The CC's SAM is the whole garment's and a
        /// trainee does one operation of it, so using that would not be
        /// an approximation, it would be several times the truth. A
        /// column left empty says "not measured here"; a column filled
        /// with the wrong arithmetic says something false in the same
        /// shape as every real figure beside it.
        ///
        /// What IS measured is the trainer's own question: pieces made
        /// against pieces asked for. Only present trainees' targets are
        /// counted, for the same reason only present people's minutes
        /// are - a target belonging to somebody who did not come in is
        /// not a target the day missed.
        ///
        /// ── a range, counted a day at a time ──────────────────────────
        ///
        /// The OWE sheet is a period, not a date: a week or a month to
        /// date as often as today. So [present] here is person-days, the
        /// same quantity the factory's own TotalPresent is over a range,
        /// and the minutes beside it are worked out from it the same way.
        /// Printing one day's pieces against a month of line figures was
        /// the alternative, and it would have read as the training
        /// section having had a very quiet month.
        ///
        /// Walked a day at a time rather than summed whole, because
        /// present has to be asked per day: somebody in on Monday and
        /// away on Tuesday owes the sheet one day's target, not two and
        /// not none. Each day's payroll read is cached, and the sheet
        /// beside this one already reads attendance per day.
        ///
        /// GET: api/training/summary?fromDate=2026-12-01&toDate=2026-12-22
        [HttpGet("summary")]
        public async Task<IActionResult> Summary(
            [FromQuery] DateTime? date = null,
            [FromQuery] DateTime? fromDate = null,
            [FromQuery] DateTime? toDate = null)
        {
            var from = (fromDate ?? date ?? DateTime.Now).Date;
            var to = (toDate ?? date ?? DateTime.Now).Date;
            if (to < from) (from, to) = (to, from);

            var assignments = (await _firestore.TrainingAssignments.GetSnapshotAsync())
                .Documents
                .Select(d => (Id: d.Id, Record: d.ConvertTo<TrainingAssignment>()))
                .Where(x => x.Record.IsActive)
                .ToList();

            // One read of the whole collection, then grouped by day -
            // rather than a query per day of the period.
            var qtyByDay = (await _firestore.TrainingDailyOutputs.GetSnapshotAsync())
                .Documents
                .Select(d => d.ConvertTo<TrainingDailyOutput>())
                .GroupBy(o => o.EntryDate)
                .ToDictionary(
                    g => g.Key,
                    g => g.GroupBy(o => o.AssignmentId)
                        .ToDictionary(a => a.Key, a => a.Sum(o => o.Qty)));

            // Who among them payroll calls a tailor, by the factory's own
            // rule rather than a second one written here - a trainee is
            // split off the same way every other head on the sheet is.
            var isTailor = await TailorCodesAsync();

            var present = 0;
            var tailors = 0;
            var absent = 0;
            var target = 0;
            var production = 0;

            for (var day = from; day <= to; day = day.AddDays(1))
            {
                var attendance = await _attendance.GetCodesForDateAsync(day);
                var dayKey = day.ToString("yyyy-MM-dd");
                var madeToday = qtyByDay.GetValueOrDefault(dayKey);

                foreach (var (id, record) in assignments)
                {
                    var employee = (record.EmployeeCode ?? string.Empty).Trim();
                    var code = attendance.GetValueOrDefault(employee);

                    if (CompanyAttendanceService.IsAbsent(code)) absent++;
                    if (!CompanyAttendanceService.IsPresent(code)) continue;

                    present++;
                    if (isTailor.Contains(employee)) tailors++;
                    target += record.DailyTarget > 0 ? record.DailyTarget : 0;
                    production += madeToday?.GetValueOrDefault(id) ?? 0;
                }
            }

            // ── earned minutes, from the target and NOT from a SAM ────────
            //
            // There is no SAM for what a trainee does. Not on the
            // assignment, not on the layout's operation, nowhere - the
            // CC's SAM is the whole garment's and a trainee does one
            // operation of it. So the minutes here are earned against
            // the trainee's OWN plan: a day's target is a day's minutes,
            // and the pieces that came off earn their share of it.
            //
            // That makes this percentage "how much of what we asked for
            // did we get", which is the trainer's question and is NOT
            // the factory's OWE above it. The two are never added
            // together, and TOTAL SUMMARY does not include this row.
            var earnedMinutes = target > 0
                ? Math.Round((double)production / target * present * WorkingMinutesPerDay, 0)
                : (double?)null;

            return Ok(new
            {
                success = true,
                fromDate = from.ToString("yyyy-MM-dd"),
                toDate = to.ToString("yyyy-MM-dd"),
                // How many people are in training at all - a headcount,
                // not a person-day figure like the two below it.
                trainees = assignments.Count,
                present,
                tailors,
                others = present - tailors,
                absent,
                availableMinutes = present * WorkingMinutesPerDay,
                earnedMinutes,
                target,
                production,
                // Unanswerable rather than nought where nobody present
                // had a target set - the same rule the sheet itself
                // follows, and for the same reason.
                efficiency = target > 0
                    ? Math.Round((double)production / target * 100, 1)
                    : (double?)null,
            });
        }

        /// Every day this trainee has worked on this operation, oldest
        /// first - the history behind one row of the sheet, which is the
        /// only way to see whether somebody is actually getting faster
        /// rather than having had one good week.
        ///
        /// GET: api/training/{id}/days
        [HttpGet("{id}/days")]
        public async Task<IActionResult> Days(string id)
        {
            if (string.IsNullOrWhiteSpace(id))
                return BadRequest(new { success = false, message = "Which trainee?" });

            var assignment = await _firestore.TrainingAssignments.Document(id).GetSnapshotAsync();
            if (!assignment.Exists)
                return NotFound(new { success = false, message = "That training record is gone." });

            var record = assignment.ConvertTo<TrainingAssignment>();

            var days = (await _firestore.TrainingDailyOutputs
                    .WhereEqualTo(nameof(TrainingDailyOutput.AssignmentId), id)
                    .GetSnapshotAsync())
                .Documents
                .Select(d => d.ConvertTo<TrainingDailyOutput>())
                .OrderBy(d => d.EntryDate, StringComparer.Ordinal)
                .Select(d => new
                {
                    date = d.EntryDate,
                    qty = d.Qty,
                    target = record.DailyTarget,
                    efficiency = record.DailyTarget > 0
                        ? (double?)Math.Round((double)d.Qty / record.DailyTarget * 100, 1)
                        : null,
                    enteredBy = d.EnteredBy,
                    updatedAt = d.UpdatedAt,
                })
                .ToList();

            return Ok(new
            {
                success = true,
                employeeCode = record.EmployeeCode,
                employeeName = record.EmployeeName,
                operationName = record.OperationName,
                ccNo = record.CcNo,
                lineName = record.LineName,
                dailyTarget = record.DailyTarget,
                days,
            });
        }

        /// Put a trainee on an operation.
        ///
        /// A person learning a SECOND operation gets a second record
        /// rather than an edit to this one, so the days and the pieces
        /// behind each skill stay apart. Only a second ACTIVE record for
        /// the same operation is refused - that is the same stint typed
        /// twice.
        [Authorize(Roles = "Admin,IE,Manager")]
        [HttpPost]
        public async Task<IActionResult> Add([FromBody] TrainingAssignmentInput body)
        {
            var code = (body.EmployeeCode ?? string.Empty).Trim().ToUpperInvariant();
            var operation = (body.OperationName ?? string.Empty).Trim();

            if (code.Length == 0)
                return BadRequest(new { success = false, message = "An employee code is needed." });
            if (operation.Length == 0)
                return BadRequest(new { success = false, message = "Which operation is being learnt?" });
            if (body.DailyTarget < 0)
                return BadRequest(new { success = false, message = "A target cannot be negative." });

            // Payroll as well as the master, because a trainee is
            // usually too new to be in the master - refusing them here
            // would refuse exactly the people this sheet is for.
            var names = await NamesAsync();
            names.TryGetValue(code, out var employeeName);

            if (string.IsNullOrWhiteSpace(employeeName))
            {
                // Not being able to NAME somebody is not proof they do
                // not exist.
                //
                // The roster is read live from payroll and held for a
                // minute. The sheet that offered this row read it on
                // the way in and had a name; by the time the trainer
                // had picked a line, an operation and a target and
                // pressed the button, that minute was up, and a vendor
                // that did not answer the second time is swallowed on
                // purpose a few lines up - so this saw an empty roster
                // and called a real person a stranger. The sheet had
                // just printed their name two columns to the left.
                //
                // The department layout is the other witness, and it
                // did not come from payroll: if it has them allocated
                // to TRAINING AND DEVELOPMENT then somebody put them
                // there, which is exactly why this row was offered.
                // Take that as proof of the person, and let the name
                // follow - Get fills it from the roster on the next
                // read that payroll does answer.
                var department = await TrainingDepartmentAsync();
                if (!department.ContainsKey(code))
                {
                    return BadRequest(new
                    {
                        success = false,
                        message =
                            $"{code} is on neither payroll nor the employee "
                            + "master, and the training department has nobody "
                            + "by that code either.",
                    });
                }

                employeeName = string.Empty;
            }

            var alreadyOn = (await _firestore.TrainingAssignments
                    .WhereEqualTo(nameof(TrainingAssignment.EmployeeCode), code)
                    .GetSnapshotAsync())
                .Documents
                .Select(d => d.ConvertTo<TrainingAssignment>())
                .Any(a => a.IsActive && string.Equals(
                    a.OperationName.Trim(), operation, StringComparison.OrdinalIgnoreCase));

            if (alreadyOn)
                return BadRequest(new
                {
                    success = false,
                    message = $"{employeeName} is already learning {operation}.",
                });

            var now = DateTime.UtcNow;
            var document = _firestore.TrainingAssignments.Document();

            await document.SetAsync(new TrainingAssignment
            {
                EmployeeCode = code,
                EmployeeName = employeeName,
                LineId = body.LineId,
                LineName = (body.LineName ?? string.Empty).Trim(),
                CcId = body.CcId,
                CcNo = (body.CcNo ?? string.Empty).Trim(),
                OperationName = operation,
                DailyTarget = body.DailyTarget,
                StartDate = DayKey(body.StartDate),
                IsActive = true,
                CreatedBy = CallerCode(),
                CreatedAt = now,
                UpdatedAt = now,
            });

            return Ok(new { success = true, id = document.Id, employeeName });
        }

        /// Change where a trainee is, what they are learning, or the
        /// target they are read against. The days already written stay -
        /// they are a record of what happened, and a corrected target
        /// re-reads the whole history through the new figure, which is
        /// what somebody correcting a typo means by it.
        [Authorize(Roles = "Admin,IE,Manager")]
        [HttpPut("{id}")]
        public async Task<IActionResult> Update(string id, [FromBody] TrainingAssignmentInput body)
        {
            var document = _firestore.TrainingAssignments.Document(id);
            var snapshot = await document.GetSnapshotAsync();
            if (!snapshot.Exists)
                return NotFound(new { success = false, message = "That training record is gone." });

            var operation = (body.OperationName ?? string.Empty).Trim();
            if (operation.Length == 0)
                return BadRequest(new { success = false, message = "Which operation is being learnt?" });
            if (body.DailyTarget < 0)
                return BadRequest(new { success = false, message = "A target cannot be negative." });

            await document.UpdateAsync(new Dictionary<string, object>
            {
                { nameof(TrainingAssignment.LineId), body.LineId },
                { nameof(TrainingAssignment.LineName), (body.LineName ?? string.Empty).Trim() },
                { nameof(TrainingAssignment.CcId), body.CcId },
                { nameof(TrainingAssignment.CcNo), (body.CcNo ?? string.Empty).Trim() },
                { nameof(TrainingAssignment.OperationName), operation },
                { nameof(TrainingAssignment.DailyTarget), body.DailyTarget },
                { nameof(TrainingAssignment.UpdatedAt), DateTime.UtcNow },
            });

            return Ok(new { success = true });
        }

        /// End a stint, or put somebody back on one.
        ///
        /// Not a delete: how long this person took to learn this
        /// operation is the one question the whole module exists to
        /// answer later, and it cannot be answered from a row that was
        /// removed the day it stopped being interesting.
        [Authorize(Roles = "Admin,IE,Manager")]
        [HttpPatch("{id}/active")]
        public async Task<IActionResult> SetActive(string id, [FromQuery] bool active)
        {
            var document = _firestore.TrainingAssignments.Document(id);
            if (!(await document.GetSnapshotAsync()).Exists)
                return NotFound(new { success = false, message = "That training record is gone." });

            await document.UpdateAsync(new Dictionary<string, object>
            {
                { nameof(TrainingAssignment.IsActive), active },
                { nameof(TrainingAssignment.CompletedDate), active ? null! : DayKey(null) },
                { nameof(TrainingAssignment.UpdatedAt), DateTime.UtcNow },
            });

            return Ok(new { success = true });
        }

        /// Remove a record entirely, and the days behind it.
        ///
        /// For a row typed in by mistake. Finishing a stint is the patch
        /// above, not this.
        [Authorize(Roles = "Admin")]
        [HttpDelete("{id}")]
        public async Task<IActionResult> Delete(string id)
        {
            var document = _firestore.TrainingAssignments.Document(id);
            if (!(await document.GetSnapshotAsync()).Exists)
                return NotFound(new { success = false, message = "That training record is gone." });

            var days = await _firestore.TrainingDailyOutputs
                .WhereEqualTo(nameof(TrainingDailyOutput.AssignmentId), id)
                .GetSnapshotAsync();

            // The days go in the same commit as the row they belong to.
            // Left behind they would be counted against nothing and
            // reappear under a new record that happened to reuse the id.
            var batch = _firestore.Db.StartBatch();
            foreach (var day in days.Documents) batch.Delete(day.Reference);
            batch.Delete(document);
            await batch.CommitAsync();

            return Ok(new { success = true });
        }

        /// The day's pieces, for one trainee or for the whole sheet at
        /// once - the trainer walks the row and types a column of
        /// numbers, then saves once.
        ///
        /// The document id is the assignment and the day together, so
        /// typing the same day twice corrects it rather than counting it
        /// twice. A negative quantity is refused; zero is kept, because a
        /// day at the machine that produced nothing is not a day off and
        /// should pull the average down.
        [Authorize(Roles = "Admin,IE,Manager,Production")]
        [HttpPost("daily")]
        public async Task<IActionResult> SaveDaily([FromBody] TrainingDailySave body)
        {
            var rows = body.Entries ?? new List<TrainingDailyInput>();
            if (rows.Count == 0)
                return BadRequest(new { success = false, message = "Nothing to save." });

            var dayKey = DayKey(body.Date);
            var seen = new HashSet<string>(StringComparer.Ordinal);

            foreach (var row in rows)
            {
                var id = (row.AssignmentId ?? string.Empty).Trim();
                if (id.Length == 0)
                    return BadRequest(new { success = false, message = "A row is missing its trainee." });
                if (!seen.Add(id))
                    return BadRequest(new { success = false, message = "The same trainee is on the sheet twice." });
                if (row.Qty < 0)
                    return BadRequest(new { success = false, message = "A quantity cannot be negative." });
            }

            var batch = _firestore.Db.StartBatch();
            var now = DateTime.UtcNow;
            var enteredBy = CallerCode();

            foreach (var row in rows)
            {
                var id = row.AssignmentId!.Trim();
                var document = _firestore.TrainingDailyOutputs.Document($"{id}_{dayKey}");

                // A cleared box means the day was not worked, which is
                // not the same as a day of nought - so the row goes
                // rather than being stored as zero, and neither half of
                // the efficiency counts it.
                if (row.Qty == null)
                {
                    batch.Delete(document);
                    continue;
                }

                batch.Set(document, new Dictionary<string, object>
                {
                    { nameof(TrainingDailyOutput.AssignmentId), id },
                    { nameof(TrainingDailyOutput.EntryDate), dayKey },
                    { nameof(TrainingDailyOutput.Qty), row.Qty.Value },
                    { nameof(TrainingDailyOutput.EnteredBy), enteredBy },
                    { nameof(TrainingDailyOutput.UpdatedAt), now },
                });
            }

            await batch.CommitAsync();

            return Ok(new { success = true, date = dayKey, saved = rows.Count });
        }
    }

    /// One line of the sheet.
    ///
    /// A named type rather than an anonymous one because the sheet is
    /// built from two sources - the training records, and the people on
    /// a training work detail who have none yet - and both have to come
    /// back through the same shape for the screen to sort them together.
    public class TrainingRow
    {
        /// Empty for somebody in the training department who has not
        /// been set up on this sheet yet. The screen reads it as a
        /// prompt: there is nothing stored to enter a day against.
        public string Id { get; set; } = string.Empty;

        public string EmployeeCode { get; set; } = string.Empty;
        public string EmployeeName { get; set; } = string.Empty;
        public int LineId { get; set; }
        public string LineName { get; set; } = string.Empty;
        public int CcId { get; set; }
        public string CcNo { get; set; } = string.Empty;
        public string OperationName { get; set; } = string.Empty;
        public int DailyTarget { get; set; }
        public string StartDate { get; set; } = string.Empty;
        public bool IsActive { get; set; }
        public string? CompletedDate { get; set; }
        public int NoOfDays { get; set; }
        public int TotalProduction { get; set; }

        /// Null when no target was set - unknown, not nought.
        public double? Efficiency { get; set; }

        public int? TodayQty { get; set; }

        /// Whether payroll's department layout has them on a training
        /// work detail right now. False on a record somebody typed in
        /// by hand, or on one whose trainee has since been moved out of
        /// the department - which is worth seeing rather than hiding.
        public bool InDepartment { get; set; }

        /// Payroll's own code for this trainee on the day being shown -
        /// "P", "AB", "LV", "WO" and the rest - or empty where payroll
        /// has said nothing about them yet.
        ///
        /// Read from the same payroll call the OWE sheet counts the
        /// factory's attendance from, so a trainee marked absent here is
        /// absent there too. A trainee is NOT on a line layout, so this
        /// is the only place their attendance can come from.
        public string AttendanceCode { get; set; } = string.Empty;

        /// [AttendanceCode] in a word, classified by the same rules the
        /// rest of the backend uses: Present, Absent, Leave, Week off,
        /// or empty for a code none of those cover and for a day payroll
        /// has not posted.
        ///
        /// Classified here rather than on the screen so that the sheet
        /// and the OWE report cannot come to disagree about what counts
        /// as present.
        public string AttendanceStatus { get; set; } = string.Empty;

        /// The work detail they stand on in that department, when there
        /// is one.
        public string WorkDetail { get; set; } = string.Empty;
    }

    public class TrainingAssignmentInput
    {
        public string? EmployeeCode { get; set; }
        public int LineId { get; set; }
        public string? LineName { get; set; }
        public int CcId { get; set; }
        public string? CcNo { get; set; }
        public string? OperationName { get; set; }
        public int DailyTarget { get; set; }
        public DateTime? StartDate { get; set; }
    }

    public class TrainingDailySave
    {
        public DateTime? Date { get; set; }
        public List<TrainingDailyInput>? Entries { get; set; }
    }

    public class TrainingDailyInput
    {
        public string? AssignmentId { get; set; }

        /// Null clears the day. Zero is a real answer - see SaveDaily.
        public int? Qty { get; set; }
    }
}
