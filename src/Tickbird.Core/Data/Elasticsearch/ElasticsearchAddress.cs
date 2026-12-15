using System.Globalization;
using Tickbird.Core.Providers;

namespace Tickbird.Core.Data.Elasticsearch;

/// <summary>
/// The address box of the Elasticsearch connection dialog: one URL (<c>https://172.20.20.28:9200</c>) or the URLs of the
/// nodes of a cluster, separated by commas. It stands for the host, port and Use SSL of the connection.
/// </summary>
/// <param name="Host">The host, or the hosts of a cluster (<c>server1, server2</c>, or <c>server1:9200, server2:9201</c> when the ports differ).</param>
/// <param name="Port">The port (the first node's when they differ).</param>
/// <param name="UseSsl">True for https, false for http, null when no scheme was typed (keep Use SSL as it is).</param>
/// <param name="Username">A user typed in the URL (<c>https://elastic:pw@host</c>), or null.</param>
/// <param name="Password">A password typed in the URL, or null.</param>
public sealed record ElasticsearchAddress(string Host, ushort Port, bool? UseSsl, string? Username = null, string? Password = null)
{
    /// <summary>The text of the address box for a connection: each node as <c>scheme://host:port</c>, separated by commas.</summary>
    public static string Format(string? host, ushort port, bool useSsl)
    {
        var scheme = useSsl ? "https" : "http";
        var nodes = ConnectionAdvisor.HostsWithPorts(host, port == 0 ? ElasticsearchClient.HttpPort : port);
        return string.Join(", ", nodes.Select(n => $"{scheme}://{Bracket(n.Host)}:{n.Port.ToString(CultureInfo.InvariantCulture)}"));
    }

    /// <summary>
    /// Reads the address box, or returns null when it holds no host. Accepts one URL or several (commas, semicolons or new
    /// lines between them, and the brackets and quotes of a pasted JSON list), with or without a scheme and port; a node
    /// without a port gets 9200.
    /// </summary>
    public static ElasticsearchAddress? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var items = text.Split(new[] { ',', ';', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(item => item.Trim('[', ']', '"', '\'', ' ', '\t')).Where(item => item.Length > 0).ToList();
        var nodes = new List<(string Host, ushort Port)>();
        bool? ssl = null;
        string? username = null, password = null;
        foreach (var item in items)
        {
            var rest = item;
            var schemeEnd = rest.IndexOf("://", StringComparison.Ordinal);
            if (schemeEnd >= 0)
            {
                var scheme = rest[..schemeEnd].ToLowerInvariant();
                if (scheme == "https") ssl = true;
                else if (scheme == "http") ssl ??= false;
                rest = rest[(schemeEnd + 3)..];
            }
            var end = rest.IndexOfAny(new[] { '/', '?', '#' });
            if (end >= 0) rest = rest[..end];
            var at = rest.LastIndexOf('@');
            if (at >= 0)
            {
                var userInfo = Uri.UnescapeDataString(rest[..at]);
                rest = rest[(at + 1)..];
                var colon = userInfo.IndexOf(':');
                username ??= colon >= 0 ? userInfo[..colon] : userInfo;
                password ??= colon >= 0 ? userInfo[(colon + 1)..] : null;
            }
            var (host, port) = SplitPort(rest);
            if (host.Length > 0) nodes.Add((host, port ?? ElasticsearchClient.HttpPort));
        }
        if (nodes.Count == 0) return null;
        var samePort = nodes.All(n => n.Port == nodes[0].Port);
        var hosts = string.Join(", ", nodes.Select(n => samePort ? n.Host : $"{Bracket(n.Host)}:{n.Port.ToString(CultureInfo.InvariantCulture)}"));
        return new ElasticsearchAddress(hosts, nodes[0].Port, ssl, string.IsNullOrEmpty(username) ? null : username, password);
    }

    /// <summary>True when the address box holds a user or password, which are moved to their own boxes.</summary>
    public bool HasCredentials => Username != null || Password != null;

    private static (string Host, ushort? Port) SplitPort(string text)
    {
        if (text.StartsWith('['))                                  // [::1]:9200
        {
            var close = text.IndexOf(']');
            if (close < 0) return (text.Trim('['), null);
            var host = text[1..close];
            var after = text[(close + 1)..];
            return (host, after.StartsWith(':') && ushort.TryParse(after[1..], NumberStyles.None, CultureInfo.InvariantCulture, out var p) ? p : null);
        }
        var colon = text.LastIndexOf(':');
        if (colon > 0 && text.IndexOf(':') == colon && ushort.TryParse(text[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var port))
            return (text[..colon], port);
        return (text, null);                                       // no port, or a bare IPv6 address
    }

    private static string Bracket(string host) => host.Contains(':') && !host.StartsWith('[') ? "[" + host + "]" : host;
}
