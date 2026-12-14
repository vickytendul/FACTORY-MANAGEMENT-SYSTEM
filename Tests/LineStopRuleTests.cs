using FactoryManagementSystem.Services.Alerts;
using FactoryManagementSystem.Services.Production;

using Snapshot = FactoryManagementSystem.Services.Production
    .ProductionSnapshotRepository.Snapshot;

namespace StopRule;

/// The line-stopped rule, against the days that are awkward rather
/// than against a factory that is running normally.
///
/// Slots, from HourlyProduction.cs: 1 = 9-10, 2 = 10-11, 3 = 11-12,
/// 4 = 12-12:30, 5 = LUNCH, 6 = 1-1:30, 7 = 1:30-2:30.
///
/// The readings are RUNNING TOTALS, so an hour is the step between two
/// of them: 100 then 200 is an hour that made a hundred, and 200 then
/// 200 is an hour that made nothing.
public class StopRuleTests
{
    private static List<Snapshot> Day(params (int Slot, double Total)[] readings) =>
        readings
            .Select(r => new Snapshot(5, r.Slot, r.Total, 0, DateTime.Now))
            .ToList();

    private static double? Check(List<Snapshot> day, int slot) =>
        LineStopWatcher.DayTotalIfStopped(day, slot);

    [Fact]
    public void A_line_that_was_working_and_stops_is_reported()
    {
        var day = Day((1, 100), (2, 200), (3, 200));
        Assert.Equal(200, Check(day, 3));
    }

    [Fact]
    public void A_holiday_says_nothing()
    {
        // Every line reads nought all day. Without the "has produced
        // today" condition this is thirty lines times eight hours of
        // messages, on a day nobody is at work.
        var day = Day((1, 0), (2, 0), (3, 0));
        Assert.Null(Check(day, 3));
    }

    [Fact]
    public void A_line_that_never_started_has_not_stopped()
    {
        var day = Day((1, 0), (2, 0), (3, 0), (4, 0), (6, 0), (7, 0));
        Assert.Null(Check(day, 7));
    }

    [Fact]
    public void The_same_stop_is_not_reported_twice()
    {
        // Down since ten. Eleven o'clock is the same news, and the hour
        // after that is the same news again.
        var day = Day((1, 100), (2, 100), (3, 100));
        Assert.Equal(100, Check(day, 2));
        Assert.Null(Check(day, 3));
    }

    [Fact]
    public void Starting_again_and_stopping_again_is_reported_again()
    {
        var day = Day((1, 100), (2, 100), (3, 160), (4, 160));
        Assert.Equal(160, Check(day, 4));
    }

    [Fact]
    public void Lunch_is_never_a_stop()
    {
        var day = Day((3, 200), (4, 250), (5, 250));
        Assert.Null(Check(day, 5));
    }

    [Fact]
    public void A_line_that_does_not_come_back_from_lunch_is_reported()
    {
        // The case the rule exists for, and the one a naive "compare
        // with the hour before" misses: the hour before 1:00 IS lunch,
        // which legitimately made nothing, so the comparison has to
        // reach back past it to the half hour before lunch.
        var day = Day((3, 200), (4, 250), (5, 250), (6, 250));
        Assert.Equal(250, Check(day, 6));
    }

    [Fact]
    public void A_line_still_working_after_lunch_says_nothing()
    {
        var day = Day((3, 200), (4, 250), (5, 250), (6, 300));
        Assert.Null(Check(day, 6));
    }

    [Fact]
    public void The_first_hour_of_the_day_never_reports()
    {
        // Nothing made by ten is a line that has not started, which is
        // not the same thing as a line that has stopped.
        Assert.Null(Check(Day((1, 0)), 1));
        Assert.Null(Check(Day((1, 120)), 1));
    }

    [Fact]
    public void An_hour_with_no_reading_says_nothing()
    {
        // The vendor was unreachable at eleven. Nothing is known about
        // that hour, and nothing is not the same as nought.
        var day = Day((1, 100), (2, 200), (4, 200));
        Assert.Null(Check(day, 3));
    }

    [Fact]
    public void A_meter_that_goes_backwards_is_not_a_stop()
    {
        // A total that falls is the vendor being strange, not a line
        // standing still, and nobody should be woken for it.
        var day = Day((1, 100), (2, 90));
        Assert.Null(Check(day, 2));
    }

    [Fact]
    public void A_fraction_of_a_piece_still_counts_as_nothing()
    {
        // The readings are decimals off somebody else's meter. No line
        // makes a fifth of a garment in an hour.
        var day = Day((1, 100), (2, 200), (3, 200.2));
        Assert.Equal(200.2, Check(day, 3));
    }

    [Fact]
    public void The_slots_this_was_written_against_have_not_moved()
    {
        // Every expectation above is written in slot numbers. If the
        // floor's day is ever re-cut, these tests are reading a
        // different factory and this is the test that says so.
        Assert.Equal(10, ShiftSlots.All.Count);
        Assert.False(ShiftSlots.All.Single(s => s.Index == 5).Production);
        Assert.Equal(10, ShiftSlots.OpenEnded.Index);
    }
}
