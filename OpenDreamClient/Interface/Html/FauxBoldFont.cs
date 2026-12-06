using System.Text;
using Robust.Client.Graphics;

namespace OpenDreamClient.Interface.Html;

/// <summary>
/// Bold made from a regular face: every glyph drawn twice, one pixel apart, and one pixel wider. Windows does the
/// same for a family with no bold face (and for a variable font such as Bahnschrift, whose weights the font engine
/// here cannot select), so bold maptext reads as bold, as in BYOND.
/// </summary>
public sealed class FauxBoldFont(Font regular) : Font {
    public override int GetAscent(float scale) => regular.GetAscent(scale);
    public override int GetHeight(float scale) => regular.GetHeight(scale);
    public override int GetDescent(float scale) => regular.GetDescent(scale);
    public override int GetLineHeight(float scale) => regular.GetLineHeight(scale);

    private static float Shift(float scale) => MathF.Max(1f, MathF.Round(scale));

    public override float DrawChar(DrawingHandleBase handle, Rune rune, Vector2 baseline, float scale, Color color, bool fallback = true) {
        regular.DrawChar(handle, rune, baseline, scale, color, fallback);
        return regular.DrawChar(handle, rune, baseline + new Vector2(Shift(scale), 0), scale, color, fallback) + Shift(scale);
    }

    public override float DrawCharOutline(DrawingHandleBase handle, Rune rune, Vector2 baseline, float scale, TextOutline outline, bool fallback = true) {
        regular.DrawCharOutline(handle, rune, baseline, scale, outline, fallback);
        return regular.DrawCharOutline(handle, rune, baseline + new Vector2(Shift(scale), 0), scale, outline, fallback) + Shift(scale);
    }

    public override CharMetrics? GetCharMetrics(Rune rune, float scale, bool fallback = true) {
        if (regular.GetCharMetrics(rune, scale, fallback) is not { } metrics)
            return null;

        var shift = (int)Shift(scale);
        return new CharMetrics(metrics.BearingX, metrics.BearingY, metrics.Advance + shift, metrics.Width + shift, metrics.Height);
    }
}
