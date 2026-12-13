using System;
using MessagePack;
using MessagePack.Formatters;

namespace APIShared.Buildings.Variants
{
    // An owner's wish to mark one building. The variant is named by its key, so registration order never matters.
    [MessagePackFormatter(typeof(BuildingVariantPacketFormatter))]
    internal sealed class BuildingVariantPacket
    {
        internal const int Protocol = 1;
        internal BuildingVariantPacket(BuildingVariantKey key, int buildingId, uint globalId)
        { Key = key; BuildingId = buildingId; GlobalId = globalId; }
        internal BuildingVariantKey Key { get; }
        internal int BuildingId { get; }
        internal uint GlobalId { get; }
        internal bool IsValid => Key.IsValid && BuildingId > 0 && BuildingId <= BuildingVariantLedger.MaximumBuildingId && GlobalId != 0;
    }

    internal sealed class BuildingVariantPacketFormatter : IMessagePackFormatter<BuildingVariantPacket>
    {
        public BuildingVariantPacketFormatter() { }

        public void Serialize(ref MessagePackWriter writer, BuildingVariantPacket value, MessagePackSerializerOptions options)
        {
            if (value == null || !value.IsValid) throw new ArgumentException("Invalid building variant request.");
            writer.WriteArrayHeader(5);
            writer.Write(BuildingVariantPacket.Protocol);
            writer.Write(value.Key.Owner);
            writer.Write(value.Key.Id);
            writer.Write(value.BuildingId);
            writer.Write(value.GlobalId);
        }

        public BuildingVariantPacket Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            if (reader.ReadArrayHeader() != 5 || reader.ReadInt32() != BuildingVariantPacket.Protocol)
                throw new MessagePackSerializationException("Unsupported building variant request.");
            var packet = new BuildingVariantPacket(new BuildingVariantKey(reader.ReadString(), reader.ReadString()),
                reader.ReadInt32(), reader.ReadUInt32());
            if (!packet.IsValid) throw new MessagePackSerializationException("Invalid building variant request.");
            return packet;
        }
    }
}
