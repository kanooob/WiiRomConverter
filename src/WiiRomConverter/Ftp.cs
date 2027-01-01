using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace WiiRomConverter;

public sealed class FtpOptions
{
    public required string Host { get; init; }
    public int Port { get; init; } = 21;
    public string User { get; init; } = "anonymous";
    public string Password { get; init; } = "";
    /// <summary>Remote root, e.g. /usb (game drive) or /sd (SD card) in WiiXplorer / FTPii.</summary>
    public string RemoteRoot { get; set; } = "/usb";
}

public sealed class FtpUploadResult
{
    public int Uploaded { get; set; }
    public int Skipped { get; set; }
    public int Failed { get; set; }
    public long BytesSent { get; set; }
}

/// <summary>
/// Minimal FTP client tuned for Wii homebrew FTP servers (WiiXplorer, FTPii):
/// passive mode with active fallback, resume via REST, skip identical sizes,
/// per-file reconnect/retry. No external dependency.
/// </summary>
public sealed class WiiFtpUploader
{
    private readonly Action<string> _log;
    private readonly Action<double> _progress;

    public WiiFtpUploader(Action<string> log, Action<double>? progress = null)
    {
        _log = log;
        _progress = progress ?? (_ => { });
    }


    /// <summary>WiiXplorer exposes the drive as usb1 (not usb) on some setups, FTPii as usb.
    /// List the virtual root and correct the requested root when a matching device exists.</summary>
    private void ResolveRemoteRoot(FtpSession ftp, FtpOptions opt, CancellationToken ct)
    {
        string wanted = NormalizeRoot(opt.RemoteRoot);
        List<string> devices;
        try { devices = ftp.ListNames("/", ct).Distinct(StringComparer.OrdinalIgnoreCase).ToList(); }
        catch { return; }
        if (devices.Count == 0) return;
        _log($"Peripheriques vus sur la console : {string.Join(", ", devices)}.");
        string leaf = wanted.Trim('/');
        string? match = devices.FirstOrDefault(d => d.Equals(leaf, StringComparison.OrdinalIgnoreCase))
            ?? devices.FirstOrDefault(d => d.StartsWith(leaf, StringComparison.OrdinalIgnoreCase)
                                           && d[leaf.Length..].All(char.IsDigit));
        if (wanted == "/")
            match = devices.FirstOrDefault(d => d.StartsWith("usb", StringComparison.OrdinalIgnoreCase));
        if (match != null && !("/" + match).Equals(wanted, StringComparison.OrdinalIgnoreCase))
        {
            _log($"Dossier console corrige automatiquement : {wanted} -> /{match} (c'est le nom du peripherique sur cette console).");
            opt.RemoteRoot = "/" + match;
        }
    }

    public string TestConnection(FtpOptions opt, CancellationToken ct = default)
    {
        using var ftp = new FtpSession(opt, _log);
        ftp.Connect(ct);
        ResolveRemoteRoot(ftp, opt, ct);
        string pwd = ftp.Pwd(ct);
        var entries = ftp.ListNames(opt.RemoteRoot, ct);
        return $"Connecte a {opt.Host}:{opt.Port}, dossier courant {pwd}, " +
               $"{opt.RemoteRoot} contient {entries.Count} element(s)" +
               (entries.Count > 0 ? " : " + string.Join(", ", entries.Take(12)) : "") + ".";
    }

    public FtpUploadResult UploadTree(string localRoot, FtpOptions opt, CancellationToken ct = default)
    {
        if (!Directory.Exists(localRoot))
            throw new DirectoryNotFoundException($"Dossier local introuvable : {localRoot}");
        var files = Directory.EnumerateFiles(localRoot, "*", SearchOption.AllDirectories)
            .Where(f => !Path.GetFileName(f).Equals("LISEZ-MOI.txt", StringComparison.OrdinalIgnoreCase))
            .Select(f => new FileInfo(f))
            .OrderBy(f => f.Length) // small files first: covers/retro land even if a big game is interrupted
            .ToList();
        long totalBytes = files.Sum(f => f.Length);
        var result = new FtpUploadResult();
        if (files.Count == 0)
        {
            _log("Rien a envoyer : le dossier de destination est vide. Convertis d'abord un jeu.");
            return result;
        }
        // Preflight: fail fast and clearly instead of retrying every file.
        try
        {
            using var probe = new FtpSession(opt, _log);
            probe.Connect(ct);
            ResolveRemoteRoot(probe, opt, ct);
            var entries = probe.ListNames(opt.RemoteRoot, ct);
            _log($"Console joignable, {NormalizeRoot(opt.RemoteRoot)} contient {entries.Count} element(s).");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"Envoi impossible vers {opt.Host}:{opt.Port}{NormalizeRoot(opt.RemoteRoot)} : {ex.Message} " +
                "Verifie dans l'ordre : 1) WiiXplorer est ouvert sur la console et son serveur FTP est demarre (menu reseau), " +
                "2) le dossier console est le peripherique liste ci-dessus (souvent /usb1 chez WiiXplorer, /usb chez FTPii, /sd ou /sd1 pour la SD), " +
                "3) l'IP est bien celle de la Wii/vWii. Puis clique une seule fois sur « Envoyer maintenant ».");
        }
        _log($"Envoi FTP vers {opt.Host}:{opt.Port}{NormalizeRoot(opt.RemoteRoot)} : {files.Count} fichier(s), {totalBytes / 1048576.0:0.0} Mio.");
        _log("Rappel vitesse : le Wi-Fi de la Wii/vWii tourne autour de 0,5 a 1,5 Mio/s. Un gros jeu Wii peut prendre tres longtemps ; les fichiers deja presents a la bonne taille sont sautes, et un envoi interrompu reprend ou il s'etait arrete.");

        long doneBytes = 0;
        var started = DateTime.UtcNow;
        FtpSession? ftp = null;
        try
        {
            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();
                string rel = Path.GetRelativePath(localRoot, file.FullName).Replace('\\', '/');
                string remotePath = JoinRemote(opt.RemoteRoot, rel);
                bool ok = false;
                for (int attempt = 1; attempt <= 3 && !ok; attempt++)
                {
                    try
                    {
                        ftp ??= Connect(opt, ct);
                        long sent = ftp.UploadFile(file.FullName, remotePath, ct,
                            fraction => _progress(totalBytes == 0 ? 1 : (double)(doneBytes + fraction * file.Length) / totalBytes));
                        if (sent < 0)
                        {
                            result.Skipped++;
                            _log($"  Deja present, saute : {rel}");
                        }
                        else
                        {
                            result.Uploaded++;
                            result.BytesSent += sent;
                            double mbps = result.BytesSent / 1048576.0 / Math.Max(1, (DateTime.UtcNow - started).TotalSeconds);
                            _log($"  OK {rel} ({file.Length / 1048576.0:0.0} Mio, moyenne {mbps:0.00} Mio/s)");
                        }
                        ok = true;
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        ftp?.Dispose();
                        ftp = null;
                        if (attempt == 3)
                        {
                            result.Failed++;
                            _log($"  ERREUR {rel} : {ex.Message}");
                        }
                        else
                        {
                            _log($"  {rel} : {ex.Message} Nouvelle tentative {attempt + 1}/3 (reprise si possible)...");
                            Thread.Sleep(1500);
                        }
                    }
                }
                doneBytes += file.Length;
                _progress(totalBytes == 0 ? 1 : (double)doneBytes / totalBytes);
            }
        }
        finally
        {
            ftp?.Dispose();
        }
        double minutes = (DateTime.UtcNow - started).TotalMinutes;
        _log($"Envoi termine en {minutes:0.0} min : {result.Uploaded} envoye(s), {result.Skipped} deja present(s), {result.Failed} erreur(s).");
        if (result.Failed == 0)
            _log("Tu peux quitter WiiXplorer et lancer USB Loader GX : les jeux doivent apparaitre (pense a activer les sources Wii + GameCube dans le filtre).");
        return result;
    }

    private FtpSession Connect(FtpOptions opt, CancellationToken ct)
    {
        var ftp = new FtpSession(opt, _log);
        ftp.Connect(ct);
        return ftp;
    }

    internal static string NormalizeRoot(string root)
    {
        root = root.Trim().Replace('\\', '/');
        if (root.Length == 0) root = "/";
        if (!root.StartsWith('/')) root = "/" + root;
        if (root.Length > 1) root = root.TrimEnd('/');
        return root;
    }

    internal static string JoinRemote(string root, string rel)
    {
        root = NormalizeRoot(root);
        return (root == "/" ? "" : root) + "/" + rel.TrimStart('/');
    }

    /// <summary>Scans local /24 networks for an FTP server that looks like a Wii (sd/usb folders).</summary>
    public List<string> DiscoverWii(CancellationToken ct = default)
    {
        var candidates = new List<string>();
        var subnets = new HashSet<string>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up) continue;
            if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            foreach (var addr in nic.GetIPProperties().UnicastAddresses)
            {
                if (addr.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                var b = addr.Address.GetAddressBytes();
                if (b[0] == 169 && b[1] == 254) continue;
                subnets.Add($"{b[0]}.{b[1]}.{b[2]}.");
            }
        }
        if (subnets.Count == 0)
        {
            _log("Detection : aucun reseau local IPv4 trouve.");
            return candidates;
        }
        foreach (var subnet in subnets)
        {
            _log($"Detection : scan de {subnet}0/24, ports 21 (FTP) et 4299 (Homebrew Channel)...");
            var found = new System.Collections.Concurrent.ConcurrentBag<string>();
            Parallel.For(1, 255, new ParallelOptions { MaxDegreeOfParallelism = 64, CancellationToken = ct }, i =>
            {
                string ip = subnet + i;
                try
                {
                    using var client = new TcpClient();
                    var connect = client.ConnectAsync(ip, 21);
                    if (connect.Wait(400))
                    {
                        client.ReceiveTimeout = 800;
                        var stream = client.GetStream();
                        var buf = new byte[512];
                        int read = stream.Read(buf, 0, buf.Length);
                        string banner = Encoding.ASCII.GetString(buf, 0, read);
                        if (banner.StartsWith("220")) { found.Add(ip + "|FTP : " + banner.Trim()); return; }
                    }
                }
                catch { /* pas de serveur FTP ici */ }
                try
                {
                    using var client = new TcpClient();
                    var connect = client.ConnectAsync(ip, WiiloadClient.Port);
                    if (connect.Wait(400)) found.Add(ip + "|Homebrew Channel (wiiload)");
                }
                catch { /* pas de HBC ici */ }
            });
            foreach (var entry in found.OrderBy(x => x))
            {
                string ip = entry.Split('|')[0];
                string banner = entry[(ip.Length + 1)..];
                _log($"  Console probable : {ip} ({banner})");
                candidates.Add(ip);
            }
        }
        if (candidates.Count == 0)
            _log("Detection : ni serveur FTP ni Homebrew Channel trouves. Ouvre la Homebrew Channel sur la Wii/vWii (ou WiiXplorer + son serveur FTP), puis reessaie. Verifie aussi que le PC et la console sont sur le meme reseau.");
        return candidates;
    }
}

internal sealed class FtpSession : IDisposable
{
    private readonly FtpOptions _opt;
    private readonly Action<string> _log;
    private TcpClient? _control;
    private StreamReader? _reader;
    private StreamWriter? _writer;
    private readonly HashSet<string> _ensuredDirs = new(StringComparer.OrdinalIgnoreCase);

    public FtpSession(FtpOptions opt, Action<string> log)
    {
        _opt = opt;
        _log = log;
    }

    public void Connect(CancellationToken ct)
    {
        _control = new TcpClient { ReceiveTimeout = 30000, SendTimeout = 30000 };
        try
        {
            _control.ConnectAsync(_opt.Host, _opt.Port, ct).AsTask().GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Connexion FTP refusee par {_opt.Host}:{_opt.Port} : rien n'ecoute sur ce port (serveur FTP de WiiXplorer pas demarre, ou mauvaise IP).");
        }
        var stream = _control.GetStream();
        _reader = new StreamReader(stream, Encoding.UTF8);
        _writer = new StreamWriter(stream, new UTF8Encoding(false)) { NewLine = "\r\n", AutoFlush = true };
        Expect(220, ct);
        Send($"USER {(string.IsNullOrWhiteSpace(_opt.User) ? "anonymous" : _opt.User)}", ct);
        var (code, _) = ReadReply(ct);
        if (code == 331)
        {
            Send($"PASS {_opt.Password}", ct);
            Expect(230, ct);
        }
        else if (code != 230)
        {
            throw new InvalidOperationException($"Connexion FTP refusee (code {code}). Verifie l'identifiant/mot de passe de WiiXplorer/FTPii.");
        }
        Send("TYPE I", ct);
        ReadReply(ct);
        Send("OPTS UTF8 ON", ct);
        ReadReply(ct); // optional, ignore result
    }

    public string Pwd(CancellationToken ct)
    {
        Send("PWD", ct);
        var (code, text) = ReadReply(ct);
        if (code != 257) return "?";
        int first = text.IndexOf('"');
        int last = text.LastIndexOf('"');
        return first >= 0 && last > first ? text[(first + 1)..last] : text;
    }

    public List<string> ListNames(string remoteDir, CancellationToken ct)
    {
        try
        {
            return ListNamesCore($"NLST {remoteDir}", ct);
        }
        catch (InvalidOperationException) when (remoteDir != "/")
        {
            // FTPii refuses NLST with a path argument (550 Function not implemented):
            // enter the directory first, then list without argument.
            Send($"CWD {remoteDir}", ct);
            var (cwdCode, cwdText) = ReadReply(ct);
            if (cwdCode != 250)
                throw new InvalidOperationException($"Dossier {remoteDir} introuvable sur la console (code {cwdCode} : {cwdText}). Verifie le nom du peripherique (usb, usb1, sd, sd1...).");
            try { return ListNamesCore("NLST", ct); }
            finally { Send("CWD /", ct); ReadReply(ct); }
        }
    }

    private List<string> ListNamesCore(string command, CancellationToken ct)
    {
        using var data = OpenDataConnection(ct);
        Send(command, ct);
        var (code, text) = ReadReply(ct);
        if (code is not (150 or 125)) throw new InvalidOperationException($"Liste impossible via {command} (code {code} : {text}).");
        var names = new List<string>();
        using (var reader = new StreamReader(data.GetStream(), Encoding.UTF8))
        {
            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                line = line.Trim();
                if (line.Length == 0 || line is "." or "..") continue;
                names.Add(line.Split('/').Last());
            }
        }
        Expect(226, ct);
        return names.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Returns bytes actually sent, or -1 when the remote file already has the right size.</summary>
    public long UploadFile(string localPath, string remotePath, CancellationToken ct, Action<double> fileProgress)
    {
        long localSize = new FileInfo(localPath).Length;
        EnsureRemoteDir(ParentDir(remotePath), ct);
        long remoteSize = RemoteSize(remotePath, ct);
        if (remoteSize == localSize && localSize > 0) return -1;
        long resumeFrom = 0;
        if (remoteSize > 0 && remoteSize < localSize)
        {
            Send($"REST {remoteSize}", ct);
            var (restCode, _) = ReadReply(ct);
            if (restCode == 350) resumeFrom = remoteSize;
        }
        using var data = OpenDataConnection(ct);
        Send($"STOR {remotePath}", ct);
        var (code, text) = ReadReply(ct);
        if (code is not (150 or 125))
            throw new InvalidOperationException($"Envoi refuse pour {remotePath} (code {code} : {text}).");
        long sent = 0;
        using (var input = File.OpenRead(localPath))
        {
            input.Position = resumeFrom;
            var stream = data.GetStream();
            var buffer = new byte[256 * 1024];
            int read;
            while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                stream.Write(buffer, 0, read);
                sent += read;
                if (localSize > 0) fileProgress((double)(resumeFrom + sent) / localSize);
            }
            stream.Flush();
        }
        data.Close();
        Expect(226, ct);
        long finalSize = RemoteSize(remotePath, ct);
        if (finalSize != localSize)
            throw new InvalidOperationException($"Taille finale incoherente pour {remotePath} : {finalSize} au lieu de {localSize} octets.");
        return sent;
    }

    private long RemoteSize(string remotePath, CancellationToken ct)
    {
        Send($"SIZE {remotePath}", ct);
        var (code, text) = ReadReply(ct);
        if (code == 213 && long.TryParse(text.Trim().Split(' ').Last(), out long size)) return size;
        return -1;
    }

    private void EnsureRemoteDir(string remoteDir, CancellationToken ct)
    {
        if (remoteDir is "" or "/") return;
        string current = "";
        foreach (var part in remoteDir.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            current += "/" + part;
            if (_ensuredDirs.Contains(current)) continue;
            Send($"MKD {current}", ct);
            ReadReply(ct); // 257 created, 550 already exists: both fine, STOR will tell us if truly broken
            _ensuredDirs.Add(current);
        }
    }

    private static string ParentDir(string remotePath)
    {
        int slash = remotePath.LastIndexOf('/');
        return slash <= 0 ? "/" : remotePath[..slash];
    }

    private TcpClient OpenDataConnection(CancellationToken ct)
    {
        // Passive first (WiiXplorer / FTPii both support it in practice).
        Send("PASV", ct);
        var (code, text) = ReadReply(ct);
        if (code == 227)
        {
            int open = text.IndexOf('(');
            int close = text.IndexOf(')', open + 1);
            if (open >= 0 && close > open)
            {
                var nums = text[(open + 1)..close].Split(',').Select(s => int.Parse(s.Trim())).ToArray();
                if (nums.Length == 6)
                {
                    string ip = $"{nums[0]}.{nums[1]}.{nums[2]}.{nums[3]}";
                    // Some homebrew servers report a bogus/zero IP: fall back to the control host.
                    if (ip == "0.0.0.0") ip = _opt.Host;
                    int port = nums[4] * 256 + nums[5];
                    var client = new TcpClient { ReceiveTimeout = 60000, SendTimeout = 60000 };
                    client.ConnectAsync(ip, port, ct).AsTask().GetAwaiter().GetResult();
                    return client;
                }
            }
        }
        // Active fallback.
        var listener = new TcpListener(IPAddress.Any, 0);
        listener.Start();
        try
        {
            int localPort = ((IPEndPoint)listener.LocalEndpoint).Port;
            string localIp = ((IPEndPoint)_control!.Client.LocalEndPoint!).Address.ToString();
            Send($"PORT {localIp.Replace('.', ',')},{localPort / 256},{localPort % 256}", ct);
            var (portCode, portText) = ReadReply(ct);
            if (portCode != 200)
                throw new InvalidOperationException($"Mode passif et actif refuses par le serveur FTP (code {portCode} : {portText}).");
            var accept = listener.AcceptTcpClientAsync(ct).AsTask();
            if (!accept.Wait(TimeSpan.FromSeconds(20)))
                throw new InvalidOperationException("Le serveur FTP ne s'est pas connecte en mode actif (pare-feu Windows ?).");
            return accept.Result;
        }
        finally
        {
            listener.Stop();
        }
    }

    private void Send(string command, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        _writer!.WriteLine(command);
    }

    private void Expect(int expected, CancellationToken ct)
    {
        var (code, text) = ReadReply(ct);
        if (code != expected)
            throw new InvalidOperationException($"Reponse FTP inattendue : code {code} ({text}), attendu {expected}.");
    }

    private (int Code, string Text) ReadReply(CancellationToken ct)
    {
        string? line = _reader!.ReadLine();
        if (line == null) throw new InvalidOperationException("Connexion FTP fermee par la console.");
        if (line.Length < 3 || !int.TryParse(line[..3], out int code))
            throw new InvalidOperationException($"Reponse FTP illisible : {line}");
        var text = new StringBuilder(line.Length > 4 ? line[4..] : "");
        if (line.Length > 3 && line[3] == '-')
        {
            string prefix = line[..3] + " ";
            while (true)
            {
                string? next = _reader.ReadLine();
                if (next == null) break;
                if (next.StartsWith(prefix)) { text.Append(' ').Append(next[4..]); break; }
                text.Append(' ').Append(next);
            }
        }
        ct.ThrowIfCancellationRequested();
        return (code, text.ToString().Trim());
    }

    public void Dispose()
    {
        try { _writer?.WriteLine("QUIT"); } catch { }
        _reader?.Dispose();
        _writer?.Dispose();
        _control?.Dispose();
    }
}
