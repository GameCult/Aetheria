using System;
using System.Buffers;
using System.Collections.Generic;
using MessagePack;
using MessagePack.Formatters;

namespace Aetheria.Aetherlight
{
    internal static class AetherlightCodec
    {
        internal static readonly MessagePackSerializerOptions Options =
            MessagePackSerializerOptions.Standard.WithResolver(AetherlightResolver.Instance);

        internal static byte[] Encode<T>(T value)
        {
            return MessagePackSerializer.Serialize(value, Options);
        }

        internal static T Decode<T>(byte[] bytes)
        {
            if (bytes == null) throw new ArgumentNullException(nameof(bytes));
            return MessagePackSerializer.Deserialize<T>(bytes, Options);
        }

        internal static T Decode<T>(ReadOnlyMemory<byte> bytes)
        {
            return MessagePackSerializer.Deserialize<T>(bytes, Options);
        }
    }

    public sealed partial class AetherlightResolver : IFormatterResolver
    {
        public static readonly AetherlightResolver Instance = new AetherlightResolver();

        private AetherlightResolver()
        {
        }

        public IMessagePackFormatter<T> GetFormatter<T>()
        {
            return FormatterCache<T>.Formatter;
        }

        private static class FormatterCache<T>
        {
            public static readonly IMessagePackFormatter<T> Formatter;

            static FormatterCache()
            {
                Formatter = (IMessagePackFormatter<T>)AetherlightResolverMap.GetFormatter(typeof(T));
            }
        }

        internal static partial class AetherlightResolverMap
        {
            private static readonly Dictionary<Type, object> Formatters = BuildFormatters();

            internal static object GetFormatter(Type type)
            {
                return Formatters.TryGetValue(type, out object formatter) ? formatter : null;
            }

            private static Dictionary<Type, object> BuildFormatters()
            {
                var map = new Dictionary<Type, object>();
                RegisterWireFormatters(map);
                RegisterRequestFormatters(map);
                RegisterResponseFormatters(map);
                return map;
            }

            private static void RegisterWireFormatters(Dictionary<Type, object> map)
            {
                map[typeof(bool)] = BooleanFormatter.Instance;
                map[typeof(bool?)] = new StaticNullableFormatter<bool>(BooleanFormatter.Instance);
                map[typeof(int)] = Int32Formatter.Instance;
                map[typeof(int?)] = new StaticNullableFormatter<int>(Int32Formatter.Instance);
                map[typeof(uint)] = UInt32Formatter.Instance;
                map[typeof(uint?)] = new StaticNullableFormatter<uint>(UInt32Formatter.Instance);
                map[typeof(long)] = Int64Formatter.Instance;
                map[typeof(long?)] = new StaticNullableFormatter<long>(Int64Formatter.Instance);
                map[typeof(ulong)] = UInt64Formatter.Instance;
                map[typeof(ulong?)] = new StaticNullableFormatter<ulong>(UInt64Formatter.Instance);
                map[typeof(string)] = NullableStringFormatter.Instance;
                map[typeof(string[])] = new ArrayFormatter<string>();
                map[typeof(List<string>)] = new ListFormatter<string>();
                map[typeof(byte[])] = ByteArrayFormatter.Instance;

                var guidFormatter = new Rfc4122GuidFormatter();
                map[typeof(Guid)] = guidFormatter;
                map[typeof(Guid?)] = new StaticNullableFormatter<Guid>(guidFormatter);

                RegisterStruct(map, new OpaqueGuidIdFormatter<WorldId>(g => new WorldId(g), id => id.Value));
                RegisterStruct(map, new OpaqueGuidIdFormatter<CommandId>(g => new CommandId(g), id => id.Value));
                RegisterStruct(map, new OpaqueGuidIdFormatter<SubjectId>(g => new SubjectId(g), id => id.Value));
                RegisterStruct(map, new OpaqueGuidIdFormatter<EntityId>(g => new EntityId(g), id => id.Value));
                RegisterStruct(map, new OpaqueGuidIdFormatter<EdgeId>(g => new EdgeId(g), id => id.Value));
                RegisterStruct(map, new OpaqueGuidIdFormatter<AffordanceId>(g => new AffordanceId(g), id => id.Value));
                RegisterStruct(map, new OpaqueGuidIdFormatter<EventId>(g => new EventId(g), id => id.Value));

                RegisterStruct(map, new StringNewtypeFormatter<PrincipalId>(s => new PrincipalId(s), v => v.Value));
                RegisterStruct(map, new StringNewtypeFormatter<Statement>(s => new Statement(s), v => v.Value));
                RegisterStruct(map, new StringNewtypeFormatter<AffordanceKindName>(s => new AffordanceKindName(s), v => v.Value));
                RegisterStruct(map, new StringNewtypeFormatter<Role>(s => new Role(s), v => v.Value));
                RegisterStruct(map, new StringNewtypeFormatter<OfficeName>(s => new OfficeName(s), v => v.Value));
                RegisterStruct(map, new StringNewtypeFormatter<AuthorityKindName>(s => new AuthorityKindName(s), v => v.Value));
                RegisterStruct(map, new StringNewtypeFormatter<GrievanceKindName>(s => new GrievanceKindName(s), v => v.Value));
                RegisterStruct(map, new StringNewtypeFormatter<DraftHandle>(s => new DraftHandle(s), v => v.Value));

                RegisterStruct(map, new ImportKeyFormatter());
                RegisterStruct(map, new FictionalMinutesFormatter());
                RegisterStruct(map, new TickMinutesFormatter());
                RegisterStruct(map, new CostFormatter());
                RegisterStruct(map, new QuantityFormatter());
                RegisterStruct(map, new PressureMagnitudeFormatter());
                RegisterStruct(map, new CommitmentKeyFormatter());

                RegisterStruct(map, new SnakeEnumFormatter<Confidence>(new[]
                {
                    (Confidence.Doubted, "doubted"),
                    (Confidence.Believed, "believed"),
                    (Confidence.Certain, "certain"),
                }));
                RegisterStruct(map, new SnakeEnumFormatter<SubjectKind>(new[]
                {
                    (SubjectKind.Person, "person"),
                    (SubjectKind.Institution, "institution"),
                    (SubjectKind.Population, "population"),
                }));
                RegisterStruct(map, new SnakeEnumFormatter<EntityKind>(new[]
                {
                    (EntityKind.Place, "place"),
                    (EntityKind.Resource, "resource"),
                    (EntityKind.Fact, "fact"),
                    (EntityKind.Channel, "channel"),
                }));
                RegisterStruct(map, new SnakeEnumFormatter<EdgeKind>(new[]
                {
                    (EdgeKind.Route, "route"),
                }));
                RegisterStruct(map, new SnakeEnumFormatter<CommitmentKind>(new[]
                {
                    (CommitmentKind.Routine, "routine"),
                    (CommitmentKind.Obligation, "obligation"),
                    (CommitmentKind.Goal, "goal"),
                }));
                RegisterStruct(map, new SnakeEnumFormatter<CustodySlot>(new[]
                {
                    (CustodySlot.Carrier, "carrier"),
                    (CustodySlot.Pod, "pod"),
                    (CustodySlot.Airlock, "airlock"),
                    (CustodySlot.Aboard, "aboard"),
                }));
                RegisterStruct(map, new SnakeEnumFormatter<ReputationAspect>(new[]
                {
                    (ReputationAspect.Capability, "capability"),
                    (ReputationAspect.Discretion, "discretion"),
                }));
                RegisterStruct(map, new SnakeEnumFormatter<VerseRenderPath>(new[]
                {
                    (VerseRenderPath.ShipAction, "ship_action"),
                    (VerseRenderPath.Conversation, "conversation"),
                }));
                RegisterStruct(map, new SnakeEnumFormatter<VerseReferentKind>(new[]
                {
                    (VerseReferentKind.Person, "person"),
                    (VerseReferentKind.Faction, "faction"),
                    (VerseReferentKind.Population, "population"),
                    (VerseReferentKind.Place, "place"),
                    (VerseReferentKind.Cargo, "cargo"),
                }));
            }

            internal static void RegisterStruct<T>(Dictionary<Type, object> map, IMessagePackFormatter<T> formatter)
                where T : struct
            {
                map[typeof(T)] = formatter;
                map[typeof(T?)] = new StaticNullableFormatter<T>(formatter);
                map[typeof(T[])] = new ArrayFormatter<T>();
                map[typeof(List<T>)] = new ListFormatter<T>();
            }

            internal static void RegisterClass<T>(Dictionary<Type, object> map, IMessagePackFormatter<T> formatter)
                where T : class
            {
                map[typeof(T)] = formatter;
                map[typeof(T[])] = new ArrayFormatter<T>();
                map[typeof(List<T>)] = new ListFormatter<T>();
            }

            static partial void RegisterRequestFormatters(Dictionary<Type, object> map);
            static partial void RegisterResponseFormatters(Dictionary<Type, object> map);
        }
    }

    internal static class Rfc4122Guid
    {
        internal static void Write(ref MessagePackWriter writer, Guid value)
        {
            byte[] bytes = value.ToByteArray();
            SwapMixedEndian(bytes);
            writer.Write(bytes);
        }

        internal static Guid Read(ref MessagePackReader reader)
        {
            switch (reader.NextMessagePackType)
            {
                case MessagePackType.Binary:
                {
                    ReadOnlySequence<byte>? seq = reader.ReadBytes();
                    if (!seq.HasValue || seq.Value.Length != 16)
                    {
                        long len = seq.HasValue ? seq.Value.Length : -1;
                        throw new MessagePackSerializationException(
                            $"Expected 16-byte RFC 4122 UUID bin, got length {len}.");
                    }

                    byte[] bytes = new byte[16];
                    seq.Value.CopyTo(bytes);
                    SwapMixedEndian(bytes);
                    return new Guid(bytes);
                }
                case MessagePackType.String:
                {
                    string text = reader.ReadString();
                    if (!Guid.TryParseExact(text, "D", out Guid guid))
                    {
                        throw new MessagePackSerializationException(
                            $"Invalid hyphenated UUID string '{text}'.");
                    }

                    return guid;
                }
                default:
                    throw new MessagePackSerializationException(
                        $"Expected bin(16) or hyphenated UUID string, got {reader.NextMessagePackType}.");
            }
        }

        private static void SwapMixedEndian(byte[] bytes)
        {
            byte b0 = bytes[0];
            byte b1 = bytes[1];
            bytes[0] = bytes[3];
            bytes[1] = bytes[2];
            bytes[2] = b1;
            bytes[3] = b0;

            byte b4 = bytes[4];
            bytes[4] = bytes[5];
            bytes[5] = b4;

            byte b6 = bytes[6];
            bytes[6] = bytes[7];
            bytes[7] = b6;
        }
    }

    internal ref struct MsgPackMapReader
    {
        private int _remaining;
        private readonly HashSet<string> _seen;

        public MsgPackMapReader(ref MessagePackReader reader)
        {
            if (reader.NextMessagePackType != MessagePackType.Map)
            {
                throw new MessagePackSerializationException(
                    $"Expected MessagePack map, got {reader.NextMessagePackType}.");
            }

            _remaining = reader.ReadMapHeader();
            _seen = new HashSet<string>(_remaining, StringComparer.Ordinal);
        }

        public bool TryReadKey(ref MessagePackReader reader, out string key)
        {
            if (_remaining <= 0)
            {
                key = null;
                return false;
            }

            _remaining--;
            if (reader.NextMessagePackType != MessagePackType.String)
            {
                throw new MessagePackSerializationException(
                    $"Expected UTF-8 string map key, got {reader.NextMessagePackType}.");
            }

            key = reader.ReadString();
            if (key == null)
            {
                throw new MessagePackSerializationException("MessagePack map key cannot be null.");
            }

            if (!_seen.Add(key))
            {
                throw new MessagePackSerializationException($"Duplicate MessagePack map key '{key}'.");
            }

            return true;
        }
    }

    internal static class MsgPackMap
    {
        internal static void Require(bool present, string fieldName)
        {
            if (!present)
            {
                throw new MessagePackSerializationException($"Missing required MessagePack field '{fieldName}'.");
            }
        }

        internal static string ReadStringRequired(ref MessagePackReader reader, string fieldName)
        {
            if (reader.NextMessagePackType != MessagePackType.String)
            {
                throw new MessagePackSerializationException(
                    $"Field '{fieldName}' expected string, got {reader.NextMessagePackType}.");
            }

            return reader.ReadString();
        }

        internal static void WriteArray<T>(
            ref MessagePackWriter writer,
            IReadOnlyList<T> items,
            IMessagePackFormatter<T> formatter,
            MessagePackSerializerOptions options)
        {
            if (items == null)
            {
                writer.WriteArrayHeader(0);
                return;
            }

            writer.WriteArrayHeader(items.Count);
            for (int i = 0; i < items.Count; i++)
            {
                formatter.Serialize(ref writer, items[i], options);
            }
        }

        internal static T[] ReadArray<T>(
            ref MessagePackReader reader,
            IMessagePackFormatter<T> formatter,
            MessagePackSerializerOptions options)
        {
            if (reader.NextMessagePackType != MessagePackType.Array)
            {
                throw new MessagePackSerializationException(
                    $"Expected MessagePack array, got {reader.NextMessagePackType}.");
            }

            int count = reader.ReadArrayHeader();
            if (count == 0)
            {
                return Array.Empty<T>();
            }

            var result = new T[count];
            for (int i = 0; i < count; i++)
            {
                result[i] = formatter.Deserialize(ref reader, options);
            }

            return result;
        }

        internal static void WriteStringArray(ref MessagePackWriter writer, IReadOnlyList<string> items)
        {
            if (items == null)
            {
                writer.WriteArrayHeader(0);
                return;
            }

            writer.WriteArrayHeader(items.Count);
            for (int i = 0; i < items.Count; i++)
            {
                writer.Write(items[i]);
            }
        }

        internal static string[] ReadStringArray(ref MessagePackReader reader)
        {
            if (reader.NextMessagePackType != MessagePackType.Array)
            {
                throw new MessagePackSerializationException(
                    $"Expected MessagePack array of strings, got {reader.NextMessagePackType}.");
            }

            int count = reader.ReadArrayHeader();
            if (count == 0)
            {
                return Array.Empty<string>();
            }

            var result = new string[count];
            for (int i = 0; i < count; i++)
            {
                result[i] = ReadStringRequired(ref reader, "item");
            }

            return result;
        }

        internal static void WriteUInt32Array(ref MessagePackWriter writer, IReadOnlyList<uint> items)
        {
            if (items == null)
            {
                writer.WriteArrayHeader(0);
                return;
            }

            writer.WriteArrayHeader(items.Count);
            for (int i = 0; i < items.Count; i++)
            {
                writer.Write(items[i]);
            }
        }

        internal static uint[] ReadUInt32Array(ref MessagePackReader reader)
        {
            if (reader.NextMessagePackType != MessagePackType.Array)
            {
                throw new MessagePackSerializationException(
                    $"Expected MessagePack array of uint32, got {reader.NextMessagePackType}.");
            }

            int count = reader.ReadArrayHeader();
            if (count == 0)
            {
                return Array.Empty<uint>();
            }

            var result = new uint[count];
            for (int i = 0; i < count; i++)
            {
                result[i] = reader.ReadUInt32();
            }

            return result;
        }

        internal static void WriteNullableStruct<T>(
            ref MessagePackWriter writer,
            T? value,
            IMessagePackFormatter<T> formatter,
            MessagePackSerializerOptions options)
            where T : struct
        {
            if (!value.HasValue)
            {
                writer.WriteNil();
                return;
            }

            formatter.Serialize(ref writer, value.Value, options);
        }

        internal static T? ReadNullableStruct<T>(
            ref MessagePackReader reader,
            IMessagePackFormatter<T> formatter,
            MessagePackSerializerOptions options)
            where T : struct
        {
            if (reader.TryReadNil())
            {
                return null;
            }

            return formatter.Deserialize(ref reader, options);
        }

        internal static void WriteNullableClass<T>(
            ref MessagePackWriter writer,
            T value,
            IMessagePackFormatter<T> formatter,
            MessagePackSerializerOptions options)
            where T : class
        {
            if (value == null)
            {
                writer.WriteNil();
                return;
            }

            formatter.Serialize(ref writer, value, options);
        }

        internal static T ReadNullableClass<T>(
            ref MessagePackReader reader,
            IMessagePackFormatter<T> formatter,
            MessagePackSerializerOptions options)
            where T : class
        {
            if (reader.TryReadNil())
            {
                return null;
            }

            return formatter.Deserialize(ref reader, options);
        }
    }

    internal static class MsgPackTagged
    {
        internal static void WriteUnit(ref MessagePackWriter writer, string tag)
        {
            writer.WriteMapHeader(1);
            writer.Write("type");
            writer.Write(tag);
        }

        internal static void WriteHeader(ref MessagePackWriter writer, string tag)
        {
            writer.WriteMapHeader(2);
            writer.Write("type");
            writer.Write(tag);
            writer.Write("data");
        }

        internal static void ReadEnvelope(
            ref MessagePackReader reader,
            out string tag,
            out ReadOnlySequence<byte> dataBytes,
            out bool hasData)
        {
            tag = null;
            dataBytes = default;
            hasData = false;

            var map = new MsgPackMapReader(ref reader);
            while (map.TryReadKey(ref reader, out string key))
            {
                switch (key)
                {
                    case "type":
                        tag = MsgPackMap.ReadStringRequired(ref reader, "type");
                        break;
                    case "data":
                        dataBytes = reader.ReadRaw();
                        hasData = true;
                        break;
                    default:
                        throw new MessagePackSerializationException(
                            $"Unexpected key '{key}' in tagged union envelope.");
                }
            }

            if (tag == null)
            {
                throw new MessagePackSerializationException("Missing 'type' key in tagged union envelope.");
            }
        }

        internal static void EnsureUnit(string tag, bool hasData, ReadOnlySequence<byte> dataBytes)
        {
            if (!hasData)
            {
                return;
            }

            var dataReader = new MessagePackReader(dataBytes);
            if (!dataReader.TryReadNil())
            {
                throw new MessagePackSerializationException(
                    $"Unit variant '{tag}' must not carry non-nil 'data'.");
            }
        }

        internal static MessagePackReader EnsureData(string tag, bool hasData, ReadOnlySequence<byte> dataBytes)
        {
            if (!hasData)
            {
                throw new MessagePackSerializationException($"Variant '{tag}' requires 'data'.");
            }

            return new MessagePackReader(dataBytes);
        }

        internal static MessagePackSerializationException UnknownVariant(string unionName, string tag)
        {
            return new MessagePackSerializationException($"Unknown {unionName} variant '{tag}'.");
        }
    }

    internal sealed class Rfc4122GuidFormatter : IMessagePackFormatter<Guid>
    {
        public void Serialize(ref MessagePackWriter writer, Guid value, MessagePackSerializerOptions options)
        {
            Rfc4122Guid.Write(ref writer, value);
        }

        public Guid Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            return Rfc4122Guid.Read(ref reader);
        }
    }

    internal sealed class OpaqueGuidIdFormatter<T> : IMessagePackFormatter<T> where T : struct
    {
        private readonly Func<Guid, T> _wrap;
        private readonly Func<T, Guid> _unwrap;

        public OpaqueGuidIdFormatter(Func<Guid, T> wrap, Func<T, Guid> unwrap)
        {
            _wrap = wrap;
            _unwrap = unwrap;
        }

        public void Serialize(ref MessagePackWriter writer, T value, MessagePackSerializerOptions options)
        {
            Rfc4122Guid.Write(ref writer, _unwrap(value));
        }

        public T Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            return _wrap(Rfc4122Guid.Read(ref reader));
        }
    }

    internal sealed class StringNewtypeFormatter<T> : IMessagePackFormatter<T> where T : struct
    {
        private readonly Func<string, T> _wrap;
        private readonly Func<T, string> _unwrap;

        public StringNewtypeFormatter(Func<string, T> wrap, Func<T, string> unwrap)
        {
            _wrap = wrap;
            _unwrap = unwrap;
        }

        public void Serialize(ref MessagePackWriter writer, T value, MessagePackSerializerOptions options)
        {
            writer.Write(_unwrap(value));
        }

        public T Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            return _wrap(MsgPackMap.ReadStringRequired(ref reader, typeof(T).Name));
        }
    }

    internal sealed class SnakeEnumFormatter<T> : IMessagePackFormatter<T> where T : struct, Enum
    {
        private readonly Dictionary<T, string> _toWire;
        private readonly Dictionary<string, T> _fromWire;

        public SnakeEnumFormatter(IReadOnlyList<(T Value, string Wire)> entries)
        {
            _toWire = new Dictionary<T, string>(entries.Count);
            _fromWire = new Dictionary<string, T>(entries.Count, StringComparer.Ordinal);
            for (int i = 0; i < entries.Count; i++)
            {
                _toWire[entries[i].Value] = entries[i].Wire;
                _fromWire[entries[i].Wire] = entries[i].Value;
            }
        }

        public void Serialize(ref MessagePackWriter writer, T value, MessagePackSerializerOptions options)
        {
            if (!_toWire.TryGetValue(value, out string wire))
            {
                throw new MessagePackSerializationException($"Unsupported {typeof(T).Name} value '{value}'.");
            }

            writer.Write(wire);
        }

        public T Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            string wire = MsgPackMap.ReadStringRequired(ref reader, typeof(T).Name);
            if (!_fromWire.TryGetValue(wire, out T value))
            {
                throw new MessagePackSerializationException($"Unknown {typeof(T).Name} wire value '{wire}'.");
            }

            return value;
        }
    }

    internal sealed class ImportKeyFormatter : IMessagePackFormatter<ImportKey>
    {
        private const string RecordFieldName = "rec" + "ord";

        public void Serialize(ref MessagePackWriter writer, ImportKey value, MessagePackSerializerOptions options)
        {
            writer.WriteMapHeader(2);
            writer.Write("schema");
            writer.Write(value.Schema);
            writer.Write(RecordFieldName);
            writer.Write(value.RecordKey);
        }

        public ImportKey Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            string schema = null;
            string recordKey = null;

            var map = new MsgPackMapReader(ref reader);
            while (map.TryReadKey(ref reader, out string key))
            {
                switch (key)
                {
                    case "schema":
                        schema = MsgPackMap.ReadStringRequired(ref reader, "schema");
                        break;
                    case RecordFieldName:
                        recordKey = MsgPackMap.ReadStringRequired(ref reader, RecordFieldName);
                        break;
                    default:
                        reader.Skip();
                        break;
                }
            }

            MsgPackMap.Require(schema != null, "schema");
            MsgPackMap.Require(recordKey != null, RecordFieldName);
            return new ImportKey(schema, recordKey);
        }
    }

    internal sealed class FictionalMinutesFormatter : IMessagePackFormatter<FictionalMinutes>
    {
        public void Serialize(ref MessagePackWriter writer, FictionalMinutes value, MessagePackSerializerOptions options)
        {
            writer.Write(value.Value);
        }

        public FictionalMinutes Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            return new FictionalMinutes(reader.ReadUInt64());
        }
    }

    internal sealed class TickMinutesFormatter : IMessagePackFormatter<TickMinutes>
    {
        public void Serialize(ref MessagePackWriter writer, TickMinutes value, MessagePackSerializerOptions options)
        {
            writer.Write(value.Value);
        }

        public TickMinutes Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            return new TickMinutes(reader.ReadUInt32());
        }
    }

    internal sealed class CostFormatter : IMessagePackFormatter<Cost>
    {
        public void Serialize(ref MessagePackWriter writer, Cost value, MessagePackSerializerOptions options)
        {
            writer.Write(value.Value);
        }

        public Cost Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            return new Cost(reader.ReadUInt32());
        }
    }

    internal sealed class QuantityFormatter : IMessagePackFormatter<Quantity>
    {
        public void Serialize(ref MessagePackWriter writer, Quantity value, MessagePackSerializerOptions options)
        {
            writer.Write(value.Value);
        }

        public Quantity Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            return new Quantity(reader.ReadUInt64());
        }
    }

    internal sealed class PressureMagnitudeFormatter : IMessagePackFormatter<PressureMagnitude>
    {
        public void Serialize(ref MessagePackWriter writer, PressureMagnitude value, MessagePackSerializerOptions options)
        {
            writer.Write(value.Value);
        }

        public PressureMagnitude Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            return new PressureMagnitude(reader.ReadUInt32());
        }
    }

    internal sealed class CommitmentKeyFormatter : IMessagePackFormatter<CommitmentKey>
    {
        public void Serialize(ref MessagePackWriter writer, CommitmentKey value, MessagePackSerializerOptions options)
        {
            writer.WriteMapHeader(2);
            writer.Write("command");
            Rfc4122Guid.Write(ref writer, value.Command.Value);
            writer.Write("index");
            writer.Write(value.Index);
        }

        public CommitmentKey Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            CommandId command = default;
            bool hasCommand = false;
            uint index = 0;
            bool hasIndex = false;

            var map = new MsgPackMapReader(ref reader);
            while (map.TryReadKey(ref reader, out string key))
            {
                switch (key)
                {
                    case "command":
                        command = new CommandId(Rfc4122Guid.Read(ref reader));
                        hasCommand = true;
                        break;
                    case "index":
                        index = reader.ReadUInt32();
                        hasIndex = true;
                        break;
                    default:
                        reader.Skip();
                        break;
                }
            }

            MsgPackMap.Require(hasCommand, "command");
            MsgPackMap.Require(hasIndex, "index");
            return new CommitmentKey(command, index);
        }
    }
}
