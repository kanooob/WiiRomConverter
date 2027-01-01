using System.Diagnostics;

namespace WiiRomConverter;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm(args));
    }
}

internal sealed class MainForm : Form
{
    private readonly ListBox _files = new();
    private readonly TextBox _dest = new();
    private readonly TextBox _log = new();
    private readonly ProgressBar _progress = new();
    private readonly CheckBox _covers = new() { Text = "Jaquettes GameTDB (2D, 3D, full, disc) + wiitdb.xml", Checked = true, AutoSize = true };
    private readonly CheckBox _split = new() { Text = "Découper les WBFS > 4 Go pour FAT32 (.wbf1…)", Checked = true, AutoSize = true };
    private readonly CheckBox _keepAll = new() { Text = "Garder les partitions update/chaîne Wii (plus gros, inutile en général)", Checked = false, AutoSize = true };
    private readonly Button _convert = new() { Text = "▶  Tout convertir", Height = 44, Font = new Font("Segoe UI", 12, FontStyle.Bold) };
    private readonly Button _cancel = new() { Text = "Annuler", Height = 44, Enabled = false };
    private readonly TextBox _wiiIp = new() { Width = 118, PlaceholderText = "192.168.1.x" };
    private readonly NumericUpDown _wiiPort = new() { Minimum = 1, Maximum = 65535, Value = 21, Width = 70 };
    private readonly ComboBox _remoteRoot = new() { Width = 92, DropDownStyle = ComboBoxStyle.DropDown };
    private readonly TextBox _ftpUser = new() { Width = 92, Text = "anonymous" };
    private readonly TextBox _ftpPass = new() { Width = 92, UseSystemPasswordChar = true };
    private readonly CheckBox _sendAfter = new() { Text = "Envoyer à la Wii/vWii après conversion", AutoSize = true };
    private readonly List<Button> _networkButtons = new();
    private CancellationTokenSource? _cts;

    public MainForm(string[] args)
    {
        Text = "Wii ROM Converter — tout-en-un Wii / GameCube / rétro";
        Width = 980;
        Height = 780;
        MinimumSize = new Size(840, 620);
        StartPosition = FormStartPosition.CenterScreen;
        Font = new Font("Segoe UI", 10);
        AllowDrop = true;
        DragEnter += (_, e) => { if (e.Data?.GetDataPresent(DataFormats.FileDrop) == true) e.Effect = DragDropEffects.Copy; };
        DragDrop += (_, e) =>
        {
            if (e.Data?.GetData(DataFormats.FileDrop) is string[] dropped) AddPaths(dropped);
        };

        var header = new Label
        {
            Text = "Glisse tes fichiers ici : ISO, WBFS, RVZ, ZIP/7Z, WAD, ROMs rétro…\n" +
                   "Sortie prête à copier sur SD / FAT32 : wbfs/ (USB Loader GX), games/ (Nintendont), wad/, émulateurs, jaquettes GameTDB.",
            AutoSize = false,
            Height = 52,
            Dock = DockStyle.Top,
            Font = new Font("Segoe UI", 11, FontStyle.Bold),
            ForeColor = Color.FromArgb(20, 60, 110),
        };

        _files.Dock = DockStyle.Fill;
        _files.AllowDrop = true;
        _files.DragEnter += (_, e) => { if (e.Data?.GetDataPresent(DataFormats.FileDrop) == true) e.Effect = DragDropEffects.Copy; };
        _files.DragDrop += (_, e) =>
        {
            if (e.Data?.GetData(DataFormats.FileDrop) is string[] dropped) AddPaths(dropped);
        };

        var addFiles = new Button { Text = "Ajouter des fichiers…", AutoSize = true };
        addFiles.Click += (_, _) =>
        {
            using var dlg = new OpenFileDialog
            {
                Multiselect = true,
                Filter = "Jeux et ROMs|*.iso;*.gcm;*.wbfs;*.rvz;*.wia;*.gcz;*.ciso;*.zip;*.7z;*.rar;*.wad;*.nes;*.fds;*.smc;*.sfc;*.gb;*.gbc;*.gba;*.md;*.gen;*.smd;*.sms;*.gg;*.n64;*.z64;*.v64;*.nds;*.cue;*.bin|Tous les fichiers|*.*",
            };
            if (dlg.ShowDialog(this) == DialogResult.OK) AddPaths(dlg.FileNames);
        };
        var addFolder = new Button { Text = "Ajouter un dossier…", AutoSize = true };
        addFolder.Click += (_, _) =>
        {
            using var dlg = new FolderBrowserDialog { Description = "Dossier contenant tes jeux / ROMs" };
            if (dlg.ShowDialog(this) == DialogResult.OK) AddPaths(new[] { dlg.SelectedPath });
        };
        var remove = new Button { Text = "Retirer la sélection", AutoSize = true };
        remove.Click += (_, _) =>
        {
            foreach (var item in _files.SelectedItems.Cast<object>().ToList()) _files.Items.Remove(item);
        };
        var clear = new Button { Text = "Tout vider", AutoSize = true };
        clear.Click += (_, _) => _files.Items.Clear();
        var help = new Button { Text = "Formats / aide", AutoSize = true };
        help.Click += (_, _) => MessageBox.Show(this,
            "Ce que fait l'outil, en une passe :\n\n" +
            "• Wii ISO/RVZ/WIA/GCZ/CISO/NKit → WBFS scrubbé dans wbfs/Titre [ID]/, découpé pour FAT32 si besoin.\n" +
            "  Les formats Dolphin (RVZ…) utilisent ton DolphinTool.exe automatiquement, sans ouvrir Dolphin.\n" +
            "  S'il est introuvable : installe Dolphin ou copie DolphinTool.exe à côté de ce programme.\n" +
            "• GameCube ISO/GCM/RVZ → games/Titre [ID]/game.iso (disc2.iso pour le 2e disque), format Nintendont.\n" +
            "• WBFS existant → renommé/rangé proprement, redécoupé FAT32 si besoin.\n" +
            "• ZIP extraits tout seuls ; 7Z/RAR via ton 7-Zip s'il est installé.\n" +
            "• WAD → dossier wad/ (installation via WAD manager ou EmuNAND USB Loader GX).\n" +
            "• Rétro NES/SNES/GB/GBA/Mega Drive/N64… → dossiers des émulateurs Wii (snes9xgx/roms, etc.).\n" +
            "  Pas d'injection Virtual Console : ça demanderait un WAD de base officiel, les émulateurs font mieux.\n" +
            "• Jaquettes GameTDB 2D/3D/full/disc + wiitdb.xml dans apps/usbloader_gx/.\n\n" +
            "Envoi direct en réseau local : sur la Wii ou la vWii, lance WiiXplorer depuis la Homebrew Channel,\n" +
            "démarre son serveur FTP (menu réseau) et laisse-le ouvert : il affiche l'IP de la console.\n" +
            "Dans l'app, clique « Détecter la Wii » ou tape l'IP, choisis /usb pour le disque de jeux ou /sd pour la carte SD,\n" +
            "« Tester », puis « Envoyer maintenant » ou coche l'envoi après conversion. Les fichiers déjà présents sont sautés\n" +
            "et un envoi interrompu reprend où il s'était arrêté. Attention vitesse : le Wi-Fi Wii/vWii fait environ\n" +
            "0,5 à 1,5 Mio/s, un gros jeu peut prendre une heure ; pour une grosse bibliothèque, le disque branché au PC reste imbattable.\n\n" +
            "Ensuite : active les sources Wii + GameCube dans USB Loader GX, et c'est tout.",
            "Wii ROM Converter — aide", MessageBoxButtons.OK, MessageBoxIcon.Information);

        var fileButtons = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = true };
        fileButtons.Controls.AddRange(new Control[] { addFiles, addFolder, remove, clear, help });

        _dest.Text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Wii - Pret a copier");
        var browseDest = new Button { Text = "Choisir…", AutoSize = true };
        browseDest.Click += (_, _) =>
        {
            using var dlg = new FolderBrowserDialog { Description = "Dossier de destination (ou directement la racine SD/FAT32)" };
            if (dlg.ShowDialog(this) == DialogResult.OK) _dest.Text = dlg.SelectedPath;
        };
        var openDest = new Button { Text = "Ouvrir", AutoSize = true };
        openDest.Click += (_, _) =>
        {
            try
            {
                Directory.CreateDirectory(_dest.Text);
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_dest.Text}\"") { UseShellExecute = true });
            }
            catch (Exception ex) { Log("Ouverture impossible : " + ex.Message); }
        };
        var destRow = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 4 };
        destRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        destRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        destRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        destRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        destRow.Controls.Add(new Label { Text = "Destination :", AutoSize = true, Anchor = AnchorStyles.Left }, 0, 0);
        _dest.Dock = DockStyle.Fill;
        destRow.Controls.Add(_dest, 1, 0);
        destRow.Controls.Add(browseDest, 2, 0);
        destRow.Controls.Add(openDest, 3, 0);

        var options = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false };
        options.Controls.AddRange(new Control[] { _covers, _split, _keepAll });

        // --- Envoi direct Wii/vWii en reseau local (FTP WiiXplorer / FTPii) ---
        _remoteRoot.Items.AddRange(new object[] { "/usb1", "/usb", "/sd", "/sd1", "/" });
        _remoteRoot.Text = "/usb";
        var detect = new Button { Text = "Détecter la Wii", AutoSize = true };
        detect.Click += async (_, _) => await DetectWiiAsync();
        var testFtp = new Button { Text = "Tester", AutoSize = true };
        testFtp.Click += async (_, _) => await TestFtpAsync();
        var sendNow = new Button { Text = "Envoyer maintenant", AutoSize = true };
        sendNow.Click += async (_, _) => await SendNowAsync();
        var launchHbc = new Button { Text = "Lancer WiiXplorer via HBC", AutoSize = true };
        launchHbc.Click += async (_, _) => await LaunchWiiXplorerAsync();
        var installHbc = new Button { Text = "Installer sur SD via HBC", AutoSize = true };
        installHbc.Click += async (_, _) => await InstallWiiXplorerAsync();
        var autoFtpii = new Button { Text = "Envoi auto via HBC (FTPii, sans toucher a la TV)", AutoSize = true };
        autoFtpii.Click += async (_, _) => await AutoSendFtpiiAsync();
        var networkRow = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = true };
        networkRow.Controls.AddRange(new Control[]
        {
            new Label { Text = "Wii/vWii (FTP WiiXplorer)  IP :", AutoSize = true, Anchor = AnchorStyles.Left },
            _wiiIp,
            new Label { Text = "Port :", AutoSize = true },
            _wiiPort,
            new Label { Text = "Dossier console :", AutoSize = true },
            _remoteRoot,
            new Label { Text = "Utilisateur :", AutoSize = true },
            _ftpUser,
            new Label { Text = "Mot de passe :", AutoSize = true },
            _ftpPass,
            detect, testFtp, sendNow, _sendAfter, launchHbc, installHbc, autoFtpii,
        });
        var networkBox = new GroupBox
        {
            Text = "Envoi direct Wii / vWii en réseau local — Homebrew Channel ouverte, ou WiiXplorer + serveur FTP démarré",
            Dock = DockStyle.Top,
            Height = 152,
            Padding = new Padding(8),
        };
        networkBox.Controls.Add(networkRow);
        _networkButtons.AddRange(new[] { detect, testFtp, sendNow, launchHbc, installHbc, autoFtpii });
        LoadSettings();

        _progress.Dock = DockStyle.Top;
        _progress.Height = 22;
        _progress.Minimum = 0;
        _progress.Maximum = 1000;

        var actionRow = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2 };
        actionRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        actionRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _convert.Dock = DockStyle.Fill;
        _cancel.Width = 110;
        actionRow.Controls.Add(_convert, 0, 0);
        actionRow.Controls.Add(_cancel, 1, 0);
        _convert.Click += async (_, _) => await ConvertAsync();
        _cancel.Click += (_, _) => _cts?.Cancel();

        _log.Multiline = true;
        _log.ReadOnly = true;
        _log.ScrollBars = ScrollBars.Vertical;
        _log.Dock = DockStyle.Fill;
        _log.Font = new Font("Consolas", 9.5f);
        _log.BackColor = Color.FromArgb(18, 22, 30);
        _log.ForeColor = Color.FromArgb(220, 230, 240);

        var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, SplitterDistance = 190 };
        split.Panel1.Controls.Add(_files);
        split.Panel2.Controls.Add(_log);

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 7, Padding = new Padding(10) };
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.Controls.Add(header, 0, 0);
        layout.Controls.Add(fileButtons, 0, 1);
        layout.Controls.Add(split, 0, 2);
        layout.Controls.Add(destRow, 0, 3);
        layout.Controls.Add(options, 0, 4);
        layout.Controls.Add(networkBox, 0, 5);
        var bottom = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, AutoSize = true };
        bottom.Controls.Add(_progress, 0, 0);
        bottom.Controls.Add(actionRow, 0, 1);
        layout.Controls.Add(bottom, 0, 6);
        Controls.Add(layout);

        if (args.Length > 0) AddPaths(args);
        string? dolphin = WiiConverter.FindDolphinTool();
        Log(dolphin != null
            ? $"DolphinTool détecté : {dolphin} (les RVZ/WIA/GCZ/CISO/NKit seront convertis tout seuls)."
            : "DolphinTool non détecté : ISO/WBFS/rétro/WAD marchent sans lui. Pour les RVZ, installe Dolphin ou copie DolphinTool.exe à côté de ce programme.");
        Log("Prêt. Glisse tes fichiers, choisis la destination, clique « Tout convertir ».");
    }

    private void AddPaths(IEnumerable<string> paths)
    {
        foreach (var p in paths)
            if (!_files.Items.Contains(p)) _files.Items.Add(p);
    }

    private void Log(string message)
    {
        if (InvokeRequired) { BeginInvoke(() => Log(message)); return; }
        _log.AppendText(message + Environment.NewLine);
    }


    private void SetBusy(bool busy)
    {
        _convert.Enabled = !busy;
        _cancel.Enabled = busy;
        foreach (var b in _networkButtons) b.Enabled = !busy;
    }

    private async Task ConvertAsync()
    {
        if (_files.Items.Count == 0)
        {
            MessageBox.Show(this, "Ajoute d'abord des fichiers ou un dossier (ou glisse-les dans la fenêtre).",
                "Wii ROM Converter", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        var inputs = _files.Items.Cast<string>().ToList();
        var options = new ConvertOptions
        {
            Destination = _dest.Text.Trim(),
            DownloadCovers = _covers.Checked,
            DownloadWiiTdb = _covers.Checked,
            SplitForFat32 = _split.Checked,
            KeepAllPartitions = _keepAll.Checked,
        };
        _cts = new CancellationTokenSource();
        SetBusy(true);
        _progress.Value = 0;
        try
        {
            var converter = new WiiConverter(Log, fraction =>
            {
                if (InvokeRequired) BeginInvoke(() => _progress.Value = (int)(fraction * 1000));
                else _progress.Value = (int)(fraction * 1000);
            });
            var result = await Task.Run(() => converter.ConvertAll(inputs, options, _cts.Token));
            _progress.Value = 1000;
            string summary = $"Terminé : {result.Succeeded} OK, {result.Skipped} ignoré(s), {result.Failed} erreur(s).";
            if (_sendAfter.Checked && result.Succeeded > 0)
            {
                Log("Envoi direct à la Wii/vWii...");
                _progress.Value = 0;
                var ftpResult = await UploadToWiiAsync(_cts.Token);
                summary += $"\n\nEnvoi console : {ftpResult.Uploaded} envoyé(s), {ftpResult.Skipped} déjà présent(s), {ftpResult.Failed} erreur(s).";
                _progress.Value = 1000;
            }
            else
            {
                summary += "\n\nCopie le contenu du dossier de destination à la racine de ta SD / partition FAT32, ou clique « Envoyer maintenant » pour l'envoyer en réseau local.";
            }
            MessageBox.Show(this, summary, "Wii ROM Converter", MessageBoxButtons.OK,
                result.Failed == 0 ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
        }
        catch (OperationCanceledException)
        {
            Log("Annulé.");
        }
        catch (Exception ex)
        {
            Log("ERREUR : " + ex.Message);
        }
        finally
        {
            SetBusy(false);
            _cts.Dispose();
            _cts = null;
        }
    }

    // ---------- envoi direct Wii/vWii ----------

    private FtpOptions FtpOptionsFromUi()
    {
        string host = _wiiIp.Text.Trim();
        if (host.Length == 0)
            throw new InvalidOperationException("Entre l'IP de la Wii/vWii (affichée par WiiXplorer quand son serveur FTP tourne), ou clique « Détecter la Wii ».");
        SaveSettings();
        return new FtpOptions
        {
            Host = host,
            Port = (int)_wiiPort.Value,
            User = _ftpUser.Text.Trim(),
            Password = _ftpPass.Text,
            RemoteRoot = _remoteRoot.Text.Trim(),
        };
    }

    private async Task<FtpUploadResult> UploadToWiiAsync(CancellationToken ct)
    {
        var opt = FtpOptionsFromUi();
        string localRoot = _dest.Text.Trim();
        var uploader = new WiiFtpUploader(Log, fraction =>
        {
            if (InvokeRequired) BeginInvoke(() => _progress.Value = (int)(fraction * 1000));
            else _progress.Value = (int)(fraction * 1000);
        });
        return await Task.Run(() => uploader.UploadTree(localRoot, opt, ct));
    }

    private async Task RunBusyAsync(Func<CancellationToken, Task> work)
    {
        _cts = new CancellationTokenSource();
        SetBusy(true);
        _progress.Value = 0;
        try
        {
            await work(_cts.Token);
        }
        catch (OperationCanceledException)
        {
            Log("Annulé. Relance l'envoi quand tu veux : il reprendra où il s'était arrêté.");
        }
        catch (Exception ex)
        {
            Log("ERREUR : " + ex.Message);
            MessageBox.Show(this, ex.Message, "Wii ROM Converter", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            SetBusy(false);
            _cts.Dispose();
            _cts = null;
        }
    }

    private Task DetectWiiAsync() => RunBusyAsync(async ct =>
    {
        Log("Recherche d'un serveur FTP Wii sur le réseau local...");
        var uploader = new WiiFtpUploader(Log);
        var found = await Task.Run(() => uploader.DiscoverWii(ct));
        if (found.Count > 0)
        {
            _wiiIp.Text = found[0];
            Log(found.Count == 1
                ? $"IP remplie automatiquement : {found[0]}. Clique « Tester » pour vérifier /usb ou /sd."
                : $"{found.Count} serveurs FTP trouvés, j'ai mis le premier ({found[0]}). Vérifie avec « Tester », change l'IP si ce n'est pas la console.");
            SaveSettings();
        }
    });

    private Task TestFtpAsync() => RunBusyAsync(async ct =>
    {
        var opt = FtpOptionsFromUi();
        Log($"Test de connexion FTP vers {opt.Host}:{opt.Port}{opt.RemoteRoot}...");
        var uploader = new WiiFtpUploader(Log);
        string report = await Task.Run(() => uploader.TestConnection(opt, ct));
        Log(report);
        MessageBox.Show(this, report + "\n\nLa console répond, tu peux envoyer.", "Wii ROM Converter",
            MessageBoxButtons.OK, MessageBoxIcon.Information);
    });

    private Task SendNowAsync() => RunBusyAsync(async ct =>
    {
        var result = await UploadToWiiAsync(ct);
        _progress.Value = 1000;
        MessageBox.Show(this,
            $"Envoi terminé : {result.Uploaded} envoyé(s), {result.Skipped} déjà présent(s), {result.Failed} erreur(s).\n\n" +
            "Quitte WiiXplorer sur la console et lance USB Loader GX.",
            "Wii ROM Converter", MessageBoxButtons.OK,
            result.Failed == 0 ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
    });

    private async Task<string> EnsureConsoleIpAsync(CancellationToken ct)
    {
        string ip = _wiiIp.Text.Trim();
        if (ip.Length > 0) return ip;
        Log("IP vide : recherche de la console sur le réseau local...");
        var uploader = new WiiFtpUploader(Log);
        var found = await Task.Run(() => uploader.DiscoverWii(ct));
        if (found.Count == 0)
            throw new InvalidOperationException("Console introuvable sur le réseau. Ouvre la Homebrew Channel sur la Wii/vWii, puis tape son IP (bouton HOME dans la HBC pour l'afficher) ou relance la détection.");
        _wiiIp.Text = found[0];
        SaveSettings();
        return found[0];
    }

    private Task LaunchWiiXplorerAsync() => RunBusyAsync(async ct =>
    {
        string ip = await EnsureConsoleIpAsync(ct);
        var wiiload = new WiiloadClient(Log);
        var (dol, _) = await Task.Run(() => wiiload.GetWiiXplorer(ct));
        Log("Envoi de WiiXplorer à la Homebrew Channel (la console doit être sur l'écran principal de la HBC)...");
        await Task.Run(() => wiiload.SendExecutable(ip, dol, "boot.dol", ct));
        Log("WiiXplorer doit démarrer sur la TV. Démarre son serveur FTP depuis le menu réseau, je détecte la suite tout seul.");
        bool ftpUp = await Task.Run(() => wiiload.WaitForFtp(ip, (int)_wiiPort.Value, TimeSpan.FromMinutes(3), ct));
        if (ftpUp)
        {
            var opt = FtpOptionsFromUi();
            var uploader = new WiiFtpUploader(Log);
            Log(await Task.Run(() => uploader.TestConnection(opt, ct)));
            MessageBox.Show(this, "WiiXplorer tourne sur la console et son serveur FTP répond.\nTu peux cliquer « Envoyer maintenant », ou cocher l'envoi après conversion.",
                "Wii ROM Converter", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        else
        {
            Log("Serveur FTP toujours pas détecté après 3 minutes. Vérifie sur la TV que WiiXplorer est ouvert et que son serveur FTP est démarré, puis clique « Tester ».");
        }
    });

    private Task InstallWiiXplorerAsync() => RunBusyAsync(async ct =>
    {
        string ip = await EnsureConsoleIpAsync(ct);
        var wiiload = new WiiloadClient(Log);
        var (_, installZip) = await Task.Run(() => wiiload.GetWiiXplorer(ct));
        Log("Envoi du paquet WiiXplorer à la Homebrew Channel pour installation sur la SD...");
        await Task.Run(() => wiiload.SendAppZip(ip, installZip, "wiixplorer.zip", ct));
        MessageBox.Show(this,
            "Paquet envoyé. Sur la TV, la Homebrew Channel demande confirmation : accepte, WiiXplorer s'installe dans SD:/apps/wiixplorer.\n\n" +
            "Ensuite lance-le depuis la HBC et démarre son serveur FTP, ou utilise « Lancer WiiXplorer via Homebrew Channel » pour le démarrer directement depuis ici.",
            "Wii ROM Converter", MessageBoxButtons.OK, MessageBoxIcon.Information);
    });


    private Task AutoSendFtpiiAsync() => RunBusyAsync(async ct =>
    {
        string ip = await EnsureConsoleIpAsync(ct);
        var wiiload = new WiiloadClient(Log);
        var (dol, _) = await Task.Run(() => wiiload.GetHomebrew("ftpii", "FTPii", ct));
        Log("Envoi de FTPii a la Homebrew Channel (console sur l'ecran principal de la HBC). Son serveur FTP demarre tout seul, rien a toucher sur la TV.");
        await Task.Run(() => wiiload.SendExecutable(ip, dol, "boot.dol", ct));
        bool ftpUp = await Task.Run(() => wiiload.WaitForFtp(ip, (int)_wiiPort.Value, TimeSpan.FromSeconds(60), ct,
            "FTPii demarre son serveur FTP tout seul, laisse-lui quelques secondes."));
        if (!ftpUp)
            throw new InvalidOperationException("FTPii lance mais son serveur FTP ne repond pas apres 60 secondes. Verifie sur la TV ce que FTPii affiche, ou passe par WiiXplorer.");
        Log($"FTPii pret, envoi automatique vers {ip}{_remoteRoot.Text}...");
        FtpUploadResult result;
        try
        {
            result = await UploadToWiiAsync(ct);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(ex.Message +
                " Si FTPii ne voit pas ton disque USB (frequent avec les disques durs), ce n'est pas un bug de l'app : " +
                "reviens a la Homebrew Channel, clique « Lancer WiiXplorer via HBC », demarre son serveur FTP sur la TV, puis « Envoyer maintenant ».");
        }
        _progress.Value = 1000;
        MessageBox.Show(this,
            $"Envoi auto termine : {result.Uploaded} envoye(s), {result.Skipped} deja present(s), {result.Failed} erreur(s).\n\n" +
            "Quitte FTPii sur la console et lance USB Loader GX.",
            "Wii ROM Converter", MessageBoxButtons.OK,
            result.Failed == 0 ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
    });

    private static string SettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "WiiRomConverter", "settings.txt");

    private void SaveSettings()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            File.WriteAllLines(SettingsPath, new[]
            {
                "ip=" + _wiiIp.Text.Trim(),
                "port=" + (int)_wiiPort.Value,
                "root=" + _remoteRoot.Text.Trim(),
                "user=" + _ftpUser.Text.Trim(),
                "sendAfter=" + _sendAfter.Checked,
                "dest=" + _dest.Text.Trim(),
                // mot de passe volontairement jamais enregistre
            });
        }
        catch { /* reglages best effort */ }
    }

    private void LoadSettings()
    {
        try
        {
            if (!File.Exists(SettingsPath)) return;
            foreach (var line in File.ReadAllLines(SettingsPath))
            {
                var parts = line.Split('=', 2);
                if (parts.Length != 2) continue;
                switch (parts[0])
                {
                    case "ip": _wiiIp.Text = parts[1]; break;
                    case "port": if (int.TryParse(parts[1], out int p)) _wiiPort.Value = Math.Clamp(p, 1, 65535); break;
                    case "root": _remoteRoot.Text = parts[1]; break;
                    case "user": _ftpUser.Text = parts[1]; break;
                    case "sendAfter": _sendAfter.Checked = parts[1] == "True"; break;
                    case "dest": if (parts[1].Length > 0) _dest.Text = parts[1]; break;
                }
            }
        }
        catch { /* reglages best effort */ }
    }
}
