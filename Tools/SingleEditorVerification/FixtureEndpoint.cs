using System.Net;
using System.Net.Sockets;

// Use one loopback origin for both HTTP requests and the fake Editor socket.
// Only explicit browser previews use their documented fixed port.
internal sealed class FixtureEndpoint
{
    public string Address { get; }
    public Uri EditorSocket { get; }

    public FixtureEndpoint(int previewPort = 0)
    {
        using var listener = new TcpListener(IPAddress.Loopback, previewPort);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Address = $"http://127.0.0.1:{port}";
        EditorSocket = new Uri($"ws://127.0.0.1:{port}/api/editor/connect");
    }
}
