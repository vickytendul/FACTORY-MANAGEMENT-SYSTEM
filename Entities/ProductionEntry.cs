using Google.Cloud.Firestore;

namespace FactoryManagementSystem.Entities
{
    /// How one colour of one CC was split out of the line's production on
    /// one day.
    ///
    /// The vendor's Sewing Production Report owns the line total - this
    /// record never adds to it, it only says which colour the pieces came
    /// from. That is why [OkQty] and [RejQty] are stored per colour and
    /// the day's line figure is always read from the vendor.
    [FirestoreData]
    public class ProductionEntry
    {
        /// Business day as yyyy-MM-dd, a string on purpose: a Firestore
        /// DateTime is an instant, and a production day is a date on a
        /// factory wall, not midnight UTC.
        [FirestoreProperty]
        public string EntryDate { get; set; } = string.Empty;

        [FirestoreProperty]
        public int LineId { get; set; }

        [FirestoreProperty]
        public string LineName { get; set; } = string.Empty;

        [FirestoreProperty]
        public int CcId { get; set; }

        [FirestoreProperty]
        public string CcNo { get; set; } = string.Empty;

        [FirestoreProperty]
        public string Color { get; set; } = string.Empty;

        [FirestoreProperty]
        public double OkQty { get; set; }

        [FirestoreProperty]
        public double RejQty { get; set; }

        [FirestoreProperty]
        public string EnteredBy { get; set; } = string.Empty;

        [FirestoreProperty]
        public DateTime UpdatedAt { get; set; }
    }
}
