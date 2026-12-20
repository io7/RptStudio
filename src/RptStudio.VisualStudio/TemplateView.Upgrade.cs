using System.Windows;
using System.Windows.Controls;

namespace RptStudio.VisualStudio;

internal sealed partial class TemplateView
{
    internal static bool ConfirmUpgrade(string name, UpgradeReview review)
    {
        const string id = "RptStudioUpgrade";
        var (window, body, next, _) = ParameterDialog(Application.Current?.MainWindow,
            "Create an editable copy of " + name + "?", id, 570, 440,
            review.HasLosses ? "Accept losses and choose file…" : "Choose new file…");
        var summary = Named(new TextBlock { Text = review.Detail, TextWrapping = TextWrapping.Wrap },
            review.Detail, id + "Details");
        UseDesignerTextColor(summary);
        body.Children.Add(summary);
        next.Click += (_, _) => window.DialogResult = true;
        return window.ShowDialog() == true;
    }
}
