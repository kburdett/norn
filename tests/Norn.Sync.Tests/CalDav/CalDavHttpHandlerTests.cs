using System.Net;
using System.Net.Sockets;
using System.Text;
using Norn.Sync.CalDav;

namespace Norn.Sync.Tests.CalDav;

/// <summary>Connections, against a real socket: that's where servers differ.</summary>
public sealed class CalDavHttpHandlerTests
{
    /// <summary>
    /// Answers one request per connection in HTTP/1.0 without saying it will close, as Radicale's own
    /// server does. It never does close, as if that were still on its way: a client that sends
    /// another request there gets no answer.
    /// </summary>
    [Fact]
    public async Task AnHttp10ConnectionIsNotUsedAgain()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        List<TcpClient> connections = [];
        Task serving = Task.Run(async () =>
        {
            byte[] response = Encoding.ASCII.GetBytes("HTTP/1.0 207 Multi-Status\r\nContent-Length: 31\r\n\r\n<d:multistatus xmlns:d=\"DAV:\"/>");
            while (true)
            {
                TcpClient connection = await listener.AcceptTcpClientAsync(cancellationToken);
                connections.Add(connection);
                byte[] request = new byte[8192];
                int read = 0;
                while (!Encoding.UTF8.GetString(request, 0, read).EndsWith("propfind>", StringComparison.Ordinal))
                    read += await connection.GetStream().ReadAsync(request.AsMemory(read), cancellationToken);
                await connection.GetStream().WriteAsync(response, cancellationToken);
            }
        }, cancellationToken);
        Uri url = new($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/norn/tasks/");
        using CalDavClient client = new(url, new CalDavCredentials("norn", "pw"));

        for (int i = 0; i < 3; i++)
            await CalDavCalendarSync.GetStateAsync(client, url, cancellationToken).WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);

        Assert.Equal(3, connections.Count);
        listener.Stop();
        await Assert.ThrowsAnyAsync<Exception>(() => serving);
        connections.ForEach(c => c.Dispose());
    }
}
