using Robust.Shared.Configuration;

namespace OpenDreamClient.Rendering;

[CVarDefs]
public abstract class RenderingCVars {
    /// <summary>
    /// Icons rotated, scaled or skewed by their transform are sampled bilinearly unless they have PIXEL_SCALE, as in
    /// BYOND (on, the default). Off draws every icon point sampled. The ".smoothsprites" command flips it.
    /// </summary>
    public static readonly CVarDef<bool> SmoothTransforms =
        CVarDef.Create("opendream.smooth_transforms", true, CVar.CLIENTONLY);
}
