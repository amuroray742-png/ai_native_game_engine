using System;
using System.Text;
using Google.Protobuf.Reflection;

namespace AiNative.Multiplayer.Protocol.Serialization
{
    /// <summary>Checks wire information that a generated parser discards during merge. Descriptors come from the local schema.</summary>
    public static class WireValidation
    {
        private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);

        public static bool TryValidate(ReadOnlySpan<byte> bytes, MessageDescriptor descriptor, int maxDepth)
        {
            try
            {
                return ReadMessage(bytes, descriptor, maxDepth);
            }
            catch (DecoderFallbackException)
            {
                return false;
            }
        }

        private static bool ReadMessage(ReadOnlySpan<byte> bytes, MessageDescriptor descriptor, int depth)
        {
            if (depth <= 0)
            {
                return false;
            }
            Span<ulong> fields = stackalloc ulong[(descriptor.Fields.InDeclarationOrder().Count + 63) / 64];
            Span<ulong> unions = stackalloc ulong[(descriptor.Oneofs.Count + 63) / 64];
            fields.Clear();
            unions.Clear();
            while (!bytes.IsEmpty)
            {
                if (!ReadVarint(ref bytes, out ulong tag) || tag < 8 || tag > uint.MaxValue)
                {
                    return false;
                }
                FieldDescriptor field = descriptor.FindFieldByNumber((int)(tag >> 3));
                if (field == null || (!field.IsRepeated && !FirstOccurrence(fields, field.Index)) ||
                    (field.ContainingOneof != null && !FirstOccurrence(unions, field.ContainingOneof.Index)))
                {
                    return false;
                }
                int wireType = (int)(tag & 7);
                if (wireType == 2)
                {
                    if (!ReadVarint(ref bytes, out ulong length) || length > (ulong)bytes.Length)
                    {
                        return false;
                    }
                    ReadOnlySpan<byte> value = bytes.Slice(0, (int)length);
                    bytes = bytes.Slice((int)length);
                    if (!LengthDelimited(value, field, depth))
                    {
                        return false;
                    }
                }
                else if (wireType != ScalarWireType(field.FieldType) || !ReadScalar(ref bytes, field, wireType))
                {
                    return false;
                }
            }
            return true;
        }

        private static bool FirstOccurrence(Span<ulong> bits, int index)
        {
            ulong mask = 1UL << (index % 64);
            ref ulong word = ref bits[index / 64];
            if ((word & mask) != 0)
            {
                return false;
            }
            word |= mask;
            return true;
        }

        private static bool LengthDelimited(ReadOnlySpan<byte> value, FieldDescriptor field, int depth)
        {
            switch (field.FieldType)
            {
                case FieldType.Bytes:
                    return true;
                case FieldType.String:
                    StrictUtf8.GetCharCount(value);
                    return true;
                case FieldType.Message:
                    return ReadMessage(value, field.MessageType, depth - 1);
            }
            int wireType = ScalarWireType(field.FieldType);
            if (!field.IsRepeated || wireType < 0)
            {
                return false;
            }
            while (!value.IsEmpty)
            {
                if (!ReadScalar(ref value, field, wireType))
                {
                    return false;
                }
            }
            return true;
        }

        private static int ScalarWireType(FieldType type) => type switch
        {
            FieldType.Fixed64 or FieldType.SFixed64 or FieldType.Double => 1,
            FieldType.Fixed32 or FieldType.SFixed32 or FieldType.Float => 5,
            FieldType.Int32 or FieldType.UInt32 or FieldType.Int64 or FieldType.UInt64 or
                FieldType.SInt32 or FieldType.SInt64 or FieldType.Bool or FieldType.Enum => 0,
            _ => -1
        };

        private static bool ReadScalar(ref ReadOnlySpan<byte> bytes, FieldDescriptor field, int wireType)
        {
            if (wireType != 0)
            {
                int size = wireType == 1 ? 8 : 4;
                if (bytes.Length < size)
                {
                    return false;
                }
                bytes = bytes.Slice(size);
                return true;
            }
            if (!ReadVarint(ref bytes, out ulong value))
            {
                return false;
            }
            switch (field.FieldType)
            {
                case FieldType.Bool:
                    return value <= 1;
                case FieldType.UInt32:
                case FieldType.SInt32:
                    return value <= uint.MaxValue;
                case FieldType.Int32:
                case FieldType.Enum:
                    // Negative int32s are sign-extended to 64 bits on the wire.
                    bool fits = value <= int.MaxValue || unchecked((long)value) is >= int.MinValue and < 0;
                    return fits && (field.FieldType != FieldType.Enum ||
                        field.EnumType.FindValueByNumber(unchecked((int)value)) != null);
                default:
                    return true;
            }
        }

        private static bool ReadVarint(ref ReadOnlySpan<byte> bytes, out ulong value)
        {
            value = 0;
            for (int shift = 0; shift < 64 && !bytes.IsEmpty; shift += 7)
            {
                byte next = bytes[0];
                bytes = bytes.Slice(1);
                if (shift == 63 && next > 1)
                {
                    return false;
                }
                value |= (ulong)(next & 0x7f) << shift;
                if (next < 128)
                {
                    return true;
                }
            }
            return false;
        }
    }
}
