using Microsoft.Extensions.Caching.Memory;
using Npgsql;

namespace FactoryManagementSystem.Services.Attendance
{
    /// Payroll's own attendance, kept so a past day still reads the same.
    ///
    /// The vendor's Employee_Att answers only for a range that INCLUDES
    /// today. Asked for a past date on its own it returns an empty array,
    /// and the report then falls back to what supervisors marked in this
    /// app - which is how 05 Oct read 574 present while it was today and
    /// 498 the morning after, on the same output.
    ///
    /// So whenever payroll's answer is in hand it is written here, and a
    /// past day is read back from here instead of asked for again. No
    /// source flag: this is new data with no Firestore history behind it.
    public sealed class PayrollSnapshotRepository
    {
        private readonly NpgsqlDataSource _dataSource;
        private readonly ILogger<PayrollSnapshotRepository> _log;
        private readonly IMemoryCache _cache;

        public PayrollSnapshotRepository(
            NpgsqlDataSource dataSource,
            ILogger<PayrollSnapshotRepository> log,
            IMemoryCache cache)
        {
            _dataSource = dataSource;
            _log = log;
            _cache = cache;
        }

        /// A day that has been captured and has ended does not change.
        ///
        /// This whole class exists because a past day must read the same
        /// tomorrow as it did today - see the note above. That is also
        /// the licence to keep it: a reading of the 3rd of November
        /// taken this morning is the reading of the 3rd of November.
        ///
        /// What it was costing: this read was uncached altogether, and
        /// the OWE sheet takes it on every pass. One day is 28 kB, which
        /// looked like nothing - but the sheet is usually asked for a
        /// MONTH, and the month grows. By the 30th it is a whole month
        /// of the factory, near 800 kB, fetched again for every screen
        /// that refreshes and every figure anybody opens.
        private static readonly TimeSpan ClosedDayTtl = TimeSpan.FromHours(12);

        private static string Key(DateTime day) => $"PayrollSnapshot:{day:yyyyMMdd}";

        /// Today is never kept. PayrollCaptureService writes over it
        /// every hour and a supervisor opening the sheet should see the
        /// last thing payroll posted, not the one before it.
        ///
        /// UTC and not the factory's date, deliberately: IST is ahead,
        /// so a day this calls closed has certainly closed on the floor.
        /// Erring that way costs one uncached read and the other way
        /// would settle a day that is still being written.
        private static bool Closed(DateTime day) => day.Date < DateTime.UtcNow.Date;

        /// What was kept for these days. Days with nothing kept are simply
        /// absent from the result, so the caller can tell "nobody was
        /// present" from "this day was never captured".
        public async Task<Dictionary<DateTime, Dictionary<string, string>>> LoadAsync(
            DateTime fromDate, DateTime toDate)
        {
            var byDate = new Dictionary<DateTime, Dictionary<string, string>>();

            // Whatever of the range is closed and already in hand. An
            // empty map is kept and served as absence, which is how a
            // day that was never captured stops being asked for again -
            // the caller's "absent means never captured" still holds,
            // because an empty one is not added to the answer.
            var wanted = new List<DateTime>();
            for (var d = fromDate.Date; d <= toDate.Date; d = d.AddDays(1))
            {
                if (Closed(d)
                    && _cache.TryGetValue(Key(d), out Dictionary<string, string>? held)
                    && held != null)
                {
                    if (held.Count > 0) byDate[d] = held;
                    continue;
                }
                wanted.Add(d);
            }

            if (wanted.Count == 0) return byDate;

            // Blank statuses are skipped on the way in now, but a day was
            // written before that and would otherwise come back as a day
            // on which nobody was anything.
            await using var cmd = _dataSource.CreateCommand("""
                select attendance_date, employee_code, status
                from public.payroll_attendance
                where attendance_date = any(@d)
                  and coalesce(trim(status), '') <> ''
                """);
            cmd.Parameters.Add(new NpgsqlParameter("d",
                NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Date)
            {
                Value = wanted.ToArray(),
            });

            var fetched = new Dictionary<DateTime, Dictionary<string, string>>();
            await using (var r = await cmd.ExecuteReaderAsync())
            {
                while (await r.ReadAsync())
                {
                    var day = r.GetDateTime(0).Date;
                    if (!fetched.TryGetValue(day, out var map))
                    {
                        map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        fetched[day] = map;
                    }
                    map[r.GetString(1)] = r.GetString(2);
                }
            }

            // Every day that was asked for is kept if it is closed, the
            // ones that came back empty included: an uncaptured day
            // costs one query once, not one on every pass.
            foreach (var d in wanted)
            {
                var map = fetched.GetValueOrDefault(d);
                if (map != null) byDate[d] = map;
                if (Closed(d))
                {
                    _cache.Set(
                        Key(d),
                        map ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                        ClosedDayTtl);
                }
            }

            return byDate;
        }

        /// Keeps one day's attendance, replacing whatever was kept before.
        ///
        /// Today's is written over on every view, because payroll posts
        /// through the day and the last answer is the right one. A past
        /// day is written once and then never fetched again, so it settles.
        ///
        /// One statement for the whole day rather than eight hundred: the
        /// codes and statuses go down as arrays and Postgres unnests them.
        public async Task SaveAsync(DateTime date, Dictionary<string, string> statuses)
        {
            // Whatever is kept for this day is now the old answer. Today
            // is never kept so this is usually nothing, but a day can be
            // captured after it has closed - the capture that runs at
            // one in the morning writes the day that just ended - and
            // that one must not go on being served from memory.
            _cache.Remove(Key(date.Date));

            // Only the people payroll actually said something about.
            //
            // Asked for a range that includes today, the vendor answers
            // with today's roster and leaves a past day's column BLANK -
            // it does not refuse, it returns everybody with nothing
            // against them. Keeping that wrote 831 rows of empty string
            // for 05 Oct, which is not a record of a day, it is a record
            // of having asked too late.
            var real = statuses
                .Where(kv => !string.IsNullOrWhiteSpace(kv.Value))
                .ToList();

            // Nothing said about anybody means the day is still
            // uncaptured, and it has to stay that way - a day marked as
            // kept is a day nothing will ever try to keep again.
            if (real.Count == 0) return;

            var codes = new string[real.Count];
            var values = new string[real.Count];
            var i = 0;
            foreach (var (code, status) in real)
            {
                codes[i] = code;
                values[i] = status.Trim();
                i++;
            }

            try
            {
                await using var cmd = _dataSource.CreateCommand("""
                    insert into public.payroll_attendance
                        (attendance_date, employee_code, status, captured_at)
                    select @d, c, s, now()
                    from unnest(@codes::text[], @statuses::text[]) as t(c, s)
                    on conflict (attendance_date, employee_code) do update
                        set status = excluded.status,
                            captured_at = excluded.captured_at
                    """);
                cmd.Parameters.AddWithValue("d", date.Date);
                cmd.Parameters.Add(new NpgsqlParameter("codes", codes));
                cmd.Parameters.Add(new NpgsqlParameter("statuses", values));
                await cmd.ExecuteNonQueryAsync();
            }
            catch (Exception ex)
            {
                // Keeping a copy is not what the caller asked for - they
                // asked for a report, and they already have the figures.
                // A failure here costs tomorrow's reading of today, which
                // the next view of this date repairs.
                _log.LogError(ex, "Payroll attendance not kept for {Date}", date);
            }
        }
    }
}
