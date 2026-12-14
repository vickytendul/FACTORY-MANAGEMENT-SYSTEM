using FactoryManagementSystem.Services.Production;

using Snapshot = FactoryManagementSystem.Services.Production
    .ProductionSnapshotRepository.Snapshot;

namespace FactoryManagementSystem.Services.Alerts
{
    /// Tells somebody when a line that was working stops.
    ///
    /// Until this existed, a line down from ten o'clock was a thing the
    /// office learned from the evening report. The figures were never
    /// the problem - the hourly readings have always known - but
    /// nothing read them until a person opened a page.
    ///
    /// WHEN IT LOOKS
    ///
    /// Nowhere near a timer of its own. HourlySnapshotService already
    /// wakes two minutes after every hour ends and writes down what
    /// each line has made; that is the one moment in the day when the
    /// server knows something new about every line at once, so the
    /// question is asked there and the cost of asking it is one query.
    ///
    /// The price is lateness, and it should be said plainly: a line
    /// that stops at 10:05 is reported at 11:02, because the hour it
    /// made nothing in is not over until eleven. Faster than that is
    /// not a smaller change to this file - it means reading the vendor
    /// meter several times an hour, which is a different load on their
    /// API and a different design.
    ///
    /// WHAT COUNTS AS STOPPED
    ///
    /// The hour that just ended produced nothing, the line HAS produced
    /// today, and the hour before it produced something.
    ///
    /// All three matter, and the second two are what keep the alert
    /// worth reading:
    ///
    ///   A line that has made nothing all day has not stopped - it
    ///   never started. Holidays, Sundays, lines nobody allocated, a
    ///   line still being laid out: every one of them reads nought all
    ///   day on every line, and without this condition a public holiday
    ///   is thirty lines times eight hours of messages.
    ///
    ///   A line down since ten is still down at eleven and at twelve.
    ///   Only the hour it STOPPED in is news; the rest is the same news
    ///   repeated until people stop reading it. So the alert goes out
    ///   on the change and not on the state, and a line that starts
    ///   again and stops again is reported again, which is right.
    ///
    /// Lunch is skipped on both sides. A line makes nothing between
    /// half twelve and one because it is meant to, and the hour after
    /// lunch is compared against the half hour BEFORE lunch rather than
    /// against lunch itself - otherwise a line that fails to come back
    /// from its break, which is exactly the thing worth knowing, is the
    /// one case this would stay quiet about.
    public sealed class LineStopWatcher
    {
        private readonly ProductionSnapshotRepository _snapshots;
        private readonly LineStopAlertRepository _alerts;
        private readonly WhatsAppSender _whatsApp;
        private readonly ILogger<LineStopWatcher> _log;

        public LineStopWatcher(
            ProductionSnapshotRepository snapshots,
            LineStopAlertRepository alerts,
            WhatsAppSender whatsApp,
            ILogger<LineStopWatcher> log)
        {
            _snapshots = snapshots;
            _alerts = alerts;
            _whatsApp = whatsApp;
            _log = log;
        }

        /// A reading below this is nothing. The readings are decimals
        /// off the vendor's meter, so an exact comparison against zero
        /// is a comparison that can be wrong for reasons nobody will
        /// ever find; and no line makes half a piece.
        private const double Nothing = 0.5;

        private static bool IsNothing(double hour) => Math.Abs(hour) < Nothing;

        /// Looks at the hour [slotIndex] just closed, and tells whoever
        /// is configured about any line that stopped in it.
        public async Task CheckAsync(int slotIndex, CancellationToken stop = default)
        {
            var slot = ShiftSlots.All.FirstOrDefault(s => s.Index == slotIndex);
            if (slot is null || !slot.Production) return;

            var day = HourlyProductionService.FloorNow.Date;

            Dictionary<int, List<Snapshot>> byLine;
            try
            {
                byLine = await _snapshots.GetForDayAsync(day);
            }
            catch (Exception ex)
            {
                // The readings are written whatever happens here. An
                // alert not raised costs the alert; it costs no data.
                _log.LogWarning(ex, "Line stop check could not read the day.");
                return;
            }

            foreach (var (lineId, readings) in byLine.OrderBy(p => p.Key))
            {
                if (stop.IsCancellationRequested) return;

                var dayTotal = DayTotalIfStopped(readings, slotIndex);
                if (dayTotal is null) continue;

                await RaiseAsync(day, lineId, slot, dayTotal.Value, stop);
            }
        }

        /// The day's total so far if this line stopped in [slotIndex],
        /// and null if it did not - which is the ordinary answer.
        ///
        /// Public, and static, because this is the whole rule. Everything
        /// else in this file is plumbing around it: the deciding is here,
        /// it depends on nothing but the readings handed to it, and it is
        /// the part that has to be checked against the awkward days - the
        /// holiday, the line that never started, the one that failed to
        /// come back from lunch - rather than against a running factory.
        public static double? DayTotalIfStopped(
            IReadOnlyList<Snapshot> readings, int slotIndex)
        {
            // A line makes nothing over lunch because it is meant to.
            if (!IsProduction(slotIndex)) return null;

            var now = At(readings, slotIndex);
            if (now is null) return null;

            // Never started is not stopped. See the note above: this
            // one condition is what makes a holiday silent.
            if (now.Value.CumulativeOutput <= 0) return null;

            if (!IsNothing(HourBefore(readings, now.Value))) return null;

            // And the hour before has to have been a working one, or
            // this is the same stop reported for the third time.
            var earlier = LastProductionBefore(readings, slotIndex);
            if (earlier is null) return null;
            if (IsNothing(HourBefore(readings, earlier.Value))) return null;

            return now.Value.CumulativeOutput;
        }

        /// What was made in [reading]'s own slot.
        ///
        /// The readings are running totals, so an hour is the step
        /// between two of them - and the step is taken from whatever
        /// reading came immediately before, lunch included, because the
        /// meter does not stop climbing just because the slot carries
        /// no target.
        private static double HourBefore(
            IReadOnlyList<Snapshot> readings, Snapshot reading)
        {
            var before = Last(readings, s => s.SlotIndex < reading.SlotIndex);
            return reading.CumulativeOutput - (before?.CumulativeOutput ?? 0);
        }

        private static Snapshot? At(IReadOnlyList<Snapshot> readings, int slotIndex) =>
            Last(readings, s => s.SlotIndex == slotIndex);

        /// The nearest reading before [slotIndex] whose slot is one the
        /// floor was meant to be sewing in - so, not lunch.
        private static Snapshot? LastProductionBefore(
            IReadOnlyList<Snapshot> readings, int slotIndex) =>
            Last(readings, s => s.SlotIndex < slotIndex && IsProduction(s.SlotIndex));

        private static bool IsProduction(int slotIndex) =>
            ShiftSlots.All.FirstOrDefault(s => s.Index == slotIndex)?.Production == true;

        private static Snapshot? Last(
            IReadOnlyList<Snapshot> readings, Func<Snapshot, bool> matches)
        {
            Snapshot? found = null;
            foreach (var r in readings)
                if (matches(r) && (found is null || r.SlotIndex > found.Value.SlotIndex))
                    found = r;
            return found;
        }

        /// Claims the alert, and sends it if the claim was ours.
        private async Task RaiseAsync(
            DateTime day, int lineId, ShiftSlots.Slot slot,
            double dayTotal, CancellationToken stop)
        {
            var line = $"Line {lineId}";
            var total = dayTotal.ToString("0");
            var detail = $"{slot.Label}: nothing made; day total {total}";

            long? claim;
            try
            {
                claim = await _alerts.ClaimAsync(day, lineId, slot.Index, detail);
            }
            catch (Exception ex)
            {
                // Without a claim there is no way to know whether this
                // was already sent, and the safe side of that is quiet.
                _log.LogWarning(
                    ex, "Could not claim a stop alert for line {Line}.", lineId);
                return;
            }

            if (claim is null) return;

            _log.LogInformation(
                "{Line} made nothing in {Slot}; day total {Total}.",
                line, slot.Label, total);

            if (!_whatsApp.Configured)
            {
                await Mark(claim.Value, false, "WhatsApp is not configured");
                return;
            }

            // In the order the approved template numbers them: {{1}}
            // the line, {{2}} the hour, {{3}} the day's total.
            //
            // The line goes in as the NUMBER alone, not as "Line 5".
            // The template reads "Line {{1}} has stopped", so the word
            // is already in the approved wording and sending it again
            // here would put it on the wall twice.
            //
            // The word has to live in the template rather than in this
            // parameter, because Meta rejects a template whose body
            // begins with a variable - so "{{1}} has stopped" is not a
            // wording that can be approved in the first place.
            var result = await _whatsApp.SendAsync(
                [lineId.ToString(), slot.Label, total], stop);

            await Mark(claim.Value, result.Delivered, result.Note);
        }

        private async Task Mark(long id, bool delivered, string note)
        {
            try
            {
                await _alerts.MarkAsync(id, delivered, note);
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Could not record a stop alert's outcome.");
            }
        }
    }
}
