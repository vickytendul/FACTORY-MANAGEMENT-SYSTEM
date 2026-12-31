using FactoryManagementSystem.Entities;
using FactoryManagementSystem.Services;
using FactoryManagementSystem.Services.Departments;
using FactoryManagementSystem.Services.Layouts;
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
    /// The sheet calls this block DIRECT, which is this factory's own
    /// word for it and so the one it is labelled with. It was called
    /// INDIRECT for a day, on the reading that the operators are the
    /// direct labour and everybody else is not; the floor says
    /// otherwise, and the floor names its own people.
    ///
    /// One block, not two. Splitting it into the work a line needs
    /// done for it and the work that keeps the factory open was also
    /// tried and taken out: it drew a line the floor does not draw,
    /// and it invited reading one half as the real figure and losing
    /// the other.
    [ApiController]
    [Route("api/direct")]
    public class DirectLabourController : ControllerBase
    {
        private readonly CompanyApiClient _companyApi;
        private readonly CompanyAttendanceService _attendance;

        /// The line layouts, through whichever store this deployment
        /// reads - NOT FirestoreService, which this controller used to
        /// ask directly.
        ///
        /// Render reads Supabase, and has for weeks. Firestore answered
        /// that call with a stale set, which cost nothing while the
        /// only thing [onLine] did was keep somebody out of a
        /// department row they were never in. The moment it also
        /// decided who counted as placed nowhere, every operator
        /// Firestore had forgotten became an unplaced person: the
        /// off-the-lines block read 390 against a true 39 and UNIT II
        /// came to 826 on a day 567 people came in.
        ///
        /// Everything else that reads the layouts goes through this
        /// interface - the Strength Summary, the line rows, the OWE
        /// figures. This was the one caller that did not, which is
        /// exactly why its answer could drift from theirs unnoticed.
        private readonly ILayoutRepository _layouts;

        /// The day's cover rows - who is standing in for somebody on a
        /// line today.
        ///
        /// A line counts a person covering on it even when no layout
        /// puts them there, which is right: their minutes were worked
        /// on that line. This block has to know, or it counts the same
        /// person again as somebody off the lines - which it did, for
        /// two people on 30 December, until the unit total was asked to
        /// tally and would not.
        private readonly Services.Attendance.IAttendanceRepository? _marks;
        private readonly DepartmentLayoutRepository? _departments;

        /// The floor as it stood on each day of the range, where that
        /// was written down.
        ///
        /// Without it this block reads a past week off today's layout -
        /// the comment in [GatherAsync] has said so for as long as the
        /// block has existed - because layout_transactions keeps only
        /// the floor as it is now. Null when Supabase is not configured,
        /// and empty for every day before the capture was turned on; in
        /// both cases the live layout answers, as it always did.
        private readonly Services.Layouts.LayoutHistoryRepository? _history;

        /// Who the floor has said does not belong in this block.
        ///
        /// Everybody who came in and did not stand on a line is counted
        /// here, which is what makes the unit's headcount tally and is
        /// also why the GM is in it. The people who allocate mark the
        /// exceptions on the Layout Allocation screen; nobody marked is
        /// the block exactly as it read before any of this, so the
        /// figures are right on the day it ships with nothing marked.
        private readonly EmployeeDirectMarkRepository? _directMarks;

        /// Whether a day that was written down is used in place of the
        /// live layout. LayoutHistory:UsePastDays, default on.
        ///
        /// Here because it changes figures the floor reads. The day it
        /// goes out it changes nothing at all - there is no history
        /// behind it yet, and today always answers from the live layout
        /// - but from tomorrow a past day stops moving when somebody
        /// changes a CC, and anybody comparing against a printed sheet
        /// will see the difference. One setting turns it off.
        private readonly bool _usePastDays;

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
            ILayoutRepository layouts,
            Services.Attendance.IAttendanceRepository? marks = null,
            DepartmentLayoutRepository? departments = null,
            Services.Layouts.LayoutHistoryRepository? history = null,
            IConfiguration? configuration = null,
            EmployeeDirectMarkRepository? directMarks = null)
        {
            _directMarks = directMarks;
            _companyApi = companyApi;
            _attendance = attendance;
            _layouts = layouts;
            _marks = marks;
            _departments = departments;
            _history = history;
            _usePastDays = !string.Equals(
                configuration?["LayoutHistory:UsePastDays"], "false",
                StringComparison.OrdinalIgnoreCase);
        }

        /// The three trades worth naming off the lines, or nothing.
        ///
        /// A tailor, a checker and a helper are the people a sewing
        /// line is short of, so a tailor in cutting or a checker in
        /// packing is a question somebody can act on this morning. A
        /// driver or an accountant is not: no line was ever held up
        /// for want of one, and listing them would bury the three that
        /// matter in a column of names nobody is going to read.
        ///
        /// Matched on what the designation contains, not what it
        /// equals, because payroll writes TAILOR GRADE A and SEWING
        /// HELPER and LINE CHECKER. Tailor is tested first: a grade or
        /// a line number can follow the trade, but the trade is the
        /// word that decides.
        private static readonly string[] TradeOrder =
            { "TAILOR", "CHECKER", "HELPER" };

        private static string? Trade(string? designation)
        {
            var text = (designation ?? string.Empty).ToUpperInvariant();
            if (text.Contains("TAILOR")) return "TAILOR";
            if (text.Contains("CHECKER")) return "CHECKER";
            if (text.Contains("HELPER")) return "HELPER";
            return null;
        }

        private static string Label(string? name)
        {
            var text = (name ?? string.Empty).Trim();
            return text.Length == 0 ? "(NO DEPARTMENT)" : text.ToUpperInvariant();
        }

        /// The departments this block does not count at all.
        ///
        /// The factory's own list, given department by department. They
        /// are the work that keeps the building open rather than the
        /// work a sewing line is waiting on: nobody moves a security
        /// guard onto a short line, and counting one as manpower makes
        /// the figure the floor reads mean less, not more.
        ///
        /// They are not hidden - each has a page of its own where its
        /// people are counted - and nothing here is a judgement about
        /// them. It is only that this sheet is about the lines.
        ///
        /// IE and HO are in the list and not in the data: the factory
        /// named them and the layouts call the first IED and have no
        /// second. Kept so that a department added under either name
        /// later is left out without anybody having to remember why.
        private static readonly HashSet<string> NotCounted =
            new(StringComparer.OrdinalIgnoreCase)
            {
                "HR", "HUMAN RESOURCES", "HO", "HEAD OFFICE",
                "ADMIN", "ADMINISTRATION",
                "IE", "IED",
                "TRANSPORT", "TRANSPORTS",
                "ELECTRICAL", "MAINTENANCE", "SECURITY", "CIVIL",
                "CANTEEN",
            };

        /// Out of the block like the rest, and counted on the way out.
        ///
        /// The sheet prints the department as a row of its own below the
        /// off-the-lines row, outside the unit's total: the people are
        /// in the building and learning the job, which the floor wants
        /// to see, and they are not manpower a line can call on, which
        /// is why nothing adds them up.
        ///
        /// The upskilling row beside it holds the ones who have been set
        /// up on an operation - a subset of these, shown again with
        /// their output against their own target. Two views of one
        /// department, which is what the factory asked for.
        ///
        /// The overlap used to cost nothing, both rows being outside
        /// every total. Training is inside UNIT II now, so it costs
        /// something: upskilling's people and their minutes are already
        /// counted there, and the sheet prints that row's minutes as a
        /// dash rather than print the same day's work twice under two
        /// headings. Its output stays - that is the one thing training
        /// does not say, and it is counted nowhere else.
        private static readonly HashSet<string> TrainingDepartments =
            new(StringComparer.OrdinalIgnoreCase)
            {
                "TRAINING AND DEVELOPMENT", "TRAINING",
            };

        /// The departments that count their tailors and nobody else.
        ///
        /// Cutting and the stores hold a handful of sewing operators
        /// who are off the lines today and could be back on one
        /// tomorrow, which is the whole question this block exists to
        /// answer. The rest of those departments - the cutters, the
        /// storekeepers - are doing their own work and are no more a
        /// line's to draw on than a driver is.
        private static readonly HashSet<string> TailorsOnly =
            new(StringComparer.OrdinalIgnoreCase)
            {
                "CUTTING", "STORE", "STORES",
            };

        /// Staff, told apart from the floor by the code payroll gave
        /// them: GUL for the lines, GUA for everybody else.
        ///
        /// Left out wherever a department layout puts them, because a
        /// staff member sitting in quality is staff, not a checker the
        /// floor can call on.
        ///
        /// Only here, never on a line. Two people on line 37 carry a
        /// GUA code and work that line; the factory looked and said to
        /// leave them where they are, so the line rows and every OWE
        /// percentage on the sheet are untouched by this.
        private const string StaffPrefix = "GUA";

        /// The row somebody in no layout at all is counted on when
        /// payroll files them under TAILOR.
        ///
        /// TAILOR is a trade and not a place: this factory has no such
        /// department and no layout has ever put anybody in one, yet
        /// 526 of the 733 on the roster are filed under it. They are
        /// sewing people waiting to be given a line, so the sewing row
        /// is where the floor looks for them.
        ///
        /// Every other department name payroll uses is a real one and
        /// is taken as written.
        private const string UnplacedSewingRow = "SEWING";

        /// A day on which nobody stood in for anybody.
        private static readonly HashSet<string> EmptyCovers = new();

        /// On the roster and already gone.
        ///
        /// The field is never blank: an active employee carries the
        /// sentinel 9999-01-01, so this compares the date rather than
        /// testing for emptiness. Same rule the Strength Summary's own
        /// roster uses, so the two pages cannot disagree about who is
        /// still employed.
        private static bool HasLeft(CompanyApiEmployee employee)
        {
            var leaving = (employee.DateOfReleave ?? string.Empty).Trim();
            return leaving.Length > 0
                && DateTime.TryParse(leaving, out var left)
                && left.Date <= DateTime.Now.Date;
        }

        /// The direct block over a range, by department: everybody who came
        /// in and did not stand on a sewing line.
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
        /// One person this block counted, on one day.
        ///
        /// Person-days: somebody present on three days of a range is
        /// three of these, which is what every figure here is made of.
        private sealed record Counted(
            DateTime Day,
            string Code,
            string Name,
            string Designation,
            /// The row they are printed on.
            string Department,
            /// Which breakdown column holds them - TAILOR, CHECKER or
            /// HELPER - or null for the remainder the sheet prints as
            /// UNALLOCATED. Off the designation, through [Trade].
            string? Trade,
            /// Whether they are in the row's TAILOR figure. A different
            /// rule from [Trade] - payroll's own category, the one the
            /// line rows use - and deliberately false for somebody no
            /// layout places, who belongs in the remainder.
            bool Tailor,
            /// A department layout put them somewhere, or nobody did.
            bool Placed,
            /// Printed on the TRAINING row beside the block.
            bool Training);

        /// Everything both endpoints are built from, or why neither can
        /// be answered.
        private sealed record Gathered(
            string? Message,
            List<Counted> People,
            int OnLinePresent,
            int Days)
        {
            public bool Ok => Message == null;
        }

        /// The one pass over the day's people.
        ///
        /// Counting and listing are the same pass over the same people
        /// - [Summary] adds these up and [People] prints them - so the
        /// list behind a figure can never be longer or shorter than the
        /// figure that opened it. Two routines deciding separately who
        /// is in a department is exactly how a drill-down comes to
        /// disagree with the number it was opened from, and the floor
        /// then trusts neither.
        private async Task<Gathered> GatherAsync(DateTime from, DateTime to)
        {
            var counted = new List<Counted>();

            // The roster for the range: who exists and what payroll
            // files them under. Department membership does not change
            // by the day, so this is read once rather than per day -
            // only attendance is a daily question.
            var roster = await _companyApi.FetchEmployeesAsync(CompCode, from, to);

            // Everybody standing on a sewing line, as the layout has it
            // now. The same snapshot the OWE rows above are built from,
            // which is what matters here: direct is defined as "not in
            // those rows", so it has to be the same reading of who is
            // in them.
            //
            // This is today's answer, and the fallback for any past day
            // that was never written down. For those days it carries the
            // old wrongness - somebody who has since moved onto a line
            // reads as having been on it then too - because there is no
            // record anywhere to do better from. Days the capture did
            // write are taken from it instead, just below.
            var onLine = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (var transaction in
                    await _layouts.GetActiveLayoutTransactionsAsync())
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
                return new Gathered("The line layout could not be read, so "
                        + "the direct block cannot be told apart from the lines.", counted, 0, 0);
            }

            // An empty layout is unreadable too, however quietly it came
            // back. Four hundred people stand on the lines every morning,
            // so nought is never the answer - it means the store this
            // asked is not the store the floor writes to, which is
            // exactly what happened when this controller asked Firestore
            // while every other reader had moved to Supabase. Nothing
            // threw, and the block counted all four hundred operators as
            // people nobody had placed.
            //
            // Said out loud rather than returned as a figure, because a
            // wrong headcount on a sheet the floor reads is worse than a
            // sheet that says it cannot answer.
            if (onLine.Count == 0)
            {
                return new Gathered("The line layout came back empty, so the "
                        + "direct block cannot be told apart from the lines.", counted, 0, 0);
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
                return new Gathered("The department layouts are not available, so "
                        + "the direct block cannot be counted.", counted, 0, 0);
            }

            Dictionary<string, (string Department, string WorkDetail)> placements;
            try
            {
                placements = await _departments.GetPlacementsByCodeAsync();
            }
            catch
            {
                return new Gathered("The department layouts could not be read, so "
                        + "the direct block cannot be counted.", counted, 0, 0);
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

            var days = 0;

            // The floor as it stood on each day of the range, for the
            // days that were written down.
            //
            // Days this has nothing for are absent, and fall through to
            // [onLine] above - the live layout, with the wrongness that
            // has always been there. That is every day before the
            // capture was turned on, and there is no record anywhere to
            // do better from.
            //
            // Today is deliberately not asked for: the live layout is
            // fresher than an hourly snapshot of itself, and a
            // supervisor who moves somebody at nine should see it at
            // nine.
            var history = new Dictionary<DateTime, HashSet<string>>();
            if (_history != null && _usePastDays)
            {
                try
                {
                    var past = new List<DateTime>();
                    for (var d = from; d <= to; d = d.AddDays(1))
                        if (d.Date < DateTime.UtcNow.Date) past.Add(d.Date);

                    if (past.Count > 0)
                        history = await _history.GetCodesOnLinesForDatesAsync(past);
                }
                catch
                {
                    // The live layout answers, as it did before any of
                    // this existed. Quietly, because the floor could do
                    // nothing about it either way.
                }
            }

            // Who stood in on a line, for every day of the range, in one
            // statement.
            //
            // It was a read per day inside the loop, of every column of
            // every attendance row of that day, to use one field of a
            // few of them - thirty wide uncached reads for a month view,
            // on an endpoint a page re-reads while it is open. See
            // [IAttendanceRepository.GetCoverCodesForDatesAsync].
            //
            // A range with no cover rows at all is the normal answer for
            // a quiet week and costs nothing; a store that cannot be
            // read leaves it empty, which counts a person or two twice
            // rather than refusing the whole block an answer.
            var covers = new Dictionary<DateTime, HashSet<string>>();
            if (_marks != null)
            {
                try
                {
                    var wanted = new List<DateTime>();
                    for (var d = from; d <= to; d = d.AddDays(1))
                        wanted.Add(DateTime.SpecifyKind(d.Date, DateTimeKind.Utc));

                    foreach (var row in await _marks.GetCoverRowsForDatesAsync(wanted))
                    {
                        if (!covers.TryGetValue(row.Date, out var set))
                        {
                            set = new HashSet<string>(
                                StringComparer.OrdinalIgnoreCase);
                            covers[row.Date] = set;
                        }
                        set.Add(row.ReplacementCode);
                    }
                }
                catch
                {
                    // Said in the comment above: the lesser wrong, and
                    // quietly, because the floor could do nothing about
                    // it either way.
                }
            }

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

                // Who is covering on a line today.
                //
                // A line counts somebody standing in on it whether or
                // not a layout puts them there - their minutes were
                // worked on that line, which is the whole of what the
                // lines' figures mean. So this block must not count
                // them a second time as a person off the lines.
                //
                // It had been counting them: on 30 December a tailor in
                // no layout at all and a trainee from TRAINING AND
                // DEVELOPMENT were each on a line's cover rows and each
                // also in this block, so the unit was two people over
                // its own attendance. Neither was visible until the
                // block began counting the unplaced and the unit began
                // counting training - both of which only made an older
                // gap show.
                //
                // Treated exactly like a layout row: put in the day's
                // set, so every rule below that already asks "is this
                // person on a line?" gets the right answer without
                // being changed. Covering on a line somebody is already
                // laid out on adds nothing - the set is a set.
                //
                // The day's own set, from the day's own snapshot where
                // there is one and from the live layout where there is
                // not. It used to be one set for the whole range, which
                // meant today's cover rows had to be taken back out at
                // the end of each day or a Monday stand-in read as
                // being on a line all week.
                var onLineToday = new HashSet<string>(
                    history.GetValueOrDefault(day.Date) ?? onLine,
                    StringComparer.OrdinalIgnoreCase);

                foreach (var cover in covers.GetValueOrDefault(
                    DateTime.SpecifyKind(day.Date, DateTimeKind.Utc))
                        ?? EmptyCovers)
                {
                    onLineToday.Add(cover);
                }

                foreach (var code in onLineToday)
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
                    if (onLineToday.Contains(code)) continue;

                    if (!codes.TryGetValue(code, out var payrollCode)) continue;
                    if (!CompanyAttendanceService.IsPresent(payrollCode)) continue;

                    var label = Label(placement.Department);

                    byCode.TryGetValue(code, out var employee);
                    var isTailor = SummaryService.CategoryFor(
                        employee?.DeptName, employee?.DesignationName) == "Tailor";

                    // Counted apart and reported apart: the sheet prints
                    // a TRAINING row under the off-the-lines row and does
                    // not add it into the unit. Everybody the department
                    // holds, staff code or not - the factory asked for
                    // the department, not a selection from it.
                    if (TrainingDepartments.Contains(label))
                    {
                        // Broken down by trade like every other row, so
                        // the TRAINING line adds up the same way. Today
                        // the department holds five tailors and three
                        // people the trades do not name, and reporting
                        // only the tailors left a row of five against a
                        // total of eight with nothing to explain it.
                        counted.Add(new Counted(
                            day, code, employee?.Name ?? string.Empty,
                            employee?.DesignationName ?? string.Empty,
                            label, Trade(employee?.DesignationName),
                            isTailor, Placed: true, Training: true));
                        continue;
                    }

                    // The three rules the factory gave, in the order it
                    // gave them. Applied here, at the door, so that the
                    // department's total, its trades and the block's
                    // minutes are all worked out from the same people -
                    // a filter further down could leave a row whose
                    // parts no longer add up to it.
                    if (NotCounted.Contains(label)) continue;
                    if (code.StartsWith(StaffPrefix, StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (!isTailor && TailorsOnly.Contains(label)) continue;

                    counted.Add(new Counted(
                        day, code, employee?.Name ?? string.Empty,
                        employee?.DesignationName ?? string.Empty,
                        label, Trade(employee?.DesignationName),
                        isTailor, Placed: true, Training: false));
                }

                // The people nobody has placed anywhere.
                //
                // Not on a sewing line, not on a department work detail,
                // and present. The Strength Summary calls them BAL TO
                // ALL and gives them a card of their own; this block had
                // no column for them at all, so they were simply absent
                // from a sheet whose last three rows are meant to
                // account for everybody who came in. Sixteen people on
                // 30 December: three tailors, twelve in quality and an
                // industrial engineer.
                //
                // Counted as UNALLOCATED, whatever their trade. The
                // trade columns say what a line can call on - so many
                // tailors, so many checkers - and nobody can call on
                // somebody whose whereabouts have not been recorded.
                // They are given no trade at all, so the row's existing
                // remainder picks them up and no arithmetic here has to
                // know about the remainder to keep it right.
                //
                // Written as the one rule rather than as the two cases
                // the factory asked for, a fortnight apart. The cases
                // were the same rule both times, and a third group
                // filed under a fourth department would otherwise go
                // missing in the same silence as these did.
                //
                // The count falls through the morning as people are
                // allocated, which is the point of printing it.
                foreach (var (code, employee) in byCode)
                {
                    if (onLineToday.Contains(code)) continue;
                    if (placements.ContainsKey(code)) continue;
                    if (code.StartsWith(StaffPrefix, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (HasLeft(employee)) continue;

                    if (!codes.TryGetValue(code, out var payrollCode)) continue;
                    if (!CompanyAttendanceService.IsPresent(payrollCode)) continue;

                    // Payroll's own department, except where it is not a
                    // department: 526 of the 733 on the roster are filed
                    // under TAILOR, which is a trade and a place this
                    // factory does not have - see [UnplacedSewingRow].
                    var label = Label(employee.DeptName);
                    if (label.Equals("TAILOR", StringComparison.OrdinalIgnoreCase))
                        label = UnplacedSewingRow;

                    // The same rules the placed people go through, so a
                    // department the block does not count does not get a
                    // row through this door either. TRAINING is not
                    // tested: payroll has no such department, and
                    // trainees reach this block through a work detail.
                    var isTailor = SummaryService.CategoryFor(
                        employee.DeptName, employee.DesignationName) == "Tailor";
                    if (NotCounted.Contains(label)) continue;
                    if (!isTailor && TailorsOnly.Contains(label)) continue;

                    counted.Add(new Counted(
                        day, code, employee.Name ?? string.Empty,
                        employee.DesignationName ?? string.Empty,
                        label,
                        // No trade and not in the tailor figure. One
                        // person, one place: a figure that said tailor
                        // here and unallocated beside it would be two
                        // answers to the same question on one row. The
                        // null trade is what lands them in the row's
                        // remainder, with no arithmetic to maintain.
                        Trade: null, Tailor: false,
                        Placed: false, Training: false));
                }

            }

            // The people somebody has said do not belong here.
            //
            // Taken out once, at the end, rather than at each of the two
            // places a person is added: both feed the same list, and a
            // rule applied in two places is a rule that comes apart.
            // [Summary] counts this list and [People] prints it, so one
            // filter keeps the figure and the names behind it the same.
            //
            // A read that fails leaves everybody in, which is the block
            // as it was before marking existed - the lesser wrong, and
            // the one the floor can see.
            if (_directMarks != null)
            {
                try
                {
                    var marks = await _directMarks.GetAllAsync();
                    if (marks.Count > 0)
                    {
                        counted = counted
                            .Where(p => !string.Equals(
                                marks.GetValueOrDefault(p.Code),
                                EmployeeDirectMarkRepository.Indirect,
                                StringComparison.OrdinalIgnoreCase))
                            .ToList();
                    }
                }
                catch
                {
                    // Said above: everybody stays in.
                }
            }

            return new Gathered(null, counted, onLinePresent, days);
        }

        /// The direct block over a range, by department: everybody who came
        /// in and did not stand on a sewing line.
        ///
        /// Counted from the department layouts and from payroll's own
        /// roster for the people no layout places. Not by subtracting
        /// the lines from payroll, which was tried first and was wrong
        /// by three hundred and forty-eight people - see the roster
        /// comment in [GatherAsync] for why.
        [Authorize]
        [HttpGet("summary")]
        public async Task<IActionResult> Summary(
            DateTime? fromDate, DateTime? toDate)
        {
            var from = (fromDate ?? DateTime.Now).Date;
            var to = (toDate ?? fromDate ?? DateTime.Now).Date;
            if (to < from) (from, to) = (to, from);

            var gathered = await GatherAsync(from, to);
            if (!gathered.Ok)
                return Ok(new { success = false, message = gathered.Message });

            var days = gathered.Days;
            var onLinePresent = gathered.OnLinePresent;
            var block = gathered.People.Where(p => !p.Training).ToList();
            var trainees = gathered.People.Where(p => p.Training).ToList();

            var rows = block
                .GroupBy(p => p.Department, StringComparer.OrdinalIgnoreCase)
                .Select(g => new
                {
                    department = g.Key,
                    // Person-days over a range, people over one day -
                    // the same thing the factory row's manpower is, and
                    // divided by the same working minutes.
                    present = g.Count(),
                    tailors = g.Count(p => p.Tailor),
                    others = g.Count(p => !p.Tailor),
                    availableMinutes = (double)g.Count() * WorkingMinutesPerDay,
                    // Always tailor, checker, helper in that order, so
                    // the same trade sits in the same place down the
                    // column and a row with no tailors reads as one at
                    // a glance. Ordered by count instead, a reader has
                    // to parse every row to find the tailors.
                    roles = TradeOrder
                        .Where(t => g.Any(p => p.Trade == t))
                        .Select(t => new { role = t, present = g.Count(p => p.Trade == t) })
                        .ToList(),
                    // Everybody in the row that the three trades do not
                    // name. A LINE QC is not a CHECKER and a LINE
                    // LEADER is not a HELPER - the word decides, and
                    // neither designation carries one of the three.
                    //
                    // Without this the row's trades come to less than
                    // its own total and the sheet reads as arithmetic
                    // that does not work. The people were always there
                    // and always counted; this is the column that says
                    // where they went, so the row adds up by eye.
                    unallocated = g.Count(p => p.Trade == null),
                })
                .OrderByDescending(r => r.present)
                .ThenBy(r => r.department, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var total = rows.Sum(r => r.present);
            var trainingPresent = trainees.Count;
            var trainingTailors = trainees.Count(p => p.Tailor);

            return Ok(new
            {
                success = true,
                fromDate = from.ToString("yyyy-MM-dd"),
                toDate = to.ToString("yyyy-MM-dd"),
                days,
                // How many different people, as against person-days.
                headcount = block
                    .Select(p => p.Code)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Count(),
                present = total,
                tailors = rows.Sum(r => r.tailors),
                others = rows.Sum(r => r.others),
                unallocated = rows.Sum(r => r.unallocated),
                availableMinutes = (double)total * WorkingMinutesPerDay,
                // The three figures that have to add up: everybody on
                // a line who came in, everybody off one who came in,
                // and the factory. The sheet prints all three so the
                // floor can run the sum by eye.
                onLinePresent,
                factoryPresent = onLinePresent + total,
                rows,
                // Beside the block, never inside it: not in [rows], not
                // in [present], not in [availableMinutes]. The sheet
                // prints it as a row of its own under the off-the-lines
                // row - see [TrainingDepartments].
                training = new
                {
                    present = trainingPresent,
                    tailors = trainingTailors,
                    others = trainingPresent - trainingTailors,
                    availableMinutes =
                        (double)trainingPresent * WorkingMinutesPerDay,
                    // The same shape as a department's row, so the sheet
                    // can print the TRAINING line through the same
                    // columns and have it come to its own total.
                    roles = TradeOrder
                        .Where(t => trainees.Any(p => p.Trade == t))
                        .Select(t => new
                        {
                            role = t,
                            present = trainees.Count(p => p.Trade == t),
                        })
                        .ToList(),
                    unallocated = trainees.Count(p => p.Trade == null),
                },
            });
        }

        /// The people behind one figure in the direct block.
        ///
        /// The block says how many; this says who, which is the one
        /// question a headcount always provokes - and the question the
        /// floor has to answer before it can do anything about an
        /// UNALLOCATED of twenty-one.
        ///
        /// Built from the same [GatherAsync] pass [Summary] counts, and
        /// filtered rather than recounted, so the list that opens can
        /// never be longer or shorter than the number that opened it.
        ///
        /// [department] is a row's name, or empty for the whole block.
        /// [column] is which cell was tapped.
        [Authorize]
        [HttpGet("people")]
        public async Task<IActionResult> People(
            string? department, string? column,
            DateTime? fromDate, DateTime? toDate)
        {
            var from = (fromDate ?? DateTime.Now).Date;
            var to = (toDate ?? fromDate ?? DateTime.Now).Date;
            if (to < from) (from, to) = (to, from);

            var gathered = await GatherAsync(from, to);
            if (!gathered.Ok)
                return Ok(new { success = false, message = gathered.Message });

            var want = (column ?? "total").Trim().ToUpperInvariant();
            var where = (department ?? string.Empty).Trim();

            // TRAINING is a row of the sheet like any other here, so it
            // opens the same way - and because it is gathered apart, it
            // is the one name that selects on the flag rather than on
            // the department.
            var training = TrainingDepartments.Contains(where)
                || where.Equals("TRAINING", StringComparison.OrdinalIgnoreCase);

            var people = gathered.People.Where(p => p.Training == training);
            if (where.Length > 0 && !training)
            {
                people = people.Where(p =>
                    p.Department.Equals(where, StringComparison.OrdinalIgnoreCase));
            }

            // TAILOR reads the payroll category and the other three read
            // the designation, because that is what the cells above them
            // count - see [Counted.Tailor]. Asking one rule to serve
            // both would make this list disagree with its own figure,
            // which is the only thing a drill-down must never do.
            people = want switch
            {
                "TAILOR" => people.Where(p => p.Tailor),
                "CHECKER" => people.Where(p => p.Trade == "CHECKER"),
                "HELPER" => people.Where(p => p.Trade == "HELPER"),
                "UNALLOCATED" => people.Where(p => p.Trade == null),
                "OTHERS" => people.Where(p => !p.Tailor),
                _ => people,
            };

            // One row per person, not per person-day: over a week the
            // figure is person-days and the list is still people, and
            // saying so beats printing somebody five times.
            var list = people
                .GroupBy(p => p.Code, StringComparer.OrdinalIgnoreCase)
                .Select(g => new
                {
                    code = g.Key,
                    name = g.First().Name,
                    department = g.First().Department,
                    designation = g.First().Designation,
                    // The column this person is printed in, so a list of
                    // a whole row says where each of them sits.
                    trade = g.First().Trade ?? "UNALLOCATED",
                    // Both rules, because they are two different rules
                    // and the sheet uses both - see [Counted.Tailor].
                    // Sent whatever was asked for, so a caller can fetch
                    // the whole row once and move between its columns
                    // without going back to the server and without
                    // having to know either rule.
                    tailor = g.First().Tailor,
                    // Whether a layout put them where they are. The
                    // floor's next question about an unallocated person
                    // is always "who has them?", and "nobody" is the
                    // answer that needs acting on this morning.
                    placed = g.First().Placed,
                    days = g.Count(),
                })
                .OrderBy(p => p.department, StringComparer.OrdinalIgnoreCase)
                .ThenBy(p => p.name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            return Ok(new
            {
                success = true,
                fromDate = from.ToString("yyyy-MM-dd"),
                toDate = to.ToString("yyyy-MM-dd"),
                days = gathered.Days,
                department = where.Length == 0 ? "OFF THE LINES" : where,
                column = want,
                // Person-days, the same thing the cell printed, beside
                // the headcount the list actually shows. Equal on a
                // single day; different over a range, and a reader who
                // can see both is not left wondering which is wrong.
                count = list.Sum(p => p.days),
                headcount = list.Count,
                people = list,
            });
        }
    }
}
