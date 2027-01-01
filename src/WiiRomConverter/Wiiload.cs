using System.IO.Compression;
using System.Net.Sockets;
using System.Text;

namespace WiiRomConverter;

/// <summary>
/// wiiload client: the Homebrew Channel (Wii / vWii) listens on TCP 4299 and
/// receives a .dol/.elf to launch in memory, or a .zip app package to install
/// on the SD card (with on-screen confirmation). Protocol per devkitPro wiiload:
/// "HAXX", version 0.5, args length, payload length, uncompressed length
/// (0 when the payload is sent raw, e.g. zip), zlib payload, then arguments.
/// </summary>
public sealed class WiiloadClient
{
    public const int Port = 4299;

    private readonly Action<string> _log;

    public WiiloadClient(Action<string> log) => _log = log;

    public void SendExecutable(string host, byte[] dol, string fileName, CancellationToken ct = default, int port = Port)
    {
        if (dol.Length == 0) throw new InvalidDataException("Fichier .dol vide.");
        byte[] payload = dol;
        uint uncompressed = 0;
        using (var ms = new MemoryStream())
        {
            using (var zlib = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
                zlib.Write(dol, 0, dol.Length);
            byte[] compressed = ms.ToArray();
            if (compressed.Length < dol.Length)
            {
                payload = compressed;
                uncompressed = (uint)dol.Length;
            }
        }
        _log($"Wiiload : envoi de {fileName} ({dol.Length / 1024} Kio) a {host}:{port}...");
        Send(host, port, payload, uncompressed, fileName, ct);
        _log("Wiiload : envoye, l'application doit demarrer sur la console.");
    }

    /// <summary>Sends an app zip (folder/boot.dol...) for HBC to install into SD:/apps after confirmation.</summary>
    public void SendAppZip(string host, byte[] zip, string zipName, CancellationToken ct = default, int port = Port)
    {
        if (zip.Length < 4 || zip[0] != (byte)'P' || zip[1] != (byte)'K')
            throw new InvalidDataException("Le paquet a installer n'est pas un zip valide.");
        _log($"Wiiload : envoi du paquet {zipName} ({zip.Length / 1024} Kio) a {host}:{port}...");
        Send(host, port, zip, 0, zipName, ct);
        _log("Wiiload : paquet envoye. Confirme l'installation sur l'ecran de la console.");
    }

    private void Send(string host, int port, byte[] payload, uint uncompressedLength, string arg0, CancellationToken ct)
    {
        byte[] args = Encoding.ASCII.GetBytes(arg0 + "\0\0");
        using var client = new TcpClient { ReceiveTimeout = 30000, SendTimeout = 60000 };
        try
        {
            client.ConnectAsync(host, port, ct).AsTask().GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException)
        {
            if (ex is OperationCanceledException) throw;
            throw new InvalidOperationException(
                 $"Homebrew Channel injoignable sur {host}:{port}. Ouvre la Homebrew Channel sur la Wii/vWii (ecran principal, pas un sous-menu), verifie que l'icone reseau en bas a droite est allumee, et que l'IP est la bonne (bouton HOME dans la HBC pour l'afficher).");
        }
        using var stream = client.GetStream();
        var header = new byte[16];
        Encoding.ASCII.GetBytes("HAXX").CopyTo(header, 0);
        header[4] = 0; // version major
        header[5] = 5; // version minor
        header[6] = (byte)(args.Length >> 8);
        header[7] = (byte)(args.Length & 0xFF);
        WriteBe32(header, 8, (uint)payload.Length);
        WriteBe32(header, 12, uncompressedLength);
        stream.Write(header, 0, header.Length);
        int offset = 0;
        while (offset < payload.Length)
        {
            ct.ThrowIfCancellationRequested();
            int chunk = Math.Min(64 * 1024, payload.Length - offset);
            stream.Write(payload, offset, chunk);
            offset += chunk;
        }
        stream.Write(args, 0, args.Length);
        stream.Flush();
        client.Client.Shutdown(SocketShutdown.Send);
    }

    private static void WriteBe32(byte[] b, int offset, uint v)
    {
        b[offset] = (byte)(v >> 24); b[offset + 1] = (byte)(v >> 16);
        b[offset + 2] = (byte)(v >> 8); b[offset + 3] = (byte)v;
    }

    /// <summary>
    /// Downloads WiiXplorer from the Open Shop Channel once and caches it.
    /// Returns the boot.dol bytes and an install zip (wiixplorer/boot.dol...)
    /// in the layout the Homebrew Channel expects for SD installation.
    /// </summary>
    public (byte[] Dol, byte[] InstallZip) GetWiiXplorer(CancellationToken ct = default)
        => GetHomebrew("wiixplorer", "WiiXplorer", ct);

    /// <summary>Same as GetWiiXplorer for any Open Shop Channel homebrew (e.g. ftpii).</summary>
    public (byte[] Dol, byte[] InstallZip) GetHomebrew(string slug, string displayName, CancellationToken ct = default)
    {
        string cacheDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "WiiRomConverter", slug);
        string dolPath = Path.Combine(cacheDir, "boot.dol");
        string zipPath = Path.Combine(cacheDir, slug + "-install.zip");
        if (File.Exists(dolPath) && File.Exists(zipPath))
        {
            _log($"{displayName} deja en cache local.");
            return (File.ReadAllBytes(dolPath), File.ReadAllBytes(zipPath));
        }
        _log($"Telechargement de {displayName} depuis l'Open Shop Channel (une seule fois)...");
        byte[] zipBytes;
        using (var http = new HttpClient { Timeout = TimeSpan.FromMinutes(2) })
        {
            http.DefaultRequestHeaders.UserAgent.ParseAdd("WiiRomConverter/1.1");
            zipBytes = http.GetByteArrayAsync($"https://hbb1.oscwii.org/hbb/{slug}/{slug}.zip", ct).GetAwaiter().GetResult();
        }
        using var archive = new ZipArchive(new MemoryStream(zipBytes));
        var dolEntry = archive.Entries.FirstOrDefault(e =>
            e.FullName.Replace('\\', '/').EndsWith("/boot.dol", StringComparison.OrdinalIgnoreCase)
            || e.Name.Equals("boot.dol", StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidDataException($"boot.dol introuvable dans le paquet {displayName} telecharge.");
        byte[] dol;
        using (var s = dolEntry.Open())
        using (var ms = new MemoryStream())
        {
            s.CopyTo(ms);
            dol = ms.ToArray();
        }
        // Rebuild an install zip in HBC layout: <slug>/boot.dol, meta.xml, icon.png
        using var outMs = new MemoryStream();
        using (var outZip = new ZipArchive(outMs, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var entry in archive.Entries)
            {
                if (entry.Length == 0) continue;
                string name = slug + "/" + entry.Name;
                var copy = outZip.CreateEntry(name, CompressionLevel.Optimal);
                using var src = entry.Open();
                using var dst = copy.Open();
                src.CopyTo(dst);
            }
        }
        byte[] installZip = outMs.ToArray();
        Directory.CreateDirectory(cacheDir);
        File.WriteAllBytes(dolPath, dol);
        File.WriteAllBytes(zipPath, installZip);
        _log($"{displayName} pret ({dol.Length / 1024} Kio), mis en cache pour les prochaines fois.");
        return (dol, installZip);
    }

    /// <summary>Waits until the console FTP server answers, e.g. after launching WiiXplorer via wiiload.</summary>
    public bool WaitForFtp(string host, int port, TimeSpan timeout, CancellationToken ct = default, string waitHint = "Dans WiiXplorer, demarre le serveur FTP depuis le menu reseau, puis laisse-le ouvert.")
    {
        var deadline = DateTime.UtcNow + timeout;
        bool announced = false;
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var client = new TcpClient();
                if (client.ConnectAsync(host, port, ct).AsTask().Wait(1500))
                {
                    _log($"Serveur FTP de la console detecte sur {host}:{port}.");
                    return true;
                }
            }
            catch (OperationCanceledException) { throw; }
            catch { /* pas encore pret */ }
            if (!announced)
            {
                _log("En attente du serveur FTP de la console... " + waitHint);
                announced = true;
            }
            Thread.Sleep(2000);
        }
        return false;
    }
}
