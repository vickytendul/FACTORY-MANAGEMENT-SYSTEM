namespace FactoryManagementSystem.Services.Attendance
{
    /// One attendance row, as the summary walks actually read it.
    ///
    /// An AttendanceTransaction carries twenty-three columns - zone and
    /// line names, operation names, the person's name, the balancing
    /// arrays, who marked it and when. The OWE report wants six of them
    /// and throws the rest away in memory, having first paid to have
    /// them sent: on a plan billed for what the database SENDS, that is
    /// most of the bill for the biggest reader there is.
    ///
    /// A record of its own rather than a half-filled
    /// AttendanceTransaction, so the columns that are not read cannot be
    /// read by accident. A field nobody fetched should not be reachable
    /// as an empty string a year from now.
    ///
    /// [FirestoreId] is here for the dual-read comparison, which keys on
    /// it, and for nothing else.
    public sealed record AttendanceMark(
        string FirestoreId,
        int LineId,
        string EmployeeCode,
        string AttendanceStatus,
        string? ReplacementEmployeeCode,
        DateTime AttendanceDate,
        int LayoutMasterId);
}
