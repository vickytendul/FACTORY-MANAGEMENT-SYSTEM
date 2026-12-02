namespace FactoryManagementSystem.Entities
{
    /// What one line is meant to make on one day.
    ///
    /// Pieces, because the floor plans in garments and every other
    /// figure on these screens - earned minutes, OWE, the sheet itself -
    /// is derived from a piece count rather than the other way round.
    ///
    /// One per line per day, enforced by the table rather than by
    /// people being careful: a plan is set in the morning and corrected
    /// twice before lunch, and every correction has to replace the
    /// figure instead of sitting beside it.
    public class LineTarget
    {
        public int Id { get; set; }

        public DateTime TargetDay { get; set; }

        public int LineId { get; set; }

        /// The name as it was when the plan was set, so an old plan
        /// still reads correctly after a line is renamed.
        public string LineName { get; set; } = string.Empty;

        /// Null when no plan was entered. Not zero - zero is a real plan
        /// on a line that is not running.
        public int? Target { get; set; }

        /// Days this line has run, as the FLOOR counts them.
        ///
        /// Typed beside the plan rather than derived from attendance.
        /// The two answers are not always the same one, and this sheet
        /// is read against the floor's: a day half the line sat out, a
        /// day run on overtime, a day the vendor filed late. The person
        /// filling in the plan knows which of those happened.
        ///
        /// Null means nothing was entered, which is not nought.
        public int? NoOfDays { get; set; }

        /// Pieces loaded onto the line that day, as the floor enters
        /// them.
        ///
        /// In pieces like [Target], so the sheet can read loading,
        /// target and production across one row in the same unit.
        /// Loaded with 1,200 against a plan of 1,000 having made 860 is
        /// three figures that mean something together and nothing
        /// apart.
        ///
        /// Null means nothing was entered. Nought is a real answer -
        /// a line can be loaded with nothing - so the two cannot share
        /// a value.
        public int? Loading { get; set; }

        public string EnteredByCode { get; set; } = string.Empty;
        public string EnteredByName { get; set; } = string.Empty;

        /// When it was last set - which is not when the row was made. A
        /// plan corrected at eleven is a different fact from one set at
        /// nine and left alone.
        public DateTime UpdatedAt { get; set; }
    }
}
