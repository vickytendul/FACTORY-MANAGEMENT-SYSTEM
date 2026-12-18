using Google.Cloud.Firestore;

namespace FactoryManagementSystem.Entities
{
    /// One trainee learning one operation.
    ///
    /// This is the row on the trainer's sheet: who, on which line, on
    /// which CC, learning what, and how many pieces a day they are
    /// expected to reach. It is NOT a layout row - a trainee is
    /// deliberately outside the layout, and therefore outside OWE and
    /// the strength counts, because they are not yet a body the line can
    /// be judged on.
    ///
    /// A person learning a second operation gets a SECOND assignment
    /// rather than an edit to this one, so the days and the pieces
    /// behind each skill stay separate. [IsActive] false is how a stint
    /// ends - the record is kept, because how long somebody took to
    /// learn an operation is the one thing this whole module exists to
    /// answer later.
    [FirestoreData]
    public class TrainingAssignment
    {
        [FirestoreProperty]
        public string EmployeeCode { get; set; } = string.Empty;

        /// The name as it was when the trainee was added. Stored rather
        /// than looked up every time, so an old sheet still reads
        /// correctly, and so the page opens without a roster call.
        [FirestoreProperty]
        public string EmployeeName { get; set; } = string.Empty;

        [FirestoreProperty]
        public int LineId { get; set; }

        [FirestoreProperty]
        public string LineName { get; set; } = string.Empty;

        [FirestoreProperty]
        public int CcId { get; set; }

        [FirestoreProperty]
        public string CcNo { get; set; } = string.Empty;

        [FirestoreProperty]
        public string OperationName { get; set; } = string.Empty;

        /// Pieces a day a trained operator would make on this operation.
        ///
        /// Typed, not derived: SAM is held per CC for the whole garment,
        /// so there is no per-operation standard anywhere in this system
        /// to compute it from. Skill Update already takes its TargetQty
        /// the same way, by hand, from the person who knows.
        ///
        /// Efficiency is read against this, so a zero here means the
        /// percentage cannot be stated - and it is reported as unknown
        /// rather than as nought.
        [FirestoreProperty]
        public int DailyTarget { get; set; }

        /// Business day as yyyy-MM-dd. A string for the same reason
        /// ProductionEntry stores one: a Firestore DateTime is an
        /// instant, and a day on the floor is a date on a wall.
        [FirestoreProperty]
        public string StartDate { get; set; } = string.Empty;

        /// False once the trainee has finished with this operation. The
        /// row stays and still reports; it simply leaves the live sheet.
        [FirestoreProperty]
        public bool IsActive { get; set; } = true;

        /// Set when IsActive goes false, so "took 23 days" has an end as
        /// well as a beginning even after the daily rows stop.
        [FirestoreProperty]
        public string? CompletedDate { get; set; }

        [FirestoreProperty]
        public string CreatedBy { get; set; } = string.Empty;

        [FirestoreProperty]
        public DateTime CreatedAt { get; set; }

        [FirestoreProperty]
        public DateTime UpdatedAt { get; set; }
    }
}
