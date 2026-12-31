using Microsoft.Extensions.Caching.Memory;
using Npgsql;
using NpgsqlTypes;

namespace FactoryManagementSystem.Services.Layouts
{
    /// The floor as it stood on a given day, written down while it was
    /// still true.
    ///
    /// layout_transactions is the floor as it is NOW. A row there is a
    /// position on a line, and putting a second person on that position
    /// writes over the first; Change CC only flips is_active and records
    /// no date. Either way a past day cannot be reconstructed from it,
    /// which is why every report that asks about last week is really
    /// being shown this morning's allocation.
    ///
    /// See layout_history.sql, beside this file, for the table.
    ///
    /// No source flag: this is new data with no Firestore history behind
    /// it, so it exists when Supabase is configured and not otherwise.
    public sealed class LayoutHistoryRepository
    {
        private readonly NpgsqlDataSource _dataSource;
        private readonly IMemoryCache _cache;
        private readonly ILogger<LayoutHistoryRepository> _log;

        public LayoutHistoryRepository(
            NpgsqlDataSource dataSource,
            IMemoryCache cache,
            ILogger<LayoutHistoryRepository> log)
        {
            _dataSource = dataSource;
            _cache = cache;
            _log = log;
        }

        /// Keep today's active layout as today's.
        ///
        /// One statement, and every row of it stays inside Postgres: the
        /// rows are selected from one table straight into another and
        /// never cross the wire. What comes back is a count. That is the
        /// whole reason this is shaped as an insert-select rather than a
        /// read followed by a write - on a plan that stops serving
        /// requests when its egress quota runs out, a daily copy of nine
        /// hundred rows is not something to spend.
        ///
        /// Writing the same day again overwrites it, so this can run as
        /// often as it likes and the last writing before midnight is the
        /// one that stands. That is what makes it safe to run hourly
        /// instead of trying to pick the right moment, and what lets a
        /// restarted application repair a run it missed.
        ///
        /// The day is Asia/Kolkata's, worked out by Postgres, the way
        /// every other "today" that is written down here is - Render runs
        /// in UTC, where the factory's morning shift belongs to
        /// yesterday for the first five and a half hours of it.
        ///
        /// Returns how many people were kept.
        public async Task<int> CaptureTodayAsync()
        {
            await using var cmd = _dataSource.CreateCommand("""
                insert into public.layout_history (
                    snapshot_date, employee_code,
                    line_id, line_name, cc_id, cc_no, layout_no,
                    layout_master_id, section, operation_name,
                    operation_grade, employee_name, employee_grade,
                    captured_at)
                select
                    (now() at time zone 'Asia/Kolkata')::date,
                    btrim(t.employee_code),
                    t.line_id, coalesce(t.line_name, ''),
                    coalesce(t.cc_id, 0), coalesce(t.cc_no, ''),
                    coalesce(t.layout_no, 1),
                    coalesce(t.layout_master_id, 0),
                    coalesce(t.section, ''), coalesce(t.operation_name, ''),
                    coalesce(t.operation_grade, ''),
                    coalesce(t.employee_name, ''),
                    coalesce(t.employee_grade, ''),
                    now()
                  from public.layout_transactions t
                 where t.is_active
                   and t.employee_code is not null
                   and btrim(t.employee_code) <> ''
                -- Two active rows for one person should not exist - the
                -- save path refuses it - but a primary key is not the
                -- place to find that out, so the later row wins and the
                -- statement still completes.
                on conflict (snapshot_date, employee_code) do update set
                    line_id = excluded.line_id,
                    line_name = excluded.line_name,
                    cc_id = excluded.cc_id,
                    cc_no = excluded.cc_no,
                    layout_no = excluded.layout_no,
                    layout_master_id = excluded.layout_master_id,
                    section = excluded.section,
                    operation_name = excluded.operation_name,
                    operation_grade = excluded.operation_grade,
                    employee_name = excluded.employee_name,
                    employee_grade = excluded.employee_grade,
                    captured_at = excluded.captured_at
                """);

            var kept = await cmd.ExecuteNonQueryAsync();
            _log.LogInformation(
                "Layout history: {Kept} allocation(s) kept for today.", kept);
            return kept;
        }

        /// A day that has closed does not change.
        ///
        /// Nothing ever rewrites a past day here: the capture only ever
        /// writes today, so yesterday's snapshot will read the same
        /// tonight, next week and next March. Today is never held, both
        /// because the hourly capture moves it and because no caller
        /// should be asking this for today - the live layout is fresher
        /// and is what [GetCodesOnLinesForDatesAsync] falls back to.
        private static readonly TimeSpan ClosedDayTtl = TimeSpan.FromHours(12);

        private static string CacheKey(DateTime day) =>
            $"LayoutHistory:OnLines:{day:yyyy-MM-dd}";

        /// Who was standing on a line, by day, for the days this has.
        ///
        /// Codes only - one column - because that is the whole question
        /// its caller asks: the direct block is "everybody who came in
        /// and is not in this set". A reader that needs the line or the
        /// section gets its own method rather than widening this one;
        /// the same table has already taught this application twice what
        /// fetching the row to use one field of it costs.
        ///
        /// A day this has nothing for is ABSENT from the result rather
        /// than present and empty, so the caller can tell "nobody was on
        /// a line" - which never happens - from "this day was never
        /// captured", which is every day before the capture was turned
        /// on. Those days have to fall back to the live layout, with the
        /// wrongness that has always been there; there is no record
        /// anywhere to do better from.
        public async Task<Dictionary<DateTime, HashSet<string>>>
            GetCodesOnLinesForDatesAsync(IEnumerable<DateTime> days)
        {
            var found = new Dictionary<DateTime, HashSet<string>>();

            // Today in UTC is never ahead of the factory's own date -
            // IST is UTC+5:30 - so a day called closed here has
            // certainly closed on the floor. Erring this way costs one
            // uncached read; the other way would serve a running day
            // from memory.
            var todayUtc = DateTime.UtcNow.Date;

            var wanted = new List<DateTime>();
            foreach (var day in days.Select(d => d.Date).Distinct())
            {
                if (day < todayUtc &&
                    _cache.TryGetValue(CacheKey(day), out HashSet<string>? held) &&
                    held != null)
                {
                    found[day] = held;
                    continue;
                }
                wanted.Add(day);
            }

            if (wanted.Count == 0) return found;

            await using var cmd = _dataSource.CreateCommand("""
                select snapshot_date, employee_code
                  from public.layout_history
                 where snapshot_date = any(@d)
                """);
            cmd.Parameters.Add(new NpgsqlParameter("d",
                NpgsqlDbType.Array | NpgsqlDbType.Date)
            {
                Value = wanted.ToArray(),
            });

            var fetched = new Dictionary<DateTime, HashSet<string>>();
            await using (var r = await cmd.ExecuteReaderAsync())
            {
                while (await r.ReadAsync())
                {
                    var day = r.GetDateTime(0).Date;
                    var code = r.IsDBNull(1) ? string.Empty : r.GetString(1).Trim();
                    if (code.Length == 0) continue;
                    if (!fetched.TryGetValue(day, out var set))
                    {
                        set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        fetched[day] = set;
                    }
                    set.Add(code);
                }
            }

            foreach (var (day, set) in fetched)
            {
                found[day] = set;
                if (day < todayUtc)
                    _cache.Set(CacheKey(day), set, ClosedDayTtl);
            }

            return found;
        }
    }
}
