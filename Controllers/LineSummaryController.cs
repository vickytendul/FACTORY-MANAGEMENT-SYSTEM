using System.Collections.Concurrent;
using FactoryManagementSystem.Services.Attendance;
using FactoryManagementSystem.Services.Ccs;
using FactoryManagementSystem.Services.Layouts;
using System.Text.Json;
using FactoryManagementSystem.Entities;
using FactoryManagementSystem.Services;
using Google.Cloud.Firestore;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;

namespace FactoryManagementSystem.Controllers
{
    // Line Summary - real production data for one Line, one date (Get) or a
    // date range (GetRange, one entry per day - used by the Weekly/Monthly
    // comparison views, which locally sum these per-day entries into
    // whatever periods they display).
    //
    // Data sources (see the detailed architecture audit this implementation
    // follows - Company API is primary, Firestore is minimal-only):
    //   - LayoutTransactions (Firestore): Line <-> Employee/Section/CC
    //     mapping ONLY - resolved ONCE per request regardless of how many
    //     days are requested, since Firestore only tracks CURRENT active
    //     allocation state, not a historical timeline. On Roll/SAM/CCNo are
    //     therefore the same for every day in a GetRange response - this is
    //     a genuine limitation (not an approximation this controller can
    //     resolve), not something to be papered over. Read via
    //     FirestoreService.GetActiveLayoutTransactionsAsync() - the same
    //     cached snapshot Attendance/Output/SkillTransaction/
    //     LineStrengthReport/OperatorTracking already share - so this
    //     controller costs 0 additional Firestore reads for the mapping on
    //     a warm cache, instead of its own fresh query.
    //   - CC (Firestore): SAM lookup ONLY, same as before - read via
    //     FirestoreService.GetActiveCCsAsync() (same cache-sharing reasoning),
    //     falling back to a direct lookup only for a CC that's been
    //     deactivated after being assigned (the cache is active-only, but
    //     this lookup itself never filtered by IsActive).
    //   - Employee_Att (Company API, via CompanyApiClient.FetchRawAsync):
    //     attendance for the mapped EmployeeCodes - ONE call for the whole
    //     requested date range (the vendor already returns one column per
    //     requested date in a single response), never one call per day.
    //     Replaces the old AttendanceTransactions Firestore read entirely.
    //   - SewingProdRept (Company API, via
    //     CompanyApiClient.FetchSewingProductionReportAsync): Output/Rej -
    //     ONE call for the whole requested date range (the vendor returns
    //     one OK/REJ row pair per real date within the range, each tagged
    //     with its own EffectFrom date - confirmed live), never one call
    //     per day. Replaces the old OutputTransactions Firestore read
    //     entirely.
    //
    // Deliberately NOT read here: AttendanceTransactions, OutputTransactions,
    // EmployeeMasters - see LineSummaryResponse for which metrics are
    // consequently left out of scope (Replacement, Working Minutes, OWE/EFF,
    // Earned Minutes) rather than guessed.
    [ApiController]
    [Route("api/[controller]")]
    public class LineSummaryController : ControllerBase
    {
        // Same Company compcode used everywhere else in this backend that
        // talks to the Employee_Att API (see EmployeeSyncService.CompCode).
        private const int CompanyApiCompCode = 17;

        // Same Unit_Code convention already used by every other caller of
        // SewingProdRept in this codebase (Output Entry, fetchAvailableLines).
        private const int SewingProdReptUnitCode = 14;

        // Widest range GetRange will honor in one call. NOT an arbitrary
        // ceiling - live-tested against the real vendor: a single-call
        // range of 1 month (~30 days) took ~3s, 2 months ~4s, 3 months
        // ~8s, but 4+ months (122+ days) consistently exceeded
        // CompanyApiClient's 30s HttpClient timeout and failed outright.
        // Callers that need a wide window (e.g. the Monthly comparison
        // view's 8 visible months) must issue one call per month (safely
        // ~30 days each) rather than one call for the whole window - see
        // line_summary_page.dart's _loadMonthlyRange.
        private const int MaxRangeDays = 40;

        private readonly FirestoreService _firestore;
        private readonly CompanyApiClient _companyApiClient;
        private readonly ILayoutRepository _layouts;
        private readonly IAttendanceRepository _attendance;
        private readonly ICcRepository _ccs;

        /// Null when Supabase is not configured. Without it a past day
        /// still falls back to this app's own marks, as it did before -
        /// the report works, it just cannot keep payroll's answer.
        private readonly Services.Attendance.PayrollSnapshotRepository? _payrollSnapshots;

        private readonly ILogger<LineSummaryController> _logger;

        public LineSummaryController(
            FirestoreService firestore,
            CompanyApiClient companyApiClient,
            ILayoutRepository layouts,
            IAttendanceRepository attendance,
            ICcRepository ccs,
            ILogger<LineSummaryController> logger,
            IMemoryCache answers,
            Services.Attendance.PayrollSnapshotRepository? payrollSnapshots = null,
            Services.Production.FactoryOweHourlyService? hourlyOwe = null)
        {
            _layouts = layouts;
            _attendance = attendance;
            _ccs = ccs;
            _firestore = firestore;
            _companyApiClient = companyApiClient;
            _logger = logger;
            _answers = answers;
            _payrollSnapshots = payrollSnapshots;
            _hourlyOwe = hourlyOwe;
        }

        /// Null when Supabase is not configured, like the payroll
        /// snapshots above: the hourly readings live in a Postgres table.
        /// The sheet draws without it, one figure short.
        private readonly Services.Production.FactoryOweHourlyService? _hourlyOwe;

        /// Finished answers from the two whole-floor endpoints, kept for a
        /// moment so that asking the same question twice reads the
        /// database once.
        ///
        /// Every other cache in this request lives on the controller, and
        /// controllers are built per request - so two people opening the
        /// OWE report on the same morning each read the month from
        /// scratch, and so does the same person pressing Refresh, leaving
        /// the page and coming back, or switching the trend page between
        /// its charts and its date sheet.
        ///
        /// These two endpoints are the expensive ones: [Factory] reads
        /// every allocated line's attendance for the period, and
        /// [DailySeries] does it for every day of a month. Nothing else
        /// here is worth keeping.
        ///
        /// The answer does not depend on who asked - no endpoint in this
        /// controller reads the caller - so one reading serves everybody.
        private readonly IMemoryCache _answers;

        /// Short on purpose. The pages that call these refresh themselves
        /// every ten minutes, so a few minutes is invisible to somebody
        /// watching a figure, and long enough to cover the burst when a
        /// shift starts and the floor opens the same report.
        ///
        /// It is a window, not a schedule: a reading taken at the start of
        /// it is at most one window old when that window closes, which is
        /// well inside how often payroll posts.
        ///
        /// Three minutes now, and the reason is the screens rather than
        /// the data. Ninety seconds covers a burst - the floor opening
        /// the same report at the start of a shift. What it does not
        /// cover is the ordinary day, where a dozen screens each tick on
        /// their own ten-minute clock, landing spread out rather than
        /// together: at ninety seconds almost every one of them misses
        /// and pays for its own pass over today, which is the largest
        /// uncached read left in the application.
        ///
        /// What it costs is honest to state. The page already refreshes
        /// itself only every ten minutes, so a figure on a wall is
        /// routinely that old; this moves the worst case from about
        /// eleven and a half minutes to about thirteen. Payroll posts
        /// hourly and the production snapshot is taken by the slot, so
        /// three minutes is still well inside the rate at which anything
        /// underneath actually moves. The one thing that does move
        /// faster is a supervisor marking attendance - and they do not
        /// watch it arrive here, because the OWE sheet would not have
        /// asked again for up to ten minutes either way.
        private static readonly TimeSpan AnswerTtl = TimeSpan.FromMinutes(3);

        [HttpGet]
        public async Task<IActionResult> Get(
            int lineId,
            DateTime date,
            int? ccId = null,
            int? layoutNo = null)
        {
            try
            {
                // Before the context is resolved: it splits the allocated
                // headcount into tailors and others, and needs this.
                _payrollTailors = await PayrollTailorCodesAsync(date.Date, date.Date);

                var context = await ResolveLineContextAsync(lineId, ccId, layoutNo);
                if (context == null)
                {
                    return Ok(new LineSummaryResponse());
                }

                if (context.LayoutItems.Count == 0)
                {
                    return Ok(new LineSummaryResponse
                    {
                        CCNo = context.CcNo,
                        SAM = context.Sam,
                        TotalPositions = 0,
                        TailorsOnRoll = 0,
                        OthersOnRoll = 0,
                        TotalOnRoll = 0,
                        TailorsPresent = 0,
                        OthersPresent = 0,
                        TotalPresent = 0
                    });
                }

                var dateOnly = date.Date;

                // Employee_Att (Company API) - attendance for the mapped
                // EmployeeCodes on the selected date only. Replaces the old
                // AttendanceTransactions Firestore read.
                // Who was lent out and borrowed in today - resolved BEFORE
                // the payroll fetch, because a borrowed operator's code has
                // to be in the set it asks about or their status comes back
                // missing and they are silently dropped.
                var loansByDate = await FetchLoansForRangeAsync(lineId, dateOnly, dateOnly, context);
                var loans = loansByDate[DateTime.SpecifyKind(dateOnly, DateTimeKind.Utc)];
                var codesToAsk = context.EmployeeSectionMap.Keys
                    .Concat(loans.BorrowedIn.Keys);

                var attendanceByDate = await FetchAttendanceRangeAsync(dateOnly, dateOnly, codesToAsk);
                var attendanceByCode = attendanceByDate.TryGetValue(dateOnly, out var m) ? m : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                // Payroll has not posted this day: fall back to what the
                // supervisor marked here. Without this the whole line reads
                // as 0 present AND 0 absent, which looks like a shut factory
                // rather than an unposted day.
                var payrollPosted = PayrollHasPosted(context.EmployeeSectionMap, attendanceByCode);
                var ownForDay = payrollPosted
                    ? null
                    : (await FetchOwnAttendanceRangeAsync(lineId, new[] { dateOnly }))
                        [DateTime.SpecifyKind(dateOnly, DateTimeKind.Utc)];

                // Only usable when the supervisor marked SOMETHING. No rows
                // at all does not mean a full line turned up - it means
                // nobody opened the Attendance page, which is exactly what a
                // Sunday looks like. Inferring "everyone present" from
                // silence would put a full line on a day the factory was
                // shut.
                var canEstimate = ownForDay is { Count: > 0 };
                if (canEstimate) attendanceByCode = ownForDay!;

                var split =
                    ClassifyAttendance(context.EmployeeSectionMap, attendanceByCode, loans,
                        treatMissingAsPresent: canEstimate);
                    var (tailorsPresent, othersPresent, absent, unknown, lentOut, borrowedIn) =
                        (split.TailorsPresent, split.OthersPresent, split.Absent,
                         split.Unknown, split.LentOut, split.BorrowedIn);

                int totalPresent = tailorsPresent + othersPresent;

                // SewingProdRept (Company API) - Output/Rej for this Line
                // on the selected date. Replaces the old OutputTransactions
                // Firestore read.
                var outputByDate = await FetchOutputAndRejRangeAsync(lineId, dateOnly, dateOnly);
                var (output, rej) = outputByDate.TryGetValue(dateOnly, out var o) ? o : (0, 0);

                var response = new LineSummaryResponse
                {
                    CCNo = context.CcNo,
                    SAM = context.Sam,
                    TotalPositions = context.LayoutItems.Count,
                    TailorsOnRoll = context.TailorsOnRoll,
                    OthersOnRoll = context.OthersOnRoll,
                    TotalOnRoll = context.TailorsOnRoll + context.OthersOnRoll,
                    TailorsPresent = tailorsPresent,
                    OthersPresent = othersPresent,
                    TotalPresent = totalPresent,
                    Absent = absent,
                    UnknownAttendance = unknown,
                    AttendanceEstimated = canEstimate,
                    LentOut = lentOut,
                    BorrowedIn = borrowedIn,
                    Output = output,
                    Rej = rej
                };

                return Ok(response);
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

        // GET: api/LineSummary/range?lineId=12&fromDate=2026-09-01&toDate=2026-09-30
        //
        // One LineSummaryResponse per day in [fromDate, toDate] (inclusive),
        // each with its own Date - used by the Weekly/Monthly comparison
        // views, which sum these per-day entries into whatever periods they
        // display (a week, a month) client-side. Exactly 2 Company API
        // calls total for the WHOLE range, regardless of how many days it
        // spans - never one call per day. On Roll/SAM/CCNo are resolved
        // ONCE (current Firestore state) and repeated on every day's entry,
        // since Firestore has no historical allocation timeline.
        [HttpGet("range")]
        public async Task<IActionResult> GetRange(
            int lineId,
            DateTime fromDate,
            DateTime toDate,
            int? ccId = null,
            int? layoutNo = null)
        {
            try
            {
                var from = fromDate.Date;
                var to = toDate.Date;

                if (to < from)
                {
                    return BadRequest(new { Success = false, Message = "toDate must not be before fromDate." });
                }

                if ((to - from).TotalDays > MaxRangeDays)
                {
                    return BadRequest(new { Success = false, Message = $"Range too wide - maximum {MaxRangeDays} days." });
                }

                _payrollTailors = await PayrollTailorCodesAsync(from, to);

                var context = await ResolveLineContextAsync(lineId, ccId, layoutNo);
                if (context == null || context.LayoutItems.Count == 0)
                {
                    // No active layout, or no matching positions - every day
                    // in the range gets the same "nothing to show" entry
                    // (still carries CCNo/SAM if a context was resolved),
                    // never fabricated per-day variation.
                    var emptyResults = new List<LineSummaryResponse>();
                    for (var d = from; d <= to; d = d.AddDays(1))
                    {
                        emptyResults.Add(new LineSummaryResponse
                        {
                            Date = d,
                            CCNo = context?.CcNo ?? string.Empty,
                            SAM = context?.Sam
                        });
                    }
                    return Ok(emptyResults);
                }

                // One lending picture per day - lending is a daily decision,
                // so each day still gets its own answer. What changed is the
                // fetching: the whole range is read in a fixed handful of
                // queries rather than three per day. Resolved before the
                // payroll fetch so every borrowed operator's code is in the
                // set it asks about.
                var loansByDate = await FetchLoansForRangeAsync(lineId, from, to, context);
                var borrowedCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var dayLoans in loansByDate.Values)
                    foreach (var code in dayLoans.BorrowedIn.Keys) borrowedCodes.Add(code);

                var attendanceByDate = await FetchAttendanceRangeAsync(
                    from, to, context.EmployeeSectionMap.Keys.Concat(borrowedCodes));
                var outputByDate = await FetchOutputAndRejRangeAsync(lineId, from, to);

                // One read for the whole range, used only for the days
                // payroll has not posted. Cheap enough to fetch up front:
                // it is this line's rows, which run to a handful per day.
                var dayList = new List<DateTime>();
                for (var d = from; d <= to; d = d.AddDays(1)) dayList.Add(d);
                var ownByDate = await FetchOwnAttendanceRangeAsync(lineId, dayList);

                var results = new List<LineSummaryResponse>();
                for (var d = from; d <= to; d = d.AddDays(1))
                {
                    var attendanceForDay = attendanceByDate.TryGetValue(d, out var m)
                        ? m
                        : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                    // See the single-date path: an unposted day otherwise
                    // reads as 0 present and 0 absent on every column.
                    // See the single-date path: no rows of our own means we
                    // know nothing about the day, not that everyone came in.
                    var payrollPosted = PayrollHasPosted(context.EmployeeSectionMap, attendanceForDay);
                    var canEstimate = !payrollPosted
                        && ownByDate.TryGetValue(DateTime.SpecifyKind(d, DateTimeKind.Utc), out var own)
                        && own.Count > 0;
                    if (canEstimate)
                    {
                        attendanceForDay = ownByDate[DateTime.SpecifyKind(d, DateTimeKind.Utc)];
                    }

                    var split =
                        ClassifyAttendance(context.EmployeeSectionMap, attendanceForDay, loansByDate[d],
                            treatMissingAsPresent: canEstimate);
                        var (tailorsPresent, othersPresent, absent, unknown, lentOut, borrowedIn) =
                            (split.TailorsPresent, split.OthersPresent, split.Absent,
                             split.Unknown, split.LentOut, split.BorrowedIn);
                    var (output, rej) = outputByDate.TryGetValue(d, out var o) ? o : (0, 0);

                    results.Add(new LineSummaryResponse
                    {
                        Date = d,
                        CCNo = context.CcNo,
                        SAM = context.Sam,
                        TotalPositions = context.LayoutItems.Count,
                        TailorsOnRoll = context.TailorsOnRoll,
                        OthersOnRoll = context.OthersOnRoll,
                        TotalOnRoll = context.TailorsOnRoll + context.OthersOnRoll,
                        TailorsPresent = tailorsPresent,
                        OthersPresent = othersPresent,
                        TotalPresent = tailorsPresent + othersPresent,
                        Absent = absent,
                        UnknownAttendance = unknown,
                        AttendanceEstimated = canEstimate,
                        LentOut = lentOut,
                        BorrowedIn = borrowedIn,
                        Output = output,
                        Rej = rej
                    });
                }

                return Ok(results);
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

        /// The people behind one line's figures, named.
        ///
        /// The summary says 11 present, 26 absent and 23 unknown; this says
        /// WHICH 23. A line reading a third unknown is either a payroll gap
        /// somebody has to chase or a line that genuinely was not working,
        /// and the only way to tell them apart is to look at the names.
        ///
        /// Classified exactly as ClassifyAttendance does, from the same
        /// data in the same order, so this list can never disagree with the
        /// figure it explains.
        [HttpGet("attendance-detail")]
        public async Task<IActionResult> AttendanceDetail(
            [FromQuery] int lineId, [FromQuery] DateTime date)
        {
            _payrollTailors = await PayrollTailorCodesAsync(date.Date, date.Date);

            var context = await ResolveLineContextAsync(lineId, null, null);
            if (context == null)
                return Ok(new { lineId, date, people = Array.Empty<object>() });

            var dateOnly = date.Date;
            var loansByDate = await FetchLoansForRangeAsync(lineId, dateOnly, dateOnly, context);
            var loans = loansByDate[DateTime.SpecifyKind(dateOnly, DateTimeKind.Utc)];
            var codesToAsk = context.EmployeeSectionMap.Keys.Concat(loans.BorrowedIn.Keys);

            var attendanceByDate = await FetchAttendanceRangeAsync(dateOnly, dateOnly, codesToAsk);
            var attendanceByCode = attendanceByDate.TryGetValue(dateOnly, out var m)
                ? m
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            var payrollPosted = PayrollHasPosted(context.EmployeeSectionMap, attendanceByCode);
            var ownForDay = payrollPosted
                ? null
                : (await FetchOwnAttendanceRangeAsync(lineId, new[] { dateOnly }))
                    [DateTime.SpecifyKind(dateOnly, DateTimeKind.Utc)];
            var canEstimate = ownForDay is { Count: > 0 };
            if (canEstimate) attendanceByCode = ownForDay!;

            // Names come off the layout rows, which is where the allocation
            // put them - the same place the section came from.
            var nameByCode = context.LayoutItems
                .Where(x => !string.IsNullOrWhiteSpace(x.EmployeeCode))
                .GroupBy(x => x.EmployeeCode!, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().EmployeeName ?? string.Empty,
                    StringComparer.OrdinalIgnoreCase);

            var people = new List<AttendancePerson>();
            foreach (var (code, section) in context.EmployeeSectionMap)
            {
                var isTailor = CountsAsTailor(code, section);

                string state;
                string? raw = null;

                if (loans.LentOut.Contains(code))
                {
                    state = "LentOut";
                }
                else if (!attendanceByCode.TryGetValue(code, out var status))
                {
                    // Two different things wear this label. Without payroll
                    // for the day the app's own marks are being read, and a
                    // missing row there means nobody flagged them, which is
                    // taken as present. With payroll posted, a missing row
                    // means payroll simply has nothing for this person.
                    state = canEstimate ? "Present" : "NoRecord";
                }
                else
                {
                    raw = status.Trim();
                    state = raw.Equals("P", StringComparison.OrdinalIgnoreCase)
                            || raw.Equals("Present", StringComparison.OrdinalIgnoreCase)
                        ? "Present"
                        : raw.Equals("A", StringComparison.OrdinalIgnoreCase)
                          || raw.Equals("AB", StringComparison.OrdinalIgnoreCase)
                          || raw.Equals("Absent", StringComparison.OrdinalIgnoreCase)
                            ? "Absent"
                            // A status payroll sent that is neither present
                            // nor absent - leave, on duty, comp off. Counted
                            // as unknown by the summary, but it is a
                            // different thing from no record at all, so the
                            // code itself is reported.
                            : "OtherStatus";
                }

                people.Add(new AttendancePerson(
                    code,
                    nameByCode.GetValueOrDefault(code, string.Empty),
                    section ?? string.Empty,
                    isTailor ? "TAILOR" : "OTHERS",
                    state,
                    raw));
            }

            // Leavers are out of the figures but not out of the list: they
            // are the reason a supervisor is reading it, because each one
            // is a layout row that still has to be freed.
            foreach (var code in context.LeftOnLayout)
            {
                var row = context.LayoutItems.FirstOrDefault(x =>
                    string.Equals(x.EmployeeCode, code, StringComparison.OrdinalIgnoreCase));
                var sec = (row?.Section ?? "").Trim().ToUpper();
                people.Add(new AttendancePerson(
                    code,
                    row?.EmployeeName ?? string.Empty,
                    row?.Section ?? string.Empty,
                    sec == "MAIN" || sec == "SUPER TEAM" ? "TAILOR" : "OTHERS",
                    "Left",
                    null));
            }

            // Leavers first, then the ones nobody has a record for: that is
            // the order somebody acts on them in.
            var ordered = people
                .OrderBy(p => p.State switch { "Left" => 0, "NoRecord" => 1, _ => 2 })
                .ThenBy(p => p.EmployeeCode, StringComparer.Ordinal)
                .ToList();

            return Ok(new
            {
                lineId,
                date = dateOnly,
                attendanceEstimated = canEstimate,
                onRoll = ordered.Count(p => p.State != "Left"),
                leftOnLayout = ordered.Count(p => p.State == "Left"),
                noRecordCount = ordered.Count(p => p.State == "NoRecord"),
                people = ordered,
            });
        }

        private sealed record AttendancePerson(
            string EmployeeCode,
            string EmployeeName,
            string Section,
            string Category,
            string State,
            string? PayrollStatus);

        private sealed record LineContext(
            string CcNo,
            double? Sam,
            List<LayoutTransaction> LayoutItems,
            Dictionary<string, string> EmployeeSectionMap,
            int TailorsOnRoll,
            int OthersOnRoll,
            /// Codes still on the layout belonging to people who have left.
            /// Out of every figure above, and reported so the line can be
            /// cleaned up rather than quietly carrying them.
            List<string> LeftOnLayout);

        /// Resolves the Line <-> Employee/Section/CC mapping exactly once
        /// (current Firestore state only - no historical timeline exists),
        /// shared by both Get and GetRange. Returns null when there is no
        /// active LayoutTransaction for this line at all (the "unallocated
        /// line" case) - the caller decides how to shape that into a
        /// response. A missing CC document is NOT treated as an error here
        /// (same non-fatal-SAM behavior as before) - CcNo/Sam simply fall
        /// back to whatever LayoutTransaction itself already carries / null.
        private async Task<LineContext?> ResolveLineContextAsync(int lineId, int? ccId, int? layoutNo)
        {
            // Cached (the same shared active-allocations snapshot every
            // other consumer already reuses - Attendance/Output/
            // SkillTransaction/LineStrengthReport/OperatorTracking) -
            // fetched once and reused below for both the ccId-resolution
            // step and the Line/Employee mapping, instead of two fresh
            // single-purpose Firestore queries on every Line Summary load.
            var activeLayoutTransactions = await _layouts.GetActiveLayoutTransactionsAsync();

            // A line can be running two CCs at once, and line 19 was: 47
            // people on CC 305836 and 3 on CC 339725. Resolving the CC from
            // whichever row came back first then filtering the line to that
            // CC threw the other 47 away - the line reported 3 on roll
            // against 5 present and an OWE of 456%, because the output of
            // fifty people was being divided by the minutes of five.
            //
            // So when no CC is asked for, the line is the whole line. Only
            // a caller that names a CC gets a CC-filtered view.
            var wholeLine = ccId == null;

            string? resolvedCcNo = null;
            if (ccId == null)
            {
                // The CC the line is mostly running, by allocated rows -
                // it decides SAM, and "mostly" is the honest answer when
                // the vendor reports one output figure for the whole line
                // and cannot say which CC made which piece. Deterministic,
                // where first-row-wins was not.
                var dominant = activeLayoutTransactions
                    .Where(x => x.LineId == lineId
                        && !string.IsNullOrWhiteSpace(x.EmployeeCode))
                    .GroupBy(x => x.CCId)
                    .OrderByDescending(g => g.Count())
                    .ThenBy(g => g.Key)
                    .FirstOrDefault()
                    ?? activeLayoutTransactions
                        .Where(x => x.LineId == lineId)
                        .GroupBy(x => x.CCId)
                        .OrderByDescending(g => g.Count())
                        .ThenBy(g => g.Key)
                        .FirstOrDefault();

                if (dominant != null)
                {
                    var layout = dominant.First();
                    ccId = layout.CCId;
                    resolvedCcNo = layout.CCNo;
                    layoutNo ??= NormalizeLayoutNo(layout.LayoutNo);
                }
                else
                {
                    return null;
                }
            }

            // CC lookup - cached (shared with every other consumer of
            // active CCs) covers the common case at zero extra read cost on
            // a warm cache. The cache is active-only, but the original
            // lookup here never filtered by IsActive - a CC deactivated
            // after being assigned would still need to resolve SAM/CCNo
            // exactly as before, so a cache miss falls back to the same
            // direct, unfiltered lookup this always used. SAM/CCNo behavior
            // is identical to before either way, never silently changed.
            var activeCCs = await _ccs.GetActiveAsync();
            var cc = activeCCs.FirstOrDefault(c => c.CCId == ccId);
            if (cc == null)
            {
                cc = ccId.HasValue ? await _ccs.GetByIdAsync(ccId.Value) : null;
            }

            // Line <-> Employee/Section mapping - filtered in memory from
            // the same cached snapshot fetched above, instead of a second
            // fresh Firestore query for the same collection/filter shape.
            var layoutItems = activeLayoutTransactions
                .Where(x => x.LineId == lineId)
                // Everybody standing on the line when no CC was asked for -
                // see the note above. A named CC still narrows to it.
                .Where(x => wholeLine || x.CCId == ccId)
                .Where(x => wholeLine
                    || !layoutNo.HasValue
                    || NormalizeLayoutNo(x.LayoutNo) == layoutNo.Value)
                .ToList();

            var ccNo = cc?.CCNo ?? layoutItems.FirstOrDefault()?.CCNo ?? resolvedCcNo ?? string.Empty;
            var sam = cc?.SAM;

            // Build EmployeeCode -> Section map from layout transactions
            // (only non-empty EmployeeCode rows are filled positions).
            var employeeSectionMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            int tailorsOnRoll = 0;
            int othersOnRoll = 0;

            // People who have left the company but are still standing on
            // this layout. They are NOT on roll - they are not employed -
            // and counting them was reading as "attendance unknown" for a
            // third of a line, which is a payroll gap somebody would go and
            // chase and never find.
            var left = await FetchLeftCodesAsync(
                layoutItems.Select(x => x.EmployeeCode).Where(c => !string.IsNullOrWhiteSpace(c))!);

            var leftOnLayout = new List<string>();

            foreach (var item in layoutItems)
            {
                if (string.IsNullOrWhiteSpace(item.EmployeeCode)) continue;

                if (left.Contains(item.EmployeeCode))
                {
                    if (!leftOnLayout.Contains(item.EmployeeCode, StringComparer.OrdinalIgnoreCase))
                        leftOnLayout.Add(item.EmployeeCode);
                    continue;
                }

                if (!employeeSectionMap.ContainsKey(item.EmployeeCode))
                {
                    employeeSectionMap[item.EmployeeCode] = item.Section;
                }

                if (CountsAsTailor(item.EmployeeCode, item.Section))
                    tailorsOnRoll++;
                else
                    othersOnRoll++;
            }

            return new LineContext(
                ccNo, sam, layoutItems, employeeSectionMap,
                tailorsOnRoll, othersOnRoll, leftOnLayout);
        }

        /// Which of these codes belong to somebody who has left.
        ///
        /// Payroll renames a leaver's code by appending Z - GUL1578 becomes
        /// GUL1578Z - and the layout keeps the old one, so the old code
        /// simply stops appearing in the roster and every lookup for it
        /// misses. Read as "we have no attendance for this person", which
        /// is true and useless; what it means is that they are gone.
        ///
        /// Verified against the whole roster rather than assumed: of 853
        /// rows, the 26 ending in Z all carry a real release date and the
        /// 827 that do not all carry the 9999-01-01 sentinel for still
        /// employed. No exceptions either way.
        ///
        /// A code missing from the roster WITHOUT a Z twin is left alone -
        /// that is a genuine unknown, and guessing at it would be the same
        /// mistake in the other direction.
        private async Task<HashSet<string>> FetchLeftCodesAsync(IEnumerable<string> codes)
        {
            var wanted = new HashSet<string>(codes, StringComparer.OrdinalIgnoreCase);
            var left = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (wanted.Count == 0) return left;

            // The roster for today, through the same per-request load the
            // attendance uses, so the response is fetched once and parsed
            // once however many lines ask. Who has left is a current-state
            // fact, not a per-day one - the vendor carries one release date
            // per person, not a history - so the range does not change the
            // answer.
            var today = DateTime.UtcNow.Date;
            HashSet<string> roster;
            try
            {
                (_, roster, _) = await LoadRosterAsync(today, today);
            }
            catch (InvalidOperationException)
            {
                // No roster, no way to tell a leaver from anybody else.
                // Reported as nobody having left, which leaves the figures
                // where they were rather than emptying a line.
                return left;
            }

            foreach (var code in wanted)
            {
                if (!roster.Contains(code) && roster.Contains(code + "Z"))
                    left.Add(code);
            }

            return left;
        }

        /// Calls Employee_Att ONCE for the whole [fromDate, toDate] range
        /// (the vendor returns one column per requested date in a single
        /// response - already proven by the existing Monthly View in
        /// api_attendance_page.dart) and returns only the mapped
        /// EmployeeCodes' raw attendance-code string per day, keyed
        /// case-insensitively. Uses FetchRawAsync + manual parsing (NOT the
        /// typed FetchEmployeesAsync/CompanyApiEmployee path used by
        /// EmployeeSyncService) because CompanyApiEmployee deliberately
        /// does not model the vendor's dynamic per-date columns - only
        /// FetchRawAsync's raw body carries them. Reuses the same
        /// CompanyApiClient instance/login mechanism either way - no second
        /// Company API client or auth flow is introduced.
        /// The whole roster's attendance for a range, parsed ONCE.
        ///
        /// The factory report asks for fifteen lines, and each line used to
        /// parse this response for itself - two hundred kilobytes of JSON,
        /// fifteen times for attendance and fifteen more for the leaver
        /// check. The HTTP call was already shared through the client's
        /// cache; the parsing was not, and it was most of a thirty-second
        /// response.
        ///
        /// Controllers are built per request, so these fields hold for one
        /// request and cannot leak between callers.
        ///
        /// Concurrent because the daily series warms it one day at a time
        /// and does so in parallel - sixteen vendor calls one after
        /// another is most of a minute. The keys are distinct per day, so
        /// nothing is fetched twice; this only keeps the writes safe.
        private readonly ConcurrentDictionary<(DateTime, DateTime),
            (Dictionary<DateTime, Dictionary<string, string>> Attendance,
             HashSet<string> Codes,
             HashSet<string> PayrollTailors)> _rosterByRange = new();

        private async Task<(Dictionary<DateTime, Dictionary<string, string>> Attendance,
                            HashSet<string> Codes,
                            HashSet<string> PayrollTailors)>
            LoadRosterAsync(DateTime fromDate, DateTime toDate)
        {
            if (_rosterByRange.TryGetValue((fromDate, toDate), out var cached)) return cached;

            var byDate = new Dictionary<DateTime, Dictionary<string, string>>();
            for (var d = fromDate; d <= toDate; d = d.AddDays(1))
            {
                byDate[d] = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            }
            var codes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            // Who payroll calls a tailor by trade, read off the same
            // response rather than fetched again. It is half of the rule
            // this report splits TAILOR from OTHERS by; the layout section
            // is the other half.
            var payrollTailors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var (success, statusCode, body) = await _companyApiClient.FetchRawAsync(
                CompanyApiCompCode,
                CompanyApiClient.FormatDate(fromDate),
                CompanyApiClient.FormatDate(toDate));

            if (!success)
            {
                throw new InvalidOperationException(
                    $"Company API (Employee_Att) returned HTTP {statusCode}.");
            }

            if (!string.IsNullOrWhiteSpace(body))
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    // The date keys are built once rather than per employee:
                    // formatting them inside the loop was eight hundred
                    // allocations a day of range, per line.
                    var dayKeys = new List<(DateTime Day, string Key)>();
                    for (var d = fromDate; d <= toDate; d = d.AddDays(1))
                        dayKeys.Add((d, CompanyApiClient.FormatDate(d)));

                    foreach (var employee in doc.RootElement.EnumerateArray())
                    {
                        if (!employee.TryGetProperty("tno", out var tnoProp)) continue;
                        var tno = tnoProp.ValueKind == JsonValueKind.String
                            ? tnoProp.GetString()
                            : tnoProp.ToString();
                        if (string.IsNullOrWhiteSpace(tno)) continue;

                        codes.Add(tno.Trim());

                        if (SummaryService.CategoryFor(
                                Text(employee, "DeptName"),
                                Text(employee, "DesignationName")) == "Tailor")
                        {
                            payrollTailors.Add(tno.Trim());
                        }

                        foreach (var (day, key) in dayKeys)
                        {
                            if (employee.TryGetProperty(key, out var statusProp))
                            {
                                byDate[day][tno] = statusProp.ValueKind == JsonValueKind.String
                                    ? statusProp.GetString() ?? string.Empty
                                    : statusProp.ToString();
                            }
                        }
                    }
                }
            }

            // Payroll's answer only covers a range that includes today. For
            // any day it did not answer for, what was kept the day it did
            // is used instead - without this the same date reads one way
            // today and another way tomorrow, off the same output.
            if (_payrollSnapshots != null)
            {
                var missing = byDate
                    .Where(kv => kv.Value.Count == 0)
                    .Select(kv => kv.Key)
                    .ToList();

                // Only when payroll left a day blank. Reading the table for
                // days it already answered for is a query whose result is
                // thrown away.
                if (missing.Count > 0)
                {
                    try
                    {
                        var kept = await _payrollSnapshots.LoadAsync(fromDate, toDate);
                        foreach (var day in missing)
                        {
                            if (!kept.TryGetValue(day, out var saved)) continue;
                            byDate[day] = saved;
                            foreach (var code in saved.Keys) codes.Add(code);
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Kept attendance could not be read");
                    }
                }

                foreach (var (day, statuses) in byDate)
                {
                    if (statuses.Count > 0) await KeepAsync(day, statuses);
                }
            }

            var loaded = (byDate, codes, payrollTailors);
            _rosterByRange[(fromDate, toDate)] = loaded;
            return loaded;
        }

        /// One string property of a roster row, however the vendor typed it.
        private static string Text(JsonElement row, string name) =>
            row.TryGetProperty(name, out var p)
                ? (p.ValueKind == JsonValueKind.String ? p.GetString() ?? "" : p.ToString())
                : string.Empty;

        /// The codes payroll calls a tailor by trade, for this period.
        ///
        /// Taken from the period's own roster response where there is one.
        /// A past day has none - the vendor only answers for a range that
        /// includes today, and such a day is served from the snapshots we
        /// keep, which hold a status and not a designation. Today's roster
        /// answers it instead: a person's trade does not change from one
        /// day to the next, and without this the same date would split
        /// one way today and another way tomorrow off the same output.
        ///
        /// Today's roster is already loaded by the leaver check, so this
        /// costs no extra call in the usual case. An empty set means the
        /// lookup failed, and the split falls back to the layout section
        /// alone - the behaviour this report had before.
        private async Task<HashSet<string>> PayrollTailorCodesAsync(
            DateTime fromDate, DateTime toDate)
        {
            var empty = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var (_, _, tailors) = await LoadRosterAsync(fromDate, toDate);
                if (tailors.Count > 0) return tailors;

                var today = DateTime.UtcNow.Date;
                if (fromDate == today && toDate == today) return tailors;

                var (_, _, todays) = await LoadRosterAsync(today, today);
                return todays;
            }
            catch (InvalidOperationException)
            {
                return empty;
            }
        }

        /// Who payroll calls a tailor, for the period this request is
        /// reading. Set once per request; empty until it is, which leaves
        /// the layout section as the only rule.
        ///
        /// A field rather than a parameter because the classification
        /// happens in five places down two call chains, and threading it
        /// through every one of them is how one of the five gets missed.
        /// Controllers are built per request, so this cannot leak.
        private HashSet<string> _payrollTailors =
            new(StringComparer.OrdinalIgnoreCase);

        /// The report's own half of [SummaryService.IsTailor] - it holds a
        /// set of codes rather than each person's department, so it cannot
        /// call that one directly.
        private bool CountsAsTailor(string employeeCode, string? section) =>
            _payrollTailors.Contains(employeeCode) ||
            SummaryService.IsTailorSection(section);

        /// When each day was last written, so a day is not written again on
        /// every view.
        ///
        /// Keeping a day costs an upsert of eight hundred rows. Doing that
        /// per page load put two seconds on the factory report, for a row
        /// that in the usual case is identical to the one already there.
        /// Payroll does not post minute by minute, and the capture timer
        /// writes today every hour regardless, so five minutes loses
        /// nothing.
        ///
        /// Static because it is about what this process has already
        /// written, not about one request.
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<DateTime, DateTime>
            _lastKept = new();

        private static readonly TimeSpan KeepEvery = TimeSpan.FromMinutes(5);

        private async Task KeepAsync(DateTime day, Dictionary<string, string> statuses)
        {
            var now = DateTime.UtcNow;
            if (_lastKept.TryGetValue(day, out var last) && now - last < KeepEvery) return;

            // Claimed before the write, so two requests arriving together
            // do not both do it.
            _lastKept[day] = now;
            await _payrollSnapshots!.SaveAsync(day, statuses);
        }

        /// One line's slice of the roster above. A dictionary lookup per
        /// person, where this used to be a parse of the whole response.
        private async Task<Dictionary<DateTime, Dictionary<string, string>>> FetchAttendanceRangeAsync(
            DateTime fromDate, DateTime toDate, IEnumerable<string> mappedEmployeeCodes)
        {
            var byDate = new Dictionary<DateTime, Dictionary<string, string>>();
            for (var d = fromDate; d <= toDate; d = d.AddDays(1))
            {
                byDate[d] = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            }

            var mappedCodes = new HashSet<string>(mappedEmployeeCodes, StringComparer.OrdinalIgnoreCase);
            if (mappedCodes.Count == 0) return byDate;

            var (all, _, _) = await LoadRosterAsync(fromDate, toDate);

            foreach (var (day, statuses) in all)
            {
                var slice = byDate[day];
                foreach (var code in mappedCodes)
                {
                    if (statuses.TryGetValue(code, out var status)) slice[code] = status;
                }
            }

            return byDate;
        }

        /// Classifies every mapped, on-roll EmployeeCode as Present/Absent/
        /// Unknown - "P"/"Present" -> Present, "A"/"AB"/"Absent" -> Absent,
        /// anything else (including an EmployeeCode entirely missing from
        /// the Company API response for that date) -> Unknown. Never
        /// fabricates Present or Absent for a code the Company API did not
        /// clearly report either way.
        ///
        /// "AB" is the Company API's dominant absence code, not a rare
        /// variant: a live 60-day, 919-employee fetch returned 4268 "AB"
        /// against 126 "A". It was previously unrecognized here, so most
        /// real absences fell through to Unknown and both Absent and
        /// Absenteeism under-reported. Present counts are unaffected by
        /// this, so Working/Available/Earned Minutes and OWE %/EFF % are
        /// unchanged. The remaining real codes that same fetch returned -
        /// "WO" (weekly off), "LV"/"EL"/"CL" (leave types), "OD" (on
        /// duty), "CO" (comp off), "P*" - are deliberately still Unknown
        /// rather than guessed into Present or Absent.
        /// Who this line lent out and who it borrowed in on one date.
        ///
        /// Lending is recorded nowhere of its own: covering an absent
        /// operator on another line already writes that line's attendance
        /// row with ReplacementEmployeeCode set, so both directions are read
        /// back out of those rows.
        private sealed record DayLoans(
            // This line's people who spent the day covering on another line.
            HashSet<string> LentOut,
            // People from elsewhere who spent the day covering on this line,
            // mapped to the SECTION of the operation they covered - what
            // they actually did here, which is what decides whether their
            // minutes belong in the tailor pool.
            Dictionary<string, string> BorrowedIn);

        /// Reads both directions of lending for one line, for EVERY date in
        /// a range, in a fixed handful of queries.
        ///
        /// Without this a lent-out operator is counted present on the line
        /// they left - inflating its Available Minutes for work it never
        /// received - while the line that actually got them counts their
        /// output without their minutes. Both figures are wrong, in
        /// opposite directions.
        ///
        /// This used to be a one-date method called in a loop, which cost
        /// 3 queries per day: a 34-day range ran 102 queries to return 44
        /// documents, because Firestore bills a minimum of one read even
        /// for a query that matches nothing - and 28 of those 34 days were
        /// empty. Both halves batch cleanly instead:
        ///
        ///   - borrowed in: AttendanceDate IN (up to 30 dates) + LineId
        ///   - lent out:    ReplacementEmployeeCode IN (up to 30 codes)
        ///
        /// Both are equality-only, so Firestore serves them with a zigzag
        /// merge join and neither needs a composite index declared or
        /// deployed. 34 days now costs 4 queries.
        ///
        /// The lent-out half deliberately carries no date filter: Firestore
        /// refuses two IN clauses whose combination exceeds 30 disjunctions
        /// (30 codes x 30 dates), and a date range would need an inequality,
        /// which does need a composite index. It therefore reads every row
        /// that ever named one of this line's people as a replacement - 16
        /// documents today - and filters to the range in memory. That set
        /// grows slowly with history; if it ever outgrows the per-day cost
        /// it is worth revisiting, but it is two orders of magnitude
        /// cheaper at present.
        /// Which line gets to count a borrowed-in person on a given day,
        /// when more than one filed a row for them.
        ///
        /// Keyed by employee code, then by day, to the line that keeps
        /// them. Null where nothing has been worked out - the per-line
        /// and per-day endpoints build one line at a time and have no
        /// view across the floor, and for them a person on two lines is
        /// a question that does not arise.
        private Dictionary<string, Dictionary<DateTime, int>>? _borrowClaim;

        /// One line's attendance rows for a set of dates, read once per
        /// request.
        ///
        /// The loans pass and the own-attendance pass both want exactly
        /// this, and both were asking for it: the same statement with
        /// the same parameters, twice per line, on every call. Across
        /// the floor it was the most-called query in the database by a
        /// wide margin - a hundred and thirty-three thousand times
        /// against the widest table there is.
        ///
        /// A controller is built per request, so this lives and dies
        /// with one, the same as [_borrowClaim] beside it. Nothing
        /// writes attendance in the middle of reading it.
        private readonly Dictionary<string, List<AttendanceMark>> _lineDateRows = new();

        private async Task<List<AttendanceMark>> LineDateRowsAsync(
            int lineId, IEnumerable<DateTime> utcDates)
        {
            var days = utcDates
                .Select(d => DateTime.SpecifyKind(d.Date, DateTimeKind.Utc))
                .Distinct().OrderBy(d => d).ToList();
            if (days.Count == 0) return new List<AttendanceMark>();

            var key = lineId + ":" + string.Join(
                ",", days.Select(d => d.ToString("yyyyMMdd")));
            if (_lineDateRows.TryGetValue(key, out var hit)) return hit;

            var rows = await _attendance.GetForLineDatesAsync(lineId, days);
            _lineDateRows[key] = rows;
            return rows;
        }

        /// The layout as it stood on each day of the range: day, then
        /// line, then the people placed on it. Null on the endpoints that
        /// answer for one day as it is now, where today's allocation IS
        /// the day's allocation.
        private Dictionary<DateTime, Dictionary<int, List<LayoutTransaction>>>? _layoutByDay;

        /// SAM by CC id, so a past day can be priced at the CC the line
        /// was actually running rather than at the one it runs now.
        private Dictionary<int, double?>? _samByCc;

        /// Reads the whole allocation timeline and lays out one roster per
        /// day of the range.
        ///
        /// See LayoutHistory for why this is needed and why it is
        /// possible. A day earlier than anything in the table falls back
        /// to the current allocation: a wrong headcount beats a line that
        /// reads as having nobody on it.
        private async Task BuildLayoutHistoryAsync(
            List<DateTime> days, List<LayoutTransaction> active)
        {
            // Today is not reconstructed - the active layout IS today's
            // layout, which the loop below already knows. So a report
            // that asks only about today never touches the history, and
            // reading the whole allocation table to answer it was the
            // single most expensive thing this application did. Most
            // reads of these screens are of today.
            var today = DateTime.Now.Date;
            var needsHistory = days.Any(d => d.Date < today);
            var history = needsHistory
                ? LayoutHistory.Build(await _layouts.GetAllLayoutTransactionsAsync())
                : null;

            var ccs = await _ccs.GetActiveAsync();
            _samByCc = ccs
                .Where(c => c.CCId > 0)
                .GroupBy(c => c.CCId)
                .ToDictionary(g => g.Key, g => (double?)g.First().SAM);

            // Today is not reconstructed. The active layout IS today's
            // layout - it is the record, not an inference from one - and
            // today's figures are the ones the floor reads every evening
            // and would notice moving. Reconstruction answers for days
            // that have already closed, where the active layout is the
            // wrong answer and the only one there was.
            var byDay = new Dictionary<DateTime, Dictionary<int, List<LayoutTransaction>>>();
            foreach (var d in days)
            {
                var rows = d.Date >= today || history == null || !history.CoversDay(d)
                    ? active
                    : history.AsAt(d);
                byDay[d.Date] = rows
                    .Where(r => !string.IsNullOrWhiteSpace(r.EmployeeCode))
                    .GroupBy(r => r.LineId)
                    .ToDictionary(g => g.Key, g => g.ToList());
            }
            _layoutByDay = byDay;
        }

        /// Who was on this line that day, and what its minutes were worth.
        ///
        /// The CC comes from the same rows as the people, which is the
        /// point: the floor sizes a line to the style it is running, so
        /// the headcount and the SAM change together and have to be read
        /// together. Dominant CC by allocated rows, ties on the lower id -
        /// the rule ResolveLineContextAsync already uses for today.
        private (Dictionary<string, string> Map, double? Sam, string CcNo)? LayoutOnDay(
            int lineId, DateTime day)
        {
            if (_layoutByDay == null) return null;
            if (!_layoutByDay.TryGetValue(day.Date, out var byLine)) return null;
            if (!byLine.TryGetValue(lineId, out var rows) || rows.Count == 0) return null;

            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in rows)
            {
                map[(r.EmployeeCode ?? string.Empty).Trim()] = r.Section ?? "MAIN";
            }

            var dominant = rows
                .GroupBy(r => r.CCId)
                .OrderByDescending(g => g.Count())
                .ThenBy(g => g.Key)
                .First();

            var sam = _samByCc != null
                && _samByCc.TryGetValue(dominant.Key, out var s)
                ? s
                : null;

            return (map, sam, dominant.First().CCNo ?? string.Empty);
        }

        /// Settles, for the whole floor at once, who counts a person who
        /// covered on more than one line in a day.
        ///
        /// Four people did exactly that on 20 Nov: GUL1322 on lines 1 and
        /// 23, GUL0441 on 3 and 21, GUL1695 on 3 and 23, GUL2802 on 19
        /// and 23. Each line built its own loans independently and each
        /// counted them present, so the factory's total carried four
        /// people twice - nobody is in two places at once, and the sheet
        /// said five hundred where the floor had four hundred and
        /// ninety-six.
        ///
        /// The line that covered the MOST of their operations keeps
        /// them, because that is where most of their day went. Ties
        /// break on the lower line id so the answer is the same twice
        /// running.
        ///
        /// Read once for the floor rather than per line: this is the
        /// same query [FetchLoansForRangeAsync] already runs for each
        /// line's lent-out side, asked once with every allocated code
        /// instead of fourteen times with a fourteenth of them.
        ///
        /// A person whose layout places them on no line at all cannot be
        /// claimed here, because the codes asked for are the allocated
        /// ones. Two of those stood on a line on 20 Nov and neither was
        /// on a second, so nothing is lost today; a department person
        /// splitting a day between two lines would still double count,
        /// and that is a smaller hole than the one being closed.
        private async Task BuildBorrowClaimAsync(
            List<DateTime> days, Dictionary<string, int> homeLineByCode)
        {
            var wanted = new HashSet<DateTime>(
                days.Select(d => DateTime.SpecifyKind(d.Date, DateTimeKind.Utc)));

            // code -> day -> line -> how many rows that line filed
            var seen = new Dictionary<string, Dictionary<DateTime, Dictionary<int, int>>>(
                StringComparer.OrdinalIgnoreCase);

            var rows = await _attendance.GetByReplacementCodesForDatesAsync(
                homeLineByCode.Keys.ToList(), wanted);

            foreach (var tx in rows)
            {
                var code = (tx.ReplacementEmployeeCode ?? string.Empty).Trim();
                if (code.Length == 0) continue;

                // Covering on their own line is not a loan.
                if (homeLineByCode.TryGetValue(code, out var home)
                    && home == tx.LineId)
                {
                    continue;
                }

                var day = DateTime.SpecifyKind(tx.AttendanceDate.Date, DateTimeKind.Utc);
                if (!wanted.Contains(day)) continue;

                if (!seen.TryGetValue(code, out var byDay))
                    seen[code] = byDay = new Dictionary<DateTime, Dictionary<int, int>>();
                if (!byDay.TryGetValue(day, out var byLine))
                    byDay[day] = byLine = new Dictionary<int, int>();
                byLine[tx.LineId] = byLine.GetValueOrDefault(tx.LineId) + 1;
            }

            var claim = new Dictionary<string, Dictionary<DateTime, int>>(
                StringComparer.OrdinalIgnoreCase);

            foreach (var (code, byDay) in seen)
            {
                foreach (var (day, byLine) in byDay)
                {
                    // One line is the ordinary case and needs no rule.
                    if (byLine.Count < 2) continue;
                    var winner = byLine
                        .OrderByDescending(x => x.Value)
                        .ThenBy(x => x.Key)
                        .First().Key;
                    if (!claim.TryGetValue(code, out var days2))
                        claim[code] = days2 = new Dictionary<DateTime, int>();
                    days2[day] = winner;
                }
            }

            _borrowClaim = claim;
        }

        private async Task<Dictionary<DateTime, DayLoans>> FetchLoansForRangeAsync(
            int lineId, DateTime from, DateTime to, LineContext context)
        {
            var dates = new List<DateTime>();
            for (var d = from.Date; d <= to.Date; d = d.AddDays(1))
                dates.Add(DateTime.SpecifyKind(d, DateTimeKind.Utc));

            var result = new Dictionary<DateTime, DayLoans>();
            foreach (var d in dates)
            {
                result[d] = new DayLoans(
                    new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                    new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
            }

            // Borrowed in: this line's own attendance rows across the range.
            // A replacement whose code is NOT on this line's layout came
            // from somewhere else; one that IS on it is an ordinary
            // same-line cover and is already counted through the layout.
            foreach (var tx in await LineDateRowsAsync(lineId, dates))
            {
                var code = (tx.ReplacementEmployeeCode ?? "").Trim();
                if (code.Length == 0) continue;
                if (context.EmployeeSectionMap.ContainsKey(code)) continue;

                var day = DateTime.SpecifyKind(tx.AttendanceDate.Date, DateTimeKind.Utc);
                if (!result.TryGetValue(day, out var loans)) continue;

                // The section of the row they covered, found in the
                // layout this request already loaded - no extra read.
                // Somebody who covered on two lines today belongs to
                // whichever of them the floor-wide pass settled on, so
                // the factory's total counts them once. See
                // BuildBorrowClaimAsync.
                if (_borrowClaim != null
                    && _borrowClaim.TryGetValue(code, out var claimedDays)
                    && claimedDays.TryGetValue(day, out var keeper)
                    && keeper != lineId)
                {
                    continue;
                }

                var covered = context.LayoutItems
                    .FirstOrDefault(x => x.LayoutMasterId == tx.LayoutMasterId);
                loans.BorrowedIn[code] = covered?.Section ?? "MAIN";
            }

            // Lent out: rows on ANY line naming one of this line's people as
            // the replacement.
            var codes = context.EmployeeSectionMap.Keys.ToList();
            foreach (var tx in await _attendance.GetByReplacementCodesForDatesAsync(codes, dates))
            {
                // Covering on their own line is not lending - they are
                // still here, just on a different operation.
                if (tx.LineId == lineId) continue;
                var code = (tx.ReplacementEmployeeCode ?? "").Trim();
                if (code.Length == 0) continue;

                var day = DateTime.SpecifyKind(tx.AttendanceDate.Date, DateTimeKind.Utc);
                if (!result.TryGetValue(day, out var loans)) continue;
                loans.LentOut.Add(code);
            }

            return result;
        }

        /// This line's own attendance rows for one date, as a status per
        /// employee code, for the days payroll has not posted.
        ///
        /// Read from the app's own AttendanceTransactions - the rows a
        /// supervisor actually marked on the Attendance page.
        private async Task<Dictionary<DateTime, Dictionary<string, string>>> FetchOwnAttendanceRangeAsync(
            int lineId, IReadOnlyList<DateTime> dates)
        {
            var byDate = new Dictionary<DateTime, Dictionary<string, string>>();
            foreach (var d in dates)
                byDate[DateTime.SpecifyKind(d.Date, DateTimeKind.Utc)] =
                    new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (var row in await LineDateRowsAsync(lineId, byDate.Keys.ToList()))
            {
                var day = DateTime.SpecifyKind(row.AttendanceDate.Date, DateTimeKind.Utc);
                var code = (row.EmployeeCode ?? string.Empty).Trim();
                if (code.Length == 0) continue;
                if (!byDate.TryGetValue(day, out var forDay)) continue;
                forDay[code] = row.AttendanceStatus ?? string.Empty;
            }

            return byDate;
        }

        /// Whether payroll has posted anything at all for this line on this
        /// date.
        ///
        /// Employee_Att returns the date key for every employee whatever
        /// happens, with an EMPTY value until payroll posts the day - so the
        /// key existing proves nothing. What distinguishes "nobody was
        /// marked" from "the day is not posted yet" is whether a single one
        /// of this line's operators has a non-blank status.
        private static bool PayrollHasPosted(
            Dictionary<string, string> employeeSectionMap,
            Dictionary<string, string> attendanceByCode)
            => employeeSectionMap.Keys.Any(code =>
                attendanceByCode.TryGetValue(code, out var s) && !string.IsNullOrWhiteSpace(s));

        private AttendanceSplit ClassifyAttendance(
            Dictionary<string, string> employeeSectionMap,
            Dictionary<string, string> attendanceByCode,
            DayLoans? loans = null,
            bool treatMissingAsPresent = false)
        {
            int tailorsPresent = 0, othersPresent = 0, absent = 0, unknown = 0;
            int lentOutCount = 0, borrowedInCount = 0;
            int packerPresent = 0, checkerPresent = 0, helperPresent = 0, leaderPresent = 0;
            int noTradePresent = 0;

            // The four trades the others column is made of, counted off the
            // layout's own section the moment somebody is ruled present, so
            // there is one test of presence and not two. Splitting them in a
            // second pass would be a second reading of the same rule, and the
            // day the two drifted the sheet would carry two different answers
            // for how many people stood on the line.
            // False where the layout's section is none of the four and not a
            // tailor's either. Those people are allocated to a line and are
            // not working it in any trade the sheet counts, so they are left
            // out of its strength and counted apart - the report puts them
            // with the people off the lines, which is where the floor says
            // they belong.
            // Which section is which trade is [LayoutSections.TradeOf]'s
            // to say, and only the counting is here. The words were
            // written out in three places and the drill-down would have
            // been a fourth; one of them reading CHECKERS differently
            // from the rest is a figure and a list that disagree.
            bool Trade(string? section)
            {
                switch (LayoutSections.TradeOf(section))
                {
                    case "PACKER": packerPresent++; break;
                    case "CHECKER": checkerPresent++; break;
                    case "HELPER": helperPresent++; break;
                    case "LL": leaderPresent++; break;
                    default: return false;
                }
                othersPresent++;
                return true;
            }

            foreach (var (employeeCode, section) in employeeSectionMap)
            {
                bool isTailor = CountsAsTailor(employeeCode, section);

                // Spent the day on another line. Counted separately rather
                // than as present here (their minutes were not worked on
                // this line) or as absent (they did turn up) - either would
                // be a lie, and On Roll still has to add up.
                if (loans != null && loans.LentOut.Contains(employeeCode))
                {
                    lentOutCount++;
                    continue;
                }

                if (!attendanceByCode.TryGetValue(employeeCode, out var status))
                {
                    // Normally "we do not know" - payroll carries a status
                    // for everybody, so a missing one is genuinely missing.
                    //
                    // On the fallback path it means the opposite: the map is
                    // this line's OWN attendance, which only holds the people
                    // a supervisor marked, so no row means nobody flagged
                    // them and they stood at their station. This is an
                    // INFERENCE, not a payroll fact, which is why the
                    // response says the figure was estimated.
                    if (treatMissingAsPresent)
                    {
                        if (isTailor) tailorsPresent++; else if (!Trade(section)) noTradePresent++;
                    }
                    else
                    {
                        unknown++;
                    }
                    continue;
                }

                var trimmed = status.Trim();
                if (trimmed.Equals("P", StringComparison.OrdinalIgnoreCase) ||
                    trimmed.Equals("Present", StringComparison.OrdinalIgnoreCase))
                {
                    if (isTailor) tailorsPresent++; else if (!Trade(section)) noTradePresent++;
                }
                else if (trimmed.Equals("A", StringComparison.OrdinalIgnoreCase) ||
                         trimmed.Equals("AB", StringComparison.OrdinalIgnoreCase) ||
                         trimmed.Equals("Absent", StringComparison.OrdinalIgnoreCase))
                {
                    absent++;
                }
                else
                {
                    unknown++;
                }
            }

            // Borrowed in: their minutes were worked HERE, so they belong in
            // this line's pool. Bucketed by the operation they covered here
            // rather than by their home section - a super team tailor
            // standing in as a checker did a checker's work today.
            //
            // Only if payroll says they were present, exactly like everybody
            // else. Somebody scanned in but marked absent is not counted.
            if (loans != null)
            {
                foreach (var (employeeCode, section) in loans.BorrowedIn)
                {
                    if (!attendanceByCode.TryGetValue(employeeCode, out var status)) continue;
                    var trimmed = status.Trim();
                    if (!trimmed.Equals("P", StringComparison.OrdinalIgnoreCase) &&
                        !trimmed.Equals("Present", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var sec = (section ?? "").Trim().ToUpper();
                    if (sec == "MAIN" || sec == "SUPER TEAM") tailorsPresent++;
                    else if (!Trade(sec)) noTradePresent++;
                    borrowedInCount++;
                }
            }

            return new AttendanceSplit(
                tailorsPresent, othersPresent, absent, unknown, lentOutCount, borrowedInCount,
                packerPresent, checkerPresent, helperPresent, leaderPresent,
                noTradePresent);
        }

        /// One day on one line, counted.
        ///
        /// The last four are a breakdown of [OthersPresent], not an addition
        /// to it: a packer is already in that figure and is named here as
        /// well. They do not have to come to it. A layout section this does
        /// not know a name for leaves somebody in the others column and in
        /// none of the four, which is why the sheet goes on taking its total
        /// from tailors plus others and never from adding the five.
        private sealed record AttendanceSplit(
            int TailorsPresent, int OthersPresent, int Absent, int Unknown,
            int LentOut, int BorrowedIn,
            int PackerPresent, int CheckerPresent, int HelperPresent, int LeaderPresent,

            /// Allocated to the line, present, and working it in no trade
            /// this sheet counts. NOT in [OthersPresent] and so not in the
            /// line's total: the report shows them with the people off the
            /// lines, and counting them here as well would put them in the
            /// unit twice.
            int NoTradePresent);

        /// Calls SewingProdRept ONCE for the whole [fromDate, toDate] range,
        /// for ALL lines (Line_No=0, CC_No="-") - the same all-lines call
        /// shape already proven by SewingProductionReportService.
        /// fetchAvailableLines and Output Entry's own production-report
        /// overlay - then reads out just this Line's entry, per real day.
        /// The vendor returns one OK/REJ row pair per real date within the
        /// range, each tagged with its own EffectFrom date (confirmed
        /// live), PLUS a constant extra "9999-01-01" sentinel pair that is
        /// naturally excluded here since it always falls outside
        /// [fromDate, toDate]. A day with no matching row/key becomes 0,
        /// never an error, matching the existing Output Entry convention.
        private async Task<Dictionary<DateTime, (double output, double rej)>> FetchOutputAndRejRangeAsync(
            int lineId, DateTime fromDate, DateTime toDate)
        {
            var byDate = new Dictionary<DateTime, (double output, double rej)>();
            for (var d = fromDate; d <= toDate; d = d.AddDays(1))
            {
                byDate[d] = (0, 0);
            }

            // Lowercase dd-mmm-yyyy - the exact format
            // SewingProductionReportService already sends to this same
            // vendor endpoint (only the month letters are affected by
            // ToLowerInvariant; day/year/dashes are unchanged).
            var fromStr = CompanyApiClient.FormatDate(fromDate).ToLowerInvariant();
            var toStr = CompanyApiClient.FormatDate(toDate).ToLowerInvariant();

            var report = await _companyApiClient.FetchSewingProductionReportAsync(new SewingProdReptRequest
            {
                FDate = fromStr,
                TDate = toStr,
                Line_No = 0,
                CC_No = "-",
                Unit_Code = SewingProdReptUnitCode
            });

            var lineKey = lineId.ToString();

            foreach (var row in report)
            {
                if (!DateTime.TryParse(row.EffectFrom, out var effectDate)) continue;
                var dateOnly = effectDate.Date;
                if (dateOnly < fromDate || dateOnly > toDate) continue;
                if (!byDate.ContainsKey(dateOnly)) continue;

                var value = (double)row.GetOperation(lineKey);
                var (output, rej) = byDate[dateOnly];
                if (string.Equals(row.Type, "OK", StringComparison.OrdinalIgnoreCase))
                {
                    byDate[dateOnly] = (value, rej);
                }
                else if (string.Equals(row.Type, "REJ", StringComparison.OrdinalIgnoreCase))
                {
                    byDate[dateOnly] = (output, value);
                }
            }

            return byDate;
        }

        /// One line's column of the factory report. Null when the line has
        /// no active layout to read.
        private async Task<FactoryLine?> BuildFactoryLineAsync(
            int lineId,
            List<DateTime> days,
            Dictionary<int, Dictionary<DateTime, (double output, double rej)>> outputByLine)
        {
            var context = await ResolveLineContextAsync(lineId, null, null);
            if (context == null) return null;

            var outputByDate = outputByLine.TryGetValue(lineId, out var o)
                ? o
                : new Dictionary<DateTime, (double output, double rej)>();

            var run = await AggregateLineOverDaysAsync(
                lineId, context, days, outputByDate);

            return new FactoryLine(
                LineId: lineId,
                LineName: $"LINE NO {lineId}",
                // What the line was running over THIS period, from the
                // allocation history, and only today's as a fallback for
                // a period it never ran at all.
                CcNo: run.CcNo ?? context.CcNo,
                Sam: run.Sam ?? context.Sam,
                TotalPositions: context.LayoutItems.Count,
                TailorsOnRoll: context.TailorsOnRoll,
                OthersOnRoll: context.OthersOnRoll,
                Totals: run.Totals,
                LeftOnLayout: context.LeftOnLayout.Count);
        }

        /// What each line's minutes are worth: line, the CC it is mostly
        /// running, and that CC's SAM. Nothing else.
        ///
        /// The Consolidated Down Time grid prices a stoppage at the line's
        /// SAM, and it was getting that rate out of the whole factory
        /// report - which took fifteen seconds of a nineteen-second page
        /// load to compute per-day output, attendance and leavers that
        /// were then thrown away. Worse, it was asking for a date range:
        /// SAM here comes off the CURRENT allocation and is the same for
        /// every day of any range (see this controller's own notes at the
        /// top), so the fifteen seconds bought an answer the dates could
        /// not change.
        ///
        /// Two cached reads and a group-by - no Company API call at all,
        /// which is where that time went.
        ///
        /// The dominant-CC rule is the one ResolveLineContextAsync uses,
        /// deliberately: a line can run two CCs at once, the CC with the
        /// most allocated rows decides the rate, and ties break on the
        /// lower id so the answer is the same twice running. Written
        /// twice in this file rather than shared, because sharing would
        /// mean calling the heavy resolver this exists to avoid - if one
        /// changes, change both.
        [HttpGet("line-sam")]
        public async Task<IActionResult> LineSam()
        {
            try
            {
                var layouts = await _layouts.GetActiveLayoutTransactionsAsync();
                var ccs = await _ccs.GetActiveAsync();
                var samByCc = ccs
                    .Where(c => c.CCId > 0)
                    .GroupBy(c => c.CCId)
                    .ToDictionary(g => g.Key, g => g.First());

                var rows = layouts
                    .Where(x => x.LineId > 0)
                    .GroupBy(x => x.LineId)
                    .Select(line =>
                    {
                        var dominant = line
                            .Where(x => !string.IsNullOrWhiteSpace(x.EmployeeCode))
                            .GroupBy(x => x.CCId)
                            .OrderByDescending(g => g.Count())
                            .ThenBy(g => g.Key)
                            .FirstOrDefault()
                            ?? line
                                .GroupBy(x => x.CCId)
                                .OrderByDescending(g => g.Count())
                                .ThenBy(g => g.Key)
                                .FirstOrDefault();

                        if (dominant == null) return null;

                        var first = dominant.First();
                        var cc = samByCc.TryGetValue(first.CCId, out var found)
                            ? found
                            : null;

                        return new
                        {
                            lineId = line.Key,
                            ccId = first.CCId,
                            ccNo = cc?.CCNo ?? first.CCNo ?? string.Empty,
                            // Null rather than nought where the CC master
                            // carries no rate. A zero would price every
                            // stoppage on that line at nothing, which is a
                            // figure; "we do not know" is the truth.
                            sam = cc?.SAM,
                        };
                    })
                    .Where(r => r != null)
                    .OrderBy(r => r!.lineId)
                    .ToList();

                return Ok(rows);
            }
            catch (Exception ex)
            {
                return BadRequest(new { Success = false, Message = ex.Message });
            }
        }

        /// Every allocated line side by side for one period, plus the
        /// factory as a whole - the Line Summary turned on its side. There,
        /// one line is fixed and the columns are days; here one period is
        /// fixed and the columns are lines.
        ///
        /// Built as one request rather than one per line. The pieces it
        /// needs are shared: the layout snapshot and the CC list are
        /// cached, Employee_Att is cached for a minute, and the vendor's
        /// production report already returns every line in one response -
        /// asking per line would have fetched all of that again for each.
        [HttpGet("factory")]
        public async Task<IActionResult> Factory(
            DateTime? date = null, DateTime? fromDate = null, DateTime? toDate = null)
        {
            try
            {
                var from = (fromDate ?? date ?? DateTime.Now).Date;
                var to = (toDate ?? date ?? DateTime.Now).Date;
                if (to < from) (from, to) = (to, from);

                // Keyed on the period AFTER it has been worked out, so the
                // several ways of asking for one day - date on its own, or
                // fromDate and toDate the same - are one question and not
                // three separate readings of it.
                var key = $"factory:{from:yyyy-MM-dd}:{to:yyyy-MM-dd}";
                if (_answers.TryGetValue(key, out object? ready) && ready != null)
                {
                    return Ok(ready);
                }

                var days = new List<DateTime>();
                for (var d = from; d <= to; d = d.AddDays(1)) days.Add(d);

                // Only lines somebody is actually standing on. An empty
                // column for each of the forty-four would bury the six that
                // are running.
                var active = await _layouts.GetActiveLayoutTransactionsAsync();
                var lineIds = active
                    .Where(x => !string.IsNullOrWhiteSpace(x.EmployeeCode))
                    .Select(x => x.LineId)
                    .Distinct()
                    .OrderBy(x => x)
                    .ToList();

                var outputByLine = await FetchOutputAndRejForLinesAsync(lineIds, from, to);

                // Who keeps a person who covered on two lines in one day.
                // Settled across the whole floor before any line is built,
                // because no line can see the other's rows - and two lines
                // each counting the same body is how the factory total
                // came to four more than the floor had.
                var homeLineByCode = new Dictionary<string, int>(
                    StringComparer.OrdinalIgnoreCase);
                foreach (var t in active)
                {
                    var c = (t.EmployeeCode ?? string.Empty).Trim();
                    if (c.Length > 0) homeLineByCode[c] = t.LineId;
                }
                await BuildBorrowClaimAsync(days, homeLineByCode);

                // The layout as it stood on each day of the range, which
                // is where both halves of OWE come from: who was on the
                // line, and the CC whose SAM prices what came off it.
                await BuildLayoutHistoryAsync(days, active.ToList());

                // Both roster ranges are loaded here, before anything runs
                // in parallel. The per-request cache they fill is a plain
                // dictionary, which is safe to read from many tasks at once
                // and not safe to write to - so every write happens now,
                // while this is still the only thread.
                await LoadRosterAsync(from, to);
                await LoadRosterAsync(DateTime.UtcNow.Date, DateTime.UtcNow.Date);

                // Who payroll calls a tailor, before the first line is
                // built - the split is decided inside those tasks and this
                // is the last moment there is one thread to set it from.
                _payrollTailors = await PayrollTailorCodesAsync(from, to);

                // Fifteen lines, each waiting on its own round trips to
                // Supabase for attendance and loans. Done one after
                // another that was most of the rest of the response; the
                // lines do not depend on each other, so they go together.
                //
                // Four at a time, not fifteen. Supabase's session-mode
                // pooler allows fifteen clients for the ENTIRE project and
                // refuses the sixteenth - letting every line go at once
                // took the whole pool and failed the page with
                // "EMAXCONNSESSION". Four keeps most of the speed and
                // leaves the rest of the application its connections.
                using var gate = new SemaphoreSlim(4);
                var built = await Task.WhenAll(lineIds.Select(async lineId =>
                {
                    await gate.WaitAsync();
                    try
                    {
                        return await BuildFactoryLineAsync(
                            lineId, days, outputByLine);
                    }
                    finally
                    {
                        gate.Release();
                    }
                }));

                // Ordered by line, not by whichever finished first.
                var lines = built
                    .Where(l => l != null)
                    .Select(l => l!)
                    .OrderBy(l => l.LineId)
                    .ToList();

                // The same OWE, hour by hour, for one day.
                //
                // Only for one day, and deliberately: the hours of a week
                // are seven different Tuesdays laid on top of each other,
                // and a strip that averaged them would say nothing about
                // any of them. Built from these same lines, so the last
                // cumulative figure is the factory OWE beside it rather
                // than a second opinion about it.
                var hourly = _hourlyOwe is not null && from == to
                    ? await _hourlyOwe.GetAsync(
                        from,
                        lines.Select(l => new Services.Production.FactoryOweHourlyService.Line(
                            l.LineId, l.Sam, l.Totals.TotalPresent)).ToList(),
                        // The day's own totals, so the strip ends on
                        // them. Read the same way BuildOverall reads
                        // them for the row beside it - every line that
                        // earned any - because agreeing with that row
                        // is the entire point of passing them.
                        lines.Where(l => l.EarnedMinutes != null)
                             .Sum(l => l.EarnedMinutes!.Value),
                        lines.Sum(l => l.Totals.Output))
                    : new List<Services.Production.FactoryOweHourlyService.Hour>();

                var answer = new
                {
                    fromDate = from,
                    toDate = to,
                    dayCount = days.Count,
                    lineCount = lines.Count,
                    // Finished, not a recipe: what goes in the cache is
                    // projected once here rather than again on every
                    // reader that the cache serves.
                    lines = lines.Select(Project).ToList(),
                    overall = BuildOverall(lines),
                    hourly = hourly.Select(h => new
                    {
                        slotIndex = h.SlotIndex,
                        label = h.Label,
                        minutes = h.Minutes,
                        output = h.Output,
                        earnedMinutes = h.EarnedMinutes,
                        availableMinutes = h.AvailableMinutes,
                        owePercent = h.OwePercent,
                        cumulativeEarnedMinutes = h.CumulativeEarnedMinutes,
                        cumulativeAvailableMinutes = h.CumulativeAvailableMinutes,
                        cumulativeOwePercent = h.CumulativeOwePercent,
                    }).ToList(),
                };

                _answers.Set(key, answer, AnswerTtl);
                return Ok(answer);
            }
            catch (Exception ex)
            {
                return BadRequest(new { Success = false, Message = ex.Message });
            }
        }

        /// The people behind the STRENGTH figures on the OWE sheet, named.
        ///
        /// The sheet says a line had 46 and the factory had 478. This says
        /// which 46 and which 478 - the question a headcount always
        /// provokes, and the one a supervisor has to answer before he can
        /// do anything about the number.
        ///
        /// ── why it is a sum of days and not a list of people ─────────────
        ///
        /// Over a range the sheet's TOTAL is person-days: AggregateLineOver
        /// Days adds each day's headcount, because that is what the
        /// available minutes beside it are worked out from. So every row
        /// here carries its own PresentDays, and the rows' PresentDays add
        /// up to exactly the figure that was clicked. On a single date each
        /// is 1 and the sum is simply the number of people, which is what
        /// somebody reading one day expects.
        ///
        /// ── why it is not AttendanceDetail over a range ─────────────────
        ///
        /// AttendanceDetail answers for the line as it stands TODAY and
        /// leaves out the people borrowed in, who are in the present count.
        /// This walks the days the way the sheet walks them: the layout as
        /// it stood on each one, the loans settled for that day, the
        /// supervisor's own marks on a day payroll has not posted, and the
        /// borrowed operators counted where their minutes were worked. Same
        /// order, same rules, same source - so the list cannot come to
        /// disagree with the figure it explains.
        ///
        /// [lineIds] is a comma-separated list, so one line, a team's lines
        /// or the whole floor are the same request. Empty means every
        /// allocated line, which is what TOTAL SUMMARY asks for.
        [HttpGet("present-people")]
        public async Task<IActionResult> PresentPeople(
            string? lineIds = null,
            DateTime? date = null, DateTime? fromDate = null, DateTime? toDate = null)
        {
            try
            {
                var from = (fromDate ?? date ?? DateTime.Now).Date;
                var to = (toDate ?? date ?? DateTime.Now).Date;
                if (to < from) (from, to) = (to, from);

                var days = new List<DateTime>();
                for (var d = from; d <= to; d = d.AddDays(1)) days.Add(d);

                var active = await _layouts.GetActiveLayoutTransactionsAsync();
                var allocated = active
                    .Where(x => !string.IsNullOrWhiteSpace(x.EmployeeCode))
                    .Select(x => x.LineId)
                    .Distinct()
                    .OrderBy(x => x)
                    .ToList();

                var asked = (lineIds ?? string.Empty)
                    .Split(',', StringSplitOptions.RemoveEmptyEntries
                                | StringSplitOptions.TrimEntries)
                    .Select(s => int.TryParse(s, out var v) ? v : (int?)null)
                    .Where(v => v != null)
                    .Select(v => v!.Value)
                    .ToHashSet();

                var wanted = asked.Count == 0
                    ? allocated
                    : allocated.Where(asked.Contains).ToList();

                // The same prologue the sheet itself runs, in the same
                // order. Each of these writes a per-request cache that is
                // then read from several tasks at once, so all of it
                // happens here while there is still one thread.
                var homeLineByCode = new Dictionary<string, int>(
                    StringComparer.OrdinalIgnoreCase);
                foreach (var t in active)
                {
                    var c = (t.EmployeeCode ?? string.Empty).Trim();
                    if (c.Length > 0) homeLineByCode[c] = t.LineId;
                }
                await BuildBorrowClaimAsync(days, homeLineByCode);
                await BuildLayoutHistoryAsync(days, active.ToList());
                await LoadRosterAsync(from, to);
                await LoadRosterAsync(DateTime.UtcNow.Date, DateTime.UtcNow.Date);
                _payrollTailors = await PayrollTailorCodesAsync(from, to);

                // Names off the whole allocation timeline, not just the
                // active rows: somebody who stood on this line in the first
                // week of the month and has since been moved is in the
                // figure, and a row with a code and no name is the one row
                // nobody can act on.
                var nameByCode = new Dictionary<string, string>(
                    StringComparer.OrdinalIgnoreCase);
                foreach (var t in await _layouts.GetAllLayoutTransactionsAsync())
                {
                    var c = (t.EmployeeCode ?? string.Empty).Trim();
                    if (c.Length == 0) continue;
                    var n = (t.EmployeeName ?? string.Empty).Trim();
                    if (n.Length > 0) nameByCode[c] = n;
                }

                var rows = new List<PresentPerson>();
                foreach (var lineId in wanted)
                {
                    rows.AddRange(await PresentPeopleOnLineAsync(lineId, days, nameByCode));
                }

                // Present first, because that is what was clicked; then the
                // people who were on the line and were not, which is the
                // next question. Within each, most days first.
                var ordered = rows
                    .OrderByDescending(p => p.PresentDays > 0)
                    .ThenByDescending(p => p.PresentDays)
                    .ThenBy(p => p.LineId)
                    .ThenBy(p => p.Code, StringComparer.Ordinal)
                    .ToList();

                return Ok(new
                {
                    fromDate = from,
                    toDate = to,
                    dayCount = days.Count,
                    lineIds = wanted,
                    // The three figures the sheet printed, worked out from
                    // these rows - so a mismatch is visible here rather
                    // than only to somebody adding the list up by hand.
                    tailorsPresent = ordered.Sum(p => p.PresentDaysTailor),
                    othersPresent = ordered.Sum(p => p.PresentDaysOthers),
                    totalPresent = ordered.Sum(p => p.PresentDays),
                    peopleCount = ordered.Select(p => p.Code)
                        .Distinct(StringComparer.OrdinalIgnoreCase).Count(),
                    people = ordered,
                });
            }
            catch (Exception ex)
            {
                return BadRequest(new { Success = false, Message = ex.Message });
            }
        }

        /// One person's standing on one line over the range.
        ///
        /// [LineId] and [Borrowed] are part of the identity, not just
        /// description: somebody can be on their own line for half the week
        /// and covering on another for the rest, and those are two rows
        /// because they are two different lots of minutes.
        private sealed record PresentPerson(
            string Code,
            string Name,
            string Section,
            string Category,
            bool IsTailor,
            int LineId,
            bool Borrowed,
            int PresentDays,
            /// Which column each present day landed in.
            ///
            /// Split per day and not per person, because the section is a
            /// per-day fact: a tailor who stood in as a checker for part of
            /// a month is counted under OTHERS on those days and under
            /// TAILOR on the rest, exactly as ClassifyAttendance counts
            /// them. Labelling the whole row with one category and adding
            /// the row's days to that column put line 28's November at
            /// 375/87 against the sheet's 392/70 - the same total, split
            /// seventeen days wrong.
            int PresentDaysTailor,
            int PresentDaysOthers,
            int AbsentDays,
            int UnknownDays,
            int LentOutDays,
            int DaysOnLine,
            bool Estimated)
        {
            /// Which of the sheet's strength columns holds this person.
            ///
            /// The sheet splits the strength group into the four support
            /// trades and a remainder, and a drill-down that could only
            /// say TAILOR or OTHERS could not open those columns. Worked
            /// out here, off the same [LayoutSections.TradeOf] the
            /// counting above uses, rather than by the caller reading the
            /// section itself - the client having its own copy of which
            /// section is which trade is how a column's list comes to
            /// disagree with the column.
            ///
            /// UNALLOCATED is not an absence of an answer. It is a person
            /// allocated to a line and working it in no trade the sheet
            /// counts, which is why the strength leaves them out and the
            /// off-the-lines row picks them up.
            public string Trade => IsTailor
                ? "TAILOR"
                : Services.Layouts.LayoutSections.TradeOf(Section)
                    ?? "UNALLOCATED";
        }

        /// [AggregateLineOverDaysAsync]'s walk, keeping the people instead
        /// of adding them up. Every branch below has its counterpart there;
        /// if one changes, change both.
        private async Task<List<PresentPerson>> PresentPeopleOnLineAsync(
            int lineId, List<DateTime> days, Dictionary<string, string> nameByCode)
        {
            var context = await ResolveLineContextAsync(lineId, null, null);
            if (context == null) return new List<PresentPerson>();

            var from = days[0];
            var to = days[^1];

            var loansByDate = await FetchLoansForRangeAsync(lineId, from, to, context);
            var borrowedCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var dayLoans in loansByDate.Values)
                foreach (var code in dayLoans.BorrowedIn.Keys) borrowedCodes.Add(code);

            var allCodes = new HashSet<string>(
                context.EmployeeSectionMap.Keys, StringComparer.OrdinalIgnoreCase);
            foreach (var d in days)
            {
                var onDay = LayoutOnDay(lineId, d);
                if (onDay != null)
                    foreach (var c in onDay.Value.Map.Keys) allCodes.Add(c);
            }

            var attendanceByDate = await FetchAttendanceRangeAsync(
                from, to, allCodes.Concat(borrowedCodes));
            var ownByDate = await FetchOwnAttendanceRangeAsync(lineId, days);

            // Keyed by code AND whether they were borrowed, for the reason
            // given on PresentPerson.
            var acc = new Dictionary<(string Code, bool Borrowed), int[]>();
            var meta = new Dictionary<(string Code, bool Borrowed), (string Section, bool Estimated)>();

            int[] Slot(string code, bool borrowed)
            {
                var key = (code, borrowed);
                if (!acc.TryGetValue(key, out var v)) acc[key] = v = new int[7];
                return v;
            }

            const int Present = 0, Absent = 1, Unknown = 2, LentOut = 3, OnLine = 4,
                      PresentT = 5, PresentO = 6;

            foreach (var d in days)
            {
                var onDay = LayoutOnDay(lineId, d);
                var mapForDay = onDay?.Map ?? context.EmployeeSectionMap;

                var attendanceForDay = attendanceByDate.TryGetValue(d, out var m)
                    ? m
                    : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                var payrollPosted = PayrollHasPosted(mapForDay, attendanceForDay);
                var canEstimate = !payrollPosted
                    && ownByDate.TryGetValue(DateTime.SpecifyKind(d, DateTimeKind.Utc), out var own)
                    && own.Count > 0;
                if (canEstimate)
                {
                    attendanceForDay = ownByDate[DateTime.SpecifyKind(d, DateTimeKind.Utc)];
                }

                var loans = loansByDate[d];

                foreach (var (code, section) in mapForDay)
                {
                    var slot = Slot(code, false);
                    var isTailorToday = CountsAsTailor(code, section);
                    slot[OnLine]++;
                    meta[(code, false)] = (
                        section ?? string.Empty,
                        meta.TryGetValue((code, false), out var was) && was.Estimated);

                    void CountPresent()
                    {
                        slot[Present]++;
                        if (isTailorToday) slot[PresentT]++; else slot[PresentO]++;
                    }

                    if (loans.LentOut.Contains(code)) { slot[LentOut]++; continue; }

                    if (!attendanceForDay.TryGetValue(code, out var status))
                    {
                        if (canEstimate)
                        {
                            CountPresent();
                            var mm = meta[(code, false)];
                            meta[(code, false)] = (mm.Section, true);
                        }
                        else slot[Unknown]++;
                        continue;
                    }

                    var trimmed = status.Trim();
                    if (trimmed.Equals("P", StringComparison.OrdinalIgnoreCase) ||
                        trimmed.Equals("Present", StringComparison.OrdinalIgnoreCase))
                    {
                        CountPresent();
                    }
                    else if (trimmed.Equals("A", StringComparison.OrdinalIgnoreCase) ||
                             trimmed.Equals("AB", StringComparison.OrdinalIgnoreCase) ||
                             trimmed.Equals("Absent", StringComparison.OrdinalIgnoreCase))
                    {
                        slot[Absent]++;
                    }
                    else slot[Unknown]++;
                }

                foreach (var (code, section) in loans.BorrowedIn)
                {
                    if (!attendanceForDay.TryGetValue(code, out var status)) continue;
                    var trimmed = status.Trim();
                    if (!trimmed.Equals("P", StringComparison.OrdinalIgnoreCase) &&
                        !trimmed.Equals("Present", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    // The operation they covered HERE, not their home
                    // section - a super team tailor standing in as a checker
                    // did a checker's work today, which is the rule
                    // ClassifyAttendance applies to the same rows.
                    var sec = (section ?? string.Empty).Trim().ToUpper();
                    var slot = Slot(code, true);
                    slot[Present]++;
                    if (sec == "MAIN" || sec == "SUPER TEAM") slot[PresentT]++;
                    else slot[PresentO]++;
                    slot[OnLine]++;
                    meta[(code, true)] = (section ?? string.Empty, false);
                }
            }

            var people = new List<PresentPerson>();
            foreach (var ((code, borrowed), v) in acc)
            {
                var (section, estimated) = meta.TryGetValue((code, borrowed), out var mm)
                    ? mm
                    : (string.Empty, false);

                // One label for a row whose days may have landed in both
                // columns: whichever took more of them, and TAILOR on a tie
                // because that is what the section map says when there are
                // no present days to go on.
                var isTailor = v[Present] > 0
                    ? v[PresentT] >= v[PresentO]
                    : CountsAsTailor(code, section);

                people.Add(new PresentPerson(
                    Code: code,
                    Name: nameByCode.GetValueOrDefault(code, string.Empty),
                    Section: section,
                    Category: isTailor ? "TAILOR" : "OTHERS",
                    IsTailor: isTailor,
                    LineId: lineId,
                    Borrowed: borrowed,
                    PresentDays: v[Present],
                    PresentDaysTailor: v[PresentT],
                    PresentDaysOthers: v[PresentO],
                    AbsentDays: v[Absent],
                    UnknownDays: v[Unknown],
                    LentOutDays: v[LentOut],
                    DaysOnLine: v[OnLine],
                    Estimated: estimated));
            }
            return people;
        }

        /// The same report as [Factory], but one row per DAY rather than
        /// one total over the range.
        ///
        /// This is what a trend is: the factory's OWE on the second, and
        /// on the third, and on the fourth - not its OWE across all three,
        /// which is a single number and says nothing about the shape. It
        /// was being kept by hand in a spreadsheet, a column typed in
        /// every evening off the screen this now reads from.
        ///
        /// ── why this is not twenty-six calls to Factory ──────────────
        ///
        /// It costs almost exactly what ONE Factory call over the same
        /// range costs. Every round trip in here already fetches a RANGE
        /// and comes back keyed by date - attendance, loans, own
        /// attendance, the production report - and AggregateLineOverDays
        /// then walks those days and adds them up. The only change is to
        /// stop adding: keep each day's figures apart instead of summing
        /// them, and the series falls out of the data already in hand.
        ///
        /// A month through the Factory endpoint instead would be
        /// twenty-six times those round trips to answer twenty-six
        /// questions out of one body of data.
        ///
        /// ── why it returns lines and not percentages ─────────────────
        ///
        /// A day comes back as its lines, in the shape the OWE report
        /// already parses, and the teams and the factory row are totalled
        /// on the client by the same code that totals them on that sheet.
        /// The arithmetic has exclusions in it - a line whose CC has no
        /// SAM, a line with nobody recorded present - and a second
        /// implementation of those is how a team comes to read 68% on one
        /// page and 71% on another.
        [HttpGet("daily-series")]
        public async Task<IActionResult> DailySeries(
            DateTime? fromDate = null, DateTime? toDate = null)
        {
            try
            {
                var from = (fromDate ?? DateTime.Now).Date;
                var to = (toDate ?? DateTime.Now).Date;
                if (to < from) (from, to) = (to, from);

                // Keyed on the period AFTER it has been worked out, so two
                // ways of naming the same month are one question.
                var key = $"daily-series:{from:yyyy-MM-dd}:{to:yyyy-MM-dd}";
                if (_answers.TryGetValue(key, out object? ready) && ready != null)
                {
                    return Ok(ready);
                }

                var days = new List<DateTime>();
                for (var d = from; d <= to; d = d.AddDays(1)) days.Add(d);

                var active = await _layouts.GetActiveLayoutTransactionsAsync();
                var lineIds = active
                    .Where(x => !string.IsNullOrWhiteSpace(x.EmployeeCode))
                    .Select(x => x.LineId)
                    .Distinct()
                    .OrderBy(x => x)
                    .ToList();

                var outputByLine = await FetchOutputAndRejForLinesAsync(lineIds, from, to);

                // Both roster ranges loaded before anything runs in
                // parallel, and the payroll split set, for the reasons
                // spelled out in Factory above - the per-request cache is
                // a plain dictionary and this is the last moment there is
                // one thread to write it from.
                await LoadRosterAsync(from, to);
                await LoadRosterAsync(DateTime.UtcNow.Date, DateTime.UtcNow.Date);
                _payrollTailors = await PayrollTailorCodesAsync(from, to);

                // ── and then every day on its own ────────────────────
                //
                // A day read inside a range does not always classify as
                // that day read by itself. Asked for the 1st to the 16th,
                // the 14th comes back 375 present; asked for the 14th
                // alone, 470. Twelve of the thirteen worked days agree
                // either way, so this is not a range being clipped.
                //
                // The 14th was a Saturday the vendor had not finished
                // filing. Asked for that date alone it returns nothing,
                // and with no payroll for a day this controller falls
                // back to the floor's own attendance and counts what is
                // there - 470. Asked as part of a range it returns a
                // PARTIAL row for that day, which reads as payroll having
                // posted, and the incomplete figure is used instead.
                //
                // 470 is the right answer, and the factory's own
                // spreadsheet is what settles it: it carries 40% for the
                // 14th against 90,120 earned minutes, and 90,120 over
                // 40% is 469 people. The range reading would print 50%.
                //
                // So every day is warmed here, by itself, before anything
                // reads it. Four at a time, because sixteen vendor calls
                // one after another is most of a minute, and into a cache
                // that is concurrent for exactly this.
                using (var rosterGate = new SemaphoreSlim(4))
                {
                    await Task.WhenAll(days.Select(async day =>
                    {
                        await rosterGate.WaitAsync();
                        try
                        {
                            await LoadRosterAsync(day, day);
                        }
                        finally
                        {
                            rosterGate.Release();
                        }
                    }));
                }

                // The layout as it stood on each day, so a day in the
                // trend is read with the people and the CC the line had
                // THEN. Same reason as the range path - and the trend is
                // where a style change shows up most plainly, as a step
                // in a line that nothing on the floor stepped.
                await BuildLayoutHistoryAsync(days, active.ToList());

                // Four at a time. Supabase's session pooler allows fifteen
                // clients for the whole project and refuses the sixteenth.
                using var gate = new SemaphoreSlim(4);
                var built = await Task.WhenAll(lineIds.Select(async lineId =>
                {
                    await gate.WaitAsync();
                    try
                    {
                        var context = await ResolveLineContextAsync(lineId, null, null);
                        if (context == null) return null;

                        var outputByDate = outputByLine.TryGetValue(lineId, out var o)
                            ? o
                            : new Dictionary<DateTime, (double output, double rej)>();

                        var perDay = await AggregateLinePerDayAsync(
                            lineId, context, days, outputByDate);

                        return new LineDaily(lineId, context, perDay);
                    }
                    finally
                    {
                        gate.Release();
                    }
                }));

                var withLines = built.Where(b => b != null).Select(b => b!).ToList();

                var series = new List<object>(days.Count);
                foreach (var day in days)
                {
                    var lines = withLines
                        .Where(b => b.PerDay.ContainsKey(day))
                        .Select(b => new FactoryLine(
                            LineId: b.LineId,
                            LineName: $"LINE NO {b.LineId}",
                            // What the line was running THAT day, not
                            // what it is running now. A month's sheet was
                            // labelling every row with this morning's
                            // style, so last month read as though the
                            // floor had never changed over.
                            CcNo: b.PerDay[day].CcNo ?? b.Context.CcNo,
                            Sam: b.PerDay[day].Sam ?? b.Context.Sam,
                            TotalPositions: b.Context.LayoutItems.Count,
                            TailorsOnRoll: b.Context.TailorsOnRoll,
                            OthersOnRoll: b.Context.OthersOnRoll,
                            Totals: b.PerDay[day].Totals,
                            LeftOnLayout: b.Context.LeftOnLayout.Count))
                        .OrderBy(l => l.LineId)
                        .ToList();

                    series.Add(new
                    {
                        date = day,
                        lines = lines.Select(Project),
                        overall = BuildOverall(lines),
                    });
                }

                var answer = new
                {
                    fromDate = from,
                    toDate = to,
                    dayCount = days.Count,
                    lineCount = withLines.Count,
                    days = series,
                };

                _answers.Set(key, answer, AnswerTtl);
                return Ok(answer);
            }
            catch (Exception ex)
            {
                return BadRequest(new { Success = false, Message = ex.Message });
            }
        }

        private sealed record LineDaily(
            int LineId,
            LineContext Context,
            Dictionary<DateTime, LineRun> PerDay);

        /// [AggregateLineOverDaysAsync] without the adding up.
        ///
        /// Same reads, same classification, same order - the one
        /// difference is that each day's figures are kept as that day's
        /// instead of being folded into a running total. Written beside
        /// the original rather than sharing a body with it, because the
        /// original is on the path of every OWE report the factory opens
        /// and is not worth disturbing for this; if the classification
        /// rules change, change both.
        private async Task<Dictionary<DateTime, LineRun>> AggregateLinePerDayAsync(
            int lineId,
            LineContext context,
            List<DateTime> days,
            Dictionary<DateTime, (double output, double rej)> outputByDate)
        {
            var from = days[0];
            var to = days[^1];

            var loansByDate = await FetchLoansForRangeAsync(lineId, from, to, context);
            var borrowedCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var dayLoans in loansByDate.Values)
                foreach (var code in dayLoans.BorrowedIn.Keys) borrowedCodes.Add(code);

            // Each day's attendance read AS THAT DAY, not as a slice of
            // the range - see the note at the call site, where the
            // per-day rosters were warmed. Served from that cache here,
            // so this is a dictionary lookup and not a vendor call.
            // Everybody who was on this line on any day of the range -
            // the trend is read day by day and each day has its own
            // roster, so payroll has to be asked about all of them.
            var allCodes = new HashSet<string>(
                context.EmployeeSectionMap.Keys, StringComparer.OrdinalIgnoreCase);
            foreach (var d in days)
            {
                var onDay = LayoutOnDay(lineId, d);
                if (onDay != null)
                    foreach (var c in onDay.Value.Map.Keys) allCodes.Add(c);
            }

            var codes = allCodes.Concat(borrowedCodes).ToList();
            var attendanceByDate = new Dictionary<DateTime, Dictionary<string, string>>();
            foreach (var d in days)
            {
                attendanceByDate[d] = (await FetchAttendanceRangeAsync(d, d, codes))[d];
            }

            var ownByDate = await FetchOwnAttendanceRangeAsync(lineId, days);

            var perDay = new Dictionary<DateTime, LineRun>(days.Count);

            foreach (var d in days)
            {
                var attendanceForDay = attendanceByDate.TryGetValue(d, out var m)
                    ? m
                    : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                // The line as it stood that day, same as the range path.
                var onDay = LayoutOnDay(lineId, d);
                var mapForDay = onDay?.Map ?? context.EmployeeSectionMap;
                var samForDay = onDay != null ? onDay.Value.Sam : context.Sam;

                var payrollPosted = PayrollHasPosted(mapForDay, attendanceForDay);
                var canEstimate = !payrollPosted
                    && ownByDate.TryGetValue(DateTime.SpecifyKind(d, DateTimeKind.Utc), out var own)
                    && own.Count > 0;
                if (canEstimate)
                {
                    attendanceForDay = ownByDate[DateTime.SpecifyKind(d, DateTimeKind.Utc)];
                }

                var split =
                    ClassifyAttendance(mapForDay, attendanceForDay, loansByDate[d],
                        treatMissingAsPresent: canEstimate);
                    var (tailorsPresent, othersPresent, absent, unknown, lentOut, borrowedIn) =
                        (split.TailorsPresent, split.OthersPresent, split.Absent,
                         split.Unknown, split.LentOut, split.BorrowedIn);

                var (o, r) = outputByDate.TryGetValue(d, out var v) ? v : (0, 0);

                perDay[d] = new LineRun(
                    new LineTotals(
                        tailorsPresent, othersPresent, tailorsPresent + othersPresent,
                        absent, unknown, lentOut, borrowedIn, o, r, canEstimate,
                        // One day, so one or none - and the trend page's own
                        // threshold for a day worked is attendance, same as
                        // the count this feeds.
                        tailorsPresent + othersPresent > 0 ? 1 : 0,
                        samForDay == null ? null : Math.Round(o * samForDay.Value, 2),
                        split.PackerPresent, split.CheckerPresent,
                        split.HelperPresent, split.LeaderPresent,
                        split.NoTradePresent),
                    // The CC and the SAM this day's figures were worked
                    // out from, carried out with them. They were being
                    // left behind, and the sheet then labelled every day
                    // of a month with the style the line happens to be
                    // running this morning.
                    onDay?.CcNo,
                    samForDay);
            }

            return perDay;
        }

        /// One line over one day or one period: the figures, and what
        /// the line was running while it made them.
        ///
        /// The second half used to be left behind, and the sheet then
        /// took the CC and the SAM off today's allocation instead - so
        /// last month's report labelled every line with the style it
        /// happens to be running this morning.
        private sealed record LineRun(LineTotals Totals, string? CcNo, double? Sam);

        private const double WorkingMinutesPerDay = 480;

        private sealed record LineTotals(
            int TailorsPresent, int OthersPresent, int TotalPresent,
            int Absent, int Unknown, int LentOut, int BorrowedIn,
            double Output, double Rej, bool AnyEstimated,
            /// Days in the range on which anybody stood on this line.
            ///
            /// The headcounts beside it are PERSON-days summed across
            /// the range - fifty-one people for twelve days is six
            /// hundred and twelve - so nothing else in this record says
            /// how long the line actually ran. Two lines with the same
            /// available minutes can be a big line for a week and a
            /// small one for a month, and the sheet could not tell them
            /// apart.
            ///
            /// Presence and not output: a line that was manned and
            /// produced nothing worked that day, badly. Counting output
            /// instead would quietly drop its zero out of the average
            /// and flatter the line.
            int DaysWorked = 0,

            /// Earned minutes, added up day by day at the SAM of the CC
            /// the line was running on each of them.
            ///
            /// Null where no day could be priced, and null on the paths
            /// that answer for a single day as it stands - there
            /// [FactoryLine.EarnedMinutes] does output x SAM and the two
            /// come to the same figure. It is a range crossing a style
            /// change that they part company on, and Line 14's month was
            /// 1,05,358 minutes one way and 72,335 the other.
            double? EarnedMinutes = null,

            /// What the others column is made of, by the layout's own
            /// section. A breakdown of [OthersPresent] and not an addition
            /// to it - see [AttendanceSplit], which is where these are
            /// counted and where the reason they need not add up is set
            /// out.
            int PackerPresent = 0, int CheckerPresent = 0,
            int HelperPresent = 0, int LeaderPresent = 0,

            /// Allocated to the line, present, and working it in no trade
            /// this sheet counts - see the Trade function in
            /// ClassifyAttendance. NOT in [TotalPresent]: the report shows
            /// them with the people off the lines, so counting them here
            /// as well would put them in the unit twice.
            int NoTradePresent = 0);

        private sealed record FactoryLine(
            int LineId, string LineName, string CcNo, double? Sam, int TotalPositions,
            int TailorsOnRoll, int OthersOnRoll, LineTotals Totals,
            /// Still on this line's layout, but no longer employed.
            int LeftOnLayout = 0)
        {
            /// The day-by-day sum where one was worked out, which is the
            /// only honest answer over a range that crosses a style
            /// change. Otherwise output at this line's current SAM, which
            /// is the same thing for a single day.
            public double? EarnedMinutes =>
                Totals.EarnedMinutes
                ?? (Sam == null ? null : Math.Round(Totals.Output * Sam.Value, 2));
        }

        /// The sewing teams, as the Strength Summary lays them out: four
        /// line pairs each, every ninth line skipped because it does not
        /// exist on the floor.
        ///
        /// Kept here as line ranges rather than pairs - the report groups
        /// by team and does not care which pair a line sits in.
        private static readonly (string Team, int First, int Last)[] TeamRanges =
        {
            ("TEAM-1", 1, 8),
            ("TEAM-2", 10, 17),
            ("TEAM-3", 19, 26),
            ("TEAM-4", 28, 35),
            ("TEAM-5", 37, 44),
        };

        private static string TeamOf(int lineId)
        {
            foreach (var (team, first, last) in TeamRanges)
            {
                if (lineId >= first && lineId <= last) return team;
            }
            // A line outside every team still gets a row - it is running,
            // and dropping it would make the totals disagree with the floor.
            return "OTHER";
        }

        /// Right first time: the share of pieces that passed.
        ///
        /// Null when nothing was made - a line that produced nothing is not
        /// a line with bad quality, and 0% would say it was. Rejects with
        /// no output would be 0% by the same formula, which is the one case
        /// where that reading is right.
        private static double? RftPercent(double output, double rej)
        {
            var made = output + rej;
            if (made <= 0) return null;
            return Math.Round(output / made * 100, 2);
        }

        private static double? Percent(double? earned, int presentDays)
        {
            if (earned == null) return null;
            var available = presentDays * WorkingMinutesPerDay;
            if (available <= 0) return null;
            return Math.Round(earned.Value / available * 100, 2);
        }

        private static object Project(FactoryLine line) => new
        {
            lineId = (int?)line.LineId,
            lineName = line.LineName,
            team = TeamOf(line.LineId),
            ccNo = line.CcNo,
            sam = line.Sam,
            totalPositions = line.TotalPositions,

            // People still standing on this layout who have left the
            // company. Out of every figure below - they are not employed -
            // and reported so the line gets cleaned up rather than quietly
            // carrying them as unknown attendance forever.
            leftOnLayout = line.LeftOnLayout,

            // A current-state snapshot, not summed over the period: there
            // is no historical allocation timeline to read a past day's
            // roll from, and adding today's roll up over thirty days would
            // produce a number nobody could use.
            tailorsOnRoll = line.TailorsOnRoll,
            othersOnRoll = line.OthersOnRoll,
            totalOnRoll = line.TailorsOnRoll + line.OthersOnRoll,

            // Summed over the period, so a month is person-days rather than
            // people. That is what the minutes below are derived from, and
            // what the Line Summary's own weekly and monthly columns
            // already show.
            tailorsPresent = line.Totals.TailorsPresent,
            othersPresent = line.Totals.OthersPresent,
            totalPresent = line.Totals.TotalPresent,

            // What the others figure above is made of. A breakdown of it,
            // not an addition to it, which is why totalPresent stays
            // tailors plus others - see AttendanceSplit.
            packerPresent = line.Totals.PackerPresent,
            checkerPresent = line.Totals.CheckerPresent,
            helperPresent = line.Totals.HelperPresent,
            leaderPresent = line.Totals.LeaderPresent,

            // On this line's layout, present, and working it in no trade
            // the sheet counts - so NOT in totalPresent above, and shown
            // with the people off the lines instead.
            noTradePresent = line.Totals.NoTradePresent,

            absent = line.Totals.Absent,
            unknownAttendance = line.Totals.Unknown,
            lentOut = line.Totals.LentOut,
            borrowedIn = line.Totals.BorrowedIn,
            attendanceEstimated = line.Totals.AnyEstimated,
            daysWorked = line.Totals.DaysWorked,

            output = line.Totals.Output,
            rej = line.Totals.Rej,

            workingMinutes = line.Totals.TotalPresent * WorkingMinutesPerDay,
            availableMinutesOwe = line.Totals.TotalPresent * WorkingMinutesPerDay,
            availableMinutesEff = line.Totals.TailorsPresent * WorkingMinutesPerDay,
            earnedMinutes = line.EarnedMinutes,
            owePercent = Percent(line.EarnedMinutes, line.Totals.TotalPresent),
            effPercent = Percent(line.EarnedMinutes, line.Totals.TailorsPresent),
            rftPercent = RftPercent(line.Totals.Output, line.Totals.Rej),
        };

        /// The factory column.
        ///
        /// Earned minutes are worked out PER LINE and then added, because
        /// every line has its own SAM: multiplying the factory's total
        /// output by some average SAM would credit a slow line's pieces at
        /// a fast line's rate. The percentages come from the summed
        /// minutes, never from averaging the lines' own - a line of five
        /// and a line of fifty would otherwise count the same.
        ///
        /// Two kinds of line are left out of the percentages entirely.
        ///
        /// One whose CC has no SAM has no earned minutes, and counting its
        /// people in the denominator while it adds nothing to the numerator
        /// would drag the factory down for a reason that has nothing to do
        /// with the floor.
        ///
        /// One with nobody recorded present is the same error the other way
        /// round, and it is the worse of the two. Its output still earns
        /// minutes, but it contributes no available minutes to divide them
        /// by - so it lands wholly in the numerator. On a day payroll has
        /// not posted, three such lines carried 33,000 earned minutes into
        /// a factory figure of 97% that should have read 64%.
        ///
        /// Both counts go out so the screen can say the figure covers part
        /// of the floor rather than quietly reporting a wrong one.
        ///
        /// Those exclusions apply to the PERCENTAGES only. The earned and
        /// output totals are the whole floor's, because they sit at the
        /// foot of columns the sheet has already printed line by line - a
        /// total that quietly drops rows above it is not a total, and the
        /// first person to add the column by hand finds it out.
        private static object BuildOverall(List<FactoryLine> lines)
        {
            var tailorsOnRoll = lines.Sum(l => l.TailorsOnRoll);
            var othersOnRoll = lines.Sum(l => l.OthersOnRoll);
            var tailorsPresent = lines.Sum(l => l.Totals.TailorsPresent);
            var othersPresent = lines.Sum(l => l.Totals.OthersPresent);

            var linesWithoutSam = lines.Count(l => l.EarnedMinutes == null);
            var linesWithoutAttendance = lines.Count(
                l => l.EarnedMinutes != null && l.Totals.TotalPresent == 0);

            // The lines the percentages are worked out from.
            var withSam = lines
                .Where(l => l.EarnedMinutes != null && l.Totals.TotalPresent > 0)
                .ToList();
            var earnedForPercent = withSam.Sum(l => l.EarnedMinutes!.Value);

            // The figure the sheet prints under its EARNED MINUTES column,
            // which is every line that earned any - including the ones left
            // out of the percentages above. They are different questions.
            // "How many minutes did the factory earn" is answered by the
            // whole floor; "what is the factory's OWE" cannot be, because
            // a line with no attendance brings minutes to the numerator and
            // nothing to the denominator.
            var earnedTotal = lines
                .Where(l => l.EarnedMinutes != null)
                .Sum(l => l.EarnedMinutes!.Value);

            return new
            {
                lineId = (int?)null,
                lineName = "FACTORY OVERALL",
                team = "",
                ccNo = string.Empty,
                sam = (double?)null,
                totalPositions = lines.Sum(l => l.TotalPositions),

                tailorsOnRoll,
                othersOnRoll,
                totalOnRoll = tailorsOnRoll + othersOnRoll,

                tailorsPresent,
                othersPresent,
                totalPresent = tailorsPresent + othersPresent,

                // The others figure above, broken out. Summed off the lines
                // and not recounted, so the factory's packers are its lines'
                // packers and the two can never disagree.
                packerPresent = lines.Sum(l => l.Totals.PackerPresent),
                checkerPresent = lines.Sum(l => l.Totals.CheckerPresent),
                helperPresent = lines.Sum(l => l.Totals.HelperPresent),
                leaderPresent = lines.Sum(l => l.Totals.LeaderPresent),
                noTradePresent = lines.Sum(l => l.Totals.NoTradePresent),

                absent = lines.Sum(l => l.Totals.Absent),
                unknownAttendance = lines.Sum(l => l.Totals.Unknown),
                lentOut = lines.Sum(l => l.Totals.LentOut),
                borrowedIn = lines.Sum(l => l.Totals.BorrowedIn),
                attendanceEstimated = lines.Any(l => l.Totals.AnyEstimated),

                // The MOST any line ran, not the sum of them. The
                // factory worked on a day if anybody did; adding
                // fifteen lines' day counts together would say the
                // factory ran for two hundred days in November.
                daysWorked = lines.Count == 0
                    ? 0
                    : lines.Max(l => l.Totals.DaysWorked),

                output = lines.Sum(l => l.Totals.Output),
                rej = lines.Sum(l => l.Totals.Rej),

                workingMinutes = (tailorsPresent + othersPresent) * WorkingMinutesPerDay,
                availableMinutesOwe = (tailorsPresent + othersPresent) * WorkingMinutesPerDay,
                availableMinutesEff = tailorsPresent * WorkingMinutesPerDay,

                earnedMinutes = lines.All(l => l.EarnedMinutes == null)
                    ? (double?)null
                    : Math.Round(earnedTotal, 2),
                owePercent = withSam.Count == 0
                    ? null
                    : Percent(earnedForPercent, withSam.Sum(l => l.Totals.TotalPresent)),
                effPercent = withSam.Count == 0
                    ? null
                    : Percent(earnedForPercent, withSam.Sum(l => l.Totals.TailorsPresent)),

                // Pieces across the whole floor, not the lines' own
                // percentages averaged - a line that made forty pieces
                // would otherwise weigh as much as one that made six
                // hundred.
                rftPercent = RftPercent(
                    lines.Sum(l => l.Totals.Output), lines.Sum(l => l.Totals.Rej)),

                // Across the whole floor: layout rows held by people who
                // have left. One number somebody can act on.
                leftOnLayout = lines.Sum(l => l.LeftOnLayout),

                linesWithoutSam,
                linesWithoutAttendance,

                // How many lines the percentages above actually cover. The
                // screen says so, because a figure drawn from six lines out
                // of nine looks exactly like one drawn from all nine.
                linesInPercent = withSam.Count,
                lineCount = lines.Count,
            };
        }

        /// One line's figures across the period, by exactly the rules the
        /// per-day endpoints use: payroll first, this app's own attendance
        /// when payroll has not posted and a supervisor marked something,
        /// and nothing inferred from silence.
        private async Task<LineRun> AggregateLineOverDaysAsync(
            int lineId,
            LineContext context,
            List<DateTime> days,
            Dictionary<DateTime, (double output, double rej)> outputByDate)
        {
            var from = days[0];
            var to = days[^1];

            var loansByDate = await FetchLoansForRangeAsync(lineId, from, to, context);
            var borrowedCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var dayLoans in loansByDate.Values)
                foreach (var code in dayLoans.BorrowedIn.Keys) borrowedCodes.Add(code);

            // Everybody who was on this line on ANY day of the range, not
            // just the ones on it now - payroll has to be asked about all
            // of them or a day's roster comes back unknown.
            var allCodes = new HashSet<string>(
                context.EmployeeSectionMap.Keys, StringComparer.OrdinalIgnoreCase);
            foreach (var d in days)
            {
                var onDay = LayoutOnDay(lineId, d);
                if (onDay != null)
                    foreach (var c in onDay.Value.Map.Keys) allCodes.Add(c);
            }

            var attendanceByDate = await FetchAttendanceRangeAsync(
                from, to, allCodes.Concat(borrowedCodes));
            var ownByDate = await FetchOwnAttendanceRangeAsync(lineId, days);

            int tp = 0, op = 0, ab = 0, un = 0, lo = 0, bi = 0;
            int pk = 0, ck = 0, hp = 0, ll = 0, nt = 0;
            double output = 0, rej = 0, earned = 0;
            var anySam = false;
            var anyEstimated = false;
            var daysWorked = 0;

            // Which CC the line actually ran, and for how many days of
            // this period. The figures were already worked out day by
            // day at each day's own SAM; it was only the label on them
            // that came off today's allocation, so a sheet for last
            // month said every line was running what it is running this
            // morning.
            var ranCc = new Dictionary<string, (int Days, DateTime Last, double? Sam)>();

            foreach (var d in days)
            {
                // The line as it stood THAT day - who was on it and what
                // its minutes were worth. Both move together when the CC
                // changes, and reading either off today's allocation is
                // what made a month of Line 14 read 255%.
                var onDay = LayoutOnDay(lineId, d);
                var mapForDay = onDay?.Map ?? context.EmployeeSectionMap;
                var samForDay = onDay != null ? onDay.Value.Sam : context.Sam;

                var attendanceForDay = attendanceByDate.TryGetValue(d, out var m)
                    ? m
                    : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                var payrollPosted = PayrollHasPosted(mapForDay, attendanceForDay);
                var canEstimate = !payrollPosted
                    && ownByDate.TryGetValue(DateTime.SpecifyKind(d, DateTimeKind.Utc), out var own)
                    && own.Count > 0;
                if (canEstimate)
                {
                    attendanceForDay = ownByDate[DateTime.SpecifyKind(d, DateTimeKind.Utc)];
                    anyEstimated = true;
                }

                var split =
                    ClassifyAttendance(mapForDay, attendanceForDay, loansByDate[d],
                        treatMissingAsPresent: canEstimate);
                    var (tailorsPresent, othersPresent, absent, unknown, lentOut, borrowedIn) =
                        (split.TailorsPresent, split.OthersPresent, split.Absent,
                         split.Unknown, split.LentOut, split.BorrowedIn);

                tp += tailorsPresent;
                op += othersPresent;
                ab += absent;
                un += unknown;
                lo += lentOut;
                bi += borrowedIn;
                pk += split.PackerPresent;
                ck += split.CheckerPresent;
                hp += split.HelperPresent;
                ll += split.LeaderPresent;
                nt += split.NoTradePresent;
                if (tailorsPresent + othersPresent > 0)
                {
                    daysWorked++;

                    // Days the line was actually manned, not days a
                    // layout merely existed: a style left allocated over
                    // a shutdown should not out-vote the one the floor
                    // spent the month sewing.
                    var cc = onDay?.CcNo;
                    if (!string.IsNullOrWhiteSpace(cc))
                    {
                        var seen = ranCc.GetValueOrDefault(cc!);
                        ranCc[cc!] = (seen.Days + 1, d, samForDay ?? seen.Sam);
                    }
                }

                var (o, r) = outputByDate.TryGetValue(d, out var v) ? v : (0, 0);
                output += o;
                rej += r;

                // Priced at the SAM of the CC the line ran THAT day, and
                // added up - not the whole range's output at one rate. A
                // line that changed style mid-month has two rates in it,
                // and the sheet used to charge the lot at whichever one
                // it happens to be running today.
                if (samForDay != null)
                {
                    anySam = true;
                    earned += o * samForDay.Value;
                }
            }

            // The one it ran most of, and on a tie the later one, so a
            // single date is simply that date's CC and a changeover
            // reads as the style the period mostly belonged to.
            var ran = ranCc.Count == 0
                ? ((string?)null, (double?)null)
                : ranCc
                    .OrderByDescending(x => x.Value.Days)
                    .ThenByDescending(x => x.Value.Last)
                    .Select(x => ((string?)x.Key, x.Value.Sam))
                    .First();

            return new LineRun(
                new LineTotals(
                    tp, op, tp + op, ab, un, lo, bi, output, rej, anyEstimated,
                    daysWorked, anySam ? Math.Round(earned, 2) : null,
                    pk, ck, hp, ll, nt),
                ran.Item1,
                ran.Item2);
        }

        /// The production report for every line at once.
        ///
        /// The vendor is asked with Line_No = 0, which is what the per-line
        /// version already does - it returns every line, and each row
        /// carries one column per line. Reading them all out of one
        /// response is the difference between one vendor call and one per
        /// line.
        private async Task<Dictionary<int, Dictionary<DateTime, (double output, double rej)>>>
            FetchOutputAndRejForLinesAsync(List<int> lineIds, DateTime fromDate, DateTime toDate)
        {
            var byLine = new Dictionary<int, Dictionary<DateTime, (double output, double rej)>>();
            foreach (var lineId in lineIds)
            {
                var byDate = new Dictionary<DateTime, (double output, double rej)>();
                for (var d = fromDate; d <= toDate; d = d.AddDays(1)) byDate[d] = (0, 0);
                byLine[lineId] = byDate;
            }
            if (lineIds.Count == 0) return byLine;

            var report = await _companyApiClient.FetchSewingProductionReportAsync(new SewingProdReptRequest
            {
                FDate = CompanyApiClient.FormatDate(fromDate).ToLowerInvariant(),
                TDate = CompanyApiClient.FormatDate(toDate).ToLowerInvariant(),
                Line_No = 0,
                CC_No = "-",
                Unit_Code = SewingProdReptUnitCode
            });

            foreach (var row in report)
            {
                if (!DateTime.TryParse(row.EffectFrom, out var effectDate)) continue;
                var dateOnly = effectDate.Date;
                if (dateOnly < fromDate || dateOnly > toDate) continue;

                var isOk = string.Equals(row.Type, "OK", StringComparison.OrdinalIgnoreCase);
                var isRej = string.Equals(row.Type, "REJ", StringComparison.OrdinalIgnoreCase);
                if (!isOk && !isRej) continue;

                foreach (var lineId in lineIds)
                {
                    var byDate = byLine[lineId];
                    if (!byDate.ContainsKey(dateOnly)) continue;

                    var value = (double)row.GetOperation(lineId.ToString());
                    var (output, rej) = byDate[dateOnly];
                    byDate[dateOnly] = isOk ? (value, rej) : (output, value);
                }
            }

            return byLine;
        }

        private static int NormalizeLayoutNo(int layoutNo) => layoutNo <= 0 ? 1 : layoutNo;
    }
}
