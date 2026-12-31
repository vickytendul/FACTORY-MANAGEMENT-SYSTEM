namespace FactoryManagementSystem.Entities
{
    /// One attendance row that names somebody standing in for somebody
    /// else: who was away, on which line, and who took the position.
    ///
    /// The five fields its readers actually use, out of the twenty-three
    /// an attendance row carries. It exists because both of them had
    /// been asking for the whole row - the Home Screen card for today,
    /// the direct block for every day of its range - to read four fields
    /// of the seventy-odd rows in five hundred that name a replacement.
    /// Wide, uncached, and on two screens that re-read themselves, it
    /// was a visible step in the database's egress.
    public sealed record CoverRow(
        DateTime Date,
        int LineId,
        /// The person who was away and is being covered for. Empty on a
        /// cover recorded against no particular person.
        string EmployeeCode,
        /// The person standing in.
        string ReplacementCode,
        string ReplacementName);
}
