using Google.Cloud.Firestore;

namespace FactoryManagementSystem.Entities
{
    /// What one trainee made on one day, on one assignment.
    ///
    /// The whole sheet is built from these: "No of days" is how many of
    /// these rows there are, "Tot produ" is their sum, and efficiency is
    /// that sum against the assignment's daily target times those days.
    /// Nothing is kept as a running total on the assignment itself - a
    /// stored total and the rows behind it drift apart the first time a
    /// day is corrected, and the rows are the ones that can be checked.
    ///
    /// A day with no row is a day the trainee did not work, and it
    /// counts for nothing in either half of the efficiency. That is why
    /// "No of days" is counted from the rows rather than from the
    /// calendar since StartDate: a fortnight with four days off is ten
    /// days of learning, not fourteen.
    [FirestoreData]
    public class TrainingDailyOutput
    {
        /// The assignment this day belongs to - its Firestore document
        /// id. A trainee learning two operations has two assignments,
        /// and a day's pieces belong to exactly one of them.
        [FirestoreProperty]
        public string AssignmentId { get; set; } = string.Empty;

        /// Business day as yyyy-MM-dd, a string on purpose - see
        /// TrainingAssignment.StartDate.
        [FirestoreProperty]
        public string EntryDate { get; set; } = string.Empty;

        /// Pieces made that day. Zero is a real answer - a day at the
        /// machine that produced nothing is not the same as a day off,
        /// and it should pull the average down.
        [FirestoreProperty]
        public int Qty { get; set; }

        [FirestoreProperty]
        public string EnteredBy { get; set; } = string.Empty;

        [FirestoreProperty]
        public DateTime UpdatedAt { get; set; }
    }
}
