using System.Globalization;
using Xunit;

namespace RptStudio.Tests;

public sealed class ProcessCultureTests
{
    // CI runs the suite a second time with LC_ALL=nb_NO.UTF-8 and names the culture it expects in
    // RPTSTUDIO_TEST_CULTURE. Without ICU, .NET would run that pass in the invariant culture and
    // test nothing new.
    [Fact]
    public void TheSuiteRunsInTheCultureCiAskedFor()
    {
        string? expected = Environment.GetEnvironmentVariable("RPTSTUDIO_TEST_CULTURE");
        if (string.IsNullOrEmpty(expected)) return;
        Assert.Equal(expected, CultureInfo.CurrentCulture.Name);
    }
}
