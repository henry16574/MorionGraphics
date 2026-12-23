using System.Buffers.Binary;
using System.Text;
using System.Threading;

namespace Morion.Graphics.Typography;

public sealed partial class FontRegistry
{
    private void EnsureSystemCatalogDiscovered()
    {
        if (!_discoverSystemFonts || Volatile.Read(ref _systemDiscoveryDone) != 0) return;
        lock (_sync)
        {
            if (Volatile.Read(ref _systemDiscoveryDone) != 0) return;

            List<string> fontDirs = ResolveSystemFontDirectories();
            if (fontDirs.Count == 0)
            {
                Volatile.Write(ref _systemDiscoveryDone, 1);
                return;
            }

            ReadOnlySpan<(string Family, int Weight, bool Italic, string File, int FaceIndex)> known =
            [
                ("Segoe UI", 400, false, "segoeui.ttf", 0),
                ("Segoe UI", 700, false, "segoeuib.ttf", 0),
                ("Segoe UI", 400, true, "segoeuii.ttf", 0),
                ("Segoe UI", 700, true, "segoeuiz.ttf", 0),
                ("Segoe UI", 300, false, "segoeuil.ttf", 0),
                ("Segoe UI", 600, false, "seguisb.ttf", 0),
                ("Microsoft JhengHei", 400, false, "msjh.ttc", 0),
                ("Microsoft JhengHei", 700, false, "msjhbd.ttc", 0),
                ("Microsoft JhengHei", 300, false, "msjhl.ttc", 0),
                ("Noto Sans TC", 400, false, "NotoSansTC-VF.ttf", 0),
                ("Noto Serif TC", 400, false, "NotoSerifTC-VF.ttf", 0),
                ("Noto Sans CJK TC", 400, false, Path.Combine("opentype", "noto", "NotoSansCJK-Regular.ttc"), 3),
                ("Noto Sans CJK TC", 700, false, Path.Combine("opentype", "noto", "NotoSansCJK-Bold.ttc"), 3),
                ("Noto Serif CJK TC", 400, false, Path.Combine("opentype", "noto", "NotoSerifCJK-Regular.ttc"), 3),
                ("Noto Serif CJK TC", 700, false, Path.Combine("opentype", "noto", "NotoSerifCJK-Bold.ttc"), 3),
                ("Noto Sans TC", 400, false, Path.Combine("opentype", "noto", "NotoSansCJK-Regular.ttc"), 3),
                ("Noto Sans TC", 700, false, Path.Combine("opentype", "noto", "NotoSansCJK-Bold.ttc"), 3),
                ("Noto Sans TC", 400, false, Path.Combine("noto-cjk", "NotoSansCJK-Regular.ttc"), 3),
                ("Noto Sans TC", 700, false, Path.Combine("noto-cjk", "NotoSansCJK-Bold.ttc"), 3),
                ("Consolas", 400, false, "consola.ttf", 0),
                ("Consolas", 700, false, "consolab.ttf", 0),
                ("Consolas", 400, true, "consolai.ttf", 0),
                ("Cascadia Mono", 400, false, "CascadiaMono.ttf", 0),
                ("Cascadia Code", 400, false, "CascadiaCode.ttf", 0),
                ("Arial", 400, false, "arial.ttf", 0),
                ("Arial", 700, false, "arialbd.ttf", 0),
                ("Arial", 400, true, "ariali.ttf", 0),
                ("Tahoma", 400, false, "tahoma.ttf", 0),
                ("Yu Gothic", 400, false, "YuGothR.ttc", 0),
                ("DejaVu Sans", 400, false, "DejaVuSans.ttf", 0),
                ("DejaVu Sans", 400, false, Path.Combine("truetype", "dejavu", "DejaVuSans.ttf"), 0),
                ("DejaVu Sans", 700, false, Path.Combine("truetype", "dejavu", "DejaVuSans-Bold.ttf"), 0),
                ("DejaVu Sans", 400, false, Path.Combine("dejavu-sans-fonts", "DejaVuSans.ttf"), 0),
                ("DejaVu Sans Mono", 400, false, Path.Combine("truetype", "dejavu", "DejaVuSansMono.ttf"), 0),
                ("DejaVu Sans Mono", 700, false, Path.Combine("truetype", "dejavu", "DejaVuSansMono-Bold.ttf"), 0),
                ("Ubuntu Sans", 400, false, Path.Combine("truetype", "ubuntu", "UbuntuSans[wdth,wght].ttf"), 0),
                ("Ubuntu Sans", 400, true, Path.Combine("truetype", "ubuntu", "UbuntuSans-Italic[wdth,wght].ttf"), 0),
                ("Ubuntu", 400, false, Path.Combine("truetype", "ubuntu", "Ubuntu[wdth,wght].ttf"), 0),
                ("Ubuntu", 400, true, Path.Combine("truetype", "ubuntu", "Ubuntu-Italic[wdth,wght].ttf"), 0),
                ("Ubuntu Sans Mono", 400, false, Path.Combine("truetype", "ubuntu", "UbuntuSansMono[wght].ttf"), 0),
                ("Ubuntu Sans Mono", 400, true, Path.Combine("truetype", "ubuntu", "UbuntuSansMono-Italic[wght].ttf"), 0),
                ("Ubuntu Mono", 400, false, Path.Combine("truetype", "ubuntu", "UbuntuMono[wght].ttf"), 0),
                ("Ubuntu", 400, false, Path.Combine("truetype", "ubuntu", "Ubuntu-R.ttf"), 0),
                ("Ubuntu", 700, false, Path.Combine("truetype", "ubuntu", "Ubuntu-B.ttf"), 0),
                ("Ubuntu Mono", 400, false, Path.Combine("truetype", "ubuntu", "UbuntuMono-R.ttf"), 0),
                ("Ubuntu Mono", 700, false, Path.Combine("truetype", "ubuntu", "UbuntuMono-B.ttf"), 0),
                ("Liberation Sans", 400, false, "LiberationSans-Regular.ttf", 0),
                ("Liberation Sans", 400, false, Path.Combine("truetype", "liberation", "LiberationSans-Regular.ttf"), 0),
                ("Liberation Sans", 400, false, Path.Combine("liberation-sans", "LiberationSans-Regular.ttf"), 0),
                ("Liberation Mono", 400, false, Path.Combine("truetype", "liberation", "LiberationMono-Regular.ttf"), 0),
                ("Liberation Mono", 700, false, Path.Combine("truetype", "liberation", "LiberationMono-Bold.ttf"), 0),
                ("Noto Sans", 400, false, Path.Combine("truetype", "noto", "NotoSans-Regular.ttf"), 0),
                ("Noto Sans", 400, false, Path.Combine("noto", "NotoSans-Regular.ttf"), 0),
                ("PingFang TC", 400, false, "PingFang.ttc", 0)
            ];

            foreach (string fontDir in fontDirs)
            {
                foreach ((string fam, int w, bool it, string file, int idx) in known)
                {
                    string path = Path.Combine(fontDir, file);
                    if (File.Exists(path))
                    {
                        _lazyCandidates.Add(new LazyFontCandidate(fam, w, it, path, idx));
                    }
                }

                DiscoverDynamicSystemFonts(fontDir);
            }

            if (_lazyCandidates.Count > 0)
            {
                Volatile.Write(ref _hasAnyFont, 1);
            }

            Volatile.Write(ref _systemDiscoveryDone, 1);
        }
    }

    internal int DiscoverDirectoryCandidates(string directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath)) return 0;
        lock (_sync)
        {
            int before = _lazyCandidates.Count;
            DiscoverDynamicSystemFonts(directoryPath);
            if (_lazyCandidates.Count > 0)
            {
                Volatile.Write(ref _hasAnyFont, 1);
            }
            return _lazyCandidates.Count - before;
        }
    }

    private void DiscoverDynamicSystemFonts(string fontDir)
    {
        try
        {
            var seenFaces = new HashSet<string>(_lazyCandidates.Select(c => $"{c.FilePath}#{c.FaceIndex}"), StringComparer.OrdinalIgnoreCase);
            var enumOpts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
            foreach (string file in Directory.EnumerateFiles(fontDir, "*.*", enumOpts))
            {
                string ext = Path.GetExtension(file);
                if (!ext.Equals(".ttf", StringComparison.OrdinalIgnoreCase) &&
                    !ext.Equals(".otf", StringComparison.OrdinalIgnoreCase) &&
                    !ext.Equals(".ttc", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                ReadLightweightFontHeaders(file, seenFaces, _lazyCandidates);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 忽略無權限讀取之系統目錄
        }
    }

    private static void ReadLightweightFontHeaders(string path, HashSet<string> seenFaces, List<LazyFontCandidate> output)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            Span<byte> head12 = stackalloc byte[12];
            if (fs.Read(head12) < 12) return;
            uint tag = BinaryPrimitives.ReadUInt32BigEndian(head12[..4]);
            if (tag == 0x74746366u) // "ttcf" TrueType/OpenType Collection
            {
                uint numFonts = Math.Min(16u, BinaryPrimitives.ReadUInt32BigEndian(head12.Slice(8, 4)));
                if (numFonts == 0) return;
                byte[] offBytes = new byte[numFonts * 4];
                if (fs.Read(offBytes) < offBytes.Length) return;
                for (int i = 0; i < (int)numFonts; i++)
                {
                    string key = $"{path}#{i}";
                    if (seenFaces.Contains(key)) continue;
                    uint faceOffset = BinaryPrimitives.ReadUInt32BigEndian(offBytes.AsSpan(i * 4, 4));
                    if (TryReadSingleFaceHeaderAt(fs, faceOffset, path, out string fam, out int w, out bool it, out FontWidth fw))
                    {
                        output.Add(new LazyFontCandidate(fam, w, it, path, i, fw));
                        seenFaces.Add(key);
                    }
                }
                return;
            }

            if (!seenFaces.Contains($"{path}#0") &&
                TryReadSingleFaceHeaderAt(fs, 0, path, out string singleFam, out int sw, out bool sit, out FontWidth sfw))
            {
                output.Add(new LazyFontCandidate(singleFam, sw, sit, path, 0, sfw));
                seenFaces.Add($"{path}#0");
            }
        }
        catch
        {
            // Ignore unreadable or malformed font files cleanly.
        }
    }

    private static bool TryReadSingleFaceHeaderAt(
        FileStream fs,
        long faceOffset,
        string path,
        out string family,
        out int weight,
        out bool italic,
        out FontWidth width)
    {
        family = string.Empty;
        weight = 400;
        italic = false;
        width = FontWidth.Normal;
        try
        {
            if (faceOffset < 0 || faceOffset + 12 > fs.Length) return false;
            fs.Position = faceOffset;
            Span<byte> head12 = stackalloc byte[12];
            if (fs.Read(head12) < 12) return false;
            uint tag = BinaryPrimitives.ReadUInt32BigEndian(head12[..4]);
            if (tag is not (0x00010000u or 0x4F54544Fu)) return false;

            ushort numTables = BinaryPrimitives.ReadUInt16BigEndian(head12.Slice(4, 2));
            if (numTables is 0 or > 128) return false;
            byte[] dir = new byte[numTables * 16];
            if (fs.Read(dir) < dir.Length) return false;

            uint nameOff = 0, nameLen = 0, os2Off = 0, os2Len = 0;
            for (int i = 0; i < numTables; i++)
            {
                int o = i * 16;
                uint t = BinaryPrimitives.ReadUInt32BigEndian(dir.AsSpan(o, 4));
                if (t == 0x6E616D65u) { nameOff = BinaryPrimitives.ReadUInt32BigEndian(dir.AsSpan(o + 8, 4)); nameLen = BinaryPrimitives.ReadUInt32BigEndian(dir.AsSpan(o + 12, 4)); }
                else if (t == 0x4F532F32u) { os2Off = BinaryPrimitives.ReadUInt32BigEndian(dir.AsSpan(o + 8, 4)); os2Len = BinaryPrimitives.ReadUInt32BigEndian(dir.AsSpan(o + 12, 4)); }
            }

            if (os2Off > 0 && os2Len >= 64)
            {
                fs.Position = os2Off;
                Span<byte> os2 = stackalloc byte[64];
                if (fs.Read(os2) == 64)
                {
                    weight = Math.Clamp((int)BinaryPrimitives.ReadUInt16BigEndian(os2.Slice(4, 2)), 100, 900);
                    int wCls = Math.Clamp((int)BinaryPrimitives.ReadUInt16BigEndian(os2.Slice(6, 2)), 1, 9);
                    width = (FontWidth)wCls;
                    ushort fsSel = BinaryPrimitives.ReadUInt16BigEndian(os2.Slice(62, 2));
                    italic = (fsSel & 1) != 0;
                }
            }

            if (nameOff > 0 && nameLen >= 6 && nameLen <= 256 * 1024)
            {
                fs.Position = nameOff;
                byte[] nb = new byte[nameLen];
                if (fs.Read(nb) == nb.Length)
                {
                    family = ExtractFamilyName(nb) ?? Path.GetFileNameWithoutExtension(path);
                    return !string.IsNullOrWhiteSpace(family);
                }
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    internal static string? ExtractFamilyName(ReadOnlySpan<byte> nameTable)
    {
        if (nameTable.Length < 6) return null;
        ushort count = BinaryPrimitives.ReadUInt16BigEndian(nameTable.Slice(2, 2));
        ushort strOff = BinaryPrimitives.ReadUInt16BigEndian(nameTable.Slice(4, 2));
        string? bestName = null;
        int bestScore = 0;

        for (int i = 0; i < count; i++)
        {
            int rec = 6 + (i * 12);
            if (rec + 12 > nameTable.Length) break;
            ushort platform = BinaryPrimitives.ReadUInt16BigEndian(nameTable.Slice(rec, 2));
            ushort langId = BinaryPrimitives.ReadUInt16BigEndian(nameTable.Slice(rec + 4, 2));
            ushort nameId = BinaryPrimitives.ReadUInt16BigEndian(nameTable.Slice(rec + 6, 2));
            if (nameId is not (1 or 16)) continue;
            ushort len = BinaryPrimitives.ReadUInt16BigEndian(nameTable.Slice(rec + 8, 2));
            ushort off = BinaryPrimitives.ReadUInt16BigEndian(nameTable.Slice(rec + 10, 2));
            if ((long)strOff + off + len > nameTable.Length) continue;

            ReadOnlySpan<byte> raw = nameTable.Slice(strOff + off, len);
            string decoded = (platform is 0 or 3
                ? Encoding.BigEndianUnicode.GetString(raw)
                : Encoding.Latin1.GetString(raw)).Trim();
            if (string.IsNullOrWhiteSpace(decoded)) continue;

            bool isEnglish = (platform == 3 && langId == 0x0409) || platform == 0 || (platform == 1 && langId == 0);
            int score = (nameId == 16, isEnglish) switch
            {
                (true, true) => 4,
                (true, false) => 3,
                (false, true) => 2,
                (false, false) => 1
            };
            if (score > bestScore)
            {
                bestScore = score;
                bestName = decoded;
                if (bestScore == 4) break;
            }
        }
        return bestName;
    }

    private static List<string> ResolveSystemFontDirectories()
    {
        var dirs = new List<string>();
        static void AddIfExists(List<string> list, string? p)
        {
            if (!string.IsNullOrEmpty(p) && Directory.Exists(p) && !list.Contains(p, StringComparer.OrdinalIgnoreCase))
                list.Add(p);
        }

        AddIfExists(dirs, Environment.GetFolderPath(Environment.SpecialFolder.Fonts));
        if (OperatingSystem.IsMacOS())
        {
            AddIfExists(dirs, "/System/Library/Fonts");
            AddIfExists(dirs, "/Library/Fonts");
        }
        else if (OperatingSystem.IsAndroid())
        {
            AddIfExists(dirs, "/system/fonts");
            AddIfExists(dirs, "/product/fonts");
            AddIfExists(dirs, "/vendor/fonts");
        }
        else if (OperatingSystem.IsLinux())
        {
            if (Morion.Graphics.Hardware.AndroidHostEnvironment.IsAndroidBionicHost())
            {
                AddIfExists(dirs, "/system/fonts");
                AddIfExists(dirs, "/product/fonts");
                AddIfExists(dirs, "/vendor/fonts");
            }
            AddIfExists(dirs, "/usr/share/fonts");
            AddIfExists(dirs, "/usr/local/share/fonts");
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrEmpty(home))
                AddIfExists(dirs, Path.Combine(home, ".local", "share", "fonts"));
        }
        return dirs;
    }
}
