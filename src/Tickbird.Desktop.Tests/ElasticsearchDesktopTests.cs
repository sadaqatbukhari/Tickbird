using System.Net;
using System.Net.Http;
using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Tickbird.Core.Data;
using Tickbird.Core.Providers;
using Tickbird.Core.Settings;
using Tickbird.Desktop.Services;
using Tickbird.Desktop.Views.Requests;

namespace Tickbird.Desktop.Tests;

/// <summary>Elasticsearch in the app: the connection dialog (API key or password, skip TLS) and the query tab's Convert to Query DSL.</summary>
public class ElasticsearchDesktopTests
{
    private static async Task<(Window Owner, FormDialog Dialog, Task<DatabaseConnection?> Result)> Open(DatabaseConnection? existing)
    {
        var owner = new Window();
        owner.Show();
        var result = TickbirdDialogs.ConnectionAsync(owner, existing, new TickbirdSettings());
        if (result.IsFaulted) await result;
        var dialog = Assert.IsType<FormDialog>(Assert.Single(owner.OwnedWindows));
        dialog.UpdateLayout();
        Pump();
        return (owner, dialog, result);
    }

    private static void Pump() { for (var i = 0; i < 5; i++) Dispatcher.UIThread.RunJobs(); }

    private static T Named<T>(FormDialog d, string name) where T : Control => d.GetLogicalDescendants().OfType<T>().Single(c => c.Name == name);
    private static ComboBox ServerBox(FormDialog d) => d.GetLogicalDescendants().OfType<ComboBox>().Single(c => c.Items.Cast<object>().Contains("Elasticsearch"));
    private static TextBox User(FormDialog d) => d.GetLogicalDescendants().OfType<TextBox>().Single(t => t.Watermark == "Enter username");
    private static NumericUpDown Port(FormDialog d) => d.GetLogicalDescendants().OfType<NumericUpDown>().Single();

    private static void Choose(FormDialog dialog, string name)
    {
        var box = ServerBox(dialog);
        box.SelectedIndex = box.Items.Cast<object>().ToList().IndexOf(name);
        Pump();
    }

    private static async Task<DatabaseConnection?> Save(FormDialog dialog, Task<DatabaseConnection?> result)
    {
        var save = Assert.Single(dialog.GetLogicalDescendants().OfType<Button>(), b => b.IsDefault);
        save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump();
        Assert.True(result.IsCompleted, "The dialog did not save: " + dialog.Validate?.Invoke());   // rather than wait forever
        return await result;
    }

    [AvaloniaFact]
    public async Task ChoosingElasticsearch_ShowsItsPort_TheApiKeyLabel_AndSkipTls()
    {
        var (owner, dialog, _) = await Open(null);
        try
        {
            var skipTls = Named<CheckBox>(dialog, "ConnectionSkipTlsVerify");
            Assert.False(skipTls.IsVisible);                                       // InfluxDB 1.x first: not offered

            Choose(dialog, "Elasticsearch");

            Assert.Equal(9200, (int)Port(dialog).Value!);
            Assert.True(skipTls.IsVisible);
            Assert.True(User(dialog).IsVisible);
            Assert.Contains(dialog.GetLogicalDescendants().OfType<TextBlock>(), t => t.Text == "Password" && t.IsVisible);
            Assert.Contains("9200", Named<TextBlock>(dialog, "ConnectionHint").Text);
            // One address box instead of the connection string, host, port and Use SSL; the certificate options are folded away.
            Assert.True(Named<TextBox>(dialog, "ConnectionAddress").IsVisible);
            Assert.False(Named<TextBox>(dialog, "ConnectionHost").IsEffectivelyVisible);
            Assert.False(Named<TextBox>(dialog, "ConnectionUrl").IsEffectivelyVisible);
            Assert.True(Named<WrapPanel>(dialog, "ConnectionAuthChoice").IsVisible);
            Assert.False(Named<Expander>(dialog, "ConnectionTlsOptions").IsExpanded);
        }
        finally { owner.Close(); }
    }

    [AvaloniaFact]
    public async Task WithoutAUser_TheSecretIsSavedAsAnApiKey()
    {
        var (owner, dialog, result) = await Open(null);
        try
        {
            Choose(dialog, "Elasticsearch");
            Named<TextBox>(dialog, "ConnectionHost").Text = "search.example.com";
            User(dialog).Text = "";
            Named<TextBox>(dialog, "ConnectionSecret").Text = "a2V5OnNlY3JldA==";
            Named<CheckBox>(dialog, "ConnectionSkipTlsVerify").IsChecked = true;
            var saved = await Save(dialog, result);

            Assert.NotNull(saved);
            Assert.Equal(DatabaseKind.Elasticsearch, saved!.Kind);
            Assert.Equal("a2V5OnNlY3JldA==", saved.Token);
            Assert.Null(saved.Password);
            Assert.True(saved.SkipTlsVerify);
            Assert.Null(saved.Database);
        }
        finally { owner.Close(); }
    }

    [AvaloniaFact]
    public async Task WithAUser_TheSecretIsThePassword()
    {
        var (owner, dialog, result) = await Open(null);
        try
        {
            Choose(dialog, "Elasticsearch");
            User(dialog).Text = "elastic";
            Named<TextBox>(dialog, "ConnectionSecret").Text = "changeme";
            var saved = await Save(dialog, result);

            Assert.Equal("elastic", saved!.Username);
            Assert.Equal("changeme", saved.Password);
            Assert.Null(saved.Token);
            Assert.False(saved.SkipTlsVerify);
        }
        finally { owner.Close(); }
    }

    [AvaloniaFact]
    public async Task EditingAnApiKeyConnection_ShowsTheKey_AndKeepsSkipTls()
    {
        var existing = new DatabaseConnection("1", "es", "localhost", 9200, null, null, true, null, InfluxDbServerVersion.InfluxDb1, "the-key")
        {
            Kind = DatabaseKind.Elasticsearch, SkipTlsVerify = true
        };
        var (owner, dialog, result) = await Open(existing);
        try
        {
            Assert.Equal("the-key", Named<TextBox>(dialog, "ConnectionSecret").Text);
            Assert.True(Named<CheckBox>(dialog, "ConnectionSkipTlsVerify").IsChecked);
            var saved = await Save(dialog, result);
            Assert.Equal("the-key", saved!.Token);
            Assert.True(saved.SkipTlsVerify);
        }
        finally { owner.Close(); }
    }

    [AvaloniaFact]
    public async Task ACluster_IsSaved_WithItsNodesAndFingerprint()
    {
        var (owner, dialog, result) = await Open(null);
        try
        {
            var row = Named<StackPanel>(dialog, "ConnectionFingerprintRow");
            Assert.False(row.IsVisible);                                            // InfluxDB 1.x first: not offered
            Choose(dialog, "Elasticsearch");
            Assert.True(row.IsVisible);

            // Pasting the "urls" of a cluster's config fills the host with every node.
            Named<TextBox>(dialog, "ConnectionUrl").Text = "[\"https://server1:9200\", \"https://server2:9200\", \"https://server3:9200\"]";
            Pump();
            Assert.Equal("server1, server2, server3", Named<TextBox>(dialog, "ConnectionHost").Text);
            Assert.Equal(9200, (int)Port(dialog).Value!);
            Assert.Equal("https://server1:9200, https://server2:9200, https://server3:9200", Named<TextBox>(dialog, "ConnectionAddress").Text);

            User(dialog).Text = "elastic";
            Named<TextBox>(dialog, "ConnectionSecret").Text = "pw";
            var fingerprint = string.Join(":", Enumerable.Repeat("AB", 32));
            Named<TextBox>(dialog, "ConnectionFingerprint").Text = fingerprint;
            var saved = await Save(dialog, result);

            Assert.Equal("server1, server2, server3", saved!.Host);
            Assert.True(saved.UseSsl);
            Assert.Equal(fingerprint, saved.CertificateFingerprint);
            Assert.Equal(new[] { "server1", "server2", "server3" }, ElasticsearchClient.NodesOf(saved).Select(n => n.Host));
        }
        finally { owner.Close(); }
    }

    [AvaloniaFact]
    public async Task AWrongFingerprint_StopsSaving()
    {
        var (owner, dialog, result) = await Open(null);
        try
        {
            Choose(dialog, "Elasticsearch");
            Named<CheckBox>(dialog, "ConnectionSkipTlsVerify").IsChecked = false;
            dialog.GetLogicalDescendants().OfType<ToggleSwitch>().Single().IsChecked = true;      // Use SSL
            Named<TextBox>(dialog, "ConnectionFingerprint").Text = "AB:CD";
            Pump();
            var save = Assert.Single(dialog.GetLogicalDescendants().OfType<Button>(), b => b.IsDefault);
            save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Pump();
            Assert.False(result.IsCompleted);                                       // the dialog stays open with the error
            Assert.Contains(dialog.GetLogicalDescendants().OfType<TextBlock>(), t => t.Text?.Contains("64 hexadecimal digits") == true);
        }
        finally { owner.Close(); }
    }

    [AvaloniaFact]
    public async Task TheAddressBox_GivesTheHostPortAndSsl()
    {
        var (owner, dialog, result) = await Open(null);
        try
        {
            Choose(dialog, "Elasticsearch");
            Named<TextBox>(dialog, "ConnectionAddress").Text = "https://172.20.20.28:9200";
            User(dialog).Text = "elastic";
            Named<TextBox>(dialog, "ConnectionSecret").Text = "pw";
            var saved = await Save(dialog, result);

            Assert.Equal("172.20.20.28", saved!.Host);
            Assert.Equal(9200, saved.Port);
            Assert.True(saved.UseSsl);
            Assert.Equal("elastic", saved.Username);
        }
        finally { owner.Close(); }
    }

    [AvaloniaFact]
    public async Task NodesOnOtherPorts_KeepTheirPorts()
    {
        var (owner, dialog, result) = await Open(null);
        try
        {
            Choose(dialog, "Elasticsearch");
            Named<TextBox>(dialog, "ConnectionAddress").Text = "http://es1:9201, http://es2:9202";
            Named<RadioButton>(dialog, "ConnectionAuthNone").IsChecked = true;
            var saved = await Save(dialog, result);

            Assert.False(saved!.UseSsl);
            Assert.Equal(new[] { ("es1", (ushort)9201), ("es2", (ushort)9202) }, ElasticsearchClient.NodesOf(saved).Select(n => (n.Host, (ushort)n.Port)));
        }
        finally { owner.Close(); }
    }

    [AvaloniaFact]
    public async Task EditingACluster_ShowsItsAddress_AndOpensTheCertificateOptionsInUse()
    {
        var existing = new DatabaseConnection("1", "es", "server1, server2", 9200, "elastic", "pw", true)
        {
            Kind = DatabaseKind.Elasticsearch, CertificateFingerprint = string.Join(":", Enumerable.Repeat("AB", 32))
        };
        var (owner, dialog, result) = await Open(existing);
        try
        {
            Assert.Equal("https://server1:9200, https://server2:9200", Named<TextBox>(dialog, "ConnectionAddress").Text);
            Assert.True(Named<RadioButton>(dialog, "ConnectionAuthBasic").IsChecked);
            Assert.True(Named<Expander>(dialog, "ConnectionTlsOptions").IsExpanded);
            var saved = await Save(dialog, result);
            Assert.Equal("server1, server2", saved!.Host);
            Assert.Equal("pw", saved.Password);
        }
        finally { owner.Close(); }
    }

    [AvaloniaFact]
    public async Task EditingAUserAndPassword_ShowsBoth()
    {
        var existing = new DatabaseConnection("1", "PROD", "172.20.20.28", 9200, "elastic", "pw", true) { Kind = DatabaseKind.Elasticsearch };
        var (owner, dialog, _) = await Open(existing);
        try
        {
            Pump();
            dialog.UpdateLayout();
            Assert.True(Named<RadioButton>(dialog, "ConnectionAuthBasic").IsChecked);
            Assert.True(User(dialog).IsEffectivelyVisible, "user box hidden");
            Assert.True(User(dialog).Bounds.Height > 0, "user box has no height");
            Assert.Equal("elastic", User(dialog).Text);
            Assert.True(Named<TextBox>(dialog, "ConnectionSecret").IsEffectivelyVisible, "password box hidden");
        }
        finally { owner.Close(); }
    }

    [AvaloniaFact]
    public async Task ClickingTheSignInChoices_ShowsTheirFields()
    {
        var existing = new DatabaseConnection("1", "PROD", "172.20.20.28", 9200, null, null, true) { Kind = DatabaseKind.Elasticsearch };
        var (owner, dialog, _) = await Open(existing);
        try
        {
            var secret = Named<TextBox>(dialog, "ConnectionSecret");
            Assert.True(Named<RadioButton>(dialog, "ConnectionAuthNone").IsChecked);
            Assert.False(User(dialog).IsVisible);
            void Click(string name)
            {
                // A real mouse click, as the user does it (a raised Click event does not check a radio button).
                dialog.UpdateLayout();
                var radio = Named<RadioButton>(dialog, name);
                var at = Avalonia.VisualExtensions.TranslatePoint(radio, new Avalonia.Point(8, radio.Bounds.Height / 2), dialog)!.Value;
                Avalonia.Headless.HeadlessWindowExtensions.MouseDown(dialog, at, Avalonia.Input.MouseButton.Left);
                Avalonia.Headless.HeadlessWindowExtensions.MouseUp(dialog, at, Avalonia.Input.MouseButton.Left);
                Pump();
                Assert.True(radio.IsChecked, name + " was not checked by the click");
            }

            Click("ConnectionAuthBasic");
            Assert.True(User(dialog).IsVisible);
            Assert.True(secret.IsVisible);
            Click("ConnectionAuthApiKey");
            Assert.False(User(dialog).IsVisible);
            Assert.True(secret.IsVisible);
            Click("ConnectionAuthNone");
            Assert.False(secret.IsVisible);
            Click("ConnectionAuthBasic");
            Assert.True(User(dialog).IsVisible);
            Assert.True(secret.IsVisible);
        }
        finally { owner.Close(); }
    }

    [AvaloniaFact]
    public async Task TheSignInChoice_ShowsOnlyItsFields()
    {
        var (owner, dialog, result) = await Open(null);
        try
        {
            Choose(dialog, "Elasticsearch");
            Named<TextBox>(dialog, "ConnectionAddress").Text = "https://localhost:9200";
            User(dialog).Text = "elastic";
            var secret = Named<TextBox>(dialog, "ConnectionSecret");

            Pump();
            Assert.Equal("localhost", Named<TextBox>(dialog, "ConnectionHost").Text);
            Named<RadioButton>(dialog, "ConnectionAuthApiKey").IsChecked = true;
            Pump();
            Assert.Equal("localhost", Named<TextBox>(dialog, "ConnectionHost").Text);
            Assert.Equal("https://localhost:9200", Named<TextBox>(dialog, "ConnectionAddress").Text);
            Assert.False(User(dialog).IsVisible);
            Assert.True(secret.IsVisible);
            Assert.Contains(dialog.GetLogicalDescendants().OfType<TextBlock>(), t => t.Text == "API key" && t.IsVisible);

            Named<RadioButton>(dialog, "ConnectionAuthNone").IsChecked = true;
            Pump();
            Assert.False(User(dialog).IsVisible);
            Assert.False(secret.IsVisible);

            Named<RadioButton>(dialog, "ConnectionAuthApiKey").IsChecked = true;
            secret.Text = "a2V5OnNlY3JldA==";
            var saved = await Save(dialog, result);
            Assert.Equal("a2V5OnNlY3JldA==", saved!.Token);
            Assert.Null(saved.Username);                   // the user typed before is not saved with an API key
            Assert.Null(saved.Password);
        }
        finally { owner.Close(); }
    }

    [AvaloniaFact]
    public async Task NoSignIn_SavesNoSecrets()
    {
        var existing = new DatabaseConnection("1", "es", "localhost", 9200, "elastic", "pw", false) { Kind = DatabaseKind.Elasticsearch };
        var (owner, dialog, result) = await Open(existing);
        try
        {
            Named<RadioButton>(dialog, "ConnectionAuthNone").IsChecked = true;
            var saved = await Save(dialog, result);
            Assert.Null(saved!.Username);
            Assert.Null(saved.Password);
            Assert.Null(saved.Token);
        }
        finally { owner.Close(); }
    }

    [AvaloniaFact]
    public async Task AUserInTheUrl_MovesToTheSignInBoxes()
    {
        var (owner, dialog, _) = await Open(null);
        try
        {
            Choose(dialog, "Elasticsearch");
            Named<RadioButton>(dialog, "ConnectionAuthNone").IsChecked = true;
            var address = Named<TextBox>(dialog, "ConnectionAddress");
            address.Text = "https://elastic:s%40cret@es.example.com:9243";
            address.RaiseEvent(new RoutedEventArgs(Avalonia.Input.InputElement.LostFocusEvent));
            Pump();

            Assert.Equal("https://es.example.com:9243", address.Text);       // no password left in the URL
            Assert.True(Named<RadioButton>(dialog, "ConnectionAuthBasic").IsChecked);
            Assert.Equal("elastic", User(dialog).Text);
            Assert.Equal("s@cret", Named<TextBox>(dialog, "ConnectionSecret").Text);
        }
        finally { owner.Close(); }
    }

    [AvaloniaFact]
    public async Task OtherDatabases_KeepHostAndPort()
    {
        var (owner, dialog, _) = await Open(null);
        try
        {
            Assert.True(Named<TextBox>(dialog, "ConnectionHost").IsVisible);
            Assert.False(Named<TextBox>(dialog, "ConnectionAddress").IsVisible);
            Assert.False(Named<WrapPanel>(dialog, "ConnectionAuthChoice").IsVisible);
            Assert.False(Named<Expander>(dialog, "ConnectionTlsOptions").IsVisible);
        }
        finally { owner.Close(); }
    }

    [AvaloniaFact]
    public async Task TheButtons_StayOutsideTheScrollingForm()
    {
        var (owner, dialog, _) = await Open(null);
        try
        {
            var scroll = dialog.GetLogicalDescendants().OfType<ScrollViewer>().Single(v => v.Name == "FormBodyScroll");
            var save = Assert.Single(dialog.GetLogicalDescendants().OfType<Button>(), b => b.IsDefault);
            Assert.DoesNotContain(save, scroll.GetLogicalDescendants());
            Assert.Contains(Named<TextBox>(dialog, "ConnectionHost"), scroll.GetLogicalDescendants());
        }
        finally { owner.Close(); }
    }

    private const string Sql = "SELECT host FROM logs WHERE host = 'web-1' LIMIT 10";

    private static (QueryView View, Window Host, TranslateHandler Handler) SqlTab(string text = Sql)
    {
        var handler = new TranslateHandler();
        var client = new ElasticsearchClient(new DatabaseConnection("es", "es", "localhost", 9200, null, null, false) { Kind = DatabaseKind.Elasticsearch }, handler);
        var view = new QueryView { Client = client, Database = ElasticsearchClient.IndicesGroup, EditorText = text };
        var host = new Window { Content = view, Width = 900, Height = 500 };
        host.Show();
        Pump();
        return (view, host, handler);
    }

    [AvaloniaFact]
    public async Task ConvertToQueryDsl_ReplacesTheSqlWithTheSearch()
    {
        var (view, host, handler) = SqlTab();
        try
        {
            Assert.True(view.LanguageSwitch.IsVisible);
            Assert.Equal("SQL", view.FromLanguageButton.Content);
            Assert.Equal("Query DSL", view.ToLanguageButton.Content);
            Assert.True(view.FromLanguageButton.IsChecked);

            await view.TranslateAsync();

            Assert.StartsWith("GET logs/_search\n{", view.Editor.Text);
            Assert.Contains("\"host.keyword\"", view.Editor.Text);
            Assert.Equal(Sql, handler.Sql);
            Assert.True(view.ToLanguageButton.IsChecked);
            view.Editor.Undo();
            Assert.Equal(Sql, view.Editor.Text);     // Ctrl+Z brings the SQL back
        }
        finally { host.Close(); }
    }

    [AvaloniaFact]
    public async Task TheSwitch_KeepsBothVersions_AndTheEditsOfEach()
    {
        var (view, host, handler) = SqlTab();
        try
        {
            await view.SwitchLanguageAsync(toNative: true);
            Assert.Equal(1, handler.Calls);
            Assert.False(view.ShowsFromLanguage);

            // Edit the request, go back to SQL, then to the request again: the edit is still there, and nothing is converted again.
            view.Editor.Document.Replace(0, view.Editor.Document.TextLength, view.Editor.Text.Replace("\"size\":10", "\"size\":25"));
            var edited = view.Editor.Text;
            await view.SwitchLanguageAsync(toNative: false);
            Assert.Equal(Sql, view.Editor.Text);
            Assert.True(view.FromLanguageButton.IsChecked);
            Assert.False(view.ToLanguageButton.IsChecked);
            await view.SwitchLanguageAsync(toNative: true);
            Assert.Equal(edited, view.Editor.Text);
            Assert.Equal(1, handler.Calls);

            // A changed SQL is converted again.
            await view.SwitchLanguageAsync(toNative: false);
            view.Editor.Document.Replace(0, view.Editor.Document.TextLength, Sql.Replace("web-1", "web-2"));
            await view.SwitchLanguageAsync(toNative: true);
            Assert.Equal(2, handler.Calls);
            Assert.Equal(Sql.Replace("web-1", "web-2"), handler.Sql);
        }
        finally { host.Close(); }
    }

    [AvaloniaFact]
    public async Task ClickingTheButtons_Switches()
    {
        var (view, host, _) = SqlTab();
        try
        {
            view.ToLanguageButton.RaiseEvent(new RoutedEventArgs(Avalonia.Controls.Primitives.ToggleButton.ClickEvent));
            for (var i = 0; i < 20 && view.ShowsFromLanguage; i++) { await Task.Delay(10); Pump(); }
            Assert.StartsWith("GET logs/_search", view.Editor.Text);
            Assert.True(view.ToLanguageButton.IsChecked);
            view.FromLanguageButton.RaiseEvent(new RoutedEventArgs(Avalonia.Controls.Primitives.ToggleButton.ClickEvent));
            Pump();
            Assert.Equal(Sql, view.Editor.Text);
            Assert.True(view.FromLanguageButton.IsChecked);
            // Clicking the language already shown keeps it marked.
            view.FromLanguageButton.RaiseEvent(new RoutedEventArgs(Avalonia.Controls.Primitives.ToggleButton.ClickEvent));
            Pump();
            Assert.True(view.FromLanguageButton.IsChecked);
        }
        finally { host.Close(); }
    }

    [AvaloniaFact]
    public async Task ARequestWrittenByHand_HasNoSqlToGoBackTo()
    {
        var (view, host, handler) = SqlTab("GET logs/_search\n{ \"size\": 5 }");
        try
        {
            Assert.True(view.ToLanguageButton.IsChecked);
            _ = view.SwitchLanguageAsync(toNative: false);       // says so in a message
            Pump();
            Assert.Single(host.OwnedWindows);
            Assert.StartsWith("GET logs/_search", view.Editor.Text);
            Assert.Equal(0, handler.Calls);
            host.OwnedWindows[0].Close();
        }
        finally { host.Close(); }
    }

    [AvaloniaFact]
    public void OtherDatabases_HaveNoConvertAction()
    {
        var view = new QueryView
        {
            Client = DatabaseClientFactory.Create(new DatabaseConnection("i", "i", "localhost", 8086, null, null, false)), Database = "telegraf"
        };
        var host = new Window { Content = view };
        host.Show();
        try
        {
            Pump();
            Assert.False(view.CanTranslate);
            Assert.False(view.LanguageSwitch.IsVisible);
        }
        finally { host.Close(); }
    }

    private sealed class TranslateHandler : HttpMessageHandler
    {
        public string? Sql { get; private set; }

        public int Calls { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath != "/_sql/translate") return new HttpResponseMessage(HttpStatusCode.NotFound);
            Sql = (string?)Newtonsoft.Json.Linq.JObject.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))["query"];
            Calls++;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"size\":10,\"query\":{\"term\":{\"host.keyword\":{\"value\":\"web-1\"}}}}", Encoding.UTF8, "application/json")
            };
        }
    }
}
