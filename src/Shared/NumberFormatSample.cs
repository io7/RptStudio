using System;
using System.Globalization;

namespace RptStudio;

internal static class NumberFormatSample
{
    internal static string Format(bool suppressZero, string negative, bool thousands, bool leadingZero,
        int decimals, int rounding, string thousandsSymbol, string decimalSymbol,
        string currencySymbolType = "0", string currencySymbol = "", string currencyPosition = "0",
        bool reverseSign = false, string? zeroValueString = null)
    {
        // SAP previews the same negative value at every precision in the Number tab.
        const decimal sample = 55555.555555555555m;
        decimals = Math.Max(0, Math.Min(10, decimals));
        int places = Math.Min(decimals, 11 - rounding);
        decimal unit = places < 0 ? (decimal)Math.Pow(10, -places) : 1m;
        decimal value = decimal.Round(sample / unit, Math.Max(0, places), MidpointRounding.AwayFromZero) * unit;
        bool hasSymbol = currencySymbolType is "1" or "2" && !string.IsNullOrEmpty(currencySymbol);
        bool leading = currencyPosition is not ("2" or "3");
        bool signOutside = currencyPosition is "1" or "3";
        string WithSymbol(string body) => leading ? currencySymbol + body : body + currencySymbol;
        if (value == 0)
        {
            if (suppressZero) return "";
            if (zeroValueString != null && zeroValueString != "<Default Format>")
                return hasSymbol ? WithSymbol(zeroValueString) : zeroValueString;
        }

        string[] parts = value.ToString((thousands ? "N" : "F") + decimals, CultureInfo.InvariantCulture).Split('.');
        string integer = value == 0 && !leadingZero && decimals > 0 ? "" : parts[0].Replace(",", thousandsSymbol);
        string text = decimals == 0 ? integer : integer + decimalSymbol + parts[1];
        if (value == 0 || reverseSign) return hasSymbol ? WithSymbol(text) : text;
        string inner = hasSymbol && signOutside ? WithSymbol(text) : text;
        string signed = negative switch
        {
            "0" => inner,
            "2" => inner + "-",
            "3" => "(" + inner + ")",
            _ => "-" + inner
        };
        return hasSymbol && !signOutside ? WithSymbol(signed) : signed;
    }
}
