using System;
using System.Buffers;
using System.Text;
using MessagePack;
using MessagePack.Formatters;

namespace APIShared.Networking
{
    internal enum StablePacketTransport : byte
    {
        Message = 1,
        Chore = 2,
        AuthenticatedChore = 3
    }

    // Route identity is carried losslessly. The registered type and formatter stay local.
    internal readonly struct StablePacketKey : IEquatable<StablePacketKey>
    {
        private const byte EnvelopeVersion = 1;
        private const int FixedKeyBytes = 6;
        private const int MaximumNameBytes = 96;
        internal const int MaximumKeyBytes = FixedKeyBytes + 2 * MaximumNameBytes;
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);

        internal readonly string OwnerGuid;
        internal readonly string RegistrationId;
        internal readonly StablePacketTransport Transport;
        internal readonly ushort ProtocolVersion;
        private readonly byte[] encoded;

        internal StablePacketKey(string ownerGuid, string registrationId, StablePacketTransport transport, ushort protocolVersion)
        {
            if (!ValidTransport(transport)) throw new ArgumentOutOfRangeException(nameof(transport));
            if (protocolVersion == 0) throw new ArgumentOutOfRangeException(nameof(protocolVersion));

            OwnerGuid = ownerGuid;
            RegistrationId = registrationId;
            Transport = transport;
            ProtocolVersion = protocolVersion;
            byte[] owner = EncodeName(ownerGuid, nameof(ownerGuid));
            byte[] id = EncodeName(registrationId, nameof(registrationId));
            encoded = new byte[FixedKeyBytes + owner.Length + id.Length];
            encoded[0] = EnvelopeVersion;
            encoded[1] = (byte)transport;
            encoded[2] = unchecked((byte)protocolVersion);
            encoded[3] = (byte)(protocolVersion >> 8);
            encoded[4] = (byte)owner.Length;
            encoded[5] = (byte)id.Length;
            Buffer.BlockCopy(owner, 0, encoded, FixedKeyBytes, owner.Length);
            Buffer.BlockCopy(id, 0, encoded, FixedKeyBytes + owner.Length, id.Length);
        }

        private StablePacketKey(string ownerGuid, string registrationId, StablePacketTransport transport,
            ushort protocolVersion, byte[] wire)
        {
            OwnerGuid = ownerGuid;
            RegistrationId = registrationId;
            Transport = transport;
            ProtocolVersion = protocolVersion;
            encoded = wire;
        }

        internal bool IsValid => encoded != null;
        internal int EncodedLength => encoded.Length;
        internal string AgreementKey => Convert.ToBase64String(encoded);
        internal void Write(ref MessagePackWriter writer) => writer.Write(encoded);

        internal static bool TryDecode(byte[] bytes, out StablePacketKey key)
        {
            key = default;
            if (bytes == null || bytes.Length < FixedKeyBytes || bytes[0] != EnvelopeVersion)
                return false;

            var transport = (StablePacketTransport)bytes[1];
            ushort protocol = (ushort)(bytes[2] | bytes[3] << 8);
            int ownerLength = bytes[4], idLength = bytes[5];
            if (!ValidTransport(transport) || protocol == 0 ||
                ownerLength < 1 || ownerLength > MaximumNameBytes || idLength < 1 || idLength > MaximumNameBytes ||
                bytes.Length != FixedKeyBytes + ownerLength + idLength)
                return false;

            try
            {
                string owner = Utf8.GetString(bytes, FixedKeyBytes, ownerLength);
                string id = Utf8.GetString(bytes, FixedKeyBytes + ownerLength, idLength);
                if (!ValidName(owner) || !ValidName(id)) return false;
                key = new StablePacketKey(owner, id, transport, protocol, bytes);
                return true;
            }
            catch (DecoderFallbackException) { return false; }
        }

        private static bool ValidTransport(StablePacketTransport transport) =>
            transport >= StablePacketTransport.Message && transport <= StablePacketTransport.AuthenticatedChore;

        private static bool ValidName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return false;
            foreach (char value in name)
                if (char.IsControl(value)) return false;
            return true;
        }

        private static byte[] EncodeName(string name, string argument)
        {
            if (!ValidName(name) || name.Length > MaximumNameBytes || Utf8.GetByteCount(name) > MaximumNameBytes)
                throw new ArgumentException("A route name requires 1–96 UTF-8 bytes without control characters.", argument);
            return Utf8.GetBytes(name);
        }

        public bool Equals(StablePacketKey other) =>
            string.Equals(OwnerGuid, other.OwnerGuid, StringComparison.Ordinal) &&
            string.Equals(RegistrationId, other.RegistrationId, StringComparison.Ordinal) &&
            Transport == other.Transport && ProtocolVersion == other.ProtocolVersion;

        public override bool Equals(object value) => value is StablePacketKey other && Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = (OwnerGuid == null ? 0 : StringComparer.Ordinal.GetHashCode(OwnerGuid));
                hash = (hash * 397) ^ (RegistrationId == null ? 0 : StringComparer.Ordinal.GetHashCode(RegistrationId));
                hash = (hash * 397) ^ (int)Transport;
                return (hash * 397) ^ ProtocolVersion;
            }
        }
    }

    [MessagePackFormatter(typeof(StablePacketEnvelopeFormatter))]
    internal sealed class StablePacketEnvelope
    {
        internal const int MaximumMessageBodyBytes = 1024 * 1024;

        internal StablePacketEnvelope(StablePacketKey key, byte[] body)
        {
            Key = key;
            Body = body;
        }

        internal StablePacketKey Key { get; }
        internal byte[] Body { get; }

        internal static int MaximumChoreBodyBytes(StablePacketKey key, int limit)
        {
            if (!key.IsValid) throw new ArgumentException("Invalid route.", nameof(key));
            if (limit < sizeof(short) || limit > ChoreSendPolicy.MaximumPayloadBytes)
                throw new ArgumentOutOfRangeException(nameof(limit));

            // Carrier Int16, fixarray(2), binary route key and binary body.
            int room = limit - sizeof(short) - 1 - key.EncodedLength - BinaryHeaderBytes(key.EncodedLength);
            if (room <= 2) return 0;
            // A MessagePack bin8 prefix is two bytes. From 256 bytes bin16 uses three.
            return room - BinaryHeaderBytes(Math.Max(0, room - 2));
        }

        internal static int MaximumBodyBytes(StablePacketKey key) =>
            key.Transport == StablePacketTransport.Message
                ? MaximumMessageBodyBytes
                : MaximumChoreBodyBytes(key, ChoreSendPolicy.MaximumPayloadBytes);

        private static int BinaryHeaderBytes(int length) => length <= byte.MaxValue ? 2 : length <= ushort.MaxValue ? 3 : 5;
    }

    internal sealed class StablePacketEnvelopeFormatter : IMessagePackFormatter<StablePacketEnvelope>
    {
        public StablePacketEnvelopeFormatter() { }

        public void Serialize(ref MessagePackWriter writer, StablePacketEnvelope value, MessagePackSerializerOptions options)
        {
            if (value == null || !value.Key.IsValid || value.Body == null || value.Body.Length == 0 ||
                value.Body.Length > StablePacketEnvelope.MaximumBodyBytes(value.Key))
                throw new MessagePackSerializationException("Stable packet envelope is invalid or oversized.");

            writer.WriteArrayHeader(2);
            value.Key.Write(ref writer);
            writer.Write(value.Body);
        }

        public StablePacketEnvelope Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            if (reader.ReadArrayHeader() != 2) return null;
            ReadOnlySequence<byte>? wireKey = reader.ReadBytes();
            if (!wireKey.HasValue || wireKey.Value.Length > StablePacketKey.MaximumKeyBytes ||
                !StablePacketKey.TryDecode(wireKey.Value.ToArray(), out var key))
                return null;

            ReadOnlySequence<byte>? body = reader.ReadBytes();
            if (!reader.End || !body.HasValue || body.Value.Length == 0 || body.Value.Length > StablePacketEnvelope.MaximumBodyBytes(key))
                return null;

            return new StablePacketEnvelope(key, body.Value.ToArray());
        }
    }
}
