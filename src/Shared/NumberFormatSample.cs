using System;
using System.Globalization;

namespace RptStudio;

internal static class NumberFormatSample
{
    internal static string SystemDefault => Format(false, "1", true, true, 2, 9, ",", ".");

    internal static string Format(bool suppressZero, string negative, bool thousands, bool leadingZero,
        int decimals, int rounding, string thousandsSymbol, string decimalSymbol,
        string currencySymbolType = "0", string currencySymbol = "", bool signOutsideSymbol = false)
    {
        // SAP previews the same negative value at every precision in the Number tab.
        const decimal sample = 55555.555555555555m;
        decimals = Math.Max(0, Math.Min(10, decimals));
        int places = Math.Min(decimals, 11 - rounding);
        decimal unit = places < 0 ? (decimal)Math.Pow(10, -places) : 1m;
        decimal value = decimal.Round(sample / unit, Math.Max(0, places), MidpointRounding.AwayFromZero) * unit;
        if (value == 0 && suppressZero) return "";

        string[] parts = value.ToString((thousands ? "N" : "F") + decimals, CultureInfo.InvariantCulture).Split('.');
        string integer = value == 0 && !leadingZero && decimals > 0 ? "" : parts[0].Replace(",", thousandsSymbol);
        string text = decimals == 0 ? integer : integer + decimalSymbol + parts[1];
        bool hasSymbol = currencySymbolType is "1" or "2" && !string.IsNullOrEmpty(currencySymbol);
        string inner = hasSymbol && signOutsideSymbol ? currencySymbol + text : text;
        string signed = value == 0 ? inner : negative switch
        {
            "0" => inner,
            "2" => inner + "-",
            "3" => "(" + inner + ")",
            _ => "-" + inner
        };
        return hasSymbol && !signOutsideSymbol ? currencySymbol + signed : signed;
    }
}
