using OpenDreamShared.Dream;

namespace OpenDreamClient.Rendering;

/// <summary>
/// animate() on a filter: the values between a filter's start and end, as BYOND animates them. Numbers and colours
/// blend; flags, icons and render sources take their end value. Filters of different types do not blend.
/// </summary>
public static class DreamFilterInterpolation {
    private static float L(float a, float b, float t) => a + (b - a) * t;

    private static Color L(Color a, Color b, float t) =>
        new(L(a.R, b.R, t), L(a.G, b.G, t), L(a.B, b.B, t), L(a.A, b.A, t));

    public static DreamFilter Interpolate(DreamFilter start, DreamFilter end, float t) {
        if (t >= 1f || start.GetType() != end.GetType())
            return end;
        if (t <= 0f)
            return start;

        switch (start, end) {
            case (DreamFilterRipple s, DreamFilterRipple e):
                return e with { X = L(s.X, e.X, t), Y = L(s.Y, e.Y, t), Size = L(s.Size, e.Size, t), Repeat = L(s.Repeat, e.Repeat, t), Radius = L(s.Radius, e.Radius, t), Falloff = L(s.Falloff, e.Falloff, t) };
            case (DreamFilterRays s, DreamFilterRays e):
                return e with { X = L(s.X, e.X, t), Y = L(s.Y, e.Y, t), Size = L(s.Size, e.Size, t), Color = L(s.Color, e.Color, t), Offset = L(s.Offset, e.Offset, t), Density = L(s.Density, e.Density, t), Threshold = L(s.Threshold, e.Threshold, t), Factor = L(s.Factor, e.Factor, t) };
            case (DreamFilterBloom s, DreamFilterBloom e):
                return e with { Threshold = L(s.Threshold, e.Threshold, t), Size = L(s.Size, e.Size, t), Offset = L(s.Offset, e.Offset, t), Alpha = L(s.Alpha, e.Alpha, t) };
            case (DreamFilterWave s, DreamFilterWave e):
                return e with { X = L(s.X, e.X, t), Y = L(s.Y, e.Y, t), Size = L(s.Size, e.Size, t), Offset = L(s.Offset, e.Offset, t) };
            case (DreamFilterOutline s, DreamFilterOutline e):
                return e with { Size = L(s.Size, e.Size, t), Color = L(s.Color, e.Color, t) };
            case (DreamFilterDropShadow s, DreamFilterDropShadow e):
                return e with { X = L(s.X, e.X, t), Y = L(s.Y, e.Y, t), Size = L(s.Size, e.Size, t), Offset = L(s.Offset, e.Offset, t), Color = L(s.Color, e.Color, t) };
            case (DreamFilterBlur s, DreamFilterBlur e):
                return e with { Size = L(s.Size, e.Size, t) };
            case (DreamFilterAngularBlur s, DreamFilterAngularBlur e):
                return e with { X = L(s.X, e.X, t), Y = L(s.Y, e.Y, t), Size = L(s.Size, e.Size, t) };
            case (DreamFilterRadialBlur s, DreamFilterRadialBlur e):
                return e with { X = L(s.X, e.X, t), Y = L(s.Y, e.Y, t), Size = L(s.Size, e.Size, t) };
            case (DreamFilterMotionBlur s, DreamFilterMotionBlur e):
                return e with { X = L(s.X, e.X, t), Y = L(s.Y, e.Y, t) };
            case (DreamFilterDisplace s, DreamFilterDisplace e):
                return e with { X = L(s.X, e.X, t), Y = L(s.Y, e.Y, t), Size = L(s.Size, e.Size, t) };
            case (DreamFilterAlpha s, DreamFilterAlpha e):
                return e with { X = L(s.X, e.X, t), Y = L(s.Y, e.Y, t) };
            case (DreamFilterLayer s, DreamFilterLayer e):
                return e with { X = L(s.X, e.X, t), Y = L(s.Y, e.Y, t), Color = L(s.Color, e.Color, t) };
            case (DreamFilterColor s, DreamFilterColor e): {
                ColorMatrix.Interpolate(in s.Color, in e.Color, t, out var blended);
                return e with { Color = blended };
            }
            default:
                return end;
        }
    }
}
