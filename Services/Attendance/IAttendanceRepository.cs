using FactoryManagementSystem.Entities;

namespace FactoryManagementSystem.Services.Attendance
{
    /// Every AttendanceTransaction read and write, behind one interface so
    /// the store can be swapped without the controllers - or the JSON they
    /// return - noticing.
    ///
    /// Identity is the Firestore DOCUMENT id, carried on
    /// AttendanceTransaction.FirestoreId. AttendanceId is 0 on every row in
    /// Firebase and is deliberately not stored, exactly as TransactionId is
    /// not stored for layout rows.
    public interface IAttendanceRepository
    {
        /// Attendance for one line/CC/date. Cached on the Firestore path.
        Task<List<AttendanceTransaction>> GetForLineDateAsync(int lineId, int ccId, DateTime utcDate);

        /// The whole factory's attendance for one date. Cached on the
        /// Firestore path.
        Task<List<AttendanceTransaction>> GetForDateAsync(DateTime utcDate);

        /// Rows on ANY line for that date naming one of these employees as
        /// the replacement - who is standing in for somebody today.
        Task<List<AttendanceTransaction>> GetByReplacementCodesAsync(
            DateTime utcDate, IEnumerable<string> replacementCodes);

        /// One line's rows across a range of dates. Used by the Line Summary
        /// "borrowed in" half.
        ///
        /// An [AttendanceMark] and not the whole row: these two are the
        /// reports' readers and the reports read six columns of
        /// twenty-three. See AttendanceMark.
        Task<List<AttendanceMark>> GetForLineDatesAsync(int lineId, IEnumerable<DateTime> utcDates);

        /// Rows on any line, across these dates, naming one of these
        /// employees as the replacement. The Line Summary "lent out" half.
        ///
        /// It was unbounded by date, which matched the Firestore query it
        /// replaced and cost a great deal more here: both callers throw
        /// away every row outside the range they asked about, so every
        /// line's lent-out pass was reading the whole history of those
        /// codes to use a fortnight of it. Sixty-eight thousand calls
        /// against the widest table in the database.
        Task<List<AttendanceMark>> GetByReplacementCodesForDatesAsync(
            IEnumerable<string> replacementCodes, IEnumerable<DateTime> utcDates);

        /// Who stood in on a line, by day, over a range: the employee
        /// codes and nothing else.
        ///
        /// One statement for the whole range, two columns, and only the
        /// rows that name a replacement - which on a normal day is
        /// seventy-odd out of five hundred.
        ///
        /// It exists because the obvious way cost far too much. The
        /// direct block wanted the cover codes and called
        /// [GetForDateAsync] once per day of its range: twenty-three
        /// columns of every attendance row of every day, names and
        /// arrays included, uncached, to read one field. A month view
        /// is thirty of those reads in one request, and the OWE page
        /// re-reads itself while it is open. It put six megabytes on
        /// the wire per request and showed up the same afternoon as a
        /// step in the database's egress.
        ///
        /// The lesson is the one above it: a query written for the
        /// field you want, not the row it sits in.
        Task<Dictionary<DateTime, HashSet<string>>> GetCoverCodesForDatesAsync(
            IEnumerable<DateTime> utcDates);

        void InvalidateCache();

        /// Applies one line/CC/date's attendance as a unit: rows that
        /// already exist are updated, the rest are created. Returns how many
        /// rows were touched.
        ///
        /// `allowCreate` is the Save/Update distinction the controller
        /// already makes - Update must refuse to invent a row that is not
        /// there, and says which employee was missing.
        Task<int> ApplyAsync(AttendancePlan plan, bool allowCreate);
    }

    /// One line/CC/date's worth of attendance, resolved by the caller.
    ///
    /// Grouped rather than applied row by row for the same reason the layout
    /// allocation plan is: the whole save is one all-or-nothing unit, so a
    /// failure partway cannot leave half a line marked.
    public sealed record AttendancePlan(
        int LineId,
        int CCId,
        DateTime AttendanceDate,
        IReadOnlyList<AttendanceTransaction> Rows);
}
