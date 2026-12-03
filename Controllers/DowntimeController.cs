using FactoryManagementSystem.Entities;
using FactoryManagementSystem.Services.Downtime;
using FactoryManagementSystem.Services.Feeding;
using FactoryManagementSystem.Services.Machine;
using Microsoft.AspNetCore.Mvc;

namespace FactoryManagementSystem.Controllers
{
    /// Why a line stopped, line by line, in somebody's own words.
    ///
    /// The feeding requests already measure one kind of lost time, and
    /// measure it exactly because a clock does it. This records the
    /// other kind - the stoppages nobody is timing, where the only
    /// record that will ever exist is a sentence typed the same day.
    [ApiController]
    [Route("api/[controller]")]
    public class DowntimeController : ControllerBase
    {
        private readonly DowntimeEntryRepository _entries;
        private readonly FeedingRequestRepository _feeding;
        private readonly MachineRequestRepository _machines;

        public DowntimeController(
            DowntimeEntryRepository entries,
            FeedingRequestRepository feeding,
            MachineRequestRepository machines)
        {
            _entries = entries;
            _feeding = feeding;
            _machines = machines;
        }

        private static object Public(DowntimeEntry e) => new
        {
            e.Id,
            e.CreatedAt,
            // The factory day, as the server filtered on it. A report
            // that groups by day must group on this and not on a
            // timestamp re-read in the browser's own zone.
            EntryDay = e.EntryDay.ToString("yyyy-MM-dd"),
            e.LineId,
            e.LineName,
            e.Domain,
            e.Department,
            e.Reason,
            e.FromAt,
            e.ToAt,
            e.ApprovedAt,
            e.ApprovedByCode,
            e.ApprovedByName,
            e.IsApproved,
            // The GM having read it and refused it, with the reason.
            // A third state, because a missing approval used to mean
            // both "nobody has looked" and "looked at and refused".
            e.RejectedAt,
            e.RejectedByCode,
            e.RejectedByName,
            e.RejectedNote,
            e.IsRejected,
            e.IsDecided,
            // Worked out here rather than on each screen, so the form,
            // the list and any report that adds them up cannot round
            // the same stoppage three ways.
            e.Minutes,
            // What it cost in garments, as somebody standing there put
            // it. Null when nobody has said, which is not zero.
            e.PiecesLost,
            e.EnteredByCode,
            e.EnteredByName,
        };

        /// The signed-in employee code, or null when no login is in
        /// force - with Auth__Required=false every request arrives as
        /// the synthetic "open-access" Admin, which is not a person.
        private string? CallerCode()
        {
            var name = User.Identity?.Name?.Trim();
            if (string.IsNullOrEmpty(name)) return null;
            return string.Equals(name, "open-access", StringComparison.OrdinalIgnoreCase)
                ? null
                : name;
        }

        // GET: api/Downtime/options
        //
        // The two lists the form's dropdowns are built from, sent rather
        // than written into the app. They are still being settled - the
        // department list had a gap in it the day it was written down -
        // and a list the screen keeps its own copy of is a list that
        // goes stale the first time somebody adds a word to it.
        //
        // The department list is the written-down one plus every
        // department anybody has since typed into the box behind
        // "Others". A word typed once is offered from then on, so the
        // second person to stop for Embroidery picks it rather than
        // spelling it their own way - and "Others" stays last, where a
        // catch-all has to be to stop being the first thing read.
        [HttpGet("options")]
        public async Task<IActionResult> Options()
        {
            var known = DowntimeEntry.Departments;
            var departments = known.ToList();
            try
            {
                var used = await _entries.GetDepartmentsUsedAsync();
                var extra = used
                    .Where(d => DowntimeEntry.Canonical(known, d) == null)
                    .OrderBy(d => d, StringComparer.OrdinalIgnoreCase);
                // Before the catch-all, which is the last word in the
                // written-down list.
                departments.InsertRange(departments.Count - 1, extra);
            }
            catch
            {
                // The written-down list is the list. A form that cannot
                // offer last week's typed department still works; one
                // that will not open because of it does not.
            }

            return Ok(new
            {
                Domains = DowntimeEntry.Domains,
                Departments = departments,
            });
        }

        // GET: api/Downtime/by-line?from=2026-10-01&to=2026-10-31
        //
        // What a line lost over a period, from all three places it can
        // be lost, added up.
        //
        // Three different kinds of thing, deliberately summed into one
        // figure because that is what the OWE sheet's column is: time
        // the line was not sewing.
        //
        //   feeding   a request that ran past the four working hours it
        //             was allowed. A clock, which nobody can argue with.
        //   machine   a request for a mechanic, from the minute the line
        //             called to the minute the machine ran again. Also a
        //             clock, and with two people's agreement on it - one
        //             called, one came - which is why it needs no
        //             approval.
        //   recorded  somebody writing down when a line stopped and when
        //             it started. An account, not a measurement, which
        //             is why only the signed ones are in the total.
        //
        // The parts come down beside the total as well as inside it. A
        // line showing four hours lost is a different conversation
        // depending on whether it was waiting for cloth, waiting for a
        // mechanic, or standing for a reason somebody typed - and a
        // sheet that can only say "four hours" sends somebody to ask
        // the question again.
        //
        // Only approved stoppages are counted. The rest come down
        // beside the total, split by what is actually true of them:
        // PendingMinutes is nobody has decided yet, RejectedMinutes is
        // the GM read it and would not have it. Neither is in the
        // column, but the sheet can say which is which rather than
        // quietly reading as though the line never stood.
        //
        // The arithmetic is here and not on the screen so the sheet,
        // its exported file and anything built on this later cannot add
        // the same two numbers up differently.
        [HttpGet("by-line")]
        public async Task<IActionResult> ByLine(
            [FromQuery] DateTime? from = null, [FromQuery] DateTime? to = null)
        {
            try
            {
                var start = (from ?? DateTime.Now).Date;
                var end = (to ?? start).Date;
                if (end < start) (start, end) = (end, start);

                var requests = await _feeding.GetForRangeAsync(start, end);
                var stoppages = await _entries.GetForRangeAsync(start, end);
                var machines = await _machines.GetForRangeAsync(start, end);

                var feedingByLine = requests
                    .Where(r => r.LineId > 0)
                    .GroupBy(r => r.LineId)
                    .ToDictionary(
                        g => g.Key,
                        g => (int)Math.Round(g.Sum(r => r.Downtime.TotalMinutes)));

                // A mechanic called for, from the minute the line rang
                // to the minute the machine ran again.
                //
                // In the total without anybody approving it, unlike a
                // typed stoppage. It is a clock rather than an account,
                // and two people have already agreed on it - the line
                // raised it and the mechanic came - which is a stronger
                // record than one person's sentence that the GM then
                // has to accept.
                //
                // Cancelled requests are left out: raised and then not
                // needed is not a machine that stopped.
                var machineByLine = machines
                    .Where(m => m.LineId > 0
                             && m.Stage != MachineRequest.StageCancelled)
                    .GroupBy(m => m.LineId)
                    .ToDictionary(
                        g => g.Key,
                        g => (int)Math.Round(g.Sum(m => m.Downtime.TotalMinutes)));

                // Everything written down that has not been refused.
                //
                // It used to be approved stoppages only, on the grounds
                // that a stoppage is somebody's account and the sheet
                // is read as settled. What that actually produced was a
                // sheet showing no down time on a day three lines
                // stood: the entry was written within the hour and the
                // GM signed it the next morning, so the report was
                // wrong for exactly as long as anybody was looking at
                // it. A figure that arrives a day late is not a more
                // careful figure, it is a missing one.
                //
                // Refused is still out. That is a decision somebody
                // made, not a decision nobody has got to yet, and the
                // two are not the same silence.
                //
                // What is counted but unsigned is sent on separately as
                // pendingByLine, so the sheet can mark it rather than
                // print it as settled.
                //
                // The feeding half was never filtered: it comes off a
                // clock, and a clock is not somebody's account of
                // anything.
                var recordedByLine = stoppages
                    .Where(e => e.LineId > 0 && e.Minutes != null && !e.IsRejected)
                    .GroupBy(e => e.LineId)
                    .ToDictionary(g => g.Key, g => g.Sum(e => e.Minutes!.Value));

                // How much of the counted figure nobody has signed yet.
                //
                // It is inside recordedByLine above, not beside it, so
                // this is a part of the total rather than an addition
                // to it - the sheet marks the figure with a star and
                // says how many of its minutes are unsigned. Adding the
                // two would count every new stoppage twice.
                //
                // Waiting means undecided. A refused stoppage is not
                // waiting for anything: counting it here would keep a
                // settled figure in a queue and the star beside the
                // down time column would never go out.
                var pendingByLine = stoppages
                    .Where(e => e.LineId > 0 && e.Minutes != null && !e.IsDecided)
                    .GroupBy(e => e.LineId)
                    .ToDictionary(g => g.Key, g => g.Sum(e => e.Minutes!.Value));

                // Read and refused. Neither counted nor outstanding,
                // but sent rather than dropped: a figure that vanishes
                // between two reports is one somebody goes looking for.
                var rejectedByLine = stoppages
                    .Where(e => e.LineId > 0 && e.Minutes != null && e.IsRejected)
                    .GroupBy(e => e.LineId)
                    .ToDictionary(g => g.Key, g => g.Sum(e => e.Minutes!.Value));

                // Every line that appears anywhere, so a line with only
                // recorded stoppages and no late feeding is not missed -
                // and nor is one whose whole day is still waiting to be
                // signed, which would otherwise have nothing to carry
                // its pending figure.

                // What the floor wrote, line by line, for the REMARKS
                // column of the OWE sheet.
                //
                // The minutes above answer how long; this answers what
                // happened, and a sheet that can only say "eighty
                // minutes" sends somebody to ask the question again.
                // It is the sentence a supervisor typed on the Down
                // Time Entry screen, carried through unchanged.
                //
                // Every stoppage of the day, longest first, so a
                // narrow column that can only show one line shows the
                // one worth showing. Pending and rejected ones are
                // here as well as approved: the minutes column leaves
                // them out because it is an account that has been
                // settled, but "what happened" is worth reading before
                // anybody has signed it, and leaving them out would
                // make the sheet say nothing happened on a day the
                // line plainly stood.
                var remarksByLine = stoppages
                    .Where(e => e.LineId > 0
                             && !string.IsNullOrWhiteSpace(e.Reason))
                    .GroupBy(e => e.LineId)
                    .ToDictionary(
                        g => g.Key,
                        g => g.OrderByDescending(e => e.Minutes ?? 0)
                              .ThenBy(e => e.FromAt)
                              .Select(e => new LineRemark(
                                  e.Domain,
                                  e.Department,
                                  e.Reason.Trim(),
                                  e.Minutes,
                                  // So the sheet can mark the ones
                                  // nobody has signed off rather than
                                  // printing them as settled fact.
                                  e.IsApproved,
                                  e.IsRejected))
                              .ToList());

                var lineIds = feedingByLine.Keys
                    .Concat(machineByLine.Keys)
                    .Concat(recordedByLine.Keys)
                    .Concat(pendingByLine.Keys)
                    .Concat(rejectedByLine.Keys)
                    // And one whose only record is a sentence with no
                    // minutes on it yet. It stood, somebody said why,
                    // and leaving it out would drop the saying as well.
                    .Concat(remarksByLine.Keys)
                    .Distinct()
                    .OrderBy(id => id)
                    .ToList();
                var names = new Dictionary<int, string>();
                foreach (var r in requests.Where(r => r.LineId > 0))
                    names[r.LineId] = r.LineName;
                // Entries written later win, so a renamed line reads as
                // it is called now.
                foreach (var e in stoppages.Where(e => e.LineId > 0 && e.LineName.Length > 0))
                    names[e.LineId] = e.LineName;
                foreach (var m in machines.Where(m => m.LineId > 0 && m.LineName.Length > 0))
                    names[m.LineId] = m.LineName;

                var lines = lineIds.Select(id =>
                {
                    var fed = feedingByLine.GetValueOrDefault(id);
                    var mac = machineByLine.GetValueOrDefault(id);
                    var rec = recordedByLine.GetValueOrDefault(id);
                    return new
                    {
                        LineId = id,
                        LineName = names.GetValueOrDefault(id, string.Empty),
                        FeedingMinutes = fed,
                        MachineMinutes = mac,
                        RecordedMinutes = rec,
                        PendingMinutes = pendingByLine.GetValueOrDefault(id),
                        RejectedMinutes = rejectedByLine.GetValueOrDefault(id),
                        DowntimeMinutes = fed + mac + rec,
                        Remarks = remarksByLine.GetValueOrDefault(id)
                                  ?? new List<LineRemark>(),
                    };
                }).ToList();

                return Ok(new
                {
                    From = start,
                    To = end,
                    Lines = lines,
                    TotalFeedingMinutes = lines.Sum(x => x.FeedingMinutes),
                    TotalMachineMinutes = lines.Sum(x => x.MachineMinutes),
                    TotalRecordedMinutes = lines.Sum(x => x.RecordedMinutes),
                    TotalPendingMinutes = lines.Sum(x => x.PendingMinutes),
                    TotalRejectedMinutes = lines.Sum(x => x.RejectedMinutes),
                    TotalDowntimeMinutes = lines.Sum(x => x.DowntimeMinutes),
                });
            }
            catch (Exception ex)
            {
                return BadRequest(new { Success = false, Message = ex.Message });
            }
        }

        // GET: api/Downtime?date=2026-10-21
        // GET: api/Downtime?from=2026-10-01&to=2026-10-31
        [HttpGet]
        public async Task<IActionResult> Get(
            [FromQuery] DateTime? date = null,
            [FromQuery] DateTime? from = null,
            [FromQuery] DateTime? to = null)
        {
            try
            {
                if (from != null || to != null)
                {
                    var start = (from ?? to ?? DateTime.Now).Date;
                    var end = (to ?? from ?? DateTime.Now).Date;
                    if (end < start) (start, end) = (end, start);
                    var range = await _entries.GetForRangeAsync(start, end);
                    return Ok(range.Select(Public));
                }

                var day = (date ?? DateTime.Now).Date;
                var rows = await _entries.GetForDayAsync(day);
                return Ok(rows.Select(Public));
            }
            catch (Exception ex)
            {
                return BadRequest(new { Success = false, Message = ex.Message });
            }
        }

        /// Every department already recorded, or none of them.
        ///
        /// Only ever used to fold a second spelling into the first, so
        /// a read that fails costs one department written twice rather
        /// than a stoppage nobody could record.
        private async Task<IReadOnlyCollection<string>> SafeDepartmentsUsedAsync()
        {
            try
            {
                return await _entries.GetDepartmentsUsedAsync();
            }
            catch
            {
                return Array.Empty<string>();
            }
        }

        /// Everything a stoppage has to satisfy, in one place.
        ///
        /// Written once because it is checked twice - a new entry and a
        /// correction of a refused one are the same thing with the same
        /// rules, and two copies of "a reason is at least three
        /// characters" are two rules by the end of the month.
        ///
        /// Returns the refusal to send, or null and a filled [clean]
        /// when the body is good.
        ///
        /// [usedDepartments] is every department already recorded, so a
        /// typed one is folded into its existing spelling rather than
        /// standing beside it. Passed in rather than read here: this
        /// stays a pure check over the body it was given.
        private static IActionResult? Validate(
            DowntimeCreate body,
            IReadOnlyCollection<string> usedDepartments,
            out DowntimeEntry clean)
        {
            clean = new DowntimeEntry();

            if (body.LineId <= 0)
                return new BadRequestObjectResult(
                    new { Success = false, Message = "Pick a line." });

            // The domain is checked against its list rather than taken
            // as sent, so the report can group on the column later. Six
            // of them, settled, and a seventh would be somebody's typo.
            var domain = DowntimeEntry.Canonical(DowntimeEntry.Domains, body.Domain);
            if (domain == null)
            {
                return new BadRequestObjectResult(new
                {
                    Success = false,
                    Message = "Pick a domain: "
                            + string.Join(", ", DowntimeEntry.Domains) + ".",
                });
            }

            // The department is not held to its list. Behind "Others"
            // is a box to name the one that stopped the line, and what
            // is typed there is the department - folded into an
            // existing spelling where there is one, so the column stays
            // groupable without the list having to have been complete
            // before the floor found out it was not.
            var department = DowntimeEntry.CanonicalDepartment(
                body.Department, usedDepartments);
            if (department == null)
            {
                return new BadRequestObjectResult(new
                {
                    Success = false,
                    Message = "Say which department: "
                            + string.Join(", ", DowntimeEntry.Departments)
                            + " - or name one.",
                });
            }

            var reason = (body.Reason ?? string.Empty).Trim();
            if (reason.Length < 3)
            {
                // The whole point of the record. A domain and a
                // department without one say a line stopped and leave
                // nobody able to say why a month later.
                return new BadRequestObjectResult(
                    new { Success = false, Message = "Say what happened." });
            }

            // How long it stood. Required, because a down time report
            // with no duration is a list of complaints: the minutes are
            // the only part of this anybody adds up.
            if (body.FromAt == null || body.ToAt == null)
            {
                return new BadRequestObjectResult(new
                {
                    Success = false,
                    Message = "Say when the line stopped and when it ran again.",
                });
            }

            var from = body.FromAt.Value.ToUniversalTime();
            var to = body.ToAt.Value.ToUniversalTime();

            if (to <= from)
            {
                return new BadRequestObjectResult(new
                {
                    Success = false,
                    Message = "The line cannot have started again before it stopped.",
                });
            }

            // A day and a half of down time on one line is a typo far
            // more often than it is a day and a half, and the figure
            // goes straight into a report nobody re-reads.
            if (to - from > TimeSpan.FromHours(12))
            {
                return new BadRequestObjectResult(new
                {
                    Success = false,
                    Message = "That is longer than a shift - check the times.",
                });
            }

            // What it cost in garments. Optional: a stoppage written
            // down while it is still going on is a real entry, and the
            // alternative to leaving this empty is somebody typing a
            // nought to get past the field.
            var pieces = body.PiecesLost;
            if (pieces != null)
            {
                if (pieces < 0)
                {
                    return new BadRequestObjectResult(new
                    {
                        Success = false,
                        Message = "Pieces lost cannot be negative.",
                    });
                }

                // A line makes something like eight hundred in a day.
                // Five figures against one stoppage is a slip of the
                // hand far more often than it is a count, and it goes
                // straight into a column that is summed.
                if (pieces > 20000)
                {
                    return new BadRequestObjectResult(new
                    {
                        Success = false,
                        Message = "That is more pieces than a line makes in a "
                                + "month - check the figure.",
                    });
                }
            }

            clean = new DowntimeEntry
            {
                LineId = body.LineId,
                LineName = (body.LineName ?? string.Empty).Trim(),
                Domain = domain,
                Department = department,
                Reason = reason,
                FromAt = from,
                ToAt = to,
                PiecesLost = pieces,
            };
            return null;
        }

        // PUT: api/Downtime/{id}
        //
        // Rewriting a stoppage, which is how a refusal gets answered.
        //
        // The GM says the capacity figure is wrong, or the department
        // is, or the reason says nothing. Deleting and retyping loses
        // who wrote it and when, and leaves two rows in the day for
        // anybody reading the table directly. So the entry is corrected
        // in place and goes back in the queue - the refusal is cleared
        // by the same statement, because a corrected entry still
        // wearing the old verdict would never be looked at again.
        //
        // An approved entry is not editable. The signature is on these
        // exact figures; changing them underneath it would leave the
        // GM's name on something he never read. Withdraw first.
        [HttpPut("{id:int}")]
        public async Task<IActionResult> Update(
            int id, [FromBody] DowntimeCreate body)
        {
            try
            {
                var entry = await _entries.GetByIdAsync(id);
                if (entry == null)
                    return NotFound(new { Success = false, Message = "No such entry." });

                // The person who wrote it, or the office. One line
                // rewriting another line's account of a stoppage is how
                // a report quietly loses the bad days - the same reason
                // delete is restricted.
                var caller = CallerCode();
                var mine = caller == null
                        || string.Equals(entry.EnteredByCode, caller,
                                         StringComparison.OrdinalIgnoreCase);
                if (!mine && !User.IsInRole("Admin") && !User.IsInRole("Manager"))
                {
                    return StatusCode(403, new
                    {
                        Success = false,
                        Message = "Only the person who wrote this entry can change it.",
                    });
                }

                if (entry.IsApproved)
                {
                    return BadRequest(new
                    {
                        Success = false,
                        Message = "This one is already approved. Ask for the "
                                + "approval to be withdrawn before changing it.",
                    });
                }

                var bad = Validate(body, await SafeDepartmentsUsedAsync(), out var clean);
                if (bad != null) return bad;

                clean.Id = id;
                if (!await _entries.UpdateAsync(clean))
                {
                    // The statement refuses an approved row, so nothing
                    // changed means it was signed while this was being
                    // typed.
                    return BadRequest(new
                    {
                        Success = false,
                        Message = "It was approved while you were editing. "
                                + "Nothing was changed.",
                    });
                }

                var after = await _entries.GetByIdAsync(id);
                return Ok(new
                {
                    Success = true,
                    Entry = after == null ? null : Public(after),
                    Message = "Changed, and back with the GM.",
                });
            }
            catch (Exception ex)
            {
                return BadRequest(new { Success = false, Message = ex.Message });
            }
        }

        // POST: api/Downtime
        [HttpPost]
        public async Task<IActionResult> Create([FromBody] DowntimeCreate body)
        {
            try
            {
                var bad = Validate(body, await SafeDepartmentsUsedAsync(), out var clean);
                if (bad != null) return bad;

                // The token where there is one, and only otherwise what
                // the screen said. A name typed into a form is a claim;
                // a token is not.
                clean.EnteredByCode = CallerCode()
                                    ?? (body.EnteredByCode ?? string.Empty).Trim();
                clean.EnteredByName = (body.EnteredByName ?? string.Empty).Trim();

                var saved = await _entries.CreateAsync(clean);
                return Ok(new { Success = true, Entry = Public(saved) });
            }
            catch (Exception ex)
            {
                return BadRequest(new { Success = false, Message = ex.Message });
            }
        }

        // POST:   api/Downtime/{id}/approve
        // DELETE: api/Downtime/{id}/approve
        //
        // The GM signing one stoppage off, or taking it back.
        //
        // One at a time, deliberately. A line can stand three times in a
        // day - Material against Cutting, Method against Trims Store,
        // something else again - and each is a different account to
        // accept. A button that signed the day would accept all three
        // at once, which is not what reading them is.
        [HttpPost("{id:int}/approve")]
        public Task<IActionResult> Approve(int id) => _SetApproval(id, true);

        [HttpDelete("{id:int}/approve")]
        public Task<IActionResult> Unapprove(int id) => _SetApproval(id, false);

        private async Task<IActionResult> _SetApproval(int id, bool approve)
        {
            try
            {
                // Admin and Manager, which is the GM and the office.
                // Not the people who write the entries: an account
                // signed by whoever wrote it has not been reviewed,
                // only finished.
                //
                // With Auth__Required=false there is nobody to check,
                // and that flag exists so the app can run with no login
                // at all - so it reads as "no check in force" rather
                // than as somebody who fails every check.
                var caller = CallerCode();
                if (caller != null
                    && !User.IsInRole("Admin") && !User.IsInRole("Manager"))
                {
                    // 403 and not 401: signed in perfectly well, just
                    // not theirs to sign.
                    return StatusCode(403, new
                    {
                        Success = false,
                        Message = approve
                            ? "Only the GM or a manager approves a stoppage."
                            : "Only the GM or a manager can withdraw an approval.",
                    });
                }

                var entry = await _entries.GetByIdAsync(id);
                if (entry == null)
                    return NotFound(new { Success = false, Message = "No such entry." });

                await _entries.SetApprovalAsync(
                    id,
                    approve ? (caller ?? "open-access") : null,
                    approve ? (User.Identity?.Name ?? string.Empty) : null);

                var after = await _entries.GetByIdAsync(id);
                return Ok(new
                {
                    Success = true,
                    Entry = after == null ? null : Public(after),
                    Message = approve ? "Approved." : "Approval withdrawn.",
                });
            }
            catch (Exception ex)
            {
                return BadRequest(new { Success = false, Message = ex.Message });
            }
        }

        // POST:   api/Downtime/{id}/reject   { note }
        // DELETE: api/Downtime/{id}/reject
        //
        // The GM reading a stoppage and not accepting it, or putting it
        // back in the queue.
        //
        // The third state. Without it a refusal and an unread entry are
        // the same row - the report says WAITING to both, so a decision
        // that has been made reads as a queue, and the person who wrote
        // it never finds out what was wrong with it.
        //
        // The note is required. A refusal with no reason is the same
        // failure as a stoppage with no reason, one level up: nothing
        // is learned and the same entry comes back tomorrow.
        [HttpPost("{id:int}/reject")]
        public Task<IActionResult> Reject(int id, [FromBody] DowntimeReject? body)
            => _SetRejection(id, true, body?.Note);

        [HttpDelete("{id:int}/reject")]
        public Task<IActionResult> Unreject(int id)
            => _SetRejection(id, false, null);

        private async Task<IActionResult> _SetRejection(
            int id, bool reject, string? note)
        {
            try
            {
                // The same people who may sign. Refusing an account is
                // a reading of it, not a correction of it, and the
                // person who wrote it refusing their own is not a
                // review.
                var caller = CallerCode();
                if (caller != null
                    && !User.IsInRole("Admin") && !User.IsInRole("Manager"))
                {
                    return StatusCode(403, new
                    {
                        Success = false,
                        Message = reject
                            ? "Only the GM or a manager can refuse a stoppage."
                            : "Only the GM or a manager can reopen a stoppage.",
                    });
                }

                var reason = (note ?? string.Empty).Trim();
                if (reject && reason.Length < 3)
                {
                    return BadRequest(new
                    {
                        Success = false,
                        Message = "Say why it is not accepted.",
                    });
                }

                var entry = await _entries.GetByIdAsync(id);
                if (entry == null)
                    return NotFound(new { Success = false, Message = "No such entry." });

                await _entries.SetRejectionAsync(
                    id,
                    reject ? (caller ?? "open-access") : null,
                    reject ? (User.Identity?.Name ?? string.Empty) : null,
                    reject ? reason : null);

                var after = await _entries.GetByIdAsync(id);
                return Ok(new
                {
                    Success = true,
                    Entry = after == null ? null : Public(after),
                    Message = reject
                        ? "Marked as not accepted."
                        : "Back in the queue.",
                });
            }
            catch (Exception ex)
            {
                return BadRequest(new { Success = false, Message = ex.Message });
            }
        }

        // DELETE: api/Downtime/{id}
        //
        // Only the person who wrote it, or an Admin or Manager. A typed
        // sentence is exactly the kind of thing somebody gets wrong and
        // wants back, and an entry nobody can remove is one people stop
        // making carefully - but one line deleting another line's
        // account of a stoppage is how a report quietly loses the bad
        // days.
        [HttpDelete("{id:int}")]
        public async Task<IActionResult> Delete(int id)
        {
            try
            {
                var entry = await _entries.GetByIdAsync(id);
                if (entry == null)
                    return NotFound(new { Success = false, Message = "No such entry." });

                var caller = CallerCode();
                var mine = caller == null
                           || string.Equals(caller, entry.EnteredByCode,
                               StringComparison.OrdinalIgnoreCase);

                if (!mine && !User.IsInRole("Admin") && !User.IsInRole("Manager"))
                {
                    // 403 and not 401: signed in perfectly well, just
                    // not theirs to remove.
                    return StatusCode(403, new
                    {
                        Success = false,
                        Message = $"This entry is {entry.EnteredByName}'s. "
                                + "Ask them, or an Admin, to remove it.",
                    });
                }

                await _entries.DeleteAsync(id);
                return Ok(new { Success = true, Message = "Entry removed." });
            }
            catch (Exception ex)
            {
                return BadRequest(new { Success = false, Message = ex.Message });
            }
        }
    }

    public class DowntimeCreate
    {
        public int LineId { get; set; }
        public string? LineName { get; set; }
        public string Domain { get; set; } = string.Empty;
        public string Department { get; set; } = string.Empty;
        public string Reason { get; set; } = string.Empty;

        /// When the line stopped and when it ran again. Both required -
        /// the minutes between them are the figure the report is added
        /// up on.
        public DateTime? FromAt { get; set; }
        public DateTime? ToAt { get; set; }

        /// What the stoppage cost in garments. Optional, and null means
        /// nobody has said rather than nothing lost.
        public int? PiecesLost { get; set; }

        public string? EnteredByCode { get; set; }
        public string? EnteredByName { get; set; }
    }

    /// Why the GM would not accept a stoppage. Required - see
    /// DowntimeController.Reject.
    public class DowntimeReject
    {
        public string? Note { get; set; }
    }

    /// One thing that happened to a line, as the floor wrote it.
    ///
    /// The REMARKS column of the OWE sheet. [Minutes] is null while
    /// nobody has put a length on it, which is a different thing from
    /// nought and is printed as such.
    ///
    /// [Approved] and [Rejected] are both false while it is waiting:
    /// the sheet marks those rather than printing an unsigned account
    /// as settled fact.
    public sealed record LineRemark(
        string Domain,
        string? Department,
        string Reason,
        int? Minutes,
        bool Approved,
        bool Rejected);
}
