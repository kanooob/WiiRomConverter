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
    private CancellationTokenSource? _cts;

    public MainForm(string[] args)
    {
        Text = "Wii ROM Converter — tout-en-un Wii / GameCube / rétro";
        Width = 980;
        Height = 720;
        MinimumSize = new Size(820, 600);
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
            "Ensuite : copie le CONTENU du dossier de destination à la racine de ta SD / partition FAT32,\n" +
            "active les sources Wii + GameCube dans USB Loader GX, et c'est tout.",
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

        var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, SplitterDistance = 230 };
        split.Panel1.Controls.Add(_files);
        split.Panel2.Controls.Add(_log);

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 6, Padding = new Padding(10) };
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.Controls.Add(header, 0, 0);
        layout.Controls.Add(fileButtons, 0, 1);
        layout.Controls.Add(split, 0, 2);
        layout.Controls.Add(destRow, 0, 3);
        layout.Controls.Add(options, 0, 4);
        var bottom = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, AutoSize = true };
        bottom.Controls.Add(_progress, 0, 0);
        bottom.Controls.Add(actionRow, 0, 1);
        layout.Controls.Add(bottom, 0, 5);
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
        _convert.Enabled = false;
        _cancel.Enabled = true;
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
            MessageBox.Show(this,
                $"Terminé : {result.Succeeded} OK, {result.Skipped} ignoré(s), {result.Failed} erreur(s).\n\n" +
                "Copie le contenu du dossier de destination à la racine de ta SD / partition FAT32.",
                "Wii ROM Converter", MessageBoxButtons.OK,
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
            _convert.Enabled = true;
            _cancel.Enabled = false;
            _cts.Dispose();
            _cts = null;
        }
    }
}
