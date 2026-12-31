using FactoryManagementSystem.Entities;
using Google.Cloud.Firestore;

namespace FactoryManagementSystem.Services.Attendance
{
    /// The Firestore attendance store - existing production behaviour,
    /// moved here rather than rewritten, so it stays a working rollback
    /// target.
    ///
    /// The two cached reads delegate to FirestoreService, which already owns
    /// the attendance cache and its version counter and is shared with the
    /// temporary bypass. Duplicating that here would give the two a way to
    /// disagree about what a write invalidated.
    public sealed class FirestoreAttendanceRepository : IAttendanceRepository
    {
        private readonly FirestoreService _firestore;

        public FirestoreAttendanceRepository(FirestoreService firestore) => _firestore = firestore;

        private static int NormalizeLayoutNo(int layoutNo) => layoutNo <= 0 ? 1 : layoutNo;

        public Task<List<AttendanceTransaction>> GetForLineDateAsync(int lineId, int ccId, DateTime utcDate)
            => _firestore.GetAttendanceForLineDateAsync(lineId, ccId, utcDate);

        public Task<List<AttendanceTransaction>> GetForDateAsync(DateTime utcDate)
            => _firestore.GetAttendanceForDateAsync(utcDate);

        /// A day at a time, which is what Firestore offers. The saving
        /// this method exists for is a Postgres one - one statement for
        /// a range, five columns of it - and there is nothing here to
        /// win: the store is not the one the factory reads any more.
        public async Task<List<CoverRow>> GetCoverRowsForDatesAsync(
            IEnumerable<DateTime> utcDates)
        {
            var found = new List<CoverRow>();
            foreach (var date in utcDates
                .Select(d => DateTime.SpecifyKind(d.Date, DateTimeKind.Utc))
                .Distinct())
            {
                foreach (var row in await _firestore
                    .GetAttendanceForDateAsync(date))
                {
                    var cover = (row.ReplacementEmployeeCode ?? string.Empty).Trim();
                    if (cover.Length == 0) continue;
                    found.Add(new CoverRow(
                        date,
                        row.LineId,
                        (row.EmployeeCode ?? string.Empty).Trim(),
                        cover,
                        (row.ReplacementEmployeeName ?? string.Empty).Trim()));
                }
            }
            return found;
        }

        public async Task<List<AttendanceTransaction>> GetByReplacementCodesAsync(
            DateTime utcDate, IEnumerable<string> replacementCodes)
        {
            var codes = replacementCodes
                .Where(c => !string.IsNullOrWhiteSpace(c))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var found = new List<AttendanceTransaction>();

            // Chunked at Firestore's WhereIn limit of 30.
            const int chunkSize = 30;
            for (int i = 0; i < codes.Count; i += chunkSize)
            {
                var chunk = codes.Skip(i).Take(chunkSize).Cast<object>().ToList();
                var snapshot = await _firestore.AttendanceTransactions
                    .WhereEqualTo(nameof(AttendanceTransaction.AttendanceDate), utcDate)
                    .WhereIn(nameof(AttendanceTransaction.ReplacementEmployeeCode), chunk)
                    .GetSnapshotAsync();
                found.AddRange(snapshot.Documents.Select(d => d.ConvertTo<AttendanceTransaction>()));
            }
            return found;
        }

        /// Firestore charges for documents and hands back whole ones
        /// whatever is asked for, so the narrowing that saves the
        /// Supabase path its bytes saves this one nothing. It maps to
        /// the same record anyway, because the two have to answer the
        /// same shape.
        public async Task<List<AttendanceMark>> GetForLineDatesAsync(
            int lineId, IEnumerable<DateTime> utcDates)
        {
            var dates = utcDates.Distinct().ToList();
            var found = new List<AttendanceMark>();

            const int chunkSize = 30;
            for (int i = 0; i < dates.Count; i += chunkSize)
            {
                var chunk = dates.Skip(i).Take(chunkSize).Cast<object>().ToList();
                var snapshot = await _firestore.AttendanceTransactions
                    .WhereIn(nameof(AttendanceTransaction.AttendanceDate), chunk)
                    .WhereEqualTo(nameof(AttendanceTransaction.LineId), lineId)
                    .GetSnapshotAsync();
                found.AddRange(snapshot.Documents
                    .Select(d => Mark(d.ConvertTo<AttendanceTransaction>())));
            }
            return found;
        }

        private static AttendanceMark Mark(AttendanceTransaction t) => new(
            t.FirestoreId,
            t.LineId,
            t.EmployeeCode,
            t.AttendanceStatus,
            t.ReplacementEmployeeCode,
            t.AttendanceDate,
            t.LayoutMasterId);

        /// The dates are applied here rather than in the query, because
        /// Firestore allows one WhereIn per query and the codes have it.
        /// The Supabase side bounds both in SQL, which is the whole point
        /// of the change; this keeps the legacy path answering the same
        /// thing.
        public async Task<List<AttendanceMark>> GetByReplacementCodesForDatesAsync(
            IEnumerable<string> replacementCodes, IEnumerable<DateTime> utcDates)
        {
            var codes = replacementCodes
                .Where(c => !string.IsNullOrWhiteSpace(c))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

            var wanted = new HashSet<DateTime>(
                utcDates.Select(d => DateTime.SpecifyKind(d.Date, DateTimeKind.Utc)));
            if (wanted.Count == 0) return new List<AttendanceMark>();

            var found = new List<AttendanceMark>();

            const int chunkSize = 30;
            for (int i = 0; i < codes.Count; i += chunkSize)
            {
                var chunk = codes.Skip(i).Take(chunkSize).Cast<object>().ToList();
                var snapshot = await _firestore.AttendanceTransactions
                    .WhereIn(nameof(AttendanceTransaction.ReplacementEmployeeCode), chunk)
                    .GetSnapshotAsync();
                found.AddRange(snapshot.Documents
                    .Select(d => d.ConvertTo<AttendanceTransaction>())
                    .Where(t => wanted.Contains(
                        DateTime.SpecifyKind(t.AttendanceDate.Date, DateTimeKind.Utc)))
                    .Select(Mark));
            }
            return found;
        }

        public void InvalidateCache() => _firestore.InvalidateAttendanceCache();

        public async Task<int> ApplyAsync(AttendancePlan plan, bool allowCreate)
        {
            if (plan.Rows.Count == 0) return 0;

            // One read for the whole save, then one batch. The row identity
            // is EmployeeCode + LayoutNo within the line/CC/date, which is
            // exactly what the controller keyed on before.
            var existing = await _firestore.GetAttendanceForLineDateAsync(
                plan.LineId, plan.CCId, plan.AttendanceDate);

            var byKey = new Dictionary<string, string>();
            foreach (var record in existing)
                byKey[BuildKey(record.EmployeeCode, record.LayoutNo)] = record.FirestoreId;

            var batch = _firestore.Db.StartBatch();
            foreach (var item in plan.Rows)
            {
                var key = BuildKey(item.EmployeeCode, item.LayoutNo);
                if (byKey.TryGetValue(key, out var docId))
                {
                    // The replacement fields and MarkedBy are genuinely
                    // nullable, and null is the value that must be stored -
                    // clearing a cover has to write null, not "". The
                    // null-forgiving marks are deliberate, not an oversight;
                    // this matches what the controller wrote before.
                    batch.Update(_firestore.AttendanceTransactions.Document(docId),
                        new Dictionary<string, object>
                        {
                            { nameof(AttendanceTransaction.AttendanceStatus), item.AttendanceStatus },
                            { nameof(AttendanceTransaction.ReplacementEmployeeCode), item.ReplacementEmployeeCode! },
                            { nameof(AttendanceTransaction.ReplacementEmployeeBarcode), item.ReplacementEmployeeBarcode! },
                            { nameof(AttendanceTransaction.ReplacementEmployeeName), item.ReplacementEmployeeName! },
                            { nameof(AttendanceTransaction.LayoutNo), item.LayoutNo },
                            // Written on every save, including when empty:
                            // clearing somebody's balancing has to erase it,
                            // not leave yesterday's entry in place.
                            { nameof(AttendanceTransaction.BalancingLayoutMasterIds), item.BalancingLayoutMasterIds },
                            { nameof(AttendanceTransaction.BalancingOperationNames), item.BalancingOperationNames },
                            { nameof(AttendanceTransaction.MarkedDateTime), item.MarkedDateTime },
                            { nameof(AttendanceTransaction.MarkedBy), item.MarkedBy! },
                        });
                }
                else
                {
                    if (!allowCreate)
                        throw new InvalidOperationException(
                            $"Attendance not found for employee {item.EmployeeCode} on "
                            + $"{plan.AttendanceDate:yyyy-MM-dd}. Use Save for new records.");

                    batch.Set(_firestore.AttendanceTransactions.Document(), item);
                }
            }

            await batch.CommitAsync();
            InvalidateCache();
            return plan.Rows.Count;
        }

        private static string BuildKey(string employeeCode, int layoutNo) =>
            $"{(employeeCode ?? string.Empty).Trim().ToUpperInvariant()}|{NormalizeLayoutNo(layoutNo)}";
    }
}
