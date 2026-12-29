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
        public async Task<List<Hour>> GetAsync(DateTime day, IReadOnlyList<Line> lines)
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

            // Only the people the sheet already counts, so the
            // denominator here and the one on the sheet are the same
            // number taken apart.
            var present = lines.Sum(l => l.Present);
            if (present <= 0) return new List<Hour>();

            var hours = new List<Hour>();
            double cumEarned = 0, cumAvailable = 0;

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
                var available = (double)present * slot.Minutes;

                cumEarned += earned;
                cumAvailable += available;

                hours.Add(new Hour(
                    slot.Index,
                    slot.Label,
                    slot.Minutes,
                    piecesBySlot.GetValueOrDefault(slot.Index),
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
