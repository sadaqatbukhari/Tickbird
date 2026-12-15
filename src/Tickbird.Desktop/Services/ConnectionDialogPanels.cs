using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Tickbird.Core.Providers;

namespace Tickbird.Desktop.Services;

/// <summary>The notes under the server fields, drawn from what the core library found (the test result has its own <see cref="ConnectionTestDialog"/>).</summary>
internal static class ConnectionDialogPanels
{
    private static readonly IBrush Ink = Brush.Parse("#17233F");
    private static readonly IBrush Muted = Brush.Parse("#7284A5");

    private static (IBrush Back, IBrush Fore, string Mark) Look(AdviceSeverity severity) => severity switch
    {
        AdviceSeverity.Error => (Brush.Parse("#FEECEB"), Brush.Parse("#B42318"), "✘"),
        AdviceSeverity.Warning => (Brush.Parse("#FFF4DB"), Brush.Parse("#8A5A00"), "⚠"),
        _ => (Brush.Parse("#EAF3FD"), Brush.Parse("#176FC1"), "ⓘ")
    };

    private static Border Note(string text, AdviceSeverity severity, string? name = null)
    {
        var (back, fore, mark) = Look(severity);
        return new Border
        {
            Name = name, Background = back, CornerRadius = new CornerRadius(5), Padding = new Thickness(9, 5),
            Child = new TextBlock { Text = mark + "  " + text, FontSize = 11.5, Foreground = fore, TextWrapping = TextWrapping.Wrap }
        };
    }

    /// <summary>Shows the notes of <see cref="ConnectionAdvisor"/> (errors, warnings, information).</summary>
    public static void RenderAdvice(StackPanel panel, IEnumerable<ConnectionAdvice> advice)
    {
        panel.Children.Clear();
        foreach (var note in advice) panel.Children.Add(Note(note.Message, note.Severity));
        panel.IsVisible = panel.Children.Count > 0;
    }
}
