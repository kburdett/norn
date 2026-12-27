using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Xml.Linq;

namespace Norn.Compat.Tests;

/// <summary>
/// Another app using the same account: plain HTTP, none of Norn's code, so what it sees and does is
/// what the server really has.
/// </summary>
internal sealed class OtherApp : IDisposable
{
    private static readonly XNamespace s_d = "DAV:";
    private static readonly XNamespace s_c = "urn:ietf:params:xml:ns:caldav";
    private static readonly XNamespace s_nc = "http://nextcloud.com/ns"; // it says a list is deleted only if asked for deleted-at
    private static readonly XNamespace s_apple = "http://apple.com/ns/ical/";

    private readonly HttpClient _http;

    public OtherApp(CompatServer server)
    {
        SocketsHttpHandler handler = new() { UseCookies = false, ConnectCallback = ConnectAsync };
        if (server.ClosesConnections) handler.PooledConnectionLifetime = TimeSpan.Zero; // .NET wouldn't notice (CalDavHttpHandler)
        _http = new HttpClient(handler) { BaseAddress = server.Url };

        // Basic goes with every request. .NET would first send each without, and servers limit those.
        if (server.UsesDigest) handler.Credentials = new NetworkCredential(server.UserName, CompatServer.Password);
        else
        {
            string login = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{server.UserName}:{CompatServer.Password}"));
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", login);
        }
    }

    public void Dispose() => _http.Dispose();

    /// <summary>
    /// A connection per request leaves thousands of closed ones behind, and Windows now and then
    /// picks a port that one of them still holds. It takes another the next time.
    /// </summary>
    private static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        for (int attempt = 1; ; attempt++)
        {
            Socket socket = new(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(context.DnsEndPoint, cancellationToken);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse && attempt < 5)
            {
                socket.Dispose();
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
    }

    /// <summary>Makes a list for tasks only.</summary>
    public Task CreateListAsync(string path, string name, string color) => SendAsync("MKCALENDAR", path, new XElement(s_c + "mkcalendar",
        new XElement(s_d + "set", new XElement(s_d + "prop",
            new XElement(s_d + "displayname", name),
            new XElement(s_apple + "calendar-color", color),
            new XElement(s_c + "supported-calendar-component-set", new XElement(s_c + "comp", new XAttribute("name", "VTODO")))))).ToString());

    /// <summary>Makes a list for tasks and events.</summary>
    public async Task<string> CreateCalendarAsync(string path, string name)
    {
        await SendAsync("MKCALENDAR", path, new XElement(s_c + "mkcalendar",
            new XElement(s_d + "set", new XElement(s_d + "prop",
                new XElement(s_d + "displayname", name),
                new XElement(s_c + "supported-calendar-component-set",
                    new XElement(s_c + "comp", new XAttribute("name", "VTODO")),
                    new XElement(s_c + "comp", new XAttribute("name", "VEVENT")))))).ToString());
        return path;
    }

    public Task RenameListAsync(string path, string name) => SendAsync("PROPPATCH", path, new XElement(s_d + "propertyupdate",
        new XElement(s_d + "set", new XElement(s_d + "prop", new XElement(s_d + "displayname", name)))).ToString());

    public Task PutAsync(string path, string ics) => SendAsync("PUT", path, ics, "text/calendar");

    public Task DeleteAsync(string path) => SendAsync("DELETE", path);

    /// <summary>There's a calendar at <paramref name="path"/>, and it isn't in the server's trash (Nextcloud).</summary>
    public async Task<bool> HasListAsync(string path)
    {
        using HttpRequestMessage request = new(new HttpMethod("PROPFIND"), path);
        request.Headers.Add("Depth", "0");
        request.Content = new StringContent(new XElement(s_d + "propfind",
            new XElement(s_d + "prop", new XElement(s_d + "resourcetype"), new XElement(s_nc + "deleted-at"))).ToString(), Encoding.UTF8, "application/xml");
        using HttpResponseMessage response = await _http.SendAsync(request, TestContext.Current.CancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound) return false;
        response.EnsureSuccessStatusCode();
        string answer = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        return XElement.Parse(answer).Descendants(s_c + "calendar").Any();
    }

    /// <summary>What the server has at <paramref name="path"/>, or null if nothing.</summary>
    public async Task<string?> GetAsync(string path)
    {
        using HttpResponseMessage response = await _http.GetAsync(new Uri(path, UriKind.Relative), TestContext.Current.CancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
    }

    private async Task SendAsync(string method, string path, string? body = null, string contentType = "application/xml")
    {
        using HttpRequestMessage request = new(new HttpMethod(method), path);
        if (body is not null) request.Content = new StringContent(body, Encoding.UTF8, contentType);
        using HttpResponseMessage response = await _http.SendAsync(request, TestContext.Current.CancellationToken);
        string answer = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.True(response.IsSuccessStatusCode, $"{method} {path}: {(int)response.StatusCode} {answer}");
    }
}
