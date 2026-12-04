using TriSoftic.GrowthEngine.Modules.Planning;

namespace TriSoftic.GrowthEngine.Tests.Unit;

public sealed class HolidayCalendarTests
{
    [Fact]
    public void A_run_date_more_than_a_week_away_is_called_prepare()
    {
        var today = new DateOnly(2026, 12, 4);
        Advice A(string date) => new("Run", "h", ["w"], date, 7, [], null, [], [], []);
        Assert.Equal("Prepare", AdvisorLogic.Settle(A("2026-12-20"), today).Verdict);
        Assert.Equal("Run", AdvisorLogic.Settle(A("2026-12-08"), today).Verdict);
    }

    [Fact]
    public void Reads_the_date_and_name_of_each_event()
    {
        var day = Assert.Single(GoogleHolidayCalendar.Parse("BEGIN:VCALENDAR\r\nBEGIN:VEVENT\r\nDTSTART;VALUE=DATE:20261225\r\nSUMMARY:Quaid-e-Azam Day\\, Christmas\r\nEND:VEVENT\r\nEND:VCALENDAR"));
        Assert.Equal(new DateOnly(2026, 12, 25), day.Date); Assert.Equal("Quaid-e-Azam Day, Christmas", day.Name);
    }
}
