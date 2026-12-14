namespace FactoryManagementSystem.Services.Production
{
    /// Reads the production meter at the end of every hour, whether or
    /// not anybody has a screen open.
    ///
    /// The vendor has no hourly figure - only a total that climbs all
    /// day - so an hour is the difference between two readings, and a
    /// reading not taken while the hour was ending can never be taken
    /// afterwards. Until this existed the only thing taking them was
    /// the screen itself, so the hours a line made were really the
    /// hours somebody happened to have the board open for: open it at
    /// ten past five and the day read as one row carrying eight hours'
    /// work and nine blank ones beside it.
    ///
    /// It sleeps until the next slot boundary rather than polling, so a
    /// working day costs nine vendor calls and an idle night costs
    /// none.
    ///
    /// Two things it still depends on. The instance has to be awake at
    /// the hour - on Render that means KeepAwake:Url is set - and the
    /// vendor has to answer. A reading the vendor refuses is retried
    /// twice before the hour is given up on, and even then nothing is
    /// lost but the split: the next reading carries everything since
    /// the last one, and the day's total is whatever the vendor says.
    public sealed class HourlySnapshotService : BackgroundService
    {
        private readonly IServiceProvider _services;
        private readonly ILogger<HourlySnapshotService> _log;

        public HourlySnapshotService(
            IServiceProvider services, ILogger<HourlySnapshotService> log)
        {
            _services = services;
            _log = log;
        }

        /// How long after an hour ends its reading is taken.
        ///
        /// Not on the stroke: the last pieces of an hour reach the
        /// vendor in the minute or two after it, and a reading taken at
        /// 11:00:00 leaves them in the eleven o'clock hour instead.
        private static readonly TimeSpan Buffer = TimeSpan.FromMinutes(2);

        private static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(3);
        private const int Retries = 2;

        /// When a slot's reading is due, in floor time. The last one
        /// closes the half three hour at 16:32, so nothing here has to
        /// worry about running into tomorrow.
        private static TimeSpan DueAt(ShiftSlots.Slot slot) => slot.To + Buffer;

        /// The slots this closes: every one but the last.
        ///
        /// The last is left open on purpose, so that a line still
        /// running at seven has somewhere to put what it makes - see
        /// ShiftSlots.OpenEnded. Closing it at half five would be the
        /// one reading that loses work rather than keeping it.
        private static IEnumerable<ShiftSlots.Slot> Closed =>
            ShiftSlots.All.Where(s => s.Index != ShiftSlots.OpenEnded.Index);

        /// The next slot to close after [now], and the moment to close
        /// it. Past the last one, it is tomorrow's first.
        private static (ShiftSlots.Slot Slot, DateTime At) Next(DateTime now)
        {
            var t = now.TimeOfDay;
            foreach (var slot in Closed)
            {
                var due = DueAt(slot);
                if (due > t) return (slot, now.Date + due);
            }
            var first = Closed.First();
            return (first, now.Date.AddDays(1) + DueAt(first));
        }

        protected override async Task ExecuteAsync(CancellationToken stop)
        {
            _log.LogInformation("Hourly production readings are on a timer.");

            // A moment after start, so it does not compete with the
            // rest of the application coming up - and because an
            // instance that restarted mid-morning should write the hour
            // it came back in before it waits for the next one.
            if (!await Wait(TimeSpan.FromMinutes(1), stop)) return;
            await ReadAsync(null, stop);

            while (!stop.IsCancellationRequested)
            {
                var (slot, at) = Next(HourlyProductionService.FloorNow);
                var wait = at - HourlyProductionService.FloorNow;
                if (wait < TimeSpan.FromSeconds(30))
                    wait = TimeSpan.FromSeconds(30);

                if (!await Wait(wait, stop)) return;
                await ReadAsync(slot.Index, stop);
            }
        }

        /// One reading, retried while the vendor is unreachable.
        ///
        /// Nought written is not proof of failure - a slot already read
        /// and a day the factory did not run both come back nought -
        /// but the two are indistinguishable from here, and a retry
        /// against a slot that is already written costs one statement
        /// that changes nothing. An hour genuinely missed costs the
        /// split for good, so the cheap thing is the one to repeat.
        private async Task ReadAsync(int? slotIndex, CancellationToken stop)
        {
            // The catch-up at startup is not a boundary: whatever it
            // finds has usually been written already, and retrying it
            // would be three vendor calls to learn that.
            var attempts = slotIndex == null ? 0 : Retries;

            for (var attempt = 0; ; attempt++)
            {
                if (stop.IsCancellationRequested) return;

                var written = 0;
                try
                {
                    using var scope = _services.CreateScope();
                    var hourly = scope.ServiceProvider
                        .GetService<HourlyProductionService>();
                    if (hourly == null) return;
                    written = await hourly.CaptureAsync(slotIndex);
                }
                catch (Exception ex)
                {
                    _log.LogWarning(ex, "Hourly reading failed.");
                }

                if (written > 0)
                {
                    _log.LogInformation(
                        "Hourly reading kept for {Lines} line(s), slot {Slot}.",
                        written, slotIndex?.ToString() ?? "last ended");
                    await WatchAsync(slotIndex, stop);
                    return;
                }

                if (attempt >= attempts)
                {
                    _log.LogInformation(
                        "Hourly reading wrote nothing for slot {Slot}.",
                        slotIndex?.ToString() ?? "last ended");
                    return;
                }

                if (!await Wait(RetryAfter, stop)) return;
            }
        }

        /// Asks whether any line stopped in the hour just written.
        ///
        /// Here rather than on a timer of its own because this is the
        /// moment the answer changes: the readings have just landed,
        /// and until the next hour closes nothing can make the answer
        /// different. See LineStopWatcher for the rule it applies.
        ///
        /// The catch-up read at startup is watched too, and on purpose.
        /// An instance that was down at 11:02 is an instance that never
        /// asked about the ten o'clock hour, and the alert table's
        /// unique row per line per hour is what makes asking twice
        /// harmless.
        ///
        /// Nothing here is allowed to disturb the reading. The readings
        /// are the record; an alert is a courtesy on top of it, and a
        /// courtesy that throws must not cost the hour.
        private async Task WatchAsync(int? slotIndex, CancellationToken stop)
        {
            try
            {
                var index = slotIndex
                    ?? ShiftSlots.LastEnded(
                        TimeOnly.FromDateTime(HourlyProductionService.FloorNow))?.Index;
                if (index == null) return;

                using var scope = _services.CreateScope();
                var watcher = scope.ServiceProvider
                    .GetService<Alerts.LineStopWatcher>();
                if (watcher == null) return;

                await watcher.CheckAsync(index.Value, stop);
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Line stop check failed.");
            }
        }

        private static async Task<bool> Wait(TimeSpan howLong, CancellationToken stop)
        {
            try
            {
                await Task.Delay(howLong, stop);
                return true;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }
    }
}
