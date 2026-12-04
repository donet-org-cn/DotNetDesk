using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace Remote.Core;

public readonly record struct RemoteEndpoint(string Host, int Port)
{
    public override string ToString() => Host.Contains(':') ? $"[{Host}]:{Port}" : $"{Host}:{Port}";

    // An embedded port takes precedence over the form's default. Configuration entries require an explicit port.
    public static bool TryParse(string? address, int? fallbackPort, out RemoteEndpoint endpoint)
    {
        endpoint = default;
        if (string.IsNullOrWhiteSpace(address) || address.Length > 512) return false;
        string text = address.Trim().Replace('：', ':');
        string host = text;
        int? port = fallbackPort;
        int separator = -1;
        bool bracketed = text[0] == '[';
        if (bracketed)
        {
            int end = text.IndexOf(']');
            if (end <= 1) return false;
            host = text[1..end];
            if (end + 1 < text.Length)
            {
                if (text[end + 1] != ':') return false;
                separator = end + 1;
            }
        }
        else
        {
            int first = text.IndexOf(':');
            if (first >= 0 && first == text.LastIndexOf(':')) { host = text[..first]; separator = first; }
        }
        if (separator >= 0)
        {
            if (!int.TryParse(text.AsSpan(separator + 1), NumberStyles.None, CultureInfo.InvariantCulture, out int n)) return false;
            port = n;
        }
        if (port is null or < 1 or > 65535 || host.Length == 0 || host.IndexOfAny(['[', ']']) >= 0) return false;
        if (!bracketed && host.EndsWith('.')) host = host[..^1];
        if (IPAddress.TryParse(host, out var ip))
        {
            if (bracketed && ip.AddressFamily != AddressFamily.InterNetworkV6) return false;
            if (ip.AddressFamily == AddressFamily.InterNetwork && host != ip.ToString()) return false;
            host = ip.ToString();
        }
        else
        {
            if (bracketed || Uri.CheckHostName(host) != UriHostNameType.Dns || host.EndsWith('.')) return false;
            try { host = new IdnMapping().GetAscii(host).ToLowerInvariant(); }
            catch (ArgumentException) { return false; }
            if (host.Length > 253 || Uri.CheckHostName(host) != UriHostNameType.Dns) return false;
        }
        endpoint = new(host, port.Value);
        return true;
    }
}
