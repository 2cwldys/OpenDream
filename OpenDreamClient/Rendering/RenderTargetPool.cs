using Robust.Client.Graphics;
using Robust.Shared.Graphics;
using Robust.Shared.Utility;

namespace OpenDreamClient.Rendering;

/// <param name="filtered">Render targets that are sampled bilinearly when drawn, instead of point sampled</param>
public sealed class RenderTargetPool(IClyde clyde, bool filtered = false) {
    private readonly Dictionary<Vector2i, List<IRenderTexture>> _renderTargets = new();
    private readonly Stack<IRenderTexture> _renderTargetsToReturn = new();

    private TextureSampleParameters? SampleParameters =>
        filtered ? new TextureSampleParameters { Filter = true, WrapMode = TextureWrapMode.None } : null;

    public IRenderTexture Rent(Vector2i size) {
        IRenderTexture result;

        if (!_renderTargets.TryGetValue(size, out var listResult)) {
            result = clyde.CreateRenderTarget(size, new(RenderTargetColorFormat.Rgba8Srgb), SampleParameters);
        } else {
            result = listResult.Count > 0
                ? listResult.Pop()
                : clyde.CreateRenderTarget(size, new(RenderTargetColorFormat.Rgba8Srgb), SampleParameters);
        }

        return result;
    }

    public void ReturnAtEndOfFrame(IRenderTexture rental) {
        _renderTargetsToReturn.Push(rental);
    }

    public void Return(IRenderTexture rental) {
        if (!_renderTargets.TryGetValue(rental.Size, out var storeList)) {
            storeList = new List<IRenderTexture>(4);
            _renderTargets.Add(rental.Size, storeList);
        }

        storeList.Add(rental);
    }

    [Access(typeof(DreamViewOverlay))]
    public void HandleEndOfFrame() {
        //some render targets need to be kept until the end of the render cycle, so return them here.
        while (_renderTargetsToReturn.TryPop(out var toReturn))
            Return(toReturn);
    }
}
