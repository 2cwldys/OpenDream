using System.Text;

namespace OpenDreamShared.Dream;

public static class StringFormatDecoder {
    /// <summary>
    /// Refer to DMCompiler.Bytecode.StringFormatEncoder for documentation (can't cref cross-project)
    /// </summary>
    private static readonly ushort FormatPrefix = 0xFF00;

    private static readonly StringBuilder UnformattedStringBuilder = new();

    /// <returns>A new version of the string, with all formatting characters removed.</returns>
    public static string RemoveFormatting(string input) => RemoveFormatting(input, keepIcons: false);

    /// <param name="keepIcons">
    /// Keep each \icon marker with the two characters after it (the appearance id) for the HTML parser to turn into an
    /// icon. Without it the marker goes and the two id characters are left behind as junk text.
    /// </param>
    public static string RemoveFormatting(string input, bool keepIcons) {
        UnformattedStringBuilder.Clear();
        UnformattedStringBuilder.EnsureCapacity(input.Length); // Trying to keep it to one malloc here
        for (var i = 0; i < input.Length; i++) {
            var c = input[i];
            if (c == StringFormatting.Icon) {
                if (keepIcons && i + 2 < input.Length)
                    UnformattedStringBuilder.Append(c).Append(input[i + 1]).Append(input[i + 2]);
                i += 2; // the appearance id is never text
                continue;
            }

            ushort bytes = c;
            if((bytes & FormatPrefix) != FormatPrefix)
                UnformattedStringBuilder.Append(c);
        }

        return UnformattedStringBuilder.ToString();
    }
}
