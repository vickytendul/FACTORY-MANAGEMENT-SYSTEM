using Google.Cloud.Firestore;

namespace FactoryManagementSystem.Entities
{
    /// The colours assigned to one CC, stored beside the CC rather than
    /// inside it.
    ///
    /// Deliberately its own Firestore collection (document id = CcId) and
    /// not a field on [CC]: CCs may live in Supabase, and adding a column
    /// there would make a cosmetic master a schema migration. Firestore is
    /// configured in every mode (the CC id counter already depends on it),
    /// so this works whichever store the CC itself is read from.
    [FirestoreData]
    public class CcColorAssignment
    {
        [FirestoreProperty]
        public int CcId { get; set; }

        /// Colour names, in the order the floor master entered them.
        /// Names only - the screen maps a name to a swatch, so no hex
        /// value has to be kept in step with it.
        [FirestoreProperty]
        public List<string> Colors { get; set; } = new();
    }
}
