using System.Diagnostics.Contracts;
using System.Text;
using OpenDreamClient.Interface.Html;
using OpenDreamClient.Interface.Html.Tags;
using OpenDreamShared.Dream;
using Robust.Client.Graphics;
using Robust.Client.ResourceManagement;
using Robust.Client.UserInterface.RichText;
using Robust.Shared.Utility;

namespace OpenDreamClient.Rendering;

/// <summary>
/// Helper for rendering maptext to a render target.
/// Adapted from RobustToolbox's RichTextEntry.
/// </summary>
public sealed class MapTextRenderer(IResourceCache resourceCache, MarkupTagManager tagManager) {
    private const float Scale = 1f;

    private readonly VectorFont _defaultFont =
        new(resourceCache.GetResource<FontResource>("/Fonts/NotoSans-Regular.ttf"), 8);

    private readonly Color _defaultColor = Color.White;

    // TODO: This is probably unoptimal and could cache a lot of things between frames
    public void RenderToTarget(DrawingHandleWorld handle, IRenderTexture texture, string maptext) {
        handle.RenderInRenderTarget(texture, () => {
            handle.SetTransform(DreamViewOverlay.CreateRenderTargetFlipMatrix(texture.Size, Vector2.Zero));

            var message = new FormattedMessage();
            HtmlParser.Parse(StringFormatDecoder.RemoveFormatting(maptext, keepIcons: true), message);

            var (_, lineBreaks) = ProcessWordWrap(message, texture.Size.X);
            var baseFont = HtmlStyleTag.MapDefaultFont() ?? _defaultFont;
            var lineHeight = baseFont.GetLineHeight(Scale);
            var context = new MarkupDrawingContext();
            context.Color.Push(_defaultColor);
            context.Font.Push(baseFont);

            // Lay every glyph out first, line by line: BYOND aligns each line inside the maptext box (center,
            // align=, text-align), which needs the line's width before anything is drawn.
            var glyphs = new List<(Rune Rune, Font Font, Color Color, float X, int Line, (Color Color, float Width)? Outline, (Color Color, float Blur, Vector2 Offset)? Glow)>();
            var lineWidths = new List<float> { 0f };
            var lineAligns = new List<TextAlign> { TextAlign.Left };
            var alignStack = new Stack<(string Tag, TextAlign Align)>();
            var lineBreakIndex = 0;
            var globalBreakCounter = 0;
            var line = 0;
            var x = 0f;
            var lineStarted = false;
            HtmlStyleTag.ResetOutline();
            var icons = new Dictionary<int, DreamIcon>(); // glyph index -> the icon drawn there

            foreach (var node in message) {
                TrackAlignment(node, alignStack);

                // An icon is one glyph as wide as the icon
                if (node.Name == "icon" && !node.Closing && node.Value.LongValue is { } appearanceId) {
                    var icon = GetInlineIcon((uint)appearanceId);
                    var iconWidth = icon.DMI?.IconSize.X ?? 0;
                    if (iconWidth > 0) {
                        if (!lineStarted) {
                            lineAligns[line] = alignStack.TryPeek(out var iconAlign) ? iconAlign.Align : TextAlign.Left;
                            lineStarted = true;
                        }

                        icons[glyphs.Count] = icon;
                        glyphs.Add((new Rune(IconRune), context.Font.TryPeek(out var iconFont) ? iconFont : _defaultFont,
                            Color.White, x, line, null, null));
                        x += iconWidth;
                        lineWidths[line] = x;
                    }

                    continue;
                }

                var text = ProcessNode(node, context);
                if (!context.Color.TryPeek(out var color))
                    color = _defaultColor;
                if (!context.Font.TryPeek(out var font))
                    font = _defaultFont;

                foreach (var rune in text.EnumerateRunes()) {
                    if (lineBreakIndex < lineBreaks.Count && lineBreaks[lineBreakIndex] == globalBreakCounter) {
                        line += 1;
                        x = 0f;
                        lineBreakIndex += 1;
                        lineWidths.Add(0f);
                        lineAligns.Add(TextAlign.Left);
                        lineStarted = false;
                    }

                    if (!lineStarted) {
                        lineAligns[line] = alignStack.TryPeek(out var active) ? active.Align : TextAlign.Left;
                        lineStarted = true;
                    }

                    glyphs.Add((rune, font, color, x, line, HtmlStyleTag.CurrentOutline, HtmlStyleTag.CurrentGlow));
                    x += font.GetCharMetrics(rune, Scale)?.Advance ?? 0;
                    lineWidths[line] = x;
                    globalBreakCounter += 1;
                }
            }

            // BYOND puts maptext at the bottom of its box (maptext_height) unless the markup asks for top or middle
            // (valign="top" on an element, or vertical-align); lines still run top to bottom within the text.
            var blockHeight = (line + 1) * lineHeight;
            var top = VerticalAlignment(maptext) switch {
                VerticalAlign.Top => texture.Size.Y - lineHeight,
                VerticalAlign.Middle => MathF.Floor((texture.Size.Y + blockHeight) / 2f) - lineHeight,
                _ => blockHeight - lineHeight
            };

            Vector2 GlyphPosition((Rune Rune, Font Font, Color Color, float X, int Line, (Color Color, float Width)? Outline, (Color Color, float Blur, Vector2 Offset)? Glow) glyph) {
                var offset = lineAligns[glyph.Line] switch {
                    TextAlign.Center => MathF.Floor((texture.Size.X - lineWidths[glyph.Line]) / 2f),
                    TextAlign.Right => MathF.Floor(texture.Size.X - lineWidths[glyph.Line]),
                    _ => 0f
                };

                var metric = glyph.Font.GetCharMetrics(glyph.Rune, Scale);
                Vector2 mod = new Vector2(0);
                if (metric.HasValue)
                    mod.Y += metric.Value.BearingY - (metric.Value.Height - metric.Value.BearingY);

                return new Vector2(offset + glyph.X, top - glyph.Line * lineHeight) + mod;
            }

            // text-shadow: a soft glow behind everything, the glyph drawn faintly at every offset within the blur radius,
            // fading towards the edge (BYOND blurs the shadow; this approximates it within the maptext box).
            foreach (var glyph in glyphs) {
                if (glyph.Glow is not { } glow)
                    continue;
                var position = GlyphPosition(glyph) + new Vector2(glow.Offset.X, -glow.Offset.Y);
                var radius = (int)Math.Clamp(MathF.Round(glow.Blur / 3f), 1f, 4f);
                for (var dx = -radius; dx <= radius; dx++) {
                    for (var dy = -radius; dy <= radius; dy++) {
                        var distance = MathF.Sqrt(dx * dx + dy * dy);
                        if (distance > radius + 0.5f)
                            continue;
                        var strength = 0.35f * (1f - distance / (radius + 1f));
                        glyph.Font.DrawChar(handle, glyph.Rune, position + new Vector2(dx, dy), Scale,
                            glow.Color.WithAlpha(glow.Color.A * strength));
                    }
                }
            }

            // -dm-text-outline: every outline first, then the text over it, so no outline covers a neighbouring letter.
            foreach (var glyph in glyphs) {
                if (glyph.Outline is not { } outline)
                    continue;
                var position = GlyphPosition(glyph);
                var width = MathF.Max(1f, MathF.Round(outline.Width));
                for (var dx = -width; dx <= width; dx++) {
                    for (var dy = -width; dy <= width; dy++) {
                        if (dx != 0 || dy != 0)
                            glyph.Font.DrawChar(handle, glyph.Rune, position + new Vector2(dx, dy), Scale, outline.Color);
                    }
                }
            }

            for (var i = 0; i < glyphs.Count; i++) {
                var glyph = glyphs[i];
                if (icons.TryGetValue(i, out var icon)) {
                    DrawInlineIcon(handle, icon, GlyphPosition(glyph));
                    continue;
                }

                glyph.Font.DrawChar(handle, glyph.Rune, GlyphPosition(glyph), Scale, glyph.Color);
            }
        }, Color.Transparent);
    }

    // Stands in for an icon among the glyphs; no font draws it
    private const int IconRune = 0xFFFC;

    // One icon per appearance, kept so its DMI is loaded by the next message that shows it
    private readonly Dictionary<uint, DreamIcon> _inlineIcons = new();
    private DreamViewOverlay? _viewOverlay;

    private DreamIcon GetInlineIcon(uint appearanceId) {
        if (_inlineIcons.TryGetValue(appearanceId, out var icon))
            return icon;

        var entitySystems = IoCManager.Resolve<IEntitySystemManager>();
        icon = new DreamIcon(entitySystems.GetEntitySystem<DMISpriteSystem>().RenderTargetPool,
            IoCManager.Resolve<OpenDreamClient.Interface.IDreamInterfaceManager>(),
            IoCManager.Resolve<Robust.Shared.Timing.IGameTiming>(), IoCManager.Resolve<IClyde>(),
            entitySystems.GetEntitySystem<ClientAppearanceSystem>(), appearanceId);
        _inlineIcons[appearanceId] = icon;
        return icon;
    }

    /// <summary>Draws an icon sitting on the text line at a glyph's position.</summary>
    private void DrawInlineIcon(DrawingHandleWorld handle, DreamIcon icon, Vector2 position) {
        _viewOverlay ??= IoCManager.Resolve<IOverlayManager>().GetOverlay<DreamViewOverlay>();
        var texture = icon.GetTexture(_viewOverlay, handle, new RendererMetaData { MainIcon = icon }, null, null);
        if (texture == null)
            return;

        handle.DrawTextureRect(texture, Box2.FromDimensions(position, texture.Size));
    }

    private enum TextAlign { Left, Center, Right }

    private enum VerticalAlign { Bottom, Middle, Top }

    private static readonly System.Text.RegularExpressions.Regex VerticalAlignMarkup = new(
        @"(?:valign\s*=\s*[""']?|vertical-align\s*:\s*)(top|middle|center|bottom)",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>The first vertical alignment the markup asks for (valign= or vertical-align:); bottom otherwise.</summary>
    private static VerticalAlign VerticalAlignment(string maptext) {
        var match = VerticalAlignMarkup.Match(maptext);
        if (!match.Success)
            return VerticalAlign.Bottom;

        return match.Groups[1].Value.ToLowerInvariant() switch {
            "top" => VerticalAlign.Top,
            "middle" or "center" => VerticalAlign.Middle,
            _ => VerticalAlign.Bottom
        };
    }

    /// <summary>
    /// Keeps the alignment in force: &lt;center&gt;, align= and style text-align on an element apply until it closes.
    /// </summary>
    private static void TrackAlignment(MarkupNode node, Stack<(string Tag, TextAlign Align)> stack) {
        if (node.Name == null)
            return;

        var name = node.Name.ToLowerInvariant();
        if (node.Closing) {
            if (stack.TryPeek(out var open) && open.Tag == name)
                stack.Pop();
            return;
        }

        TextAlign? align = name == "center" ? TextAlign.Center : null;
        if (node.Attributes.TryGetValue("align", out var alignAttribute) && ParseAlign(alignAttribute.StringValue) is { } fromAttribute)
            align = fromAttribute;

        if (node.Attributes.TryGetValue("style", out var styleAttribute) && styleAttribute.StringValue is { } style) {
            var at = style.IndexOf("text-align", StringComparison.OrdinalIgnoreCase);
            if (at >= 0) {
                var colon = style.IndexOf(':', at);
                if (colon >= 0) {
                    var end = style.IndexOf(';', colon);
                    var value = (end >= 0 ? style.Substring(colon + 1, end - colon - 1) : style.Substring(colon + 1)).Trim();
                    if (ParseAlign(value) is { } fromStyle)
                        align = fromStyle;
                }
            }
        }

        if (name is "br" or "icon" or "img" or "hr")
            return; // void elements never close

        // Every element pushes, inheriting the alignment around it when it sets none, so that its closing tag
        // pops exactly what it pushed.
        var inherited = stack.TryPeek(out var outer) ? outer.Align : TextAlign.Left;
        stack.Push((name, align ?? inherited));
    }

    private static TextAlign? ParseAlign(string? value) => value?.Trim().ToLowerInvariant() switch {
        "center" or "middle" => TextAlign.Center,
        "right" => TextAlign.Right,
        "left" => TextAlign.Left,
        _ => null
    };

    private string ProcessNode(MarkupNode node, MarkupDrawingContext context) {
        // If a nodes name is null it's a text node.
        if (node.Name == null)
            return node.Value.StringValue ?? "";

        //Skip the node if there is no markup tag for it.
        if (!tagManager.TryGetMarkupTag(node.Name, null, out var tag))
            return "";

        if (!node.Closing) {
            tag.PushDrawContext(node, context);
            return tag.TextBefore(node);
        }

        tag.PopDrawContext(node, context);
        return tag.TextAfter(node);
    }

    private (int, List<int>) ProcessWordWrap(FormattedMessage message, float maxSizeX) {
        // This method is gonna suck due to complexity.
        // Bear with me here.
        // I am so deeply sorry for the person adding stuff to this in the future.

        var lineBreaks = new List<int>();
        var baseFont = HtmlStyleTag.MapDefaultFont() ?? _defaultFont;
        var height = baseFont.GetLineHeight(Scale);

        int? breakLine;
        var wordWrap = new WordWrap(maxSizeX);
        var context = new MarkupDrawingContext();
        context.Font.Push(baseFont);
        context.Color.Push(_defaultColor);

        // Go over every node.
        // Nodes can change the markup drawing context and return additional text.
        // It's also possible for nodes to return inline controls. They get treated as one large rune.
        foreach (var node in message) {
            var text = ProcessNode(node, context);

            if (!context.Font.TryPeek(out var font))
                font = _defaultFont;

            // And go over every character.
            foreach (var rune in text.EnumerateRunes()) {
                if (ProcessRune(rune, out breakLine))
                    continue;

                // Uh just skip unknown characters I guess.
                if (!font.TryGetCharMetrics(rune, Scale, out var metrics))
                    continue;

                if (ProcessMetric(metrics, out breakLine))
                    return (height, lineBreaks);
            }
        }

        breakLine = wordWrap.FinalizeText();
        CheckLineBreak(breakLine);
        return (height, lineBreaks);

        bool ProcessRune(Rune rune, out int? outBreakLine) {
            wordWrap.NextRune(rune, out breakLine, out var breakNewLine, out var skip);
            CheckLineBreak(breakLine);
            CheckLineBreak(breakNewLine);
            outBreakLine = breakLine;
            return skip;
        }

        bool ProcessMetric(CharMetrics metrics, out int? outBreakLine) {
            wordWrap.NextMetrics(metrics, out breakLine, out var abort);
            CheckLineBreak(breakLine);
            outBreakLine = breakLine;
            return abort;
        }

        void CheckLineBreak(int? line) {
            if (line is { } l) {
                lineBreaks.Add(l);
                if (!context.Font.TryPeek(out var font))
                    font = _defaultFont;

                height += font.GetLineHeight(Scale);
            }
        }
    }

    /// <summary>
    /// Helper utility struct for word-wrapping calculations.
    /// </summary>
    private struct WordWrap {
        private readonly float _maxSizeX;

        private float _maxUsedWidth;
        private Rune _lastRune;

        // Index we put into the LineBreaks list when a line break should occur.
        private int _breakIndexCounter;

        private int _nextBreakIndexCounter;

        // If the CURRENT processing word ends up too long, this is the index to put a line break.
        private (int index, float lineSize)? _wordStartBreakIndex;

        // Word size in pixels.
        private int _wordSizePixels;

        // The horizontal position of the text cursor.
        private int _posX;

        // If a word is larger than maxSizeX, we split it.
        // We need to keep track of some data to split it into two words.
        private (int breakIndex, int wordSizePixels)? _forceSplitData = null;

        public WordWrap(float maxSizeX) {
            this = default;
            _maxSizeX = maxSizeX;
            _lastRune = new Rune('A');
        }

        public void NextRune(Rune rune, out int? breakLine, out int? breakNewLine, out bool skip) {
            _breakIndexCounter = _nextBreakIndexCounter;
            _nextBreakIndexCounter += rune.Utf16SequenceLength;

            breakLine = null;
            breakNewLine = null;
            skip = false;

            if (IsWordBoundary(_lastRune, rune) || rune == new Rune('\n')) {
                // Word boundary means we know where the word ends.
                if (_posX > _maxSizeX && _lastRune != new Rune(' ')) {
                    DebugTools.Assert(_wordStartBreakIndex.HasValue,
                        "wordStartBreakIndex can only be null if the word begins at a new line, in which case this branch shouldn't be reached as the word would be split due to being longer than a single line.");
                    //Ensure the assert had a chance to run and then just return
                    if (!_wordStartBreakIndex.HasValue)
                        return;

                    // We ran into a word boundary and the word is too big to fit the previous line.
                    // So we insert the line break BEFORE the last word.
                    breakLine = _wordStartBreakIndex!.Value.index;
                    _maxUsedWidth = Math.Max(_maxUsedWidth, _wordStartBreakIndex.Value.lineSize);
                    _posX = _wordSizePixels;
                }

                // Start a new word since we hit a word boundary.
                //wordSize = 0;
                _wordSizePixels = 0;
                _wordStartBreakIndex = (_breakIndexCounter, _posX);
                _forceSplitData = null;

                // Just manually handle newlines.
                if (rune == new Rune('\n')) {
                    _maxUsedWidth = Math.Max(_maxUsedWidth, _posX);
                    _posX = 0;
                    _wordStartBreakIndex = null;
                    skip = true;
                    breakNewLine = _breakIndexCounter;
                }
            }

            _lastRune = rune;
        }

        public void NextMetrics(in CharMetrics metrics, out int? breakLine, out bool abort) {
            abort = false;
            breakLine = null;

            // Increase word size and such with the current character.
            var oldWordSizePixels = _wordSizePixels;
            _wordSizePixels += metrics.Advance;
            // TODO: Theoretically, does it make sense to break after the glyph's width instead of its advance?
            //   It might result in some more tight packing but I doubt it'd be noticeable.
            //   Also definitely even more complex to implement.
            _posX += metrics.Advance;

            if (_posX <= _maxSizeX)
                return;

            _forceSplitData ??= (_breakIndexCounter, oldWordSizePixels);

            // Oh hey we get to break a word that doesn't fit on a single line.
            if (_wordSizePixels > _maxSizeX) {
                var (breakIndex, splitWordSize) = _forceSplitData.Value;
                if (splitWordSize == 0) {
                    // Happens if there's literally not enough space for a single character so uh...
                    // Yeah just don't.
                    abort = true;
                    return;
                }

                // Reset forceSplitData so that we can split again if necessary.
                _forceSplitData = null;
                breakLine = breakIndex;
                _wordSizePixels -= splitWordSize;
                _wordStartBreakIndex = null;
                _maxUsedWidth = Math.Max(_maxUsedWidth, _maxSizeX);
                _posX = _wordSizePixels;
            }
        }

        public int? FinalizeText() {
            // This needs to happen because word wrapping doesn't get checked for the last word.
            if (_posX > _maxSizeX) {
                if (!_wordStartBreakIndex.HasValue) {
                    throw new Exception(
                        "wordStartBreakIndex can only be null if the word begins at a new line," +
                        "in which case this branch shouldn't be reached as" +
                        "the word would be split due to being longer than a single line.");
                }

                return _wordStartBreakIndex.Value.index;
            } else {
                return null;
            }
        }

        [Pure]
        private static bool IsWordBoundary(Rune a, Rune b) {
            return a == new Rune(' ') || b == new Rune(' ') || a == new Rune('-') || b == new Rune('-');
        }
    }
}
