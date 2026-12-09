using System.Net;
using System.Net.Http;
using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Tickbird.Core.Data;
using Tickbird.Core.Navigation;
using Tickbird.Core.Providers;
using Tickbird.Core.Settings;
using Tickbird.Desktop.Services;
using Tickbird.Desktop.ViewModels;
using Tickbird.Desktop.Views;
using Tickbird.Desktop.Views.Requests;

namespace Tickbird.Desktop.Tests;

/// <summary>Elasticsearch in the app: editing documents of a search, the commands of the tree, and the cluster dashboard.</summary>
public sealed class ElasticsearchAdminDesktopTests : IDisposable
{
    private readonly string dir = Path.Combine(Path.GetTempPath(), "tickbird-es-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
    }

    private static void Pump() { for (var i = 0; i < 10; i++) Dispatcher.UIThread.RunJobs(); }

    private static DatabaseConnection Connection() =>
        new("es-1", "es-1", "localhost", 9200, "elastic", "pw", false) { Kind = DatabaseKind.Elasticsearch };

    // ------------------------------------------------------------------ editing documents

    private static ResultsView Results(string query)
    {
        var view = new ResultsView
        {
            Client = new ElasticsearchClient(Connection(), new Answers()), Database = ElasticsearchClient.IndicesGroup, Query = query
        };
        view.Show(new ResultSeries("hits (2 total)", new[] { "_index", "_id", "_score", "host" }, new Dictionary<string, string>(),
            new List<IList<object>> { new List<object> { "logs", "1", 1.0, "a" }, new List<object> { "logs", "2", 1.0, "b" } }));
        return view;
    }

    private static MenuItem Item(ResultsView view, string name) =>
        ((MenuFlyout)view.GetLogicalDescendants().OfType<Button>().Single(b => b.Name == "RecordActions").Flyout!).Items.OfType<MenuItem>().Single(i => i.Name == name);

    [AvaloniaFact]
    public void ASearch_OffersInsertEditAndDelete()
    {
        var view = Results("GET logs-2024.11.28/_search\n{ \"query\": { \"match_all\": {} } }");
        Assert.Equal("logs-2024.11.28", view.EditableTable);
        Assert.True(Item(view, "RecordInsert").IsVisible && Item(view, "RecordEdit").IsVisible && Item(view, "RecordDelete").IsVisible);
    }

    [AvaloniaTheory]
    [InlineData("SELECT * FROM logs")]
    [InlineData("GET _cat/indices")]
    public void SqlAndOtherRequests_CannotBeEdited(string query) => Assert.Null(Results(query).EditableTable);

    // ------------------------------------------------------------------ the tree

    private (MainWindow Window, MainWindowViewModel Vm, Answers Server, TreeNodeViewModel Indices, TreeNodeViewModel Index) Create()
    {
        var app = new TickbirdApp(new SettingsStore(Path.Combine(dir, "settings.json")));
        TickbirdApp.Current = app;
        var server = new Answers();
        var connection = Connection();
        app.ActiveClients.Add(new ElasticsearchClient(connection, server));
        var window = new MainWindow(app, showConnectionsOnStart: false);
        window.Show();
        var vm = (MainWindowViewModel)window.DataContext!;
        var root = new TreeNodeViewModel(connection.Name, NodeKind.Connection, null, connection);
        var indices = new TreeNodeViewModel(ElasticsearchClient.IndicesGroup, NodeKind.Database, root);
        var index = new TreeNodeViewModel("orders", NodeKind.Measurement, indices);
        indices.Children.Add(index);
        root.Children.Add(indices);
        vm.AddConnectionNode(root);
        return (window, vm, server, indices, index);
    }

    private static List<MenuItem> OpenMenu(MainWindow window, MainWindowViewModel vm, TreeNodeViewModel node)
    {
        for (var parent = node.Parent; parent != null; parent = parent.Parent) parent.IsExpanded = true;
        Pump();
        vm.SelectedNode = node;
        Pump();
        Assert.Same(node, vm.SelectedNode);
        var tree = window.FindControl<TreeView>("Tree")!;
        var menu = tree.ContextMenu!;
        tree.RaiseEvent(new ContextRequestedEventArgs());       // what a right click sends: the menu fills itself as it opens
        Pump();
        var items = menu.Items.OfType<MenuItem>().ToList();
        menu.Close();
        return items;
    }

    private static string Header(MenuItem item) => (string)item.Header!;

    [AvaloniaFact]
    public void AnIndex_HasTheIndexCommands_InItsMenu()
    {
        var (window, vm, _, _, index) = Create();
        try
        {
            var headers = OpenMenu(window, vm, index).Select(Header).ToList();
            foreach (var command in new[] { "Show Settings", "Show Stats", "Refresh Index", "Flush", "Clear Cache", "Force Merge…", "Add Alias…",
                         "Make Read-Only", "Make Writable", "Open Index", "Close Index", "Delete All Documents", "Delete Index" })
                Assert.Contains(command, headers);
            Assert.DoesNotContain("Drop Index", headers);          // the shared drop command stays hidden; Delete Index replaces it
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void TheIndicesGroup_OffersCreateIndex()
    {
        var (window, vm, _, indices, _) = Create();
        try { Assert.Contains("Create Index…", OpenMenu(window, vm, indices).Select(Header)); }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void RefreshIndex_RunsAtOnce_AndSaysSo()
    {
        var (window, vm, server, _, index) = Create();
        try
        {
            var refresh = OpenMenu(window, vm, index).Single(i => Header(i) == "Refresh Index");
            refresh.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Pump();
            Assert.Equal(("POST", "/orders/_refresh"), server.Requests.Single());
            Assert.Equal("Index orders was refreshed.", vm.Status);
            Assert.Empty(window.OwnedWindows);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void DeleteIndex_AsksForTheName_BeforeAnythingIsSent()
    {
        var (window, vm, server, _, index) = Create();
        try
        {
            var delete = OpenMenu(window, vm, index).Single(i => Header(i) == "Delete Index");
            delete.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Pump();
            var confirm = Assert.IsType<ConfirmByNameWindow>(Assert.Single(window.OwnedWindows));
            Assert.Empty(server.Requests);
            confirm.Close(false);
            Pump();
            Assert.Empty(server.Requests);
            Assert.Contains(index, index.Parent!.Children);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void OtherDatabases_HaveNoSuchCommands()
    {
        var (window, vm, _, _, _) = Create();
        try
        {
            var influx = new DatabaseConnection("i", "i", "localhost", 8086, null, null, false);
            var root = new TreeNodeViewModel("i", NodeKind.Connection, null, influx);
            var db = new TreeNodeViewModel("telegraf", NodeKind.Database, root);
            var cpu = new TreeNodeViewModel("cpu", NodeKind.Measurement, db);
            db.Children.Add(cpu);
            root.Children.Add(db);
            vm.AddConnectionNode(root);
            var headers = OpenMenu(window, vm, cpu).Select(Header).ToList();
            Assert.DoesNotContain("Delete Index", headers);
            Assert.DoesNotContain("Refresh Index", headers);
        }
        finally { window.Close(); }
    }

    // ------------------------------------------------------------------ the dashboard

    [AvaloniaFact]
    public async Task TheStatisticsView_ShowsCluster_Nodes_AndIndices()
    {
        var view = new StatsView { Client = new ElasticsearchClient(Connection(), new Answers()) };
        var host = new Window { Content = view, Width = 900, Height = 500 };
        host.Show();
        try
        {
            await view.ExecuteAsync();
            Pump();
            var categories = view.GetLogicalDescendants().OfType<ComboBox>().First();
            Assert.Equal(new[] { "Cluster", "Nodes", "Indices" }, categories.ItemsSource!.Cast<string>());
            Assert.Equal("Cluster", categories.SelectedItem);
        }
        finally { host.Close(); }
    }

    /// <summary>A small Elasticsearch: answers the dashboard and acknowledges every command, recording the requests.</summary>
    private sealed class Answers : HttpMessageHandler
    {
        public List<(string Method, string Path)> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = path switch
            {
                "/_cluster/health" => """{"cluster_name":"c","status":"green","number_of_nodes":1}""",
                "/_cluster/stats" => """{"indices":{"count":1,"docs":{"count":5}}}""",
                "/_cat/nodes" => """[{"name":"node-1"}]""",
                "/_cat/indices" => """[{"index":"orders","health":"green"}]""",
                _ => null
            };
            if (body == null)
            {
                Requests.Add((request.Method.Method, request.RequestUri.PathAndQuery));
                body = """{"acknowledged":true}""";
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }
}
