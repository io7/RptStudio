using System.Globalization;
using System.Reflection;
using Xunit.Sdk;

namespace RptStudio.Tests;

/// <summary>
/// Runs each test in the invariant culture, whatever the machine's. Dates and times on "use
/// system default" print in the printing machine's locale, and an invariant culture prints
/// en-US's formats, the text SP40 printed for these tests.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class InvariantCultureAttribute : BeforeAfterTestAttribute
{
    private CultureInfo? previous;

    public override void Before(MethodInfo methodUnderTest)
    {
        previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
    }

    public override void After(MethodInfo methodUnderTest)
    {
        if (previous != null) CultureInfo.CurrentCulture = previous;
    }
}
