using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Microsoft.AspNetCore.Http;

namespace Remote.Host;

internal static class DavProperties
{
    internal static readonly XNamespace Dav = "DAV:";
    private static readonly XNamespace Windows = "urn:schemas-microsoft-com:";
    private static readonly XName[] defaults = [Dav + "displayname", Dav + "resourcetype", Dav + "getcontentlength",
        Dav + "creationdate", Dav + "getlastmodified", Dav + "getetag", Dav + "getcontenttype", Dav + "supportedlock",
        Dav + "lockdiscovery", Windows + "Win32FileAttributes"];
    private static readonly SharedFile collection = new("", true, 0) { Attributes = 16 };
    internal static DateTimeOffset Date(long fileTime) => fileTime > 0 && fileTime <= DateTimeOffset.MaxValue.ToFileTime()
        ? new(DateTime.FromFileTimeUtc(fileTime)) : DateTimeOffset.UnixEpoch;
    private static XmlWriter Writer(Stream stream) => XmlWriter.Create(stream, new XmlWriterSettings
        { Async = true, Encoding = new UTF8Encoding(false), CloseOutput = false, OmitXmlDeclaration = false });

    internal static async Task<XElement?> Body(HttpRequest req, CancellationToken ct)
    {
        if (req.ContentLength is 0 || (req.ContentLength == null && !req.Headers.ContainsKey("Transfer-Encoding"))) return null;
        using var reader = XmlReader.Create(req.Body, new XmlReaderSettings
            { Async = true, DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 65536 });
        return (await XDocument.LoadAsync(reader, LoadOptions.None, ct).ConfigureAwait(false)).Root;
    }
    private sealed record Selection(XName[] Names, bool NamesOnly, bool Children);
    private static async Task<Selection> Select(HttpRequest req, CancellationToken ct)
    {
        var body = await Body(req, ct).ConfigureAwait(false);
        if (body != null && body.Name != Dav + "propfind") throw new DavError(400);
        bool namesOnly = body?.Element(Dav + "propname") != null;
        var explicitProps = body?.Element(Dav + "prop");
        XName[] names = explicitProps != null ? explicitProps.Elements().Select(p => p.Name).Distinct().ToArray() :
            [.. defaults.Concat(body?.Element(Dav + "include")?.Elements().Select(p => p.Name) ?? []).Distinct()];
        string depth = req.Headers["Depth"].ToString();
        if (depth is not ("" or "0" or "1" or "1,noroot")) throw new DavError(403);
        return new(names, namesOnly, depth != "0");
    }
    internal static XElement LockDiscovery(DavShare? share, string path) => new(Dav + "lockdiscovery",
        share?.ActiveLocks(path).Select(l => new XElement(Dav + "activelock",
            new XElement(Dav + "locktype", new XElement(Dav + "write")),
            new XElement(Dav + "lockscope", new XElement(Dav + "exclusive")),
            new XElement(Dav + "depth", l.Descendants ? "infinity" : "0"),
            new XElement(Dav + "timeout", "Second-" + Math.Max(1, (int)(l.Expires - DateTimeOffset.UtcNow).TotalSeconds)),
            new XElement(Dav + "locktoken", new XElement(Dav + "href", l.Token)),
            new XElement(Dav + "lockroot", new XElement(Dav + "href", share.Href(l.Path, false))))));

    private static XElement? Property(XName name, SharedFile file, DavShare? share, string path)
    {
        if (name.Namespace == Dav)
            return name.LocalName switch
            {
                "resourcetype" => new(name, file.Directory ? new XElement(Dav + "collection") : null),
                "displayname" => new(name, file.Name),
                "getcontentlength" => new(name, file.Size),
                "getcontenttype" => new(name, file.Directory ? "httpd/unix-directory" : "application/octet-stream"),
                "getlastmodified" => new(name, Date(file.Modified).ToString("R")),
                "creationdate" => new(name, Date(file.Created).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture)),
                "getetag" => new(name, file.ETag),
                "iscollection" => new(name, file.Directory ? "1" : "0"),
                "ishidden" => new(name, (file.Attributes & 2) != 0 ? "1" : "0"),
                "supportedlock" => new(name, new XElement(Dav + "lockentry",
                    new XElement(Dav + "lockscope", new XElement(Dav + "exclusive")), new XElement(Dav + "locktype", new XElement(Dav + "write")))),
                "lockdiscovery" => LockDiscovery(share, path),
                _ => null
            };
        if (name.Namespace != Windows) return null;
        return name.LocalName switch
        {
            "Win32FileAttributes" => new(name, file.Attributes.ToString("X8", CultureInfo.InvariantCulture)),
            "Win32CreationTime" => new(name, Date(file.Created).ToString("R")),
            "Win32LastModifiedTime" => new(name, Date(file.Modified).ToString("R")),
            _ => null
        };
    }
    private static XElement Propstat(IEnumerable<XElement> props, string status) =>
        new(Dav + "propstat", new XElement(Dav + "prop", props), new XElement(Dav + "status", "HTTP/1.1 " + status));
    private static XElement Item(string href, SharedFile file, DavShare? share, string path, Selection selection)
    {
        var found = new List<XElement>(); var missing = new List<XElement>();
        foreach (var name in selection.Names)
        {
            var value = Property(name, file, share, path);
            if (value == null) missing.Add(new(name));
            else found.Add(selection.NamesOnly ? new(name) : value);
        }
        return new(Dav + "response", new XElement(Dav + "href", href),
            found.Count > 0 || missing.Count == 0 ? Propstat(found, "200 OK") : null,
            missing.Count > 0 ? Propstat(missing, "404 Not Found") : null);
    }
    internal static async Task Discovery(HttpContext http, DavShare? share)
    {
        var ct = http.RequestAborted; var selection = await Select(http.Request, ct).ConfigureAwait(false);
        string root = share == null ? "/" : "/" + share.Key + "/";
        http.Response.StatusCode = 207;
        var result = new XElement(Dav + "multistatus", Item(root, collection, null, "", selection));
        if (share != null && selection.Children)
            result.Add(Item(share.Href("", true), collection with { Name = share.Label }, share, "", selection));
        await Xml(http, result, ct).ConfigureAwait(false);
    }
    internal static async Task List(HttpContext http, DavShare share, SharedDrive drive, string path, CancellationToken ct)
    {
        var selection = await Select(http.Request, ct).ConfigureAwait(false);
        var item = await drive.Stat(path, ct).ConfigureAwait(false);
        if (path.Length == 0) item = item with { Name = share.Label };
        http.Response.StatusCode = 207; http.Response.ContentType = "application/xml; charset=utf-8";
        await using var writer = Writer(http.Response.Body);
        await writer.WriteStartDocumentAsync().ConfigureAwait(false);
        await writer.WriteStartElementAsync("D", "multistatus", Dav.NamespaceName).ConfigureAwait(false);
        await Item(share.Href(path, item.Directory), item, share, path, selection).WriteToAsync(writer, ct).ConfigureAwait(false);
        if (selection.Children && item.Directory)
            await foreach (var child in drive.Entries(path, ct).ConfigureAwait(false))
            {
                string childPath = SharedDrive.Child(path, child.Name);
                await Item(share.Href(childPath, child.Directory), child, share, childPath, selection).WriteToAsync(writer, ct).ConfigureAwait(false);
            }
        await writer.WriteEndDocumentAsync().ConfigureAwait(false);
    }

    internal static async Task Xml(HttpContext http, XElement root, CancellationToken ct)
    {
        http.Response.ContentType = "application/xml; charset=utf-8";
        await using var writer = Writer(http.Response.Body);
        await root.WriteToAsync(writer, ct).ConfigureAwait(false);
    }
    internal static async Task Update(HttpContext http, DavShare share, SharedDrive drive, string path, SharedFile file, CancellationToken ct)
    {
        var body = await Body(http.Request, ct).ConfigureAwait(false);
        if (body?.Name != Dav + "propertyupdate") throw new DavError(400);
        long created = 0, accessed = 0, modified = 0; uint attributes = 0;
        var accepted = new List<XElement>(); var denied = new List<XElement>();
        foreach (var operation in body.Elements())
            foreach (var prop in operation.Element(Dav + "prop")?.Elements() ?? [])
            {
                var name = prop.Name;
                long time = 0;
                bool parsed = DateTimeOffset.TryParse(prop.Value, CultureInfo.InvariantCulture,
                    DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeUniversal, out var timestamp) &&
                    timestamp >= DateTimeOffset.FromFileTime(0);
                if (parsed) time = timestamp.ToFileTime();
                bool ok = operation.Name == Dav + "set" && name.Namespace == Windows;
                if (ok)
                    switch (name.LocalName)
                    {
                        case "Win32CreationTime" when parsed: created = time; break;
                        case "Win32LastAccessTime" when parsed: accessed = time; break;
                        case "Win32LastModifiedTime" when parsed: modified = time; break;
                        case "Win32FileAttributes" when uint.TryParse(prop.Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var attr):
                            attributes = (attr & 0x27) == 0 ? 0x80u : attr & 0x27; break;
                        default: ok = false; break;
                    }
                (ok ? accepted : denied).Add(new(name));
            }
        if (accepted.Count == 0 && denied.Count == 0) throw new DavError(400);
        if (denied.Count == 0) await drive.SetTimes(path, created, accessed, modified, attributes, ct).ConfigureAwait(false);
        http.Response.StatusCode = 207;
        await Xml(http, new XElement(Dav + "multistatus", new XElement(Dav + "response",
            new XElement(Dav + "href", share.Href(path, file.Directory)),
            accepted.Count != 0 ? Propstat(accepted, denied.Count == 0 ? "200 OK" : "424 Failed Dependency") : null,
            denied.Count != 0 ? Propstat(denied, "403 Forbidden") : null)), ct).ConfigureAwait(false);
    }
}
