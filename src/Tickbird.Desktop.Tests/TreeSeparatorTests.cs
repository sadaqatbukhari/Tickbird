using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using Tickbird.Core.Data;
using Tickbird.Core.Navigation;
using Tickbird.Core.Settings;
using Tickbird.Desktop.Services;
using Tickbird.Desktop.ViewModels;
using Tickbird.Desktop.Views;

namespace Tickbird.Desktop.Tests;

/// <summary>Connections in the Object Explorer are set apart by a hairline, so collapsed ones read as separate rows.</summary>
public class TreeSeparatorTests
{
    private static TreeNodeViewModel Connection(string name, TreeNodeViewModel? group = null)
    {
        var node = new TreeNodeViewModel(name, NodeKind.Connection, group, new DatabaseConnection(name, name, "localhost", 8086, null, null));
        var db = new TreeNodeViewModel("telegraf", NodeKind.Database, node);
        db.Children.Add(new TreeNodeViewModel("cpu", NodeKind.Measurement, db));
        node.Children.Add(db);
        return node;
    }

    private static readonly Thickness Line = new(0, 1, 0, 0);

    private static Thickness LineOf(TreeView tree, TreeNodeViewModel node)
    {
        var item = tree.GetVisualDescendants().OfType<TreeViewItem>().Single(i => ReferenceEquals(i.DataContext, node));
        var root = item.GetVisualDescendants().OfType<Border>().First(b => b.Name == "PART_LayoutRoot");
        return root.BorderThickness;
    }

    [AvaloniaFact]
    public void EveryConnectionButTheFirst_HasALineAbove()
    {
        var app = new TickbirdApp(new SettingsStore(Path.Combine(Path.GetTempPath(), "tickbird-tree-" + Guid.NewGuid().ToString("N"), "s.json")));
        TickbirdApp.Current = app;
        var window = new MainWindow(app, showConnectionsOnStart: false) { Width = 900, Height = 600 };
        var vm = (MainWindowViewModel)window.DataContext!;

        var first = Connection("Local InfluxDB");
        var second = Connection("Staging TimescaleDB");
        var third = Connection("Elasticsearch cluster");
        second.IsExpanded = true;
        var group = new TreeNodeViewModel("PROD", NodeKind.Group);
        var grouped1 = Connection("prod-1", group);
        var grouped2 = Connection("prod-2", group);
        group.Children.Add(grouped1);
        group.Children.Add(grouped2);
        group.IsExpanded = true;
        foreach (var n in new[] { first, second, third, group }) vm.Nodes.Add(n);

        window.Show();
        window.UpdateLayout();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        var tree = window.FindControl<TreeView>("Tree")!;
        var target = Environment.GetEnvironmentVariable("INFLUX_SCREENSHOT_DIR");
        if (!string.IsNullOrEmpty(target))
        {
            Directory.CreateDirectory(target);
            window.CaptureRenderedFrame()?.Save(Path.Combine(target, "tree-separators.png"));
        }

        Assert.NotEqual(Line, LineOf(tree, first));
        Assert.Equal(Line, LineOf(tree, second));
        Assert.Equal(Line, LineOf(tree, third));
        Assert.Equal(Line, LineOf(tree, group));
        Assert.NotEqual(Line, LineOf(tree, grouped1));
        Assert.Equal(Line, LineOf(tree, grouped2));
        // The rows inside a connection have no line.
        Assert.NotEqual(Line, LineOf(tree, second.Children[0]));

        window.Close();
    }
}
