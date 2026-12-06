using System.IO;
using System.Text;
using Robust.Client.Graphics;
using Robust.Client.ResourceManagement;
using Robust.Shared.ContentPack;
using Robust.Shared.Utility;

namespace OpenDreamClient.Interface.Html;

/// <summary>
/// The game's own fonts for maptext. BYOND makes every font file in the resource cache usable by its family name
/// (font-family in a style or the map control's font); the server lists those files (MsgFontResources), the client
/// fetches them and registers them here, in a content root of their own, under the family name each file declares.
/// </summary>
public static class MaptextFonts {
    private static readonly ResPath Root = new("/GameFonts");
    private static MemoryContentRoot? _contentRoot;
    private static readonly Dictionary<string, ResPath> Families = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<(ResPath Path, int Size), VectorFont> Instances = new();

    /// <summary>The map control's font, which BYOND uses for maptext that names no font: family list and size.</summary>
    public static string? DefaultFamily { get; set; }
    public static int? DefaultSize { get; set; }

    public static void Register(string fileName, byte[] data) {
        if (_contentRoot == null) {
            _contentRoot = new MemoryContentRoot();
            IoCManager.Resolve<IResourceManager>().AddRoot(Root, _contentRoot);
        }

        var relative = new ResPath(fileName);
        _contentRoot.AddOrUpdateFile(relative, data);
        var path = Root / relative;
        foreach (var family in FamilyNames(data))
            Families[family] = path;
        Families[FileStem(fileName)] = path;
    }

    // String handling instead of System.IO.Path, which the content sandbox does not allow on the client.
    /// <summary>The last part of a path ("fonts/Grand9K.ttf" -> "Grand9K.ttf").</summary>
    public static string FileName(string path) {
        var slash = Math.Max(path.LastIndexOf('/'), path.LastIndexOf('\\'));
        return slash < 0 ? path : path.Substring(slash + 1);
    }

    /// <summary>A file name without its extension ("Grand9K.ttf" -> "Grand9K").</summary>
    public static string FileStem(string path) {
        var name = FileName(path);
        var dot = name.LastIndexOf('.');
        return dot <= 0 ? name : name.Substring(0, dot);
    }

    /// <summary>The first family of a CSS font-family list that is a registered game font.</summary>
    public static bool TryGetFont(string? familyList, int size, out Font font) {
        font = default!;
        if (string.IsNullOrWhiteSpace(familyList))
            return false;

        foreach (var entry in familyList.Split(',')) {
            var family = entry.Trim().Trim('\'', '"').Trim();
            if (!Families.TryGetValue(family, out var path)) {
                if (!SystemFontStandIns.TryGetValue(family, out var standIn) || !Families.TryGetValue(standIn.Family, out path))
                    continue;

                // A pixel font only looks right at its own size or a whole multiple of it
                size = standIn.NativeSize * Math.Max(1, (int)MathF.Round(size / (float)standIn.NativeSize));
            }

            size = Math.Max(size, 1);
            if (!Instances.TryGetValue((path, size), out var instance)) {
                instance = new VectorFont(IoCManager.Resolve<IResourceCache>().GetResource<FontResource>(path), size);
                Instances[(path, size)] = instance;
            }

            font = instance;
            return true;
        }

        return false;
    }

    public static bool IsRegistered(string? familyList) => TryGetFont(familyList, 8, out _);

    /// <summary>
    /// Windows bitmap fonts BYOND draws maptext with, which no font engine can load, mapped to the closest pixel font
    /// the game ships and that font's native size: FS13's floating chat asks for 'Small Fonts'.
    /// </summary>
    private static readonly Dictionary<string, (string Family, int NativeSize)> SystemFontStandIns = new(StringComparer.OrdinalIgnoreCase) {
        ["Small Fonts"] = ("Grand9K Pixel", 6),
    };

    private static readonly Dictionary<(string Family, int Size, bool Bold, bool Italic), Font?> SystemFonts = new();

    /// <summary>
    /// The first family of a CSS font-family list that the player's system has, in the face closest to the weight
    /// and slant asked for, as BYOND takes maptext fonts from Windows.
    /// </summary>
    public static bool TryGetSystemFont(string? familyList, int size, bool bold, bool italic, out Font font) {
        font = default!;
        if (string.IsNullOrWhiteSpace(familyList))
            return false;

        size = Math.Max(size, 1);
        foreach (var entry in familyList.Split(',')) {
            var family = entry.Trim().Trim('\'', '"').Trim();
            if (family.Length == 0 || IsGenericFamily(family))
                continue;

            var key = (family.ToLowerInvariant(), size, bold, italic);
            if (!SystemFonts.TryGetValue(key, out var found)) {
                found = LoadSystemFont(family, size, bold, italic);
                SystemFonts[key] = found;
            }

            if (found != null) {
                font = found;
                return true;
            }
        }

        return false;
    }

    private static bool IsGenericFamily(string family) =>
        family.Equals("sans-serif", StringComparison.OrdinalIgnoreCase) || family.Equals("serif", StringComparison.OrdinalIgnoreCase) ||
        family.Equals("monospace", StringComparison.OrdinalIgnoreCase) || family.Equals("cursive", StringComparison.OrdinalIgnoreCase) ||
        family.Equals("fantasy", StringComparison.OrdinalIgnoreCase);

    private static Font? LoadSystemFont(string family, int size, bool bold, bool italic) {
        var systemFonts = IoCManager.Resolve<ISystemFontManager>();
        if (!systemFonts.IsSupported)
            return null;

        ISystemFontFace? best = null;
        var bestScore = int.MaxValue;
        var wantedWeight = bold ? (int)FontWeight.Bold : (int)FontWeight.Normal;
        foreach (var face in systemFonts.SystemFontFaces) {
            if (!face.FamilyName.Equals(family, StringComparison.OrdinalIgnoreCase))
                continue;

            var score = Math.Abs((int)face.Weight - wantedWeight)
                        + ((face.Slant != FontSlant.Normal) != italic ? 1000 : 0)
                        + Math.Abs((int)face.Width - (int)FontWidth.Normal) * 50;
            if (score < bestScore) {
                best = face;
                bestScore = score;
            }
        }

        Font? font;
        try {
            font = best?.Load(size);
        } catch (Exception) {
            return null; // a face the font engine cannot open
        }

        if (font == null || !bold || best == null)
            return font;

        // A family with no bold face, or a variable font (Bahnschrift) whose named weights all load as its default
        // one: Windows makes bold by thickening the regular glyphs, so this does too.
        if ((int)best.Weight < (int)FontWeight.SemiBold || SameAdvances(font, LoadSystemFont(family, size, false, italic)))
            return new FauxBoldFont(font);
        return font;
    }

    /// <summary>
    /// Whether two fonts have the same glyphs for a sample line: the same advances and the same inked widths. A bold
    /// face differs in at least the inked widths, even in a monospaced family.
    /// </summary>
    private static bool SameAdvances(Font a, Font? b) {
        if (b == null)
            return false;

        foreach (var rune in "NEXT SAVE 0123456789 abcdefghijklm".EnumerateRunes()) {
            var metricsA = a.GetCharMetrics(rune, 1f);
            var metricsB = b.GetCharMetrics(rune, 1f);
            if (metricsA?.Advance != metricsB?.Advance || metricsA?.Width != metricsB?.Width)
                return false;
        }

        return true;
    }

    /// <summary>The family names a TrueType/OpenType file declares (name table IDs 16 and 1).</summary>
    private static IEnumerable<string> FamilyNames(byte[] data) {
        var names = new List<string>();
        try {
            int U16(int at) => (data[at] << 8) | data[at + 1];
            long U32(int at) => ((long)data[at] << 24) | ((long)data[at + 1] << 16) | ((long)data[at + 2] << 8) | data[at + 3];

            var tables = U16(4);
            int nameTable = -1;
            for (var i = 0; i < tables; i++) {
                var record = 12 + i * 16;
                if (Encoding.ASCII.GetString(data, record, 4) == "name") {
                    nameTable = (int)U32(record + 8);
                    break;
                }
            }

            if (nameTable < 0)
                return names;

            var count = U16(nameTable + 2);
            var strings = nameTable + U16(nameTable + 4);
            for (var i = 0; i < count; i++) {
                var record = nameTable + 6 + i * 12;
                var platform = U16(record);
                var nameId = U16(record + 6);
                if (nameId != 1 && nameId != 16)
                    continue;

                var length = U16(record + 8);
                var offset = strings + U16(record + 10);
                var name = platform is 0 or 3
                    ? Encoding.BigEndianUnicode.GetString(data, offset, length)
                    : Encoding.ASCII.GetString(data, offset, length);
                if (!string.IsNullOrWhiteSpace(name) && !names.Contains(name))
                    names.Add(name.Trim());
            }
        } catch (Exception) {
            // not a font file we can read: it is still registered under its file name
        }

        return names;
    }
}
