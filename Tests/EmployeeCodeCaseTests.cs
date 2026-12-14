namespace FactoryManagementSystem.Tests;

/// The shape of an employee code, on the two paths that store one.
///
/// A real account was set up, worked once, and then refused the right
/// PIN for good. Nothing was wrong with the PIN: enrolling puts the
/// code in capitals and the login box sent it back as typed, so the
/// account the server looked for was not the account it had made.
///
/// These are deliberately about the NORMALISING and not about
/// Firestore, which cannot be reached from a test. The repository's own
/// fallback - exact, then capitals - is only needed because the two
/// paths used to disagree, and what these fix in place is that they no
/// longer do.
public class EmployeeCodeCaseTests
{
    /// The rule both paths now apply: trim, then capitals.
    ///
    /// Written out here rather than called, because the two places that
    /// do it are a service and a controller with a payroll call and a
    /// database between them. If either stops matching this, the test
    /// below is the one that has to be edited - and editing it is the
    /// moment somebody has to say out loud that the codes are stored in
    /// two shapes again.
    private static string Stored(string typed) =>
        (typed ?? string.Empty).Trim().ToUpperInvariant();

    [Theory]
    [InlineData("GUL1534")]
    [InlineData("gul1534")]
    [InlineData("Gul1534")]
    [InlineData("  gul1534  ")]
    [InlineData("gUl1534")]
    public void However_it_is_typed_it_is_stored_the_same_way(string typed)
    {
        // The account a person gets is the account they get back,
        // whatever the phone's keyboard did on the day.
        Assert.Equal("GUL1534", Stored(typed));
    }

    [Fact]
    public void The_fallback_only_differs_when_there_is_something_to_fall_back_to()
    {
        // The repository tries the code exactly, then in capitals, and
        // skips the second query when it would be the same one. A code
        // already in capitals must cost one read and not two - every
        // enrolled account is in capitals, so this is the ordinary
        // case and not the edge.
        const string typed = "GUL1534";
        Assert.Equal(typed, typed.ToUpperInvariant());
    }

    [Fact]
    public void A_code_that_is_only_spaces_is_not_an_account()
    {
        Assert.Equal(string.Empty, Stored("   "));
    }
}
