using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Tickbird.Core.Providers;

namespace Tickbird.Desktop.Services;

/// <summary>
/// The result of Test connection, in its own dialog over the connection editor: a header that says whether it worked,
/// every step of the test with its detail and time, the hint of a failure, and on success the databases found to pick from.
/// It opens at once with a progress bar and is filled in when the test is done; closing it cancels the test.
/// </summary>
public sealed class ConnectionTestDialog : Window
{
    private static readonly IBrush Ink = Brush.Parse("#17233F");
    private static readonly IBrush Muted = Brush.Parse("#7284A5");
    private static readonly IBrush Green = Brush.Parse("#0F6E3A");
    private static readonly IBrush GreenBack = Brush.Parse("#E7F6EC");
    private static readonly IBrush Red = Brush.Parse("#B42318");
    private static readonly IBrush RedBack = Brush.Parse("#FEECEB");
    private static readonly IBrush Blue = Brush.Parse("#176FC1");
    private static readonly IBrush BlueBack = Brush.Parse("#EAF3FD");

    private readonly CancellationTokenSource cancel = new();
    private readonly StackPanel body = new() { Spacing = 14 };

    public ConnectionTestDialog(string subject)
    {
        Name = "ConnectionTestDialog";
        Title = "Test connection";
        Width = 460;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Brushes.White;
        Foreground = Ink;
        if (Icons.Get("Connection") is { } icon) Icon = new WindowIcon(icon);

        var close = new Button { Name = "ConnectionTestClose", Content = "Close", MinWidth = 88, IsDefault = true, IsCancel = true, HorizontalContentAlignment = HorizontalAlignment.Center };
        close.Classes.Add("primary");
        close.Click += (_, _) => Close();
        Closed += (_, _) => cancel.Cancel();

        var footer = new Border
        {
            BorderBrush = TickbirdTheme.Line, BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(24, 14),
            Child = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Children = { close } }
        };
        var panel = new DockPanel();
        DockPanel.SetDock(footer, Dock.Bottom);
        panel.Children.Add(footer);
        panel.Children.Add(new ScrollViewer { Content = new Border { Padding = new Thickness(24, 20, 24, 18), Child = body }, MaxHeight = 560 });
        Content = panel;

        body.Children.Add(Header("…", BlueBack, Blue, "Testing the connection…", subject, "ConnectionTestBusy"));
        body.Children.Add(new ProgressBar { IsIndeterminate = true, Height = 4, MinHeight = 4 });
    }

    /// <summary>Cancelled when the dialog is closed, so a test still running stops.</summary>
    public CancellationToken Cancellation => cancel.Token;

    /// <summary>A problem found before anything was tried (a blank host, the HTTP port), or a test that broke.</summary>
    public void ShowProblem(string problem)
    {
        body.Children.Clear();
        body.Children.Add(Header("✘", RedBack, Red, "Cannot test the connection", problem, "ConnectionTestFailure"));
    }

    /// <summary>The steps of the test; on success also the databases found, which fill the editor's Database box.</summary>
    public void ShowReport(DiagnosticReport report, DatabaseProfile profile, TextBox database)
    {
        body.Children.Clear();
        var version = string.IsNullOrWhiteSpace(report.Version) ? profile.DisplayName : report.Version;
        body.Children.Add(report.Success
            ? Header("✔", GreenBack, Green, "Connected", $"{version} · {report.Latency.TotalMilliseconds:0} ms", "ConnectionTestSuccess")
            : Header("✘", RedBack, Red, "Connection failed", report.Steps.FirstOrDefault(s => s.Status == StepStatus.Failed)?.Name is { } failed ? $"Failed at: {failed}" : "", "ConnectionTestFailure"));

        if (!report.Success && !string.IsNullOrWhiteSpace(report.Hint))
            body.Children.Add(new Border
            {
                Name = "ConnectionTestHint", Background = BlueBack, CornerRadius = new CornerRadius(6), Padding = new Thickness(12, 9),
                Child = new TextBlock { Text = "ⓘ  " + report.Hint, Foreground = Blue, FontSize = 12, TextWrapping = TextWrapping.Wrap }
            });

        if (report.Success && profile.UsesDatabaseName && report.Databases.Count > 0) body.Children.Add(DatabasePicker(report, database));
        body.Children.Add(Steps(report));
    }

    private static Control Header(string mark, IBrush back, IBrush fore, string title, string detail, string name)
    {
        var badge = new Border
        {
            Width = 40, Height = 40, CornerRadius = new CornerRadius(20), Background = back, VerticalAlignment = VerticalAlignment.Top,
            Child = new TextBlock { Text = mark, Foreground = fore, FontSize = 18, FontWeight = FontWeight.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
        };
        var text = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center, Children =
        {
            new TextBlock { Text = title, FontSize = 16, FontWeight = FontWeight.SemiBold, Foreground = Ink },
        } };
        if (!string.IsNullOrWhiteSpace(detail))
            text.Children.Add(new TextBlock { Text = detail, FontSize = 12, Foreground = mark == "✘" ? fore : Muted, TextWrapping = TextWrapping.Wrap });
        var grid = new Grid { Name = name, ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 14 };
        grid.Children.Add(badge);
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);
        return grid;
    }

    private static Control Steps(DiagnosticReport report)
    {
        var list = new Grid { Name = "ConnectionTestSteps", ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto"), ColumnSpacing = 10, RowSpacing = 8 };
        foreach (var step in report.Steps)
        {
            var row = list.RowDefinitions.Count;
            list.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var (mark, color) = step.Status switch
            {
                StepStatus.Ok => ("✔", Green),
                StepStatus.Failed => ("✘", Red),
                _ => ("○", Muted)
            };
            Add(list, row, 0, new TextBlock { Text = mark, Foreground = color, FontSize = 12, FontWeight = FontWeight.SemiBold });
            Add(list, row, 1, new TextBlock { Text = step.Name, FontSize = 12, Foreground = step.Status == StepStatus.Skipped ? Muted : Ink, FontWeight = FontWeight.SemiBold });
            Add(list, row, 2, new TextBlock
            {
                Text = step.Detail, FontSize = 12, TextWrapping = TextWrapping.Wrap,
                Foreground = step.Status == StepStatus.Failed ? Red : Muted
            });
            if (step.Status == StepStatus.Ok && step.Elapsed > TimeSpan.Zero)
                Add(list, row, 3, new TextBlock { Text = $"{step.Elapsed.TotalMilliseconds:0} ms", FontSize = 11, Foreground = Muted, HorizontalAlignment = HorizontalAlignment.Right });
        }
        return new StackPanel { Spacing = 8, Children =
        {
            new TextBlock { Text = "STEPS", FontSize = 10, FontWeight = FontWeight.SemiBold, Foreground = Muted },
            new Border
            {
                BorderBrush = Brush.Parse("#D4DFEC"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6),
                Padding = new Thickness(12, 10), Child = list
            }
        } };
    }

    private static void Add(Grid grid, int row, int column, Control control)
    {
        Grid.SetRow(control, row);
        Grid.SetColumn(control, column);
        control.VerticalAlignment = VerticalAlignment.Top;
        grid.Children.Add(control);
    }

    private static Control DatabasePicker(DiagnosticReport report, TextBox database)
    {
        var choices = new List<string> { "(all databases)" };
        choices.AddRange(report.Databases);
        var picker = new ComboBox
        {
            Name = "ConnectionTestDatabases", ItemsSource = choices, HorizontalAlignment = HorizontalAlignment.Stretch,
            SelectedIndex = Math.Max(0, choices.IndexOf(database.Text ?? ""))
        };
        picker.SelectionChanged += (_, _) =>
        {
            if (picker.SelectedIndex < 0) return;
            database.Text = picker.SelectedIndex == 0 ? "" : choices[picker.SelectedIndex];
        };
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 10 };
        row.Children.Add(new TextBlock { Text = $"Found {report.Databases.Count} databases. Use", FontSize = 12, Foreground = Ink, VerticalAlignment = VerticalAlignment.Center });
        Grid.SetColumn(picker, 1);
        row.Children.Add(picker);
        return row;
    }
}
