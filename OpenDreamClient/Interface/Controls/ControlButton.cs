using OpenDreamClient.Interface.Controls.UI;
using OpenDreamClient.Resources;
using OpenDreamClient.Resources.ResourceTypes;
using OpenDreamShared.Interface.Descriptors;
using Robust.Client.Graphics;
using Robust.Client.ResourceManagement;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;

namespace OpenDreamClient.Interface.Controls;

internal sealed partial class ControlButton(ControlDescriptor controlDescriptor, ControlWindow window) : InterfaceControl(controlDescriptor, window) {
    [Dependency] private IResourceCache _resCache = default!;
    public const string StyleClassDMFButton = "DMFbutton";

    private Button _button;

    protected override Control CreateUIElement() {
        _button = new Button() {
            ClipText = true
        };

        _button.OnPressed += OnButtonClick;
        _button.Label.Margin = new Thickness(0, -2, 0, 0);
        _button.Label.AddStyleClass(StyleClassDMFButton);

        return _button;
    }

    protected override void UpdateElementDescriptor() {
        base.UpdateElementDescriptor();

        ControlDescriptorButton controlDescriptor = (ControlDescriptorButton)ElementDescriptor;

        _button.Text = controlDescriptor.Text.Value;

        if (controlDescriptor.IsFlat.Value) {
            // BYOND's flat button: its background colour, a one pixel line for border=line, no bevel. A checked
            // pushbox is drawn pressed: lighter, its border in the text colour.
            var background = controlDescriptor.BackgroundColor.Value != Color.Transparent
                ? controlDescriptor.BackgroundColor.Value
                : DreamStylesheet.DefaultBackgroundColor;
            var textColor = controlDescriptor.TextColor.Value != Color.Transparent ? controlDescriptor.TextColor.Value : Color.Black;
            var isChecked = controlDescriptor.IsChecked.Value;
            var hasBorder = controlDescriptor.Border.Value is "line" or "sunken";
            _button.StyleBoxOverride = new StyleBoxFlat {
                BackgroundColor = isChecked ? Color.InterpolateBetween(background, Color.White, 0.18f) : background,
                BorderThickness = new Thickness(hasBorder || isChecked ? 1 : 0),
                BorderColor = isChecked ? textColor : Color.InterpolateBetween(background, textColor, 0.45f)
            };
            _button.Label.Margin = new Thickness(0);
        } else {
            var buttonTexturePath = controlDescriptor.IsChecked.Value
                ? "/Textures/Interface/ButtonPressed.png"
                : "/Textures/Interface/Button.png";

            _button.StyleBoxOverride = new StyleBoxColoredTexture {
                Texture = _resCache.GetResource<TextureResource>(buttonTexturePath),
                BackgroundColor = controlDescriptor.BackgroundColor.Value,
                PatchMarginTop = 2,
                PatchMarginBottom = 2,
                PatchMarginLeft = 2,
                PatchMarginRight = 2
            };
            _button.Label.Margin = new Thickness(0, -2, 0, 0);
        }

        // The skin's font (BYOND's controls default to the system font, Tahoma), at its size in points
        var family = string.IsNullOrWhiteSpace(controlDescriptor.FontFamily.Value) ? "Tahoma,Arial" : controlDescriptor.FontFamily.Value + ",Tahoma,Arial";
        var size = controlDescriptor.FontSize.Value > 0 ? (int)MathF.Round(controlDescriptor.FontSize.Value) : 8;
        var bold = controlDescriptor.FontStyle.Value.Contains("bold", StringComparison.OrdinalIgnoreCase);
        _button.Label.FontOverride = OpenDreamClient.Interface.Html.MaptextFonts.TryGetSystemFont(family, size, bold, false, out var font)
            ? font
            : null;

        if (!string.IsNullOrEmpty(controlDescriptor.Image.Value)) {
            TextureRect image = new();
            var dreamResourceManager = IoCManager.Resolve<IDreamResourceManager>();
            dreamResourceManager.LookupResourceAsync(controlDescriptor.Image.AsRaw().Replace("\\","/"),
                (resourceId) => dreamResourceManager.LoadResourceAsync<DMIResource>(resourceId, dmi => {
                    image.Texture = dmi.Texture;
                }),
                () => _button.Text = "Bad Image Ref" //todo broken image texture
            );

            image.Stretch = TextureRect.StretchMode.KeepCentered;
            image.RectClipContent = true;
            _button.RemoveAllChildren();
            _button.AddChild(image);
        }
    }

    private void OnButtonClick(BaseButton.ButtonEventArgs args) {
        ControlDescriptorButton controlDescriptor = (ControlDescriptorButton)ElementDescriptor;

        if (controlDescriptor.ButtonType.Value == "pushbox") {
            controlDescriptor.IsChecked.Value = !controlDescriptor.IsChecked.Value;
            UpdateElementDescriptor();
        }

        if (!string.IsNullOrEmpty(controlDescriptor.Command.Value)) {
            InterfaceManager.RunCommand(controlDescriptor.Command.AsRaw());
        }
    }
}
