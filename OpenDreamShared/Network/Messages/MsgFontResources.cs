using Lidgren.Network;
using Robust.Shared.Network;
using Robust.Shared.Serialization;

namespace OpenDreamShared.Network.Messages;

/// <summary>
/// The font files in the game's resources (.ttf, .otf). BYOND makes every font in the resource cache usable by
/// family name in maptext; the client fetches these and registers them under the family names they declare.
/// </summary>
public sealed class MsgFontResources : NetMessage {
    public override MsgGroups MsgGroup => MsgGroups.EntityEvent;

    public string[] Paths = [];

    public override void ReadFromBuffer(NetIncomingMessage buffer, IRobustSerializer serializer) {
        var count = buffer.ReadVariableInt32();
        Paths = new string[count];
        for (var i = 0; i < count; i++)
            Paths[i] = buffer.ReadString();
    }

    public override void WriteToBuffer(NetOutgoingMessage buffer, IRobustSerializer serializer) {
        buffer.WriteVariableInt32(Paths.Length);
        foreach (var path in Paths)
            buffer.Write(path);
    }
}
