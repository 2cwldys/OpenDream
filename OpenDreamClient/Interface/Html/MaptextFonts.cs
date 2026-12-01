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
            if (!Families.TryGetValue(family, out var path) &&
                !(SystemFontStandIns.TryGetValue(family, out var standIn) && Families.TryGetValue(standIn, out path)))
                continue;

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
    /// Windows fonts BYOND draws maptext with that a game cannot ship, mapped to the closest font it does ship:
    /// FS13's floating chat asks for 'Small Fonts' (a Windows bitmap font).
    /// </summary>
    private static readonly Dictionary<string, string> SystemFontStandIns = new(StringComparer.OrdinalIgnoreCase) {
        ["Small Fonts"] = "Grand9K Pixel",
    };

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
