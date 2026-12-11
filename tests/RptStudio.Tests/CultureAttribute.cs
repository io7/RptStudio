using System.Globalization;
using System.Reflection;
using Xunit.Sdk;

namespace RptStudio.Tests;

/// <summary>
/// Runs each test in the named culture, whatever the machine's. For tests that a file format or
/// an expression must not depend on the culture: nb-NO writes "−" (U+2212) for minus, a comma
/// for the decimal point and a no-break space between thousands.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class CultureAttribute(string name) : BeforeAfterTestAttribute
{
    private CultureInfo? previous;

    public override void Before(MethodInfo methodUnderTest)
    {
        previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(name);
    }

    public override void After(MethodInfo methodUnderTest)
    {
        if (previous != null) CultureInfo.CurrentCulture = previous;
    }
}
