using Xunit;
using static RptStudio.Tests.CrewReport;

namespace RptStudio.Tests;

public sealed class LocalDateReadTests
{
    private static async Task<string> Read(string value)
    {
        var report = Formula(New, "String", "WhileReadingRecords; " + value);
        var (text, warnings) = await PrintAsync(report, rows: Rows().Take(1));
        Assert.Empty(warnings);
        return text;
    }

    [Theory, Culture("nb-NO")]
    [InlineData("ToText(DateTime(2026, 3, 5, 13, 30, 7))", "2026-03-05 13:30:07")]
    [InlineData("\"\" & DateTime(2026, 3, 5, 13, 30, 7)", "2026-03-05 13:30:07")]
    [InlineData("\"05.03.2026 13:30\"", "2026-03-05 13:30:00")]
    [InlineData("\"29.02.2024 9:04PM\"", "2024-02-29 21:04:00")]
    [InlineData("\"2026-03-05 13:30\"", "2026-03-05 13:30:00")]
    public async Task NorwegianDateTextKeepsItsTime(string input, string expected) =>
        Assert.Equal(expected + " K0", await Read($"ToText(CDateTime({input}), \"yyyy-MM-dd HH:mm:ss\")"));

    [Theory, Culture("en-GB")]
    [InlineData("ToText(Date(2026, 3, 5))", "2026-03-05")]
    [InlineData("\"25/12/2026\"", "2026-12-25")]
    [InlineData("\"12/25/2026\"", "2026-12-25")]
    [InlineData("\"2026-03-05\"", "2026-03-05")]
    public async Task ADayFirstShortDateTakesPrecedenceOverTheFallback(string input, string expected) =>
        Assert.Equal(expected + " K0", await Read($"ToText(CDate({input}), \"yyyy-MM-dd\")"));

    [Fact, Culture("en-GB")]
    public async Task TheDayAndMonthOfATimestampStayInOrder() =>
        Assert.Equal("2026-03-05 07:08:09 K0",
            await Read("ToText(CDateTime(ToText(DateTime(2026, 3, 5, 7, 8, 9))), \"yyyy-MM-dd HH:mm:ss\")"));

    [Fact, Culture("nb-NO")]
    public async Task APrintedTimestampPassesBothDateChecks() =>
        Assert.Equal("date K0", await Read("If IsDate(\"05.03.2026 13:30:00\") And IsDateTime(\"05.03.2026 13:30:00\") Then \"date\" Else \"invalid\""));

    [Theory, Culture("en-US")]
    [InlineData("05.03.2026 13:30", "2026-05-03 13:30")]
    [InlineData("12/25/2026 1:30PM", "2026-12-25 13:30")]
    [InlineData("2026-03-05 13:30", "2026-03-05 13:30")]
    public async Task TheDefaultCultureReadsTimestampsWithPeriodsSlashesOrDashes(string input, string expected) =>
        Assert.Equal(expected + " K0",
            await Read($"If IsDateTime(\"{input}\") Then ToText(CDateTime(\"{input}\"), \"yyyy-MM-dd HH:mm\") Else \"invalid\""));

    [Theory, Culture("nb-NO")]
    [InlineData("31.02.2026 13:30")]
    [InlineData("05.03.2026 13:60")]
    [InlineData("05.03.2026 13:00 14:00")]
    public async Task ALocalizedTimestampNeedsARealDateAndTime(string input) =>
        Assert.Equal("invalid K0", await Read($"If IsDateTime(\"{input}\") Then \"date\" Else \"invalid\""));
}
