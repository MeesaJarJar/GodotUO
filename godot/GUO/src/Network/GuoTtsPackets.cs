// SPDX-License-Identifier: BSD-2-Clause
// GUO (ours): the client half of the shard's NPC text-to-speech broadcast.
// The server synthesises a line once, caches it, and sends the MP3 to every
// GUO client in range that sent the hello below. Nothing is generated here,
// so this works in the browser where the old local voice tool cannot run.
using GUO.IO;

namespace GUO.Network
{
    internal static class GuoTtsPackets
    {
        /// <summary>
        /// 0xBF 0x71: "this client understands the TTS broadcast". Sent once
        /// after login so classic clients never receive the audio packet.
        /// </summary>
        public static void Send_GuoTtsHello(this NetClient socket)
        {
            const byte ID = 0xBF;

            var writer = new StackDataWriter(8);
            writer.WriteUInt8(ID);
            writer.WriteUInt16BE(6);
            writer.WriteUInt16BE(0x71);
            writer.WriteUInt8(1);

            socket.Send(writer.BufferWritten);
            writer.Dispose();
        }
    }
}
