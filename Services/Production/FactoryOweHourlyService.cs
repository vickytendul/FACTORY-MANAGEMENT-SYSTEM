using FactoryManagementSystem.Services.Layouts;
using Microsoft.Extensions.Logging;

namespace FactoryManagementSystem.Services.Production
{
    /// The factory's OWE hour by hour, the way the board on a line shows
    /// the line's.
    ///
    /// The daily figure is earned minutes over available minutes, and
    /// nothing here changes that rule - only the stretch of day it is
    /// asked about:
    ///
    ///     earned    = what each line made in the hour x that line's SAM
    ///     available = everybody present x the minutes the hour is worth
    ///     owe       = earned / available
    ///
    /// Because every slot's minutes add up to the working day, the last
    /// cumulative figure is the day's own OWE and not an approximation of
    /// it - the same numerator and the same denominator, added up in a
    /// different order.
    ///
    /// Attendance is a day's fact, not an hour's: payroll posts a person
    /// present or absent and nothing says which hour they walked in. So
    /// the headcount is the day's, and an hour is worth that headcount
    /// times its own minutes. An hour nobody was in and an hour everybody
    /// was in are told apart by what the lines made, which is the half of
    /// this the floor can actually see.
    public sealed class FactoryOweHourlyService
    {
        private readonly ProductionSnapshotRepository _snapshots;
        private readonly ILogger<FactoryOweHourlyService> _log;

        public FactoryOweHourlyService(
            ProductionSnapshotRepository snapshots,
            ILogger<FactoryOweHourlyService> log)
        {
            _snapshots = snapshots;
            _log = log;
        }

        /// One line as the OWE sheet already knows it: how fast its work
        /// is and how many people were on it.
        public readonly record struct Line(int LineId, double? Sam, int Present);

        /// One stretch of the day, closed and counted.
        public sealed record Hour(
            int SlotIndex,
            string Label,
            int Minutes,
            double Output,
            double EarnedMinutes,
            double AvailableMinutes,
            double? OwePercent,
            double CumulativeEarnedMinutes,
            double CumulativeAvailableMinutes,
            double? CumulativeOwePercent);

        /// The hours of [day] that have closed, in order.
        ///
        /// An hour is counted once a reading has been taken at its end -
        /// the same thing that lets the hourly screen draw it. The hour
        /// running now has no figure, because an hour half worked against
        /// a whole hour's minutes reads as a factory that has stopped.
        ///
        /// Returns an empty list rather than throwing: this hangs off the
        /// OWE sheet, and no sheet should fail to draw because the hourly
        /// readings are unavailable.
        /// [dayEarnedMinutes] and [dayOutput] are what the sheet itself
        /// prints for the day. Given them, the strip ends on the sheet's
        /// own figure instead of on a second arithmetic that has to
        /// agree with it; left null, it ends where the readings do, as
        /// it used to.
        public async Task<List<Hour>> GetAsync(
            DateTime day,
            IReadOnlyList<Line> lines,
            double? dayEarnedMinutes = null,
            double? dayOutput = null)
        {
            if (lines.Count == 0) return new List<Hour>();

            Dictionary<int, List<ProductionSnapshotRepository.Snapshot>> byLine;
            try
            {
                byLine = await _snapshots.GetForDayAsync(day.Date);
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Hourly readings unavailable for the factory OWE strip");
                return new List<Hour>();
            }

            if (byLine.Count == 0) return new List<Hour>();

            // What each line made in each slot. A reading covers
            // everything since the one before it, so the slot's figure is
            // the difference between consecutive readings - the same rule
            // the hourly screen reads them by.
            //
            // A day with a gap in its readings puts those hours' work in
            // the hour that was read. That is where the floor's own
            // record puts it too, and inventing a split across the gap
            // would be making figures up.
            var earnedBySlot = new Dictionary<int, double>();
            var piecesBySlot = new Dictionary<int, double>();
            foreach (var line in lines)
            {
                if (!byLine.TryGetValue(line.LineId, out var snaps)) continue;

                double last = 0;
                foreach (var s in snaps.OrderBy(x => x.SlotIndex))
                {
                    var made = Math.Max(0, s.CumulativeOutput - last);
                    last = s.CumulativeOutput;

                    piecesBySlot.TryGetValue(s.SlotIndex, out var pieces);
                    piecesBySlot[s.SlotIndex] = pieces + made;

                    // Earned minutes are worked out per line and then
                    // added, because every line has its own SAM. The
                    // factory's output times some average SAM would
                    // credit a slow line's pieces at a fast line's rate -
                    // the same reason BuildOverall sums the lines rather
                    // than multiplying the total. A line with no SAM has
                    // no earned minutes on the sheet either; its pieces
                    // still count as pieces.
                    if (line.Sam is not > 0) continue;
                    earnedBySlot.TryGetValue(s.SlotIndex, out var earned);
                    earnedBySlot[s.SlotIndex] = earned + made * line.Sam.Value;
                }
            }

            // The last slot, which no reading ever closes.
            //
            // ShiftSlots.OpenEnded is read once and for all there: "no
            // reading is taken at its end, because a reading there would
            // close it; its figure is the day's total less the last
            // reading before it". That sentence is this block. The strip
            // was leaving the slot out altogether, and leaving out an
            // hour takes out its minutes as well as its work - so the
            // strip divided a whole day by four hundred and twenty
            // minutes while the sheet beside it divided by four hundred
            // and eighty, and the two could not meet however the
            // numerator was patched.
            //
            // On 1 January the ninth slot was read at 16:32 with 4,280
            // pieces; the floor went on to 5,720 and nothing read it.
            //
            // Only once the day is over. While it is running the strip
            // is deliberately the closed hours and nothing else - an
            // hour half worked against a whole hour's minutes reads as a
            // factory that has stopped, which is the reason the current
            // hour is left out in the first place. The same objection
            // applies to the open slot at twenty past four, so it waits
            // for its own end: half five by the clock, since no reading
            // will say so.
            //
            // The slot is put in even when nothing ran in it. A day that
            // simply finished at half five has no work after the last
            // reading and still has that hour's minutes, and those are
            // what the sheet has already counted.
            var open = ShiftSlots.OpenEnded;
            var dayIsOver =
                day.Date < HourlyProductionService.FloorNow.Date
                || HourlyProductionService.FloorNow.TimeOfDay >= open.To;

            // What goes in it is the day's own total less what the
            // readings came to, and it is worked out that way round
            // deliberately.
            //
            // The first try at this added up each line's shortfall
            // instead, which is the same sum in principle and was not in
            // practice: a line's earned minutes are its day figure where
            // it has one and its output times its SAM where it does not,
            // a line can have the first without a SAM at all, and every
            // one of those branches is a way for a reconstruction to
            // come out a few thousand minutes short - as it did, twice,
            // at 53% and then 46% beside a sheet saying 48%.
            //
            // Subtracting is not a short cut round that. It is the
            // thing the caller asks for in so many words - built from
            // these same lines, so the last cumulative figure is the
            // factory OWE beside it - and the only way to be sure of it
            // is to end on the sheet's number rather than on a second
            // arithmetic that has to agree with it.
            if (dayIsOver && piecesBySlot.Count > 0) piecesBySlot.TryAdd(open.Index, 0);

            // Only the people the sheet already counts, so the
            // denominator here and the one on the sheet are the same
            // number taken apart.
            var present = lines.Sum(l => l.Present);
            if (present <= 0) return new List<Hour>();

            var hours = new List<Hour>();
            double cumEarned = 0, cumAvailable = 0, cumPieces = 0;

            foreach (var slot in ShiftSlots.All)
            {
                // Lunch carries no minutes, so it can hold no work and
                // reads as nothing. It is still skipped rather than shown
                // empty: this strip is a row of percentages, and a blank
                // among them invites the question every day.
                if (!slot.Production) continue;

                // Nothing read at this hour's end: it has not closed, or
                // the day stopped before it. Either way there is no hour
                // to show, and the ones after it are in the same state.
                if (!piecesBySlot.ContainsKey(slot.Index)) break;

                var earned = earnedBySlot.GetValueOrDefault(slot.Index);
                var pieces = piecesBySlot.GetValueOrDefault(slot.Index);
                var available = (double)present * slot.Minutes;

                // The open slot carries the rest of the day, which is
                // the day's total less everything read before it. Never
                // below nought: a day's figure that has come down since
                // the last reading is not an hour of negative work.
                if (slot.Index == open.Index && dayIsOver)
                {
                    if (dayEarnedMinutes is { } allEarned)
                        earned = Math.Max(0, allEarned - cumEarned);
                    if (dayOutput is { } allMade)
                        pieces = Math.Max(0, allMade - cumPieces);
                }

                cumEarned += earned;
                cumPieces += pieces;
                cumAvailable += available;

                hours.Add(new Hour(
                    slot.Index,
                    slot.Label,
                    slot.Minutes,
                    pieces,
                    earned,
                    available,
                    available > 0 ? earned / available * 100 : null,
                    cumEarned,
                    cumAvailable,
                    cumAvailable > 0 ? cumEarned / cumAvailable * 100 : null));
            }

            return hours;
        }
    }
}
