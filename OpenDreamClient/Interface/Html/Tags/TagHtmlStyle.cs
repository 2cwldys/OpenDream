using System.Globalization;
using System.Text.RegularExpressions;
using JetBrains.Annotations;
using Robust.Client.Graphics;
using Robust.Client.ResourceManagement;
using Robust.Client.UserInterface.RichText;
using Robust.Shared.Utility;

namespace OpenDreamClient.Interface.Html.Tags;

/// <summary>
/// The HTML that BYOND renders in maptext beyond &lt;font&gt;: bold and italic elements, and the style attribute
/// (color, font-weight, font-style, font-size) on span, div, p and center. Alignment (center, align=, text-align)
/// is applied per line by MapTextRenderer, which needs the line's width.
/// </summary>
public class HtmlStyleTag : IMarkupTagHandler {
    private static readonly Regex StyleDeclaration = new(@"([a-zA-Z-]+)\s*:\s*([^;]+)", RegexOptions.Compiled);

    // One font per size and face, shared by every element: fonts are not created per tag, and a nested
    // element can tell whether the font it inherits is the bold or italic face.
    private static readonly Dictionary<(int Size, bool Bold, bool Italic), VectorFont> Fonts = new();
    private static readonly Dictionary<Font, (int Size, bool Bold, bool Italic, string? Family)> FontStyles = new();

    // The map control's style parameter (skin.dmf), which BYOND applies to all maptext: class name -> declarations.
    private static readonly Dictionary<string, string> Stylesheet = new();
    private static readonly Regex StyleRule = new(@"([^{}]+)\{([^}]*)\}", RegexOptions.Compiled);

    // -dm-text-outline in force, kept beside the font and colour stacks of the drawing context.
    private static readonly Stack<(Color Color, float Width)?> OutlineStack = new();

    /// <summary>The outline in force for the text being laid out, or null.</summary>
    public static (Color Color, float Width)? CurrentOutline => OutlineStack.TryPeek(out var outline) ? outline : null;

    // CSS text-shadow in force: colour, blur radius and offset, drawn as a soft glow behind the text.
    private static readonly Stack<(Color Color, float Blur, Vector2 Offset)?> GlowStack = new();

    /// <summary>The text-shadow glow in force for the text being laid out, or null.</summary>
    public static (Color Color, float Blur, Vector2 Offset)? CurrentGlow => GlowStack.TryPeek(out var glow) ? glow : null;

    /// <summary>Starts a maptext layout pass with no outline or glow in force.</summary>
    public static void ResetOutline() {
        OutlineStack.Clear();
        GlowStack.Clear();
    }

    /// <summary>Takes the default map control's style parameter: ".name { declarations }" rules.</summary>
    public static void SetStylesheet(string css) {
        Stylesheet.Clear();
        foreach (Match rule in StyleRule.Matches(css)) {
            foreach (var selector in rule.Groups[1].Value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)) {
                if (!selector.StartsWith('.'))
                    continue;
                var name = selector[1..].Trim().ToLowerInvariant();
                Stylesheet[name] = Stylesheet.TryGetValue(name, out var earlier) ? earlier + ";" + rule.Groups[2].Value : rule.Groups[2].Value;
            }
        }
    }

    /// <summary>The declarations the map's stylesheet gives a class list ("center langchat"), in class order.</summary>
    public static string ClassDeclarations(string classes) {
        var result = "";
        foreach (var className in classes.Split(' ', StringSplitOptions.RemoveEmptyEntries)) {
            if (Stylesheet.TryGetValue(className.ToLowerInvariant(), out var declarations))
                result += declarations + ";";
        }

        return result;
    }

    /// <summary>The element name; the shared base is registered under a name no HTML uses.</summary>
    public virtual string Name => "fs13-html-style-base";

    /// <summary>Bold or italic forced by the element itself (b, strong, i, em).</summary>
    protected virtual bool ForceBold => false;
    protected virtual bool ForceItalic => false;

    public void PushDrawContext(MarkupNode node, MarkupDrawingContext context) {
        var color = context.Color.TryPeek(out var current) ? current : Color.White;
        var size = CurrentSize(context);
        var (bold, italic, family) = CurrentStyle(context);
        bold |= ForceBold;
        italic |= ForceItalic;

        if (node.Attributes.TryGetValue("color", out var colorAttribute) && colorAttribute.ColorValue is { } attributeColor)
            color = attributeColor;

        var outline = CurrentOutline;
        var glow = CurrentGlow;

        // The stylesheet's classes first, then the element's own style attribute, as CSS orders them.
        if (node.Attributes.TryGetValue("class", out var classAttribute) && classAttribute.StringValue is { } classes) {
            foreach (var className in classes.Split(' ', StringSplitOptions.RemoveEmptyEntries)) {
                if (Stylesheet.TryGetValue(className.ToLowerInvariant(), out var declarations))
                    ApplyDeclarations(declarations, ref color, ref bold, ref italic, ref size, ref outline, ref glow, ref family);
            }
        }

        if (node.Attributes.TryGetValue("style", out var styleAttribute) && styleAttribute.StringValue is { } style)
            ApplyDeclarations(style, ref color, ref bold, ref italic, ref size, ref outline, ref glow, ref family);

        if (node.Attributes.TryGetValue("face", out var faceAttribute) && faceAttribute.StringValue is { } face)
            family = face;

        context.Font.Push(MakeFont(size, bold, italic, family));
        context.Color.Push(color);
        OutlineStack.Push(outline);
        GlowStack.Push(glow);
    }

    public void PopDrawContext(MarkupNode node, MarkupDrawingContext context) {
        if (context.Font.Count > 1)
            context.Font.Pop();
        if (context.Color.Count > 1)
            context.Color.Pop();
        if (OutlineStack.Count > 0)
            OutlineStack.Pop();
        if (GlowStack.Count > 0)
            GlowStack.Pop();
    }

    private static void ApplyDeclarations(string declarations, ref Color color, ref bool bold, ref bool italic, ref int size,
        ref (Color Color, float Width)? outline, ref (Color Color, float Blur, Vector2 Offset)? glow, ref string? family) {
        foreach (Match declaration in StyleDeclaration.Matches(declarations)) {
            var property = declaration.Groups[1].Value.Trim().ToLowerInvariant();
            var value = declaration.Groups[2].Value.Trim();
            switch (property) {
                case "color":
                    if (TryParseCssColor(value, out var styleColor))
                        color = styleColor;
                    break;
                case "font-weight":
                    bold = value.Equals("bold", StringComparison.OrdinalIgnoreCase) || value.Equals("bolder", StringComparison.OrdinalIgnoreCase)
                           || (int.TryParse(value, out var weight) && weight >= 600);
                    break;
                case "font-style":
                    italic = value.Equals("italic", StringComparison.OrdinalIgnoreCase) || value.Equals("oblique", StringComparison.OrdinalIgnoreCase);
                    break;
                case "font-size":
                    if (TryParseCssSize(value, size, out var newSize))
                        size = newSize;
                    break;
                case "-dm-text-outline":
                    outline = ParseOutline(value);
                    break;
                case "text-shadow":
                    glow = ParseTextShadow(value);
                    break;
                case "font-family":
                    family = value;
                    break;
            }
        }
    }

    /// <summary>
    /// A CSS text-shadow ("0 0 15px #535AB2": x offset, y offset, blur, colour; the first shadow of a list);
    /// null for "none" or one without a colour.
    /// </summary>
    private static (Color Color, float Blur, Vector2 Offset)? ParseTextShadow(string value) {
        var first = value.Split(',')[0];
        var lengths = new List<float>();
        Color? color = null;
        foreach (var part in first.Split(' ', StringSplitOptions.RemoveEmptyEntries)) {
            if (part.Equals("none", StringComparison.OrdinalIgnoreCase))
                return null;
            var number = part.EndsWith("px", StringComparison.OrdinalIgnoreCase) ? part[..^2] : part;
            if (float.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out var length))
                lengths.Add(length);
            else if (TryParseCssColor(part, out var parsed))
                color = parsed;
        }

        if (color == null)
            return null;

        var offset = lengths.Count >= 2 ? new Vector2(lengths[0], lengths[1]) : Vector2.Zero;
        var blur = lengths.Count >= 3 ? lengths[2] : 0f;
        return (color.Value, blur, offset);
    }

    /// <summary>"-dm-text-outline: 1px black" (also "none", and the sharp/square keywords BYOND accepts).</summary>
    private static (Color Color, float Width)? ParseOutline(string value) {
        var width = 1f;
        Color? color = null;
        foreach (var part in value.Split(' ', StringSplitOptions.RemoveEmptyEntries)) {
            var token = part.Trim().ToLowerInvariant();
            if (token == "none")
                return null;
            if (token.EndsWith("px") && float.TryParse(token[..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out var px))
                width = px;
            else if (token is "sharp" or "square")
                continue;
            else if (TryParseCssColor(part, out var parsed))
                color = parsed;
        }

        return width > 0 ? (color ?? Color.Black, width) : null;
    }

    private static int CurrentSize(MarkupDrawingContext context) {
        if (context.Font.TryPeek(out var font)) {
            if (FontStyles.TryGetValue(font, out var known))
                return known.Size;

            switch (font) {
                case VectorFont vector:
                    return vector.Size;
                case StackedFont { Stack.Length: > 0 } stacked when stacked.Stack[0] is VectorFont first:
                    return first.Size;
            }
        }

        return 8;
    }

    private static (bool Bold, bool Italic, string? Family) CurrentStyle(MarkupDrawingContext context) =>
        context.Font.TryPeek(out var font) && FontStyles.TryGetValue(font, out var known) ? (known.Bold, known.Italic, known.Family) : (false, false, null);

    /// <summary>
    /// The map control's font (BYOND's default for maptext naming none), once the game's font file has arrived;
    /// null until then.
    /// </summary>
    public static Font? MapDefaultFont() {
        var family = MaptextFonts.DefaultFamily;
        if (string.IsNullOrEmpty(family))
            return null;
        var size = Math.Max(MaptextFonts.DefaultSize ?? 8, 1);
        return MaptextFonts.TryGetFont(family, size, out _) ? MakeFont(size, false, false, family) : null;
    }

    /// <summary>A font as text: its kind and the size, face and family it was made for (for the interface self-test).</summary>
    public static string DescribeFont(Font font) =>
        FontStyles.TryGetValue(font, out var known)
            ? $"{font.GetType().Name}(family={known.Family ?? "none"} size={known.Size} bold={known.Bold} italic={known.Italic})"
            : $"{font.GetType().Name}(not made here)";

    private static Font MakeFont(int size, bool bold, bool italic, string? family) {
        size = Math.Max(size, 1);

        // A game font named by font-family (BYOND has every font in the resource cache by family name). It has one
        // face, as most pixel fonts do, so bold and italic keep it.
        if (MaptextFonts.TryGetFont(family, size, out var gameFont)) {
            FontStyles[gameFont] = (size, bold, italic, family);
            return gameFont;
        }

        // A font the player's system has, in the face asked for, as BYOND takes it from Windows; maptext that names
        // no font gets BYOND's default, Arial.
        if (MaptextFonts.TryGetSystemFont(family, size, bold, italic, out var systemFont) ||
            MaptextFonts.TryGetSystemFont("Arial", size, bold, italic, out systemFont)) {
            FontStyles[systemFont] = (size, bold, italic, family);
            return systemFont;
        }

        if (Fonts.TryGetValue((size, bold, italic), out var cached))
            return cached;

        var file = (bold, italic) switch {
            (true, true) => "/Fonts/NotoSans-BoldItalic.ttf",
            (true, false) => "/Fonts/NotoSans-Bold.ttf",
            (false, true) => "/Fonts/NotoSans-Italic.ttf",
            _ => "/Fonts/NotoSans-Regular.ttf"
        };

        var resource = IoCManager.Resolve<IResourceCache>().GetResource<FontResource>(file);
        var font = new VectorFont(resource, size);
        Fonts[(size, bold, italic)] = font;
        FontStyles[font] = (size, bold, italic, null);
        return font;
    }

    /// <summary>CSS colors: #rgb, #rrggbb, #rrggbbaa, rgb()/rgba(), and color names.</summary>
    public static bool TryParseCssColor(string value, out Color color) {
        value = value.Trim().TrimEnd(';').Trim();
        if (value.StartsWith("rgb", StringComparison.OrdinalIgnoreCase)) {
            var open = value.IndexOf('(');
            var close = value.LastIndexOf(')');
            if (open > 0 && close > open) {
                var parts = value.Substring(open + 1, close - open - 1).Split(',', StringSplitOptions.TrimEntries);
                if (parts.Length >= 3
                    && byte.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var r)
                    && byte.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var g)
                    && byte.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var b)) {
                    var a = 1f;
                    if (parts.Length >= 4)
                        float.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out a);
                    color = new Color(r, g, b, (byte)Math.Clamp(a * 255, 0, 255));
                    return true;
                }
            }

            color = default;
            return false;
        }

        if (value.StartsWith('#') && value.Length == 4)
            value = $"#{value[1]}{value[1]}{value[2]}{value[2]}{value[3]}{value[3]}";

        if (Color.TryFromHex(value, out var hex)) {
            color = hex;
            return true;
        }

        return Color.TryFromName(value, out color);
    }

    /// <summary>CSS font sizes in pt, px or a keyword, as a font size in points.</summary>
    private static bool TryParseCssSize(string value, int current, out int size) {
        value = value.Trim().ToLowerInvariant();
        size = current;
        if (value.EndsWith("pt") && float.TryParse(value[..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out var points)) {
            size = (int)MathF.Round(points);
            return true;
        }

        if (value.EndsWith("px") && float.TryParse(value[..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out var pixels)) {
            size = (int)MathF.Round(pixels * 0.75f);
            return true;
        }

        if (value.EndsWith('%') && float.TryParse(value[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out var percent)) {
            size = (int)MathF.Round(current * percent / 100f);
            return true;
        }

        size = value switch {
            "xx-small" => 6, "x-small" => 7, "small" => 8, "medium" => 10,
            "large" => 12, "x-large" => 14, "xx-large" => 18,
            "smaller" => Math.Max(current - 2, 1), "larger" => current + 2,
            _ => current
        };
        return size != current;
    }
}

[UsedImplicitly] public sealed class TagHtmlB : HtmlStyleTag { public override string Name => "b"; protected override bool ForceBold => true; }
[UsedImplicitly] public sealed class TagHtmlStrong : HtmlStyleTag { public override string Name => "strong"; protected override bool ForceBold => true; }
[UsedImplicitly] public sealed class TagHtmlI : HtmlStyleTag { public override string Name => "i"; protected override bool ForceItalic => true; }
[UsedImplicitly] public sealed class TagHtmlEm : HtmlStyleTag { public override string Name => "em"; protected override bool ForceItalic => true; }
[UsedImplicitly] public sealed class TagHtmlSpan : HtmlStyleTag { public override string Name => "span"; }
[UsedImplicitly] public sealed class TagHtmlDiv : HtmlStyleTag { public override string Name => "div"; }
[UsedImplicitly] public sealed class TagHtmlP : HtmlStyleTag { public override string Name => "p"; }
[UsedImplicitly] public sealed class TagHtmlCenter : HtmlStyleTag { public override string Name => "center"; }
