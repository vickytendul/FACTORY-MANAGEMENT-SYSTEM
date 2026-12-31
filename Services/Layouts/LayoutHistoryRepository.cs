using Npgsql;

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
        private readonly ILogger<LayoutHistoryRepository> _log;

        public LayoutHistoryRepository(
            NpgsqlDataSource dataSource, ILogger<LayoutHistoryRepository> log)
        {
            _dataSource = dataSource;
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
    }
}
