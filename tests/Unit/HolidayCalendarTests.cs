using TriSoftic.GrowthEngine.Modules.Planning;

namespace TriSoftic.GrowthEngine.Tests.Unit;

public sealed class HolidayCalendarTests
{
    [Fact]
    public void Reads_the_date_and_name_of_each_event()
    {
        var day = Assert.Single(GoogleHolidayCalendar.Parse("BEGIN:VCALENDAR\r\nBEGIN:VEVENT\r\nDTSTART;VALUE=DATE:20261225\r\nSUMMARY:Quaid-e-Azam Day\\, Christmas\r\nEND:VEVENT\r\nEND:VCALENDAR"));
        Assert.Equal(new DateOnly(2026, 12, 25), day.Date); Assert.Equal("Quaid-e-Azam Day, Christmas", day.Name);
    }
}
