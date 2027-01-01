using System.IO.Compression;
using System.Text;
using WiiRomConverter;

string root = Path.Combine(Path.GetTempPath(), "wii-converter-test-" + Guid.NewGuid().ToString("N"));
string input = Path.Combine(root, "input");
string dest = Path.Combine(root, "dest");
Directory.CreateDirectory(input);
int failures = 0;
void Check(bool cond, string label)
{
    Console.WriteLine((cond ? "PASS " : "FAIL ") + label);
    if (!cond) failures++;
}
static void PutBe32(byte[] b, int off, uint v)
{
    b[off] = (byte)(v >> 24); b[off + 1] = (byte)(v >> 16); b[off + 2] = (byte)(v >> 8); b[off + 3] = (byte)v;
}
static void WriteAt(FileStream fs, long off, byte[] data) { fs.Position = off; fs.Write(data); }

// --- synthetic Wii ISO: game partition at 0x50000, data at +0x20000, size 0x80000, junk beyond ---
string wiiIso = Path.Combine(input, "Mario Kart Wii.iso");
using (var fs = new FileStream(wiiIso, FileMode.Create))
{
    fs.SetLength(60L * 1024 * 1024);
    var header = new byte[0x100];
    Encoding.ASCII.GetBytes("RMCP01").CopyTo(header, 0);
    header[0x18] = 0x5D; header[0x19] = 0x1C; header[0x1A] = 0x9E; header[0x1B] = 0xA3;
    Encoding.ASCII.GetBytes("Mario Kart Wii").CopyTo(header, 0x20);
    WriteAt(fs, 0, header);
    var partInfo = new byte[0x20];
    PutBe32(partInfo, 0, 1);                 // 1 game partition
    PutBe32(partInfo, 4, 0x40020 >> 2);      // table offset
    WriteAt(fs, 0x40000, partInfo);
    var entry = new byte[8];
    PutBe32(entry, 0, 0x50000 >> 2);         // partition offset
    PutBe32(entry, 4, 0);                    // type game
    WriteAt(fs, 0x40020, entry);
    var ph = new byte[0x2C0];
    PutBe32(ph, 0x2B8, 0x20000 >> 2);        // data offset rel
    PutBe32(ph, 0x2BC, 0x80000 >> 2);        // data size
    WriteAt(fs, 0x50000, ph);
    var pattern = new byte[0x80000];
    for (int i = 0; i < pattern.Length; i++) pattern[i] = (byte)(i % 251 + 1);
    WriteAt(fs, 0x70000, pattern);
    // junk far away that scrubbing must drop
    WriteAt(fs, 50L * 1024 * 1024, Enumerable.Repeat((byte)0xFF, 4096).ToArray());
}

// --- synthetic GameCube ISO ---
string gcIso = Path.Combine(input, "Melee.gcm");
using (var fs = new FileStream(gcIso, FileMode.Create))
{
    fs.SetLength(8L * 1024 * 1024);
    var header = new byte[0x100];
    Encoding.ASCII.GetBytes("GALP01").CopyTo(header, 0);
    header[0x1C] = 0xC2; header[0x1D] = 0x33; header[0x1E] = 0x9F; header[0x1F] = 0x3D;
    Encoding.ASCII.GetBytes("Super Smash Bros Melee").CopyTo(header, 0x20);
    WriteAt(fs, 0, header);
    WriteAt(fs, 1024 * 1024, Enumerable.Repeat((byte)0x42, 4096).ToArray());
}

// --- retro zip + WAD ---
string zipPath = Path.Combine(input, "retro.zip");
using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
{
    foreach (var name in new[] { "Zelda.sfc", "Mario.nes", "Sonic.md", "Pokemon.gba" })
    {
        var e = zip.CreateEntry(name);
        using var s = e.Open();
        s.Write(Enumerable.Repeat((byte)0xAB, 2048).ToArray());
    }
}
string wadPath = Path.Combine(input, "TestChannel.wad");
using (var fs = new FileStream(wadPath, FileMode.Create))
{
    var head = new byte[0x20];
    PutBe32(head, 0x00, 0x20);       // header len
    PutBe32(head, 0x08, 0x40);       // cert len
    PutBe32(head, 0x0C, 0x40);       // crl len
    PutBe32(head, 0x10, 0x2A4);      // tik len
    PutBe32(head, 0x14, 0x40);       // tmd len
    PutBe32(head, 0x18, 0x40);       // data len
    fs.Write(head);
    // Sections are 64-byte aligned; first section starts at align64(header_len)=0x40.
    fs.SetLength(0x40 + 0x40 + 0x40 + 0x2A4 + 0x40 + 0x40);
    long tikOffset = 0x40 + 0x40 + 0x40;
    WriteAt(fs, tikOffset + 0x1E0, Encoding.ASCII.GetBytes("WTST"));
}

var logs = new List<string>();
var converter = new WiiConverter(m => { logs.Add(m); Console.WriteLine("  " + m); });
var result = converter.ConvertAll(new[] { wiiIso, gcIso, zipPath, wadPath },
    new ConvertOptions { Destination = dest, DownloadCovers = false, SplitSizeBytes = 3L * 1024 * 1024 });

Check(result.Failed == 0, $"no failures (failed={result.Failed})");
string wbfs = Path.Combine(dest, "wbfs", "Mario Kart Wii [RMCP01]", "RMCP01.wbfs");
Check(File.Exists(wbfs), "wbfs created at wbfs/Titre [ID]/ID.wbfs");
Check(File.Exists(wbfs.Replace(".wbfs", ".wbf1")) || new FileInfo(wbfs).Length <= 3L * 1024 * 1024,
    "fat32 split produced .wbf1 when needed");
if (File.Exists(wbfs))
{
    // Independent WBFS parse (Dolphin reader logic): header, disc info, WLBA table.
    var parts = new List<string> { wbfs };
    for (int i = 1; File.Exists(wbfs.Replace(".wbfs", $".wbf{i}")); i++) parts.Add(wbfs.Replace(".wbfs", $".wbf{i}"));
    long virtualSize = parts.Sum(p => new FileInfo(p).Length);
    byte[] ReadVirtual(long off, int count)
    {
        var buf = new byte[count];
        int done = 0;
        long pos = off;
        foreach (var p in parts)
        {
            long len = new FileInfo(p).Length;
            if (pos >= len) { pos -= len; continue; }
            using var fs = File.OpenRead(p);
            fs.Position = pos;
            int r = fs.Read(buf, done, Math.Min(count - done, (int)(len - pos)));
            done += r; pos = 0;
            if (done >= count) break;
        }
        return buf;
    }
    var head = ReadVirtual(0, 512);
    Check(Encoding.ASCII.GetString(head, 0, 4) == "WBFS", "wbfs magic");
    uint nHdSec = (uint)((head[4] << 24) | (head[5] << 16) | (head[6] << 8) | head[7]);
    Check(nHdSec * 512L == virtualSize, $"header n_hd_sec matches virtual size ({nHdSec * 512} vs {virtualSize})");
    Check(head[8] == 9 && head[9] == 21, "sector/block shifts 512 / 2MiB");
    Check(head[12] == 1, "disc table slot 0 occupied");
    var discHeader = ReadVirtual(512, 0x100);
    Check(Encoding.ASCII.GetString(discHeader, 0, 6) == "RMCP01", "disc header copy ID");
    var table = ReadVirtual(512 + 0x100, 4483 * 2);
    ushort Block(int i) => (ushort)((table[i * 2] << 8) | table[i * 2 + 1]);
    Check(Block(0) == 1, "disc block 0 -> physical block 1");
    Check(Block(25) == 0, "junk block at 50MiB scrubbed (table entry 0)");
    // Partition data at disc offset 0x70000 lives in block 0; verify pattern survived.
    var block0 = ReadVirtual(2L * 1024 * 1024, 2 * 1024 * 1024);
    bool patternOk = true;
    for (int i = 0; i < 0x80000; i++) if (block0[0x70000 + i] != (byte)(i % 251 + 1)) { patternOk = false; break; }
    Check(patternOk, "partition data intact in wbfs block 0");
    Check(block0[0xF0000] == 0 && block0[0x1FFFFF] == 0, "unused area inside kept block zeroed");
    Console.WriteLine($"  wbfs virtual size = {virtualSize / 1048576.0:0.0} MiB from 60 MiB ISO");
}

string gcDest = Path.Combine(dest, "games", "Super Smash Bros Melee [GALP01]", "game.iso");
Check(File.Exists(gcDest) && new FileInfo(gcDest).Length == 8L * 1024 * 1024, "gamecube -> games/Titre [ID]/game.iso");
Check(File.Exists(Path.Combine(dest, "snes9xgx", "roms", "Zelda.sfc")), "snes rom sorted");
Check(File.Exists(Path.Combine(dest, "fceugx", "roms", "Mario.nes")), "nes rom sorted");
Check(File.Exists(Path.Combine(dest, "genplus", "roms", "Sonic.md")), "megadrive rom sorted");
Check(File.Exists(Path.Combine(dest, "vbagx", "roms", "Pokemon.gba")), "gba rom sorted");
Check(File.Exists(Path.Combine(dest, "wad", "TestChannel.wad")), "wad copied");
Check(logs.Any(l => l.Contains("WTST")), "wad title id parsed");
Check(File.Exists(Path.Combine(dest, "LISEZ-MOI.txt")), "readme written");
Check(WiiConverter.CoverUrls("RMCP01", "cover").First() == "https://art.gametdb.com/wii/cover/FR/RMCP01.png",
    "GameTDB PAL cover URL prefers FR");
Check(WiiConverter.CoverUrls("RMCE01", "cover3D").First() == "https://art.gametdb.com/wii/cover3D/US/RMCE01.png",
    "GameTDB US cover URL prefers US");

// RVZ without DolphinTool must fail cleanly, not crash the batch.
string rvz = Path.Combine(input, "fake.rvz");
File.WriteAllBytes(rvz, Encoding.ASCII.GetBytes("RVZ\x01fake"));
var r2 = new WiiConverter(m => Console.WriteLine("  " + m))
    .ConvertAll(new[] { rvz }, new ConvertOptions { Destination = dest, DownloadCovers = false });
if (WiiConverter.FindDolphinTool() == null)
    Check(r2.Failed == 1, "rvz without DolphinTool = clean error");

// --- FTP upload to a fake WiiXplorer, incl. skip-identical and resume ---
{
    string ftpRoot = Path.Combine(root, "fake-wii");
    using var server = new FakeFtpServer(ftpRoot);
    var ftpOpt = new FtpOptions { Host = "127.0.0.1", Port = server.Port, RemoteRoot = "/usb" };
    var uploader = new WiiFtpUploader(m => Console.WriteLine("  " + m));
    string report = uploader.TestConnection(ftpOpt);
    Check(report.Contains("/usb"), "ftp test connection lists /usb");

    var up1 = uploader.UploadTree(dest, ftpOpt);
    Check(up1.Failed == 0 && up1.Uploaded > 0, $"ftp upload ok ({up1.Uploaded} files)");
    string remoteWbfs = Path.Combine(ftpRoot, "usb", "wbfs", "Mario Kart Wii [RMCP01]", "RMCP01.wbfs");
    Check(File.Exists(remoteWbfs), "ftp wbfs landed in /usb/wbfs/Titre [ID]/");
    Check(File.Exists(Path.Combine(ftpRoot, "usb", "games", "Super Smash Bros Melee [GALP01]", "game.iso")),
        "ftp gamecube landed in /usb/games/Titre [ID]/game.iso");
    Check(!File.Exists(Path.Combine(ftpRoot, "usb", "LISEZ-MOI.txt")), "ftp skips LISEZ-MOI.txt");

    var up2 = uploader.UploadTree(dest, ftpOpt);
    Check(up2.Uploaded == 0 && up2.Skipped == up1.Uploaded, "ftp second run skips identical files");

    // Truncate a remote file: next run must resume it back to full size.
    long fullSize = new FileInfo(remoteWbfs).Length;
    using (var fs = new FileStream(remoteWbfs, FileMode.Open)) fs.SetLength(fullSize / 3);
    var up3 = uploader.UploadTree(dest, ftpOpt);
    Check(up3.Failed == 0 && new FileInfo(remoteWbfs).Length == fullSize, "ftp resume restores truncated file");
}

// --- wiiload protocol against a fake Homebrew Channel ---
{
    var wiiload = new WiiloadClient(m => Console.WriteLine("  " + m));
    byte[] dol = new byte[200_000];
    for (int i = 0; i < dol.Length; i++) dol[i] = (byte)((i / 251) % 64); // compressible, like a real .dol
    using (var fake = new FakeWiiloadServer())
    {
        wiiload.SendExecutable("127.0.0.1", dol, "boot.dol", default, fake.Port);
        var (header, payload, wiiloadArgs) = fake.Received.GetAwaiter().GetResult();
        Check(Encoding.ASCII.GetString(header, 0, 4) == "HAXX" && header[4] == 0 && header[5] == 5,
            "wiiload header magic/version");
        uint uncompressed = (uint)((header[12] << 24) | (header[13] << 16) | (header[14] << 8) | header[15]);
        Check(uncompressed == (uint)dol.Length, "wiiload uncompressed size field");
        Check(FakeWiiloadServer.Inflate(payload).SequenceEqual(dol), "wiiload dol payload round-trips (zlib)");
        Check(Encoding.ASCII.GetString(wiiloadArgs) == "boot.dol\0\0", "wiiload args = filename + double NUL");
    }
    byte[] zip;
    using (var ms = new MemoryStream())
    {
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = archive.CreateEntry("wiixplorer/boot.dol");
            using var s = entry.Open();
            s.Write(dol, 0, 4096);
        }
        zip = ms.ToArray();
    }
    using (var fake = new FakeWiiloadServer())
    {
        wiiload.SendAppZip("127.0.0.1", zip, "wiixplorer.zip", default, fake.Port);
        var (header, payload, _) = fake.Received.GetAwaiter().GetResult();
        uint uncompressed = (uint)((header[12] << 24) | (header[13] << 16) | (header[14] << 8) | header[15]);
        Check(uncompressed == 0 && payload.SequenceEqual(zip), "wiiload app zip sent raw for SD install");
    }
}

// Live GameTDB check (covers + wiitdb.xml) for a real PAL GameCube ID.
// Opt-in only: CI must not go red because GameTDB or the network hiccuped.
// Run with WIICONVERTER_LIVE_TESTS=1 to include it.
if (Environment.GetEnvironmentVariable("WIICONVERTER_LIVE_TESTS") != "1")
{
    Console.WriteLine("SKIP live GameTDB check (set WIICONVERTER_LIVE_TESTS=1 to run it)");
    Console.WriteLine(failures == 0 ? "\nALL TESTS PASSED" : $"\n{failures} FAILURE(S)");
    return failures;
}
string dest2 = Path.Combine(root, "dest2");
var r3 = new WiiConverter(m => Console.WriteLine("  " + m))
    .ConvertAll(new[] { gcIso }, new ConvertOptions { Destination = dest2, DownloadCovers = true });
Check(r3.Failed == 0, "live GameTDB run no failures");
string cover2d = Path.Combine(dest2, "apps", "usbloader_gx", "images", "2D", "GALP01.png");
if (File.Exists(cover2d))
{
    var png = File.ReadAllBytes(cover2d);
    Check(png.Length > 1000 && png[0] == 0x89 && png[1] == (byte)'P', $"GameTDB 2D cover downloaded ({png.Length} bytes)");
    Check(File.Exists(Path.Combine(dest2, "apps", "usbloader_gx", "images", "3D", "GALP01.png")), "GameTDB 3D cover downloaded");
    Check(File.Exists(Path.Combine(dest2, "apps", "usbloader_gx", "images", "full", "GALP01.png")), "GameTDB full cover downloaded");
    Check(File.Exists(Path.Combine(dest2, "apps", "usbloader_gx", "images", "disc", "GALP01.png")), "GameTDB disc cover downloaded");
    Check(File.Exists(Path.Combine(dest2, "apps", "usbloader_gx", "wiitdb.xml")), "wiitdb.xml downloaded");
}
else
{
    Console.WriteLine("WARN GameTDB unreachable from this VM, live cover check skipped");
}

Console.WriteLine(failures == 0 ? "\nALL TESTS PASSED" : $"\n{failures} FAILURE(S)");
return failures;
