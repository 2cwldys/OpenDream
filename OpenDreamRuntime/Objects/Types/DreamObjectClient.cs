using System.Security.Cryptography;
using System.Text;
using DMCompiler.Bytecode;
using OpenDreamRuntime.Procs.Native;
using OpenDreamRuntime.Rendering;
using OpenDreamRuntime.Resources;
using OpenDreamShared.Dream;

namespace OpenDreamRuntime.Objects.Types;

public sealed class DreamObjectClient : DreamObject {
    public readonly DreamConnection Connection;
    public readonly ClientScreenList Screen;
    public readonly ClientImagesList Images;
    public readonly ClientVerbsList ClientVerbs;
    public ViewRange View { get; private set; }
    public bool ShowPopupMenus { get; private set; } = true;

    /// <summary>client.color as a matrix (identity when unset): BYOND colours the client's whole view with it,
    /// except plane masters with NO_CLIENT_COLOR.</summary>
    public ColorMatrix ClientColor { get; private set; } = ColorMatrix.Identity;
    private DreamValue _colorValue = DreamValue.Null;
    public IconResource? CursorIcon;

    public DreamObjectClient(DreamObjectDefinition objectDefinition, DreamConnection connection, ServerScreenOverlaySystem? screenOverlaySystem, ServerClientImagesSystem? clientImagesSystem) : base(objectDefinition) {
        Connection = connection;
        Screen = new(ObjectTree, screenOverlaySystem, Connection);
        ClientVerbs = new(ObjectTree, this);
        Images = new(ObjectTree, clientImagesSystem, Connection);

        DreamManager.Clients.Add(this);

        View = DreamManager.WorldInstance.DefaultView;

        // A mouse_pointer_icon set as the type's default (FS13: client/mouse_pointer_icon = 'normal.dmi') never goes
        // through SetVar, so take it here; the connection sends it with the first client info update.
        if (objectDefinition.Variables.TryGetValue("mouse_pointer_icon", out var defaultCursor) &&
            !defaultCursor.IsNull && DreamResourceManager.TryLoadIcon(defaultCursor, out var cursorIcon))
            CursorIcon = cursorIcon;
    }

    protected override void HandleDeletion() {
        Connection.Session?.Channel.Disconnect("Your client object was deleted");
        DreamManager.Clients.Remove(this);

        Screen.DecRef();
        ClientVerbs.DecRef();
        Images.DecRef();

        base.HandleDeletion();
    }

    protected override bool TryGetVar(string varName, out DreamValue value) {
        switch (varName) {
            case "ckey":
                value = new(DreamProcNativeHelpers.Ckey(Connection.Key));
                return true;
            case "key":
                value = new(Connection.Key);
                return true;
            case "mob":
                Connection.Mob?.IncRef();
                value = new(Connection.Mob);
                return true;
            case "statobj":
                Connection.StatObj.IncRef();
                value = Connection.StatObj;
                return true;
            case "eye":
                Connection.Eye?.IncRef();
                value = new(Connection.Eye);
                return true;
            case "view":
                // Number if square & centerable, string representation otherwise
                if (View.CanSquareRange) {
                    value = new DreamValue(View.SquareRange.Value);
                } else {
                    value = new DreamValue(View.ToString());
                }

                return true;
            case "computer_id": // FIXME: This is not secure! Whenever RT implements a more robust (heh) method of uniquely identifying computers, replace this impl with that.
                MD5 md5 = MD5.Create();
                // Check on Robust.Shared.Network.NetUserData.HWId" if you want to seed from how RT does user identification.
                // We don't use it here because it is probably not enough to ensure security, and (as of time of writing) only works on Windows machines.
                byte[] brown = Encoding.UTF8.GetBytes(Connection.Key);
                byte[] hash = md5.ComputeHash(brown);
                string hashStr = BitConverter.ToString(hash).Replace("-", "").ToLower().Substring(0,15); // Extracting the first 15 digits to ensure it'll fit in a 64-bit number

                value = new(long.Parse(hashStr, System.Globalization.NumberStyles.HexNumber).ToString()); // Converts from hex to decimal. Output is in analogous format to BYOND's.
                return true;
            case "address":
                // TODO: Session could be null if this is gotten from /mob/Logout() or /client/Del()
                // BYOND's behavior there needs tested
                value = new(Connection.Session!.Channel.RemoteEndPoint.Address.ToString());
                return true;
            case "inactivity":
                value = new(0); // TODO
                return true;
            case "timezone":
                value = new(0); // TODO
                return true;
            case "statpanel":
                value = Connection.SelectedStatPanel is null ? DreamValue.Null : new(Connection.SelectedStatPanel);
                return true;
            case "connection":
                value = new("seeker");
                return true;
            case "screen":
                Screen.IncRef();
                value = new(Screen);
                return true;
            case "verbs":
                ClientVerbs.IncRef();
                value = new(ClientVerbs);
                return true;
            case "show_popup_menus":
                value = new(ShowPopupMenus ? 1 : 0);
                return true;
            case "images":
                Images.IncRef();
                value = new(Images);
                return true;
            case "mouse_pointer_icon":
                value = CursorIcon is null ? DreamValue.Null : new(CursorIcon);
                return true;
            case "color":
                value = _colorValue;
                if (value.TryGetValueAsDreamList(out var colorList))
                    colorList.IncRef();
                return true;
            default:
                return base.TryGetVar(varName, out value);
        }
    }

    /// <summary>Sets client.color (a colour string, a colour matrix list, or null) and fades the view to it.</summary>
    public void SetClientColor(DreamValue value, float fadeSeconds) {
        ColorMatrix matrix = ColorMatrix.Identity;
        if (value.TryGetValueAsDreamList(out var list)) {
            if (!DreamProcNativeHelpers.TryParseColorMatrix(list, out matrix))
                matrix = ColorMatrix.Identity;
        } else if (value.TryGetValueAsString(out var colorString) && ColorHelpers.TryParseColor(colorString, out var color)) {
            matrix = new ColorMatrix(color);
        }

        SetClientColorMatrix(matrix, value, fadeSeconds);
    }

    /// <summary>Sets client.color from a matrix (animate()); the var reads back as that matrix's list of 20.</summary>
    public void SetClientColorMatrix(ColorMatrix matrix, DreamValue? value, float fadeSeconds) {
        if (value is null) {
            var list = ObjectTree.CreateList();
            foreach (var number in matrix.GetValues())
                list.Add(new DreamValue(number));
            value = new DreamValue(list);
        } else if (value.Value.TryGetValueAsDreamList(out var given)) {
            given.IncRef();
        }

        if (_colorValue.TryGetValueAsDreamList(out var old))
            old.DecRef();
        _colorValue = value.Value;
        ClientColor = matrix;
        Connection.SendClientColor(matrix, fadeSeconds);
    }

    protected override void SetVar(string varName, DreamValue value) {
        switch (varName) {
            case "color":
                SetClientColor(value, 0f);
                break;
            case "mob": {
                value.TryGetValueAsDreamObject<DreamObjectMob>(out var newMob);

                Connection.Mob = newMob;
                break;
            }
            case "statobj":
                value.IncRef();
                Connection.StatObj.DecRef();
                Connection.StatObj = value;
                break;
            case "eye": {
                value.TryGetValueAsDreamObject<DreamObjectAtom>(out var newEye);
                if (newEye is not (DreamObjectMovable or null)) {
                    throw new DMException($"Cannot set eye to non-movable {value}"); // TODO: You can set it to a turf
                }

                newEye?.IncRef();
                Connection.Eye?.DecRef();
                Connection.Eye = newEye as DreamObjectMovable;
                break;
            }
            case "view": {
                if (value.TryGetValueAsInteger(out var viewInt)) {
                    View = new(viewInt);
                } else if (value.TryGetValueAsString(out var viewStr)) {
                    View = new(viewStr);
                } else {
                    View = DreamManager.WorldInstance.DefaultView;
                }

                Connection.SendClientInfoUpdate();
                break;
            }
            case "show_popup_menus": {
                // TODO: See what BYOND does with non-integer values. Per the ref only 0 should disable, but this needs to be verified.
                if (value.TryGetValueAsInteger(out var viewInt) && viewInt == 0) {
                    ShowPopupMenus = false;
                } else {
                    ShowPopupMenus = true;
                }

                Connection.SendClientInfoUpdate();
                break;
            }
            case "screen": {
                Screen.Cut();

                if (value.TryGetValueAsDreamList(out var valueList)) {
                    foreach (DreamValue screenValue in valueList.Enumerate()) {
                        Screen.Add(screenValue);
                    }
                } else if (!value.IsNull) {
                    Screen.Add(value);
                }

                break;
            }
            case "images": {
                Images.Cut();

                if (value.TryGetValueAsDreamList(out var valueList)) {
                    foreach (DreamValue screenValue in valueList.Enumerate()) {
                        Images.Add(screenValue);
                    }
                } else if (!value.IsNull) {
                    Images.Add(value);
                }

                break;
            }
            case "verbs": {
                ClientVerbs.Cut();

                if (value.TryGetValueAsDreamList(out var valueList)) {
                    foreach (DreamValue verbValue in valueList.Enumerate()) {
                        ClientVerbs.Add(verbValue);
                    }
                } else {
                    ClientVerbs.Add(value);
                }

                break;
            }
            case "statpanel":
                if (!value.TryGetValueAsString(out var statPanel))
                    return;

                Connection.SelectedStatPanel = statPanel;
                break;
            case "mouse_pointer_icon":
                //resolve the value to an icon file
                if (!value.IsNull && DreamResourceManager.TryLoadIcon(value, out var resource))
                    CursorIcon = resource;
                else
                    CursorIcon = null;

                Connection.SendClientInfoUpdate();
                break;
            default:
                base.SetVar(varName, value);
                break;
        }
    }

    public override void OperatorOutput(DreamValue b) {
        Connection.OutputDreamValue(b);
    }

    public override string GetDisplayName(StringFormatEncoder.FormatSuffix? suffix = null, ProcState? state = null) {
        // It's correct that this ignores operator"".
        return Connection.Key;
    }
}
