using Lidgren.Network;
using Robust.Shared.Maths;
using Robust.Shared.Network;
using Robust.Shared.Serialization;

namespace OpenDreamShared.Network.Messages {
    public sealed class MsgBrowse : NetMessage {
        public override MsgGroups MsgGroup => MsgGroups.EntityEvent;

        public string? Window;
        public string? HtmlSource;
        public Vector2i Size;

        /// <summary>
        /// The other browse() options that shape the window, as "name=value;name=value"
        /// (titlebar, can_resize, can_minimize, can_close); null when none were given.
        /// </summary>
        public string? WindowOptions;

        public override void ReadFromBuffer(NetIncomingMessage buffer, IRobustSerializer serializer) {
            var hasWindow = buffer.ReadBoolean();
            var hasHtml = buffer.ReadBoolean();
            var hasOptions = buffer.ReadBoolean();
            buffer.ReadPadBits();

            if (hasWindow)
                Window = buffer.ReadString();
            if (hasHtml)
                HtmlSource = buffer.ReadString();

            Size = (buffer.ReadUInt16(), buffer.ReadUInt16());
            if (hasOptions)
                WindowOptions = buffer.ReadString();
        }

        public override void WriteToBuffer(NetOutgoingMessage buffer, IRobustSerializer serializer) {
            buffer.Write(Window != null);
            buffer.Write(HtmlSource != null);
            buffer.Write(WindowOptions != null);
            buffer.WritePadBits();

            if (Window != null)
                buffer.Write(Window);
            if (HtmlSource != null)
                buffer.Write(HtmlSource);

            buffer.Write((ushort) Size.X);
            buffer.Write((ushort) Size.Y);
            if (WindowOptions != null)
                buffer.Write(WindowOptions);
        }
    }
}
