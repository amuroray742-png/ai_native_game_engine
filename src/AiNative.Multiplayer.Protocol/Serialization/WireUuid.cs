using System;
using Google.Protobuf;

namespace AiNative.Multiplayer.Protocol.Serialization
{
    /// <summary>16 UUID octets in network order, independent of the runtime's Guid memory layout.</summary>
    public static class WireUuid
    {
        public static ByteString Encode(Guid id)
        {
            Span<byte> bytes = stackalloc byte[16];
            id.TryWriteBytes(bytes);
            ReverseGuidFields(bytes);
            return ByteString.CopyFrom(bytes);
        }

        public static bool TryDecode(ByteString bytes, out Guid id)
        {
            id = Guid.Empty;
            if (bytes == null || bytes.Length != 16)
            {
                return false;
            }
            Span<byte> value = stackalloc byte[16];
            bytes.Span.CopyTo(value);
            ReverseGuidFields(value);
            id = new Guid(value);
            return true;
        }

        private static void ReverseGuidFields(Span<byte> bytes)
        {
            bytes.Slice(0, 4).Reverse();
            bytes.Slice(4, 2).Reverse();
            bytes.Slice(6, 2).Reverse();
        }
    }
}
