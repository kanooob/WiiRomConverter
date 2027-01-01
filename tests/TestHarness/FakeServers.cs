using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;

/// <summary>Minimal FTP server mimicking WiiXplorer: /usb and /sd roots on disk.</summary>
public sealed class FakeFtpServer : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly string _root;
    private readonly CancellationTokenSource _cts = new();
    public int Port { get; private set; }

    public FakeFtpServer(string root)
    {
        _root = root;
        Directory.CreateDirectory(Path.Combine(root, "usb"));
        Directory.CreateDirectory(Path.Combine(root, "sd"));
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        Task.Run(AcceptLoop);
    }

    private async Task AcceptLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
            catch { break; }
            _ = Task.Run(() => Handle(client));
        }
    }

    private string Map(string remote)
    {
        string rel = remote.TrimStart('/').Replace('/', Path.DirectorySeparatorChar);
        return Path.Combine(_root, rel);
    }

    private void Handle(TcpClient client)
    {
        using var _ = client;
        var stream = client.GetStream();
        var reader = new StreamReader(stream, Encoding.UTF8);
        var writer = new StreamWriter(stream, new UTF8Encoding(false)) { NewLine = "\r\n", AutoFlush = true };
        TcpListener? dataListener = null;
        long restOffset = 0;
        writer.WriteLine("220 FakeWiiXplorer FTP ready");
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            var parts = line.Split(' ', 2);
            string cmd = parts[0].ToUpperInvariant();
            string arg = parts.Length > 1 ? parts[1] : "";
            switch (cmd)
            {
                case "USER": writer.WriteLine("331 Password required"); break;
                case "PASS": writer.WriteLine("230 Logged in"); break;
                case "TYPE": writer.WriteLine("200 Type set"); break;
                case "OPTS": writer.WriteLine("200 OK"); break;
                case "PWD": writer.WriteLine("257 \"/\" is current directory"); break;
                case "PASV":
                    dataListener?.Stop();
                    dataListener = new TcpListener(IPAddress.Loopback, 0);
                    dataListener.Start();
                    int p = ((IPEndPoint)dataListener.LocalEndpoint).Port;
                    writer.WriteLine($"227 Entering Passive Mode (127,0,0,1,{p / 256},{p % 256})");
                    break;
                case "NLST":
                    writer.WriteLine("150 Opening data connection");
                    using (var data = dataListener!.AcceptTcpClient())
                    {
                        var dw = new StreamWriter(data.GetStream(), new UTF8Encoding(false)) { NewLine = "\r\n" };
                        string dir = Map(arg);
                        if (Directory.Exists(dir))
                            foreach (var entry in Directory.EnumerateFileSystemEntries(dir))
                                dw.WriteLine(Path.GetFileName(entry));
                        dw.Flush();
                    }
                    writer.WriteLine("226 Transfer complete");
                    break;
                case "SIZE":
                    string sizePath = Map(arg);
                    if (File.Exists(sizePath)) writer.WriteLine($"213 {new FileInfo(sizePath).Length}");
                    else writer.WriteLine("550 Not found");
                    break;
                case "MKD":
                    Directory.CreateDirectory(Map(arg));
                    writer.WriteLine("257 Directory created");
                    break;
                case "REST":
                    restOffset = long.Parse(arg);
                    writer.WriteLine("350 Restart position accepted");
                    break;
                case "STOR":
                    writer.WriteLine("150 Opening data connection");
                    string dest = Map(arg);
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    using (var data = dataListener!.AcceptTcpClient())
                    using (var fs = new FileStream(dest, restOffset > 0 ? FileMode.OpenOrCreate : FileMode.Create))
                    {
                        fs.Position = restOffset;
                        data.GetStream().CopyTo(fs);
                    }
                    restOffset = 0;
                    writer.WriteLine("226 Transfer complete");
                    break;
                case "QUIT":
                    writer.WriteLine("221 Bye");
                    return;
                default:
                    writer.WriteLine("502 Not implemented");
                    break;
            }
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _listener.Stop();
    }
}

/// <summary>Fake Homebrew Channel wiiload receiver on TCP 4299-like ephemeral port.</summary>
public sealed class FakeWiiloadServer : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    public int Port { get; }
    public Task<(byte[] Header, byte[] Payload, byte[] Args)> Received { get; }

    public FakeWiiloadServer()
    {
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        Received = Task.Run(() =>
        {
            using var client = _listener.AcceptTcpClient();
            var stream = client.GetStream();
            byte[] ReadExact(int count)
            {
                var buf = new byte[count];
                int read = 0;
                while (read < count)
                {
                    int r = stream.Read(buf, read, count - read);
                    if (r == 0) break;
                    read += r;
                }
                return buf;
            }
            var header = ReadExact(16);
            uint payloadLen = (uint)((header[8] << 24) | (header[9] << 16) | (header[10] << 8) | header[11]);
            int argsLen = (header[6] << 8) | header[7];
            var payload = ReadExact((int)payloadLen);
            var args = ReadExact(argsLen);
            return (header, payload, args);
        });
    }

    public static byte[] Inflate(byte[] payload)
    {
        using var input = new MemoryStream(payload);
        using var zlib = new ZLibStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        zlib.CopyTo(output);
        return output.ToArray();
    }

    public void Dispose() => _listener.Stop();
}
