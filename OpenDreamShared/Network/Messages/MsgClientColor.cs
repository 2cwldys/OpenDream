using Lidgren.Network;
using OpenDreamShared.Dream;
using Robust.Shared.Network;
using Robust.Shared.Serialization;

namespace OpenDreamShared.Network.Messages;

/// <summary>
/// client.color: the colour matrix applied over the client's view (every plane master without NO_CLIENT_COLOR),
/// and how long to fade to it from the current one (animate(client, color = ..., time = ...); 0 for a set).
/// </summary>
public sealed class MsgClientColor : NetMessage {
    public override MsgGroups MsgGroup => MsgGroups.EntityEvent;

    public ColorMatrix Color = ColorMatrix.Identity;
    public float FadeSeconds;

    public override void ReadFromBuffer(NetIncomingMessage buffer, IRobustSerializer serializer) {
        var v = new float[20];
        for (var i = 0; i < v.Length; i++)
            v[i] = buffer.ReadFloat();

        Color = new ColorMatrix(v[0], v[1], v[2], v[3], v[4], v[5], v[6], v[7], v[8], v[9],
            v[10], v[11], v[12], v[13], v[14], v[15], v[16], v[17], v[18], v[19]);
        FadeSeconds = buffer.ReadFloat();
    }

    public override void WriteToBuffer(NetOutgoingMessage buffer, IRobustSerializer serializer) {
        foreach (var value in Color.GetValues())
            buffer.Write(value);
        buffer.Write(FadeSeconds);
    }
}
