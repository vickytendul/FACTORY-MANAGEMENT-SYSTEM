using System.Collections.Concurrent;
using FactoryManagementSystem.Entities;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Primitives;
using Npgsql;
using NpgsqlTypes;

namespace FactoryManagementSystem.Services.Attendance
{
    /// The Supabase (Postgres) attendance store.
    ///
    /// Produces exactly what the Firestore implementation produces, field
    /// for field, so the controllers and their JSON are unchanged.
    ///
    /// Three things handled deliberately:
    ///
    /// 1. AttendanceId is 0 on every Firebase row and is NOT stored. The
    ///    identity is the Firebase document id, in firebase_doc_id, surfaced
    ///    through FirestoreId - the same choice LayoutTransaction made.
    ///
    /// 2. The balancing lists are real Postgres arrays, so they read back as
    ///    List&lt;int&gt;/List&lt;string&gt; without any join-and-split.
    ///
    /// 3. layout_no is nullable. 0 on the entity means "no value", the state
    ///    an absent Firestore field deserialises to, and is stored as NULL;
    ///    read back it becomes 1, because LayoutNo is declared `= 1` and
    ///    that is what ConvertTo&lt;T&gt; yields for an absent field.
    public sealed class SupabaseAttendanceRepository : IAttendanceRepository
    {
        private readonly NpgsqlDataSource _dataSource;
        private readonly IMemoryCache _cache;

        public SupabaseAttendanceRepository(
            NpgsqlDataSource dataSource, IMemoryCache cache)
        {
            _dataSource = dataSource;
            _cache = cache;
        }

        private static int NormalizeLayoutNo(int layoutNo) => layoutNo <= 0 ? 1 : layoutNo;

        private const string Cols = """
            select firebase_doc_id, zone_id, zone_name, line_id, line_name, cc_id, cc_no,
                   layout_no, layout_master_id, operation_id, operation_name, employee_code,
                   employee_name, designation, attendance_status, replacement_employee_barcode,
                   replacement_employee_code, replacement_employee_name,
                   balancing_layout_master_ids, balancing_operation_names,
                   attendance_date, marked_date_time, marked_by
            from public.attendance_transactions
            """;

        private static AttendanceTransaction Read(NpgsqlDataReader r) => new()
        {
            FirestoreId = r.GetString(0),
            AttendanceId = 0,               // 0 on every Firebase row; never stored
            ZoneId = r.GetInt32(1),
            ZoneName = r.GetString(2),
            LineId = r.GetInt32(3),
            LineName = r.GetString(4),
            CCId = r.GetInt32(5),
            CCNo = r.GetString(6),
            LayoutNo = r.IsDBNull(7) ? 1 : r.GetInt32(7),
            LayoutMasterId = r.GetInt32(8),
            OperationId = r.GetInt32(9),
            OperationName = r.GetString(10),
            EmployeeCode = r.GetString(11),
            EmployeeName = r.GetString(12),
            Designation = r.GetString(13),
            AttendanceStatus = r.GetString(14),
            ReplacementEmployeeBarcode = r.IsDBNull(15) ? null : r.GetString(15),
            ReplacementEmployeeCode = r.IsDBNull(16) ? null : r.GetString(16),
            ReplacementEmployeeName = r.IsDBNull(17) ? null : r.GetString(17),
            BalancingLayoutMasterIds = r.IsDBNull(18)
                ? new List<int>() : r.GetFieldValue<int[]>(18).ToList(),
            BalancingOperationNames = r.IsDBNull(19)
                ? new List<string>() : r.GetFieldValue<string[]>(19).ToList(),
            // Firestore hands the app UTC DateTimes; timestamptz comes back
            // as an offset, normalised here so callers see no difference.
            AttendanceDate = r.GetFieldValue<DateTimeOffset>(20).UtcDateTime,
            MarkedDateTime = r.GetFieldValue<DateTimeOffset>(21).UtcDateTime,
            MarkedBy = r.IsDBNull(22) ? null : r.GetString(22),
        };

        /// The six columns the reports read, and the id the dual-read
        /// comparison keys on. Seven of twenty-three: the rest were
        /// being sent across the wire and dropped in memory.
        private const string MarkCols = """
            select firebase_doc_id, line_id, employee_code, attendance_status,
                   replacement_employee_code, attendance_date, layout_master_id
            from public.attendance_transactions
            """;

        private static AttendanceMark ReadMark(NpgsqlDataReader r) => new(
            r.GetString(0),
            r.GetInt32(1),
            r.GetString(2),
            r.GetString(3),
            r.IsDBNull(4) ? null : r.GetString(4),
            r.GetFieldValue<DateTimeOffset>(5).UtcDateTime,
            r.GetInt32(6));

        private async Task<List<AttendanceMark>> MarksAsync(
            string sql, params NpgsqlParameter[] ps)
        {
            await using var cmd = _dataSource.CreateCommand(sql);
            foreach (var p in ps) cmd.Parameters.Add(p);
            await using var r = await cmd.ExecuteReaderAsync();
            var list = new List<AttendanceMark>();
            while (await r.ReadAsync()) list.Add(ReadMark(r));
            return list;
        }

        private async Task<List<AttendanceTransaction>> QueryAsync(
            string sql, params NpgsqlParameter[] ps)
        {
            await using var cmd = _dataSource.CreateCommand(sql);
            foreach (var p in ps) cmd.Parameters.Add(p);
            await using var r = await cmd.ExecuteReaderAsync();
            var list = new List<AttendanceTransaction>();
            while (await r.ReadAsync()) list.Add(Read(r));
            return list;
        }

        private static NpgsqlParameter Ts(string name, DateTime value) =>
            new(name, NpgsqlDbType.TimestampTz)
            { Value = DateTime.SpecifyKind(value, DateTimeKind.Utc) };

        // ── closed days ──────────────────────────────────────────────────
        //
        // A day that has ended does not change. The third of November will
        // read the same this afternoon as it did this morning and as it
        // will next March, so a month's report re-reading it every five
        // minutes is re-reading a fact.
        //
        // So: rows for days before today are kept for hours. Today is
        // kept too now, but only for ninety seconds - see RunningDayTtl.
        //
        // Today used to be excluded outright, so that a supervisor
        // marking attendance saw their own marking at once. That rule is
        // unchanged and is not what was keeping today out: every write
        // to this table goes through AttendanceController's POST or PUT,
        // both of which call InvalidateCache, which cancels the day's
        // token and drops it. The supervisor's own save is what clears
        // it, not the clock. Refusing to hold today as well was simply
        // belt and braces, and it was the most expensive belt in the
        // application.
        //
        // It was uncached altogether, on the grounds that Postgres is not
        // billed per row the way Firestore is. True of the query time and
        // false of the bill: this plan is billed for what it SENDS, and
        // the reports are the biggest senders there are.
        //
        // Kept per day and per caller's own question - this line's rows,
        // or these replacement codes' - so nothing is ever fetched that
        // was not asked for. The alternative, holding whole days of the
        // factory, would read twelve times what a single line's page
        // needs on the chance that ten other lines ask next.
        private static readonly TimeSpan ClosedDayTtl = TimeSpan.FromHours(2);

        /// Today, which is still being written and so is held only long
        /// enough to stop the same question being asked twice over.
        ///
        /// This was the last large uncached read in the application -
        /// fifty-one kilobytes of today's marks, taken again by every
        /// screen that refreshes, on every page that shows the floor.
        /// LineSummary had wrapped its own answer and was protected;
        /// the Home Screen card, Strength Summary, Operator Tracking
        /// and the off-the-lines block had not, and each paid for its
        /// own pass. Holding it here covers all of them at once.
        ///
        /// Ninety seconds because the devices are what make this
        /// expensive, not the data. Old builds of the app are still in
        /// use on the floor and they refresh on the interval they were
        /// built with - a minute, where the current one waits ten - and
        /// nothing in a build already installed can be changed. A
        /// window here is the only thing that caps what a client can
        /// cost, whatever it asks for and however often.
        ///
        /// A supervisor's save still clears it at once: see the note
        /// above on why that never depended on today being excluded.
        private static readonly TimeSpan RunningDayTtl = TimeSpan.FromSeconds(90);

        /// One token per day held, so a write drops that day and leaves
        /// the rest alone. IMemoryCache cannot forget by prefix;
        /// cancelling a token is how it is asked to.
        ///
        /// Per day and not one token for the lot, because a write is
        /// always about one date. Dropping everything would have made
        /// this useless exactly when it matters: supervisors mark
        /// attendance all morning, across every line, and each save
        /// would have thrown away a month of settled days to record one
        /// thing about today.
        ///
        /// Today has a token like any other day, and it is the one that
        /// gets cancelled all morning. That is the point: it is how a
        /// supervisor's own save reaches their own screen before the
        /// ninety seconds are up.
        private static readonly ConcurrentDictionary<DateTime, CancellationTokenSource>
            _dayTokens = new();

        private static CancellationTokenSource TokenFor(DateTime day) =>
            _dayTokens.GetOrAdd(day, _ => new CancellationTokenSource());

        /// Today in UTC, which is never ahead of the factory's own date:
        /// IST is UTC+5:30, so a day this calls closed has certainly
        /// closed on the floor. Erring that way costs one uncached read
        /// and the other way would serve a running day as history.
        private static DateTime TodayUtc => DateTime.UtcNow.Date;

        private static DateTime Utc(DateTime d) =>
            DateTime.SpecifyKind(d.Date, DateTimeKind.Utc);

        /// Serves whichever of [utcDates] are closed and already held,
        /// asks [fetch] for the rest in one go, and keeps the closed days
        /// among them.
        ///
        /// [scope] is what makes this question different from another
        /// about the same day - a line id, or a set of codes. Two callers
        /// asking different things about 3 Nov must not be handed each
        /// other's rows.
        private async Task<List<AttendanceMark>> HeldByDayAsync(
            string scope,
            IEnumerable<DateTime> utcDates,
            Func<DateTime[], Task<List<AttendanceMark>>> fetch)
        {
            var days = utcDates.Select(Utc).Distinct().ToList();
            if (days.Count == 0) return new List<AttendanceMark>();

            var today = TodayUtc;
            var result = new List<AttendanceMark>();
            var wanted = new List<DateTime>();

            foreach (var d in days)
            {
                if (_cache.TryGetValue(HeldKey(scope, d), out List<AttendanceMark>? hit)
                    && hit != null)
                {
                    result.AddRange(hit);
                }
                else
                {
                    wanted.Add(d);
                }
            }

            if (wanted.Count == 0) return result;

            var rows = await fetch(wanted.ToArray());
            result.AddRange(rows);

            foreach (var d in wanted)
            {
                // An empty day is kept too. A line that did not run on a
                // Sunday would otherwise be asked about for ever.
                _cache.Set(
                    HeldKey(scope, d),
                    rows.Where(r => Utc(r.AttendanceDate) == d).ToList(),
                    new MemoryCacheEntryOptions
                    {
                        AbsoluteExpirationRelativeToNow =
                            d < today ? ClosedDayTtl : RunningDayTtl,
                    }
                        .AddExpirationToken(new CancellationChangeToken(TokenFor(d).Token)));
            }

            return result;
        }

        private static string HeldKey(string scope, DateTime day) =>
            $"supabase_attendance/{scope}/{day:yyyyMMdd}";

        public Task<List<AttendanceTransaction>> GetForLineDateAsync(int lineId, int ccId, DateTime utcDate) =>
            QueryAsync(Cols + " where line_id = @l and cc_id = @c and attendance_date = @d",
                new NpgsqlParameter("l", lineId), new NpgsqlParameter("c", ccId), Ts("d", utcDate));

        public async Task<List<CoverRow>> GetCoverRowsForDatesAsync(
            IEnumerable<DateTime> utcDates)
        {
            var days = utcDates
                .Select(d => DateTime.SpecifyKind(d.Date, DateTimeKind.Utc))
                .Distinct()
                .ToArray();

            var found = new List<CoverRow>();
            if (days.Length == 0) return found;

            await using var cmd = _dataSource.CreateCommand("""
                select attendance_date, line_id, employee_code,
                       replacement_employee_code, replacement_employee_name
                  from public.attendance_transactions
                 where attendance_date = any(@d)
                   and replacement_employee_code is not null
                   and btrim(replacement_employee_code) <> ''
                """);
            cmd.Parameters.Add(new NpgsqlParameter("d",
                NpgsqlDbType.Array | NpgsqlDbType.TimestampTz)
            {
                Value = days,
            });

            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
            {
                var cover = r.IsDBNull(3) ? string.Empty : r.GetString(3).Trim();
                if (cover.Length == 0) continue;
                found.Add(new CoverRow(
                    DateTime.SpecifyKind(r.GetDateTime(0).Date, DateTimeKind.Utc),
                    r.IsDBNull(1) ? 0 : r.GetInt32(1),
                    r.IsDBNull(2) ? string.Empty : r.GetString(2).Trim(),
                    cover,
                    r.IsDBNull(4) ? string.Empty : r.GetString(4).Trim()));
            }
            return found;
        }

        public Task<List<AttendanceTransaction>> GetByReplacementCodesAsync(
            DateTime utcDate, IEnumerable<string> replacementCodes)
        {
            var codes = replacementCodes.Where(c => !string.IsNullOrWhiteSpace(c))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (codes.Length == 0) return Task.FromResult(new List<AttendanceTransaction>());
            // One statement whatever the count - Postgres has no 30-value IN
            // limit to chunk around.
            return QueryAsync(Cols + " where attendance_date = @d and replacement_employee_code = any(@c)",
                Ts("d", utcDate), new NpgsqlParameter("c", codes));
        }

        public Task<List<AttendanceMark>> GetForLineDatesAsync(
            int lineId, IEnumerable<DateTime> utcDates) =>
            HeldByDayAsync(
                $"line:{lineId}",
                utcDates,
                days => MarksAsync(
                    MarkCols + " where line_id = @l and attendance_date = any(@d)",
                    new NpgsqlParameter("l", lineId),
                    new NpgsqlParameter("d", NpgsqlDbType.Array | NpgsqlDbType.TimestampTz)
                    {
                        Value = days,
                    }));

        public Task<List<AttendanceMark>> GetByReplacementCodesForDatesAsync(
            IEnumerable<string> replacementCodes, IEnumerable<DateTime> utcDates)
        {
            var codes = replacementCodes.Where(c => !string.IsNullOrWhiteSpace(c))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (codes.Length == 0) return Task.FromResult(new List<AttendanceMark>());

            // The codes are a line's own people and change only when the
            // allocation does, so the same line asks the same question
            // day after day. Hashed rather than spelled out: fifty
            // employee codes do not belong in a cache key, and a layout
            // change simply yields a different one.
            var scope = "codes:" + CodesKey(codes);

            return HeldByDayAsync(
                scope,
                utcDates,
                days => MarksAsync(
                    MarkCols + " where replacement_employee_code = any(@c)"
                             + " and attendance_date = any(@d)",
                    new NpgsqlParameter("c", codes),
                    new NpgsqlParameter("d", NpgsqlDbType.Array | NpgsqlDbType.TimestampTz)
                    {
                        Value = days,
                    }));
        }

        private static string CodesKey(string[] codes)
        {
            var ordered = string.Join(
                ",", codes.Select(c => c.ToUpperInvariant()).OrderBy(c => c, StringComparer.Ordinal));
            var hash = System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(ordered));
            return Convert.ToHexString(hash, 0, 8);
        }

        /// Drops one day. A correction to a day that has already closed
        /// shows up at once instead of within the window, and the other
        /// twenty-nine days of the month stay where they are.
        private static void Drop(DateTime utcDate)
        {
            if (_dayTokens.TryRemove(Utc(utcDate), out var token))
            {
                token.Cancel();
                token.Dispose();
            }
        }

        /// The interface's blunt instrument, for a caller that knows
        /// something changed and not which day. Rare: the write path
        /// drops the one day it touched.
        public void InvalidateCache()
        {
            foreach (var day in _dayTokens.Keys.ToList()) Drop(day);
        }

        public async Task<int> ApplyAsync(AttendancePlan plan, bool allowCreate)
        {
            if (plan.Rows.Count == 0) return 0;

            await using var conn = await _dataSource.OpenConnectionAsync();
            await using var tx = await conn.BeginTransactionAsync();

            // Which rows already exist, by the same key the Firestore path
            // uses: employee code (case-insensitively) plus layout number,
            // within this line/CC/date.
            var existing = new Dictionary<string, string>(StringComparer.Ordinal);
            await using (var read = new NpgsqlCommand(
                "select firebase_doc_id, employee_code, layout_no from public.attendance_transactions "
                + "where line_id = @l and cc_id = @c and attendance_date = @d", conn, tx))
            {
                read.Parameters.Add(new NpgsqlParameter("l", plan.LineId));
                read.Parameters.Add(new NpgsqlParameter("c", plan.CCId));
                read.Parameters.Add(Ts("d", plan.AttendanceDate));
                await using var r = await read.ExecuteReaderAsync();
                while (await r.ReadAsync())
                    existing[Key(r.GetString(1), r.IsDBNull(2) ? 1 : r.GetInt32(2))] = r.GetString(0);
            }

            var touched = 0;
            foreach (var item in plan.Rows)
            {
                var key = Key(item.EmployeeCode, item.LayoutNo);
                if (existing.TryGetValue(key, out var docId))
                {
                    await using var cmd = new NpgsqlCommand("""
                        update public.attendance_transactions set
                          attendance_status = @st,
                          replacement_employee_code = @rc,
                          replacement_employee_barcode = @rb,
                          replacement_employee_name = @rn,
                          layout_no = @ln,
                          balancing_layout_master_ids = @bi,
                          balancing_operation_names = @bn,
                          marked_date_time = @md,
                          marked_by = @mb
                        where firebase_doc_id = @doc
                        """, conn, tx);
                    Bind(cmd, item);
                    cmd.Parameters.Add(new NpgsqlParameter("doc", docId));
                    await cmd.ExecuteNonQueryAsync();
                }
                else
                {
                    if (!allowCreate)
                        throw new InvalidOperationException(
                            $"Attendance not found for employee {item.EmployeeCode} on "
                            + $"{plan.AttendanceDate:yyyy-MM-dd}. Use Save for new records.");

                    await using var cmd = new NpgsqlCommand("""
                        insert into public.attendance_transactions
                          (firebase_doc_id, zone_id, zone_name, line_id, line_name, cc_id, cc_no,
                           layout_no, layout_master_id, operation_id, operation_name, employee_code,
                           employee_name, designation, attendance_status,
                           replacement_employee_barcode, replacement_employee_code,
                           replacement_employee_name, balancing_layout_master_ids,
                           balancing_operation_names, attendance_date, marked_date_time, marked_by)
                        values (@doc,@zid,@zn,@lid,@lnm,@cc,@ccno,@ln,@lm,@op,@opn,@ec,@en,@des,
                                @st,@rb,@rc,@rn,@bi,@bn,@ad,@md,@mb)
                        """, conn, tx);
                    Bind(cmd, item);
                    // A row created here has no Firestore document. The id is
                    // synthesised, stable and obviously not a real Firestore
                    // id, so nothing can mistake it for one.
                    cmd.Parameters.Add(new NpgsqlParameter("doc",
                        string.IsNullOrWhiteSpace(item.FirestoreId)
                            ? $"supabase-att-{Guid.NewGuid():N}" : item.FirestoreId));
                    cmd.Parameters.Add(new NpgsqlParameter("zid", item.ZoneId));
                    cmd.Parameters.Add(new NpgsqlParameter("zn", item.ZoneName ?? ""));
                    cmd.Parameters.Add(new NpgsqlParameter("lid", item.LineId));
                    cmd.Parameters.Add(new NpgsqlParameter("lnm", item.LineName ?? ""));
                    cmd.Parameters.Add(new NpgsqlParameter("cc", item.CCId));
                    cmd.Parameters.Add(new NpgsqlParameter("ccno", item.CCNo ?? ""));
                    cmd.Parameters.Add(new NpgsqlParameter("lm", item.LayoutMasterId));
                    cmd.Parameters.Add(new NpgsqlParameter("op", item.OperationId));
                    cmd.Parameters.Add(new NpgsqlParameter("opn", item.OperationName ?? ""));
                    cmd.Parameters.Add(new NpgsqlParameter("ec", item.EmployeeCode ?? ""));
                    cmd.Parameters.Add(new NpgsqlParameter("en", item.EmployeeName ?? ""));
                    cmd.Parameters.Add(new NpgsqlParameter("des", item.Designation ?? ""));
                    cmd.Parameters.Add(Ts("ad", item.AttendanceDate));
                    await cmd.ExecuteNonQueryAsync();
                }
                touched++;
            }

            await tx.CommitAsync();

            // The one day this plan touched, and here rather than only
            // in the controller: a write that forgets to drop what is
            // held is a report that goes on showing the day as it was
            // before the correction, and the one place that cannot
            // forget is the one doing the writing.
            //
            // Marking today drops nothing, because today was never
            // held - which is why a morning of marking across every
            // line leaves the month's settled days untouched.
            Drop(plan.AttendanceDate);
            return touched;
        }

        /// The nine fields an update writes, bound identically for both the
        /// update and the insert so the two cannot drift apart.
        private static void Bind(NpgsqlCommand cmd, AttendanceTransaction item)
        {
            cmd.Parameters.Add(new NpgsqlParameter("st", item.AttendanceStatus ?? ""));
            cmd.Parameters.Add(new NpgsqlParameter("rc", NpgsqlDbType.Text)
            { Value = (object?)item.ReplacementEmployeeCode ?? DBNull.Value });
            cmd.Parameters.Add(new NpgsqlParameter("rb", NpgsqlDbType.Text)
            { Value = (object?)item.ReplacementEmployeeBarcode ?? DBNull.Value });
            cmd.Parameters.Add(new NpgsqlParameter("rn", NpgsqlDbType.Text)
            { Value = (object?)item.ReplacementEmployeeName ?? DBNull.Value });
            cmd.Parameters.Add(new NpgsqlParameter("ln", NpgsqlDbType.Integer)
            { Value = item.LayoutNo <= 0 ? DBNull.Value : item.LayoutNo });
            cmd.Parameters.Add(new NpgsqlParameter("bi", NpgsqlDbType.Array | NpgsqlDbType.Integer)
            { Value = (item.BalancingLayoutMasterIds ?? new List<int>()).ToArray() });
            cmd.Parameters.Add(new NpgsqlParameter("bn", NpgsqlDbType.Array | NpgsqlDbType.Text)
            { Value = (item.BalancingOperationNames ?? new List<string>()).ToArray() });
            cmd.Parameters.Add(Ts("md", item.MarkedDateTime));
            cmd.Parameters.Add(new NpgsqlParameter("mb", NpgsqlDbType.Text)
            { Value = (object?)item.MarkedBy ?? DBNull.Value });
        }

        private static string Key(string? employeeCode, int layoutNo) =>
            $"{(employeeCode ?? string.Empty).Trim().ToUpperInvariant()}|{NormalizeLayoutNo(layoutNo)}";
    }
}
