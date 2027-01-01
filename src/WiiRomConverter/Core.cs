using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Text;

namespace WiiRomConverter;

public sealed class ConvertOptions
{
    public required string Destination { get; init; }
    public bool DownloadCovers { get; init; } = true;
    public bool DownloadWiiTdb { get; init; } = true;
    public bool SplitForFat32 { get; init; } = true;
    public bool KeepAllPartitions { get; init; }
    /// <summary>Test hook / advanced override. 0 = default FAT32 split size.</summary>
    public long SplitSizeBytes { get; init; }
}

public sealed class ConvertResult
{
    public int Succeeded { get; set; }
    public int Failed { get; set; }
    public int Skipped { get; set; }
}

public sealed class WiiConverter
{
    private const long WiiSectorSize = 0x8000;
    private const long WiiSectorsPerDisc = 143432L * 2; // dual layer upper bound
    private const long WbfsBlockSize = 2L * 1024 * 1024;
    private const long DefaultSplitSize = 4294934528L; // wbfs_file default, < FAT32 4 GiB limit
    private const long GameCubeDiscSize = 1459978240L;

    private static readonly HashSet<string> ArchiveExt = new(StringComparer.OrdinalIgnoreCase)
        { ".zip", ".7z", ".rar" };

    private static readonly Dictionary<string, string> RetroFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        [".nes"] = "fceugx/roms", [".fds"] = "fceugx/roms", [".unf"] = "fceugx/roms", [".unif"] = "fceugx/roms",
        [".smc"] = "snes9xgx/roms", [".sfc"] = "snes9xgx/roms", [".fig"] = "snes9xgx/roms",
        [".swc"] = "snes9xgx/roms", [".bsx"] = "snes9xgx/roms",
        [".gb"] = "vbagx/roms", [".gbc"] = "vbagx/roms", [".gba"] = "vbagx/roms", [".dmg"] = "vbagx/roms",
        [".md"] = "genplus/roms", [".gen"] = "genplus/roms", [".smd"] = "genplus/roms",
        [".sms"] = "genplus/roms", [".gg"] = "genplus/roms", [".sg"] = "genplus/roms", [".32x"] = "genplus/roms",
        [".n64"] = "wii64/roms", [".z64"] = "wii64/roms", [".v64"] = "wii64/roms",
        [".nds"] = "desmume/roms",
        [".pce"] = "wiimednafen/roms", [".a26"] = "wiimednafen/roms", [".a78"] = "wiimednafen/roms",
        [".lnx"] = "wiimednafen/roms", [".ws"] = "wiimednafen/roms", [".wsc"] = "wiimednafen/roms",
        [".cue"] = "wiisx/isos", [".img"] = "wiisx/isos", [".pbp"] = "wiisx/isos",
    };

    private readonly Action<string> _log;
    private readonly Action<double> _progress; // 0..1 overall
    private readonly List<string> _tempDirs = new();
    private ConvertOptions _opt = null!;
    private int _totalFiles;
    private int _doneFiles;

    public WiiConverter(Action<string> log, Action<double>? progress = null)
    {
        _log = log;
        _progress = progress ?? (_ => { });
    }

    public ConvertResult ConvertAll(IEnumerable<string> inputs, ConvertOptions options, CancellationToken ct = default)
    {
        _opt = options;
        Directory.CreateDirectory(options.Destination);
        var result = new ConvertResult();
        try
        {
            var files = ExpandInputs(inputs, ct);
            _totalFiles = Math.Max(1, files.Count);
            _doneFiles = 0;
            if (files.Count == 0)
            {
                _log("Aucun fichier reconnu. Formats : ISO/GCM/WBFS/RVZ/WIA/GCZ/CISO, ZIP/7Z/RAR, WAD, ROMs retro (NES, SNES, GB/GBC/GBA, Mega Drive, N64...).");
                result.Failed++;
                return result;
            }
            _log($"{files.Count} fichier(s) a traiter -> {options.Destination}");
            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (ConvertOne(file, ct)) result.Succeeded++;
                    else result.Skipped++;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    result.Failed++;
                    _log($"ERREUR {Path.GetFileName(file)} : {ex.Message}");
                }
                _doneFiles++;
                ReportProgress(0);
            }
            if (options.DownloadCovers && options.DownloadWiiTdb)
                TryDownloadWiiTdb(ct);
            WriteReadme();
            _log($"Termine : {result.Succeeded} OK, {result.Skipped} ignore(s), {result.Failed} erreur(s).");
            _log("Copie le CONTENU du dossier de destination a la racine de ta SD / partition FAT32 (wbfs/, games/, apps/, wad/...) puis relance USB Loader GX.");
            return result;
        }
        finally
        {
            foreach (var d in _tempDirs)
            {
                try { Directory.Delete(d, true); } catch { /* temp cleanup best effort */ }
            }
            _tempDirs.Clear();
        }
    }

    private void ReportProgress(double fractionOfCurrent)
    {
        double overall = (_doneFiles + Math.Clamp(fractionOfCurrent, 0, 1)) / _totalFiles;
        _progress(Math.Clamp(overall, 0, 1));
    }

    // ---------- input expansion ----------

    private List<string> ExpandInputs(IEnumerable<string> inputs, CancellationToken ct)
    {
        var files = new List<string>();
        foreach (var input in inputs)
        {
            ct.ThrowIfCancellationRequested();
            if (Directory.Exists(input))
            {
                foreach (var f in Directory.EnumerateFiles(input, "*", SearchOption.AllDirectories).OrderBy(x => x))
                    AddFile(files, f, ct);
            }
            else if (File.Exists(input))
            {
                AddFile(files, input, ct);
            }
            else _log($"Introuvable, ignore : {input}");
        }
        // A .bin next to a .cue is copied with the cue, not treated as a Mega Drive ROM.
        var cueBins = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in files.Where(f => f.EndsWith(".cue", StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                foreach (var line in File.ReadLines(f))
                {
                    var m = System.Text.RegularExpressions.Regex.Match(line, "FILE\\s+\"([^\"]+)\"", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    if (m.Success) cueBins.Add(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(f)!, m.Groups[1].Value)));
                }
            }
            catch { }
        }
        files.RemoveAll(f => cueBins.Contains(Path.GetFullPath(f)));
        return files;
    }

    private void AddFile(List<string> files, string path, CancellationToken ct)
    {
        string ext = Path.GetExtension(path);
        string name = Path.GetFileName(path);
        // Split WBFS continuation parts are handled through the .wbfs head file.
        if (System.Text.RegularExpressions.Regex.IsMatch(ext, @"^\.wbf\d+$", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            return;
        if (ArchiveExt.Contains(ext))
        {
            var extracted = ExtractArchive(path, ct);
            if (extracted == null) return;
            foreach (var f in Directory.EnumerateFiles(extracted, "*", SearchOption.AllDirectories).OrderBy(x => x))
                AddFile(files, f, ct);
            return;
        }
        if (IsSupported(path)) files.Add(path);
    }

    private static bool IsSupported(string path)
    {
        string ext = Path.GetExtension(path);
        string lower = path.ToLowerInvariant();
        if (lower.EndsWith(".nkit.iso") || lower.EndsWith(".nkit.gcz")) return true;
        return ext.ToLowerInvariant() switch
        {
            ".iso" or ".gcm" or ".wbfs" or ".rvz" or ".wia" or ".gcz" or ".ciso" or ".wad" or ".bin" => true,
            _ => RetroFolders.ContainsKey(ext),
        };
    }

    private string? ExtractArchive(string path, CancellationToken ct)
    {
        string dir = Path.Combine(Path.GetTempPath(), "WiiRomConverter-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        _log($"Archive : {Path.GetFileName(path)} -> extraction...");
        if (path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            ZipFile.ExtractToDirectory(path, dir, overwriteFiles: true);
            return dir;
        }
        string? sevenZip = FindTool("7z.exe", new[]
        {
            @"C:\Program Files\7-Zip\7z.exe", @"C:\Program Files (x86)\7-Zip\7z.exe",
        });
        if (sevenZip == null)
        {
            _log($"ERREUR {Path.GetFileName(path)} : 7-Zip introuvable pour extraire ce format. Installe 7-Zip (7-zip.org) ou extrais l'archive toi-meme puis re-glisse le contenu.");
            return null;
        }
        RunTool(sevenZip, $"x -y -o\"{dir}\" \"{path}\"", ct);
        return dir;
    }

    // ---------- per-file conversion ----------

    private bool ConvertOne(string path, CancellationToken ct)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        string lower = path.ToLowerInvariant();

        if (ext == ".wad") return ConvertWad(path, ct);
        if (RetroFolders.TryGetValue(ext, out var retroFolder)) return CopyRetro(path, retroFolder, ct);
        if (ext == ".bin") return CopyRetro(path, "genplus/roms", ct); // Mega Drive .bin (cue bins filtered earlier)

        // Disc images.
        string workPath = path;
        bool needsDolphin = ext is ".rvz" or ".wia" or ".gcz" or ".ciso"
            || lower.EndsWith(".nkit.iso") || lower.EndsWith(".nkit.gcz");
        if (needsDolphin)
        {
            workPath = ConvertWithDolphinTool(path, ct);
            ext = ".iso";
        }

        if (ext == ".wbfs") return ConvertWbfsInput(workPath, ct);
        if (ext is ".iso" or ".gcm") return ConvertDiscIso(workPath, path, ct);

        _log($"Ignore (format non reconnu) : {Path.GetFileName(path)}");
        return false;
    }

    private bool ConvertDiscIso(string isoPath, string originalPath, CancellationToken ct)
    {
        var header = ReadBytes(isoPath, 0, 0x100);
        bool isWii = header.Length >= 0x20 && header[0x18] == 0x5D && header[0x19] == 0x1C && header[0x1A] == 0x9E && header[0x1B] == 0xA3;
        bool isGc = header.Length >= 0x20 && header[0x1C] == 0xC2 && header[0x1D] == 0x33 && header[0x1E] == 0x9F && header[0x1F] == 0x3D;
        string id = ReadAscii(header, 0, 6);
        string title = ReadAscii(header, 0x20, 64);
        if (string.IsNullOrWhiteSpace(title)) title = Path.GetFileNameWithoutExtension(originalPath);
        title = Sanitize(title);

        if (isWii)
        {
            if (!IsValidId(id)) throw new InvalidDataException("ID de jeu Wii illisible dans l'en-tete du disque.");
            _log($"Wii : {title} [{id}] -> WBFS scrubbe" + (_opt.KeepAllPartitions ? " (toutes partitions)" : " (partition jeu seulement)"));
            string dir = Path.Combine(_opt.Destination, "wbfs", $"{title} [{id}]");
            Directory.CreateDirectory(dir);
            string outBase = Path.Combine(dir, id);
            WriteWbfsFromIso(isoPath, header, outBase, ct);
            DownloadCovers(id, ct);
            return true;
        }
        if (isGc)
        {
            if (!IsValidId(id)) throw new InvalidDataException("ID de jeu GameCube illisible dans l'en-tete du disque.");
            int discNumber = header.Length > 6 ? header[6] : 0;
            string fileName = Path.GetFileName(originalPath).ToLowerInvariant();
            bool secondDisc = discNumber >= 1 || fileName.Contains("disc 2") || fileName.Contains("disc2")
                              || fileName.Contains("disk 2") || fileName.Contains("disk2") || fileName.Contains("(disc 2)");
            string dir = Path.Combine(_opt.Destination, "games", $"{title} [{id}]");
            Directory.CreateDirectory(dir);
            string dest = Path.Combine(dir, secondDisc ? "disc2.iso" : "game.iso");
            _log($"GameCube : {title} [{id}] -> games/{title} [{id}]/{Path.GetFileName(dest)} (Nintendont)");
            CopyFileProgress(isoPath, dest, ct);
            DownloadCovers(id, ct);
            return true;
        }
        // Unknown ISO: most likely PS1 / Sega CD for WiiSX / Genesis Plus GX.
        _log($"ISO sans en-tete Wii/GameCube : {Path.GetFileName(originalPath)} -> wiisx/isos (PS1). Si c'est un jeu Sega CD, deplace-le dans genplus/roms.");
        return CopyRetro(originalPath, "wiisx/isos", ct);
    }

    private bool ConvertWbfsInput(string wbfsPath, CancellationToken ct)
    {
        var parts = SplitParts(wbfsPath);
        using var vs = new VirtualStream(parts);
        var head = ReadExact(vs, 0, 12);
        if (Encoding.ASCII.GetString(head, 0, 4) != "WBFS") throw new InvalidDataException("Fichier .wbfs invalide (magic absent).");
        long hdSec = 1L << head[8];
        var discHeader = ReadExact(vs, hdSec, 0x100);
        string id = ReadAscii(discHeader, 0, 6);
        string title = Sanitize(ReadAscii(discHeader, 0x20, 64));
        if (string.IsNullOrWhiteSpace(title)) title = Path.GetFileNameWithoutExtension(wbfsPath);
        bool isGc = discHeader[0x1C] == 0xC2 && discHeader[0x1D] == 0x33 && discHeader[0x1E] == 0x9F && discHeader[0x1F] == 0x3D;
        bool isWii = discHeader[0x18] == 0x5D && discHeader[0x19] == 0x1C && discHeader[0x1A] == 0x9E && discHeader[0x1B] == 0xA3;
        if (!IsValidId(id)) throw new InvalidDataException("ID illisible dans le fichier WBFS.");

        if (isGc && !isWii)
        {
            string dir = Path.Combine(_opt.Destination, "games", $"{title} [{id}]");
            Directory.CreateDirectory(dir);
            string dest = Path.Combine(dir, discHeader[6] >= 1 ? "disc2.iso" : "game.iso");
            _log($"GameCube (WBFS) : {title} [{id}] -> {dest}");
            ExtractWbfsToIso(vs, head, dest, GameCubeDiscSize, ct);
            DownloadCovers(id, ct);
            return true;
        }
        // Wii WBFS: normalize name/layout and FAT32 splitting, content untouched.
        string outDir = Path.Combine(_opt.Destination, "wbfs", $"{title} [{id}]");
        Directory.CreateDirectory(outDir);
        _log($"Wii (deja WBFS) : {title} [{id}] -> wbfs/{title} [{id}]/{id}.wbfs");
        using (var writer = new SplitWriter(Path.Combine(outDir, id), SplitSize()))
        {
            vs.Position = 0;
            CopyStreamProgress(vs, writer, vs.Length, ct);
        }
        DownloadCovers(id, ct);
        return true;
    }

    private bool ConvertWad(string path, CancellationToken ct)
    {
        string? titleId = TryReadWadTitleId(path);
        string dir = Path.Combine(_opt.Destination, "wad");
        Directory.CreateDirectory(dir);
        string dest = Path.Combine(dir, Path.GetFileName(path));
        _log($"WAD : {Path.GetFileName(path)}" + (titleId != null ? $" [{titleId}]" : "") + " -> wad/ (a installer avec un WAD manager, ou via EmuNAND dans USB Loader GX)");
        CopyFileProgress(path, dest, ct);
        if (titleId != null && titleId.Length == 4) DownloadCovers(titleId, ct);
        return true;
    }

    private bool CopyRetro(string path, string folder, CancellationToken ct)
    {
        string dir = Path.Combine(_opt.Destination, folder.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(dir);
        string dest = Path.Combine(dir, Path.GetFileName(path));
        _log($"{Path.GetFileName(path)} -> {folder}/");
        CopyFileProgress(path, dest, ct);
        // Copy .cue companion .bin files too.
        if (path.EndsWith(".cue", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var line in File.ReadLines(path))
            {
                var m = System.Text.RegularExpressions.Regex.Match(line, "FILE\\s+\"([^\"]+)\"", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (!m.Success) continue;
                string bin = Path.Combine(Path.GetDirectoryName(path)!, m.Groups[1].Value);
                if (File.Exists(bin)) CopyFileProgress(bin, Path.Combine(dir, Path.GetFileName(bin)), ct);
            }
        }
        return true;
    }

    // ---------- WBFS writing (ISO -> scrubbed .wbfs, FAT32 split) ----------

    private long SplitSize() => !_opt.SplitForFat32 ? long.MaxValue
        : _opt.SplitSizeBytes > 0 ? _opt.SplitSizeBytes : DefaultSplitSize;

    private void WriteWbfsFromIso(string isoPath, byte[] discHeader, string outBase, CancellationToken ct)
    {
        var used = WiiUsedRanges(isoPath, ct);
        long isoSize = new FileInfo(isoPath).Length;
        int blocksPerDisc = (int)((WiiSectorsPerDisc * WiiSectorSize + WbfsBlockSize - 1) / WbfsBlockSize);
        int blocksToScan = (int)Math.Min(blocksPerDisc, (isoSize + WbfsBlockSize - 1) / WbfsBlockSize);

        // Pass 1: decide which 2 MiB blocks hold real data (scrubbing).
        var table = new ushort[blocksPerDisc];
        var kept = new List<int>();
        var buffer = new byte[WbfsBlockSize];
        using (var iso = File.OpenRead(isoPath))
        {
            for (int i = 0; i < blocksToScan; i++)
            {
                ct.ThrowIfCancellationRequested();
                FillMaskedBlock(iso, i, used, buffer);
                bool allZero = true;
                foreach (byte b in buffer) if (b != 0) { allZero = false; break; }
                if (!allZero || i == 0)
                {
                    table[i] = (ushort)(kept.Count + 1); // block 0 = header/disc-info area
                    kept.Add(i);
                }
                if ((i & 63) == 0) ReportProgress(0.45 * i / Math.Max(1, blocksToScan));
            }
        }

        long totalSize = WbfsBlockSize + (long)kept.Count * WbfsBlockSize;
        _log($"  {kept.Count} blocs de 2 Mio conserves, taille WBFS ~{totalSize / (1024.0 * 1024):0} Mio" +
             (totalSize > SplitSize() ? ", decoupe FAT32 (.wbfs + .wbf1...)" : ""));

        // Header sector (512) + disc info (header copy + WLBA table), padded to one WBFS block.
        var headBlock = new byte[WbfsBlockSize];
        Encoding.ASCII.GetBytes("WBFS").CopyTo(headBlock, 0);
        WriteBe32(headBlock, 4, (uint)(totalSize / 512));
        headBlock[8] = 9;   // hd sector size 2^9 = 512
        headBlock[9] = 21;  // wbfs block size 2^21 = 2 MiB
        headBlock[12] = 1;  // disc table: slot 0 occupied
        Array.Copy(discHeader, 0, headBlock, 512, 0x100);
        for (int i = 0; i < blocksPerDisc; i++)
        {
            headBlock[512 + 0x100 + i * 2] = (byte)(table[i] >> 8);
            headBlock[512 + 0x100 + i * 2 + 1] = (byte)(table[i] & 0xFF);
        }

        using var writer = new SplitWriter(outBase, SplitSize());
        writer.Write(headBlock, 0, headBlock.Length);
        using (var iso = File.OpenRead(isoPath))
        {
            for (int k = 0; k < kept.Count; k++)
            {
                ct.ThrowIfCancellationRequested();
                FillMaskedBlock(iso, kept[k], used, buffer);
                writer.Write(buffer, 0, buffer.Length);
                if ((k & 31) == 0) ReportProgress(0.45 + 0.55 * k / Math.Max(1, kept.Count));
            }
        }
    }

    /// <summary>Ranges of a Wii disc that hold real data: header/partition table area + selected partitions.</summary>
    private List<(long Start, long End)> WiiUsedRanges(string isoPath, CancellationToken ct)
    {
        long isoSize = new FileInfo(isoPath).Length;
        if (isoSize < 0x50000) throw new InvalidDataException("ISO Wii trop petite / tronquee.");
        var ranges = new List<(long, long)> { (0, 0x50000) };
        var partInfo = ReadBytes(isoPath, 0x40000, 0x20);
        int partitionsFound = 0;
        for (int group = 0; group < 4; group++)
        {
            uint count = ReadBe32(partInfo, group * 8);
            long tableOffset = (long)ReadBe32(partInfo, group * 8 + 4) << 2;
            if (count == 0 || count > 64 || tableOffset <= 0 || tableOffset + count * 8 > isoSize) continue;
            var entries = ReadBytes(isoPath, tableOffset, (int)count * 8);
            for (int i = 0; i < count; i++)
            {
                long partOffset = (long)ReadBe32(entries, i * 8) << 2;
                uint type = ReadBe32(entries, i * 8 + 4);
                partitionsFound++;
                if (type != 0 && !_opt.KeepAllPartitions) continue; // game partition only
                if (partOffset <= 0 || partOffset + 0x2C0 > isoSize)
                    throw new InvalidDataException($"Table des partitions incoherente (partition {i} hors fichier). ISO probablement tronquee ou NKit : passe-la d'abord en ISO complete.");
                var ph = ReadBytes(isoPath, partOffset, 0x2C0);
                long dataOffset = (long)ReadBe32(ph, 0x2B8) << 2;
                long dataSize = (long)ReadBe32(ph, 0x2BC) << 2;
                long end = partOffset + dataOffset + dataSize;
                if (dataOffset <= 0 || end > isoSize)
                    throw new InvalidDataException("Partition Wii plus grande que le fichier : ISO tronquee ou scrubbee façon NKit. Il faut une ISO complete (ou RVZ) pour convertir proprement.");
                ranges.Add((partOffset, end));
            }
        }
        if (partitionsFound == 0)
            throw new InvalidDataException("Aucune partition Wii trouvee : ce n'est pas une ISO Wii complete (NKit/trimmee ?).");
        ranges.Sort();
        return ranges;
    }

    private static void FillMaskedBlock(Stream iso, int blockIndex, List<(long Start, long End)> used, byte[] buffer)
    {
        Array.Clear(buffer);
        long blockStart = (long)blockIndex * WbfsBlockSize;
        long blockEnd = blockStart + WbfsBlockSize;
        foreach (var (start, end) in used)
        {
            long s = Math.Max(start, blockStart);
            long e = Math.Min(end, blockEnd);
            if (e <= s) continue;
            iso.Position = s;
            int offset = (int)(s - blockStart);
            int remaining = (int)(e - s);
            while (remaining > 0)
            {
                int read = iso.Read(buffer, offset, remaining);
                if (read == 0) break;
                offset += read;
                remaining -= read;
            }
        }
    }

    private void ExtractWbfsToIso(VirtualStream vs, byte[] head, string dest, long discSize, CancellationToken ct)
    {
        long hdSec = 1L << head[8];
        long wbfsSec = 1L << head[9];
        int blocksPerDisc = (int)((WiiSectorsPerDisc * WiiSectorSize + wbfsSec - 1) / wbfsSec);
        var tableBytes = ReadExact(vs, hdSec + 0x100, blocksPerDisc * 2);
        using var outFs = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
        var buffer = new byte[wbfsSec];
        long blocksNeeded = (discSize + wbfsSec - 1) / wbfsSec;
        for (long i = 0; i < blocksNeeded; i++)
        {
            ct.ThrowIfCancellationRequested();
            ushort phys = (ushort)((tableBytes[i * 2] << 8) | tableBytes[i * 2 + 1]);
            long toWrite = Math.Min(wbfsSec, discSize - i * wbfsSec);
            if (phys == 0)
            {
                Array.Clear(buffer);
            }
            else
            {
                vs.Position = phys * wbfsSec;
                int read = 0;
                while (read < buffer.Length)
                {
                    int r = vs.Read(buffer, read, buffer.Length - read);
                    if (r == 0) break;
                    read += r;
                }
                if (read < buffer.Length) Array.Clear(buffer, read, buffer.Length - read);
            }
            outFs.Write(buffer, 0, (int)toWrite);
            if ((i & 31) == 0) ReportProgress((double)i / blocksNeeded);
        }
    }

    // ---------- DolphinTool (RVZ/WIA/GCZ/CISO/NKit -> ISO) ----------

    public static string? FindDolphinTool()
    {
        string exeDir = AppContext.BaseDirectory;
        var candidates = new List<string>
        {
            Path.Combine(exeDir, "DolphinTool.exe"),
            Path.Combine(exeDir, "Dolphin", "DolphinTool.exe"),
            @"C:\Program Files\Dolphin\DolphinTool.exe",
            @"C:\Program Files (x86)\Dolphin\DolphinTool.exe",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Dolphin", "DolphinTool.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Dolphin", "DolphinTool.exe"),
        };
        foreach (var c in candidates) if (File.Exists(c)) return c;
        return FindTool("DolphinTool.exe", Array.Empty<string>());
    }

    private string ConvertWithDolphinTool(string path, CancellationToken ct)
    {
        string? tool = FindDolphinTool();
        if (tool == null)
            throw new InvalidOperationException(
                $"{Path.GetFileName(path)} : format Dolphin (RVZ/WIA/GCZ/CISO/NKit). DolphinTool.exe introuvable : installe Dolphin (dolphin-emu.org) ou copie DolphinTool.exe a cote de WiiRomConverter.exe, puis relance. Apres ca, la conversion se fera toute seule, sans ouvrir Dolphin.");
        string dir = Path.Combine(Path.GetTempPath(), "WiiRomConverter-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        string outIso = Path.Combine(dir, Path.GetFileNameWithoutExtension(path) + ".iso");
        _log($"{Path.GetFileName(path)} -> ISO via DolphinTool (automatique)...");
        RunTool(tool, $"convert -i \"{path}\" -o \"{outIso}\" -f iso", ct);
        if (!File.Exists(outIso)) throw new InvalidOperationException("DolphinTool n'a pas produit d'ISO.");
        return outIso;
    }

    private void RunTool(string exe, string args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(exe, args)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Impossible de lancer {exe}");
        using var reg = ct.Register(() => { try { proc.Kill(true); } catch { } });
        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"{Path.GetFileName(exe)} a echoue (code {proc.ExitCode}) : {(stderr + stdout).Trim()}");
    }

    private static string? FindTool(string name, IEnumerable<string> candidates)
    {
        foreach (var c in candidates) if (File.Exists(c)) return c;
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (pathEnv != null)
            foreach (var dir in pathEnv.Split(Path.PathSeparator))
            {
                try
                {
                    string p = Path.Combine(dir.Trim(), name);
                    if (File.Exists(p)) return p;
                }
                catch { }
            }
        return null;
    }

    // ---------- GameTDB covers + wiitdb.xml ----------

    public static List<string> CoverLocales(string id)
    {
        var locales = new List<string>();
        if (id.Length >= 4)
        {
            switch (char.ToUpperInvariant(id[3]))
            {
                case 'P': locales.AddRange(new[] { "FR", "EN" }); break;
                case 'E': locales.AddRange(new[] { "US", "EN" }); break;
                case 'J': locales.AddRange(new[] { "JA", "EN" }); break;
                case 'K': locales.AddRange(new[] { "KO", "EN" }); break;
                default: locales.AddRange(new[] { "EN", "US", "FR" }); break;
            }
        }
        foreach (var l in new[] { "EN", "US", "FR" }) if (!locales.Contains(l)) locales.Add(l);
        return locales;
    }

    public static IEnumerable<string> CoverUrls(string id, string kind)
    {
        foreach (var loc in CoverLocales(id))
            yield return $"https://art.gametdb.com/wii/{kind}/{loc}/{id}.png";
    }

    private void DownloadCovers(string id, CancellationToken ct)
    {
        if (!_opt.DownloadCovers) return;
        string images = Path.Combine(_opt.Destination, "apps", "usbloader_gx", "images");
        var jobs = new (string[] Kinds, string[] Dests)[]
        {
            (new[] { "cover" }, new[] { Path.Combine(images, "2D", id + ".png") }),
            // GX configs differ: 3D covers live either in images/ or images/3D/. Fill both.
            (new[] { "cover3D" }, new[] { Path.Combine(images, id + ".png"), Path.Combine(images, "3D", id + ".png") }),
            (new[] { "coverfullHQ", "coverfull" }, new[] { Path.Combine(images, "full", id + ".png") }),
            (new[] { "disc", "disccustom" }, new[] { Path.Combine(images, "disc", id + ".png") }),
        };
        int got = 0;
        foreach (var (kinds, dests) in jobs)
        {
            if (dests.All(File.Exists)) { got++; continue; }
            byte[]? png = null;
            foreach (var kind in kinds)
            {
                foreach (var url in CoverUrls(id, kind))
                {
                    png = TryDownloadPng(url, ct);
                    if (png != null) break;
                }
                if (png != null) break;
            }
            if (png == null) continue;
            foreach (var dest in dests)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                if (!File.Exists(dest)) File.WriteAllBytes(dest, png);
            }
            got++;
        }
        _log(got > 0
            ? $"  Jaquettes GameTDB [{id}] : {got}/4 types recuperes (2D, 3D, full, disc) dans apps/usbloader_gx/images/"
            : $"  Jaquettes GameTDB [{id}] : aucune trouvee (ID absent de GameTDB ou pas de connexion). USB Loader GX pourra les telecharger lui-meme.");
    }

    private byte[]? TryDownloadPng(string url, CancellationToken ct)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("WiiRomConverter/1.0");
            using var resp = http.GetAsync(url, ct).GetAwaiter().GetResult();
            if (resp.StatusCode != HttpStatusCode.OK) return null;
            byte[] data = resp.Content.ReadAsByteArrayAsync(ct).GetAwaiter().GetResult();
            // PNG magic check: GameTDB sometimes answers 200 with an error page.
            if (data.Length < 8 || data[0] != 0x89 || data[1] != (byte)'P' || data[2] != (byte)'N' || data[3] != (byte)'G')
                return null;
            return data;
        }
        catch (OperationCanceledException) { throw; }
        catch { return null; }
    }

    private void TryDownloadWiiTdb(CancellationToken ct)
    {
        string dest = Path.Combine(_opt.Destination, "apps", "usbloader_gx", "wiitdb.xml");
        if (File.Exists(dest)) return;
        try
        {
            _log("GameTDB : telechargement de wiitdb.xml (titres/infos des jeux pour USB Loader GX)...");
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("WiiRomConverter/1.0");
            byte[] zip = http.GetByteArrayAsync("https://www.gametdb.com/wiitdb.zip", ct).GetAwaiter().GetResult();
            using var ms = new MemoryStream(zip);
            using var archive = new ZipArchive(ms);
            var entry = archive.Entries.FirstOrDefault(e => e.Name.Equals("wiitdb.xml", StringComparison.OrdinalIgnoreCase));
            if (entry == null) { _log("  wiitdb.xml absent de l'archive GameTDB, ignore."); return; }
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            entry.ExtractToFile(dest, overwrite: true);
            _log("  wiitdb.xml installe dans apps/usbloader_gx/.");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { _log($"  wiitdb.xml non recupere ({ex.Message}). Pas bloquant."); }
    }

    // ---------- misc helpers ----------

    private void WriteReadme()
    {
        string path = Path.Combine(_opt.Destination, "LISEZ-MOI.txt");
        string text =
            "Wii ROM Converter - arborescence prete a copier\r\n" +
            "================================================\r\n\r\n" +
            "Copie le CONTENU de ce dossier a la racine de ta carte SD ou de ta partition FAT32\r\n" +
            "(celle que USB Loader GX lit sur Wii / vWii), en fusionnant les dossiers.\r\n\r\n" +
            "  wbfs\\Titre [ID]\\ID.wbfs (+ .wbf1...)  jeux Wii pour USB Loader GX (decoupe FAT32 incluse)\r\n" +
            "  games\\Titre [ID]\\game.iso            jeux GameCube pour Nintendont (disc2.iso = 2e disque)\r\n" +
            "  wad\\                                  chaines/WiiWare a installer (WAD manager ou EmuNAND GX)\r\n" +
            "  apps\\usbloader_gx\\images\\            jaquettes GameTDB : 2D\\, 3D\\ (+ racine images\\), full\\, disc\\\r\n" +
            "  apps\\usbloader_gx\\wiitdb.xml         titres/infos GameTDB\r\n" +
            "  snes9xgx\\roms, fceugx\\roms, vbagx\\roms, genplus\\roms, wii64\\roms...\r\n" +
            "                                        ROMs retro pour les emulateurs Wii correspondants\r\n\r\n" +
            "Si les jaquettes ne s'affichent pas dans USB Loader GX, verifie ses chemins personnalises\r\n" +
            "(Reglages > Chemins) : ils doivent pointer vers apps/usbloader_gx/images/... comme ci-dessus.\r\n" +
            "Pense aussi a activer les sources Wii + GameCube dans le filtre d'USB Loader GX.\r\n";
        try { File.WriteAllText(path, text, Encoding.UTF8); } catch { }
    }

    private void CopyFileProgress(string source, string dest, CancellationToken ct)
    {
        long size = new FileInfo(source).Length;
        if (File.Exists(dest) && new FileInfo(dest).Length == size)
        {
            _log($"  Deja present, saute : {Path.GetFileName(dest)}");
            return;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        using var input = File.OpenRead(source);
        using var output = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
        CopyStreamProgress(input, output, size, ct);
    }

    private void CopyStreamProgress(Stream input, Stream output, long total, CancellationToken ct)
    {
        var buffer = new byte[1 << 20];
        long done = 0;
        int read;
        while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            output.Write(buffer, 0, read);
            done += read;
            if (total > 0) ReportProgress((double)done / total);
        }
    }

    private static List<string> SplitParts(string wbfsPath)
    {
        var parts = new List<string> { wbfsPath };
        string dir = Path.GetDirectoryName(wbfsPath)!;
        string baseName = Path.GetFileNameWithoutExtension(wbfsPath);
        for (int i = 1; ; i++)
        {
            string p = Path.Combine(dir, $"{baseName}.wbf{i}");
            if (!File.Exists(p)) break;
            parts.Add(p);
        }
        return parts;
    }

    private static string? TryReadWadTitleId(string path)
    {
        try
        {
            var head = ReadBytes(path, 0, 0x20);
            if (head.Length < 0x20) return null;
            uint certLen = ReadBe32(head, 0x08), crlLen = ReadBe32(head, 0x0C), tikLen = ReadBe32(head, 0x10);
            static long Align64(long v) => (v + 63) & ~63L;
            long tikOffset = Align64(0x20) + Align64(certLen) + Align64(crlLen);
            if (tikLen < 0x1E4) return null;
            var tik = ReadBytes(path, tikOffset, 0x1E4);
            // Ticket title ID: 8 bytes at +0x1DC, last 4 are the ASCII channel ID.
            string id = ReadAscii(tik, 0x1E0, 4);
            return id.Length == 4 && id.All(char.IsAsciiLetterOrDigit) ? id.ToUpperInvariant() : null;
        }
        catch { return null; }
    }

    internal static byte[] ReadBytes(string path, long offset, int count)
    {
        using var fs = File.OpenRead(path);
        return ReadExact(fs, offset, count);
    }

    internal static byte[] ReadExact(Stream s, long offset, int count)
    {
        var buf = new byte[count];
        s.Position = offset;
        int read = 0;
        while (read < count)
        {
            int r = s.Read(buf, read, count - read);
            if (r == 0) break;
            read += r;
        }
        if (read < count) Array.Resize(ref buf, read);
        return buf;
    }

    internal static uint ReadBe32(byte[] b, int offset) =>
        (uint)((b[offset] << 24) | (b[offset + 1] << 16) | (b[offset + 2] << 8) | b[offset + 3]);

    private static void WriteBe32(byte[] b, int offset, uint v)
    {
        b[offset] = (byte)(v >> 24); b[offset + 1] = (byte)(v >> 16);
        b[offset + 2] = (byte)(v >> 8); b[offset + 3] = (byte)v;
    }

    internal static string ReadAscii(byte[] b, int offset, int count)
    {
        if (offset >= b.Length) return "";
        int len = Math.Min(count, b.Length - offset);
        var sb = new StringBuilder();
        for (int i = 0; i < len; i++)
        {
            byte c = b[offset + i];
            if (c == 0) break;
            sb.Append(c is >= 0x20 and < 0x7F ? (char)c : ' ');
        }
        return sb.ToString().Trim();
    }

    private static bool IsValidId(string id) =>
        id.Length == 6 && id.All(c => char.IsAsciiLetterOrDigit(c));

    internal static string Sanitize(string title)
    {
        foreach (char c in Path.GetInvalidFileNameChars()) title = title.Replace(c, ' ');
        title = System.Text.RegularExpressions.Regex.Replace(title, @"\s+", " ").Trim().TrimEnd('.');
        if (title.Length > 60) title = title[..60].Trim();
        return title;
    }
}

/// <summary>Writes a virtual file split into .wbfs / .wbf1 / .wbf2... parts (FAT32).</summary>
internal sealed class SplitWriter : Stream
{
    private readonly string _basePath;
    private readonly long _splitSize;
    private FileStream _current;
    private int _part;
    private long _partWritten;

    public SplitWriter(string basePath, long splitSize)
    {
        _basePath = basePath;
        _splitSize = splitSize;
        _current = OpenPart(0);
    }

    private FileStream OpenPart(int part)
    {
        string path = part == 0 ? _basePath + ".wbfs" : $"{_basePath}.wbf{part}";
        _partWritten = 0;
        return new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        while (count > 0)
        {
            long room = _splitSize - _partWritten;
            if (room <= 0)
            {
                _current.Dispose();
                _current = OpenPart(++_part);
                room = _splitSize;
            }
            int chunk = (int)Math.Min(count, room);
            _current.Write(buffer, offset, chunk);
            _partWritten += chunk;
            offset += chunk;
            count -= chunk;
        }
    }

    public override bool CanWrite => true;
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() => _current.Flush();
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    protected override void Dispose(bool disposing)
    {
        if (disposing) _current.Dispose();
        base.Dispose(disposing);
    }
}

/// <summary>Reads split .wbfs/.wbf1... parts as one virtual stream.</summary>
internal sealed class VirtualStream : Stream
{
    private readonly List<(string Path, long Length)> _parts = new();
    private FileStream? _current;
    private int _currentPart = -1;
    private long _position;

    public VirtualStream(IEnumerable<string> parts)
    {
        foreach (var p in parts) _parts.Add((p, new FileInfo(p).Length));
        Length = _parts.Sum(p => p.Length);
    }

    public override long Length { get; }
    public override long Position { get => _position; set => _position = value; }
    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;

    public override int Read(byte[] buffer, int offset, int count)
    {
        if (_position >= Length) return 0;
        long remainingInPart;
        long partStart = 0;
        int part = 0;
        for (; part < _parts.Count; part++)
        {
            if (_position < partStart + _parts[part].Length) break;
            partStart += _parts[part].Length;
        }
        if (part >= _parts.Count) return 0;
        remainingInPart = partStart + _parts[part].Length - _position;
        if (_currentPart != part)
        {
            _current?.Dispose();
            _current = File.OpenRead(_parts[part].Path);
            _currentPart = part;
        }
        _current!.Position = _position - partStart;
        int toRead = (int)Math.Min(count, remainingInPart);
        int read = _current.Read(buffer, offset, toRead);
        _position += read;
        return read;
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        _position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            SeekOrigin.End => Length + offset,
            _ => _position,
        };
        return _position;
    }

    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    protected override void Dispose(bool disposing)
    {
        if (disposing) _current?.Dispose();
        base.Dispose(disposing);
    }
}
