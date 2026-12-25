using System.Globalization;
using RptStudio.VisualStudio;
using Xunit;

namespace RptStudio.Tests;

public sealed class FontSizeTextTests
{
    // VS Code reads a number box, which takes no thousands separator either.
    [Theory]
    [InlineData("en-US")]
    [InlineData("en-GB")]
    [InlineData("de-DE")]
    [InlineData("nb-NO")]
    public void ACommaAndAPeriodAreBothTheDecimalSign(string culture)
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
            foreach (var (text, expected) in new[] { ("10,5", 10.5), ("10.5", 10.5), (" 12 ", 12), ("1,05", 1.05), ("1.050", 1.05), ("255", 255) })
            {
                Assert.True(FontSizeText.TryRead(text, out double size), text);
                Assert.Equal(expected, size);
            }
            foreach (string text in new[] { "", "ten", "1.050,5", "1,050.5", "-3", "1e2", "10,5,5", "1 0" })
                Assert.False(FontSizeText.TryRead(text, out _), text);
        }
        finally { CultureInfo.CurrentCulture = previous; }
    }
}
