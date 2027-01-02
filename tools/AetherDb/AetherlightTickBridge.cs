using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Al = Aetheria.Aetherlight;
using Als = Aetheria.Aetherlight.Sifter;
using Alw = Aetheria.Aetherlight.Weaver;
using Nj = GameCult.Njordr;

public sealed class AetherlightDecodedOrder
{
    public byte Version { get; }
    public Nj.OrderId OrderId { get; }
    public Nj.CommitmentKey Commitment { get; }
    public Nj.StrategicOrderPayload Payload { get; }

    public AetherlightDecodedOrder(
        byte version,
        Nj.OrderId orderId,
        Nj.CommitmentKey commitment,
        Nj.StrategicOrderPayload payload)
    {
        Version = version;
        OrderId = orderId;
        Commitment = commitment;
        Payload = payload ?? throw new ArgumentNullException(nameof(payload));
    }
}

public sealed class AdmittedOrderProof
{
    public Nj.OrderId OrderId { get; }
    public Nj.CommitmentKey Commitment { get; }
    public Nj.OrderKind Kind { get; }
    public long Tick { get; }
    public ulong Revision { get; }
    public Al.EventId EventId { get; }
    public Al.SubjectId ActorSubject { get; }
    public Al.EntityId PlaceEntity { get; }
    public byte[] PayloadBytes { get; }
    public string OrderPayloadDigest { get; }

    public AdmittedOrderProof(
        Nj.OrderId orderId,
        Nj.CommitmentKey commitment,
        Nj.OrderKind kind,
        long tick,
        ulong revision,
        Al.EventId eventId,
        Al.SubjectId actorSubject,
        Al.EntityId placeEntity,
        byte[] payloadBytes,
        string orderPayloadDigest)
    {
        OrderId = orderId;
        Commitment = commitment;
        Kind = kind;
        Tick = tick;
        Revision = revision;
        EventId = eventId;
        ActorSubject = actorSubject;
        PlaceEntity = placeEntity;
        PayloadBytes = payloadBytes ?? throw new ArgumentNullException(nameof(payloadBytes));
        OrderPayloadDigest = orderPayloadDigest ?? throw new ArgumentNullException(nameof(orderPayloadDigest));
    }
}

public static class AetherlightOrderCodec
{
    public const byte EnvelopeVersion = 0x01;
    public const int MaxOrderPayloadBytes = 4096;

    private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static bool IsWiredOrderKind(Nj.OrderKind kind)
    {
        switch (kind)
        {
            case Nj.OrderKind.FacilitySetting:
            case Nj.OrderKind.BuildOrRemoveGear:
            case Nj.OrderKind.PriceBand:
            case Nj.OrderKind.PostObligation:
            case Nj.OrderKind.Haul:
            case Nj.OrderKind.Trade:
            case Nj.OrderKind.TransferOwnership:
            case Nj.OrderKind.ContractSettlement:
                return true;
            default:
                return false;
        }
    }

    public static byte[] Encode(Nj.StrategicOrderDraft draft)
    {
        if (draft == null) throw new ArgumentNullException(nameof(draft));
        return Encode(draft.Id, draft.Commitment, draft.Payload);
    }

    public static byte[] Encode(Nj.OrderId orderId, Nj.CommitmentKey commitment, Nj.StrategicOrderPayload payload)
    {
        if (orderId.IsEmpty) throw new ArgumentException("OrderId cannot be empty.", nameof(orderId));
        if (commitment.IsEmpty) throw new ArgumentException("Commitment cannot be empty.", nameof(commitment));
        if (commitment.Promisor != orderId.Office.Institution)
        {
            throw new ArgumentException("Commitment.Promisor must equal OrderId.Office.Institution.", nameof(commitment));
        }

        if (payload == null) throw new ArgumentNullException(nameof(payload));
        if (!IsWiredOrderKind(payload.Kind))
        {
            throw new ArgumentException($"OrderKind '{payload.Kind}' is not wired for Aetherlight admission.", nameof(payload));
        }

        if (payload is Nj.PostObligationOrder postCheck &&
            postCheck.Counterparty.HasValue &&
            postCheck.Counterparty.Value == commitment.Promisor)
        {
            throw new ArgumentException("PostObligation Counterparty cannot equal Commitment.Promisor.", nameof(payload));
        }

        var buffer = new List<byte>(256);
        buffer.Add(EnvelopeVersion);
        WriteOrderId(buffer, orderId);
        WriteCommitmentKey(buffer, commitment);
        buffer.Add(EncodeOrderKindTag(payload.Kind));

        switch (payload)
        {
            case Nj.FacilitySettingOrder facility:
                WriteFacilitySlot(buffer, facility.TargetSlot);
                WriteImportKey(buffer, facility.RecipeKey);
                buffer.Add(checked((byte)(int)facility.Mode));
                WriteBool(buffer, facility.CertifyOutput);
                break;

            case Nj.BuildOrRemoveGearOrder gear:
                WriteFacilitySlot(buffer, gear.TargetSlot);
                buffer.Add(checked((byte)(int)gear.Operation));
                WriteImportKey(buffer, gear.GearDesign);
                break;

            case Nj.PriceBandOrder band:
                WritePlaceKey(buffer, band.Place);
                WriteCommodityKey(buffer, band.Commodity);
                WriteInt64(buffer, band.MinPrice);
                WriteInt64(buffer, band.MaxPrice);
                WriteInt64(buffer, band.TargetStock);
                break;

            case Nj.PostObligationOrder post:
                WritePlaceKey(buffer, post.IssuingPlace);
                buffer.Add(checked((byte)(int)post.CommitmentKind));
                WriteNullableActorKey(buffer, post.Counterparty);
                WriteInt64(buffer, post.DueAt.Value);
                WriteNullableInt32(buffer, post.Period.HasValue ? post.Period.Value.Value : (int?)null);
                buffer.Add(checked((byte)(int)post.Dormancy));
                WriteNullableActorKey(buffer, post.DormancyRecipient);
                WriteNullableCommodityKey(buffer, post.Commodity);
                WriteInt64(buffer, post.Quantity);
                WriteInt64(buffer, post.EscrowReward);
                WriteNullableCellKey(buffer, post.EscrowCell);
                break;

            case Nj.HaulOrder haul:
                WritePlaceKey(buffer, haul.Origin);
                WritePlaceKey(buffer, haul.Destination);
                WriteNullableCommodityKey(buffer, haul.Commodity);
                WriteInt64(buffer, haul.Quantity);
                WriteNullableBatchKey(buffer, haul.SpecificBatch);
                var sortedRecords = new Nj.RecordId[haul.CarriedRecords.Count];
                for (int i = 0; i < haul.CarriedRecords.Count; i++)
                {
                    sortedRecords[i] = haul.CarriedRecords[i];
                }
                Array.Sort(sortedRecords);
                WriteInt32(buffer, sortedRecords.Length);
                for (int i = 0; i < sortedRecords.Length; i++)
                {
                    WriteRecordId(buffer, sortedRecords[i]);
                }
                break;

            case Nj.TradeOrder trade:
                WritePlaceKey(buffer, trade.Place);
                buffer.Add(checked((byte)(int)trade.Side));
                WriteCommodityKey(buffer, trade.Commodity);
                WriteInt64(buffer, trade.Quantity);
                WriteInt64(buffer, trade.LimitPrice);
                WriteNullableBatchKey(buffer, trade.SpecificBatch);
                break;

            case Nj.TransferOwnershipOrder transfer:
                WritePlaceKey(buffer, transfer.Place);
                WriteActorKey(buffer, transfer.NewOwner);
                WriteNullableOfficeKey(buffer, transfer.ReceivingOffice);
                break;

            case Nj.ContractSettlementOrder settle:
                WritePlaceKey(buffer, settle.Place);
                buffer.Add(checked((byte)(int)settle.FinalStatus));
                WriteNullableActorKey(buffer, settle.SettledBy);
                WriteInt64(buffer, settle.PaidAmount);
                WriteString(buffer, settle.ReasonCode);
                break;

            default:
                throw new ArgumentException($"Unsupported payload type '{payload.GetType().Name}'.", nameof(payload));
        }

        if (buffer.Count == 0 || buffer.Count > MaxOrderPayloadBytes)
        {
            throw new ArgumentException(
                $"Encoded order payload length ({buffer.Count} B) must be within 1..={MaxOrderPayloadBytes} bytes.",
                nameof(payload));
        }

        return buffer.ToArray();
    }

    public static AetherlightDecodedOrder Decode(byte[] bytes)
    {
        if (bytes == null) throw new ArgumentNullException(nameof(bytes));
        return Decode(bytes.AsSpan());
    }

    public static AetherlightDecodedOrder Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length == 0 || bytes.Length > MaxOrderPayloadBytes)
        {
            throw new ArgumentException(
                $"Order payload length ({bytes.Length} B) must be within 1..={MaxOrderPayloadBytes} bytes.",
                nameof(bytes));
        }

        int offset = 0;
        byte version = ReadByte(bytes, ref offset);
        if (version != EnvelopeVersion)
        {
            throw new ArgumentException($"Unsupported order envelope version 0x{version:X2}.", nameof(bytes));
        }

        Nj.OrderId orderId = ReadOrderId(bytes, ref offset);
        Nj.CommitmentKey commitment = ReadCommitmentKey(bytes, ref offset);
        if (commitment.Promisor != orderId.Office.Institution)
        {
            throw new ArgumentException("Decoded Commitment.Promisor does not match OrderId.Office.Institution.", nameof(bytes));
        }

        byte kindTag = ReadByte(bytes, ref offset);
        Nj.OrderKind kind = DecodeOrderKindTag(kindTag);

        Nj.StrategicOrderPayload payload;
        switch (kind)
        {
            case Nj.OrderKind.FacilitySetting:
            {
                Nj.FacilitySlot slot = ReadFacilitySlot(bytes, ref offset);
                Nj.ImportKey recipe = ReadImportKey(bytes, ref offset);
                var mode = (Nj.QualityMode)ReadByte(bytes, ref offset);
                bool certify = ReadBool(bytes, ref offset);
                payload = new Nj.FacilitySettingOrder(slot, recipe, mode, certify);
                break;
            }
            case Nj.OrderKind.BuildOrRemoveGear:
            {
                Nj.FacilitySlot slot = ReadFacilitySlot(bytes, ref offset);
                var op = (Nj.GearOperation)ReadByte(bytes, ref offset);
                Nj.ImportKey gear = ReadImportKey(bytes, ref offset);
                payload = new Nj.BuildOrRemoveGearOrder(slot, op, gear);
                break;
            }
            case Nj.OrderKind.PriceBand:
            {
                Nj.PlaceKey place = ReadPlaceKey(bytes, ref offset);
                Nj.CommodityKey commodity = ReadCommodityKey(bytes, ref offset);
                long minPrice = ReadInt64(bytes, ref offset);
                long maxPrice = ReadInt64(bytes, ref offset);
                long targetStock = ReadInt64(bytes, ref offset);
                payload = new Nj.PriceBandOrder(place, commodity, minPrice, maxPrice, targetStock);
                break;
            }
            case Nj.OrderKind.PostObligation:
            {
                Nj.PlaceKey issuingPlace = ReadPlaceKey(bytes, ref offset);
                var ckKind = (Nj.CommitmentKind)ReadByte(bytes, ref offset);
                Nj.ActorKey? counterparty = ReadNullableActorKey(bytes, ref offset);
                var dueAt = new Nj.FictionalMinutes(ReadInt64(bytes, ref offset));
                int? periodRaw = ReadNullableInt32(bytes, ref offset);
                Nj.TickMinutes? period = periodRaw.HasValue ? new Nj.TickMinutes(periodRaw.Value) : (Nj.TickMinutes?)null;
                var dormancy = (Nj.DormancyPolicy)ReadByte(bytes, ref offset);
                Nj.ActorKey? dormancyRecipient = ReadNullableActorKey(bytes, ref offset);
                Nj.CommodityKey? commodity = ReadNullableCommodityKey(bytes, ref offset);
                long quantity = ReadInt64(bytes, ref offset);
                long escrowReward = ReadInt64(bytes, ref offset);
                Nj.CellKey? escrowCell = ReadNullableCellKey(bytes, ref offset);
                if (counterparty.HasValue && counterparty.Value == commitment.Promisor)
                {
                    throw new ArgumentException("PostObligation Counterparty cannot equal Commitment.Promisor.", nameof(bytes));
                }

                payload = new Nj.PostObligationOrder(
                    issuingPlace,
                    ckKind,
                    counterparty,
                    dueAt,
                    period,
                    dormancy,
                    dormancyRecipient,
                    commodity,
                    quantity,
                    escrowReward,
                    escrowCell);
                break;
            }
            case Nj.OrderKind.Haul:
            {
                Nj.PlaceKey origin = ReadPlaceKey(bytes, ref offset);
                Nj.PlaceKey destination = ReadPlaceKey(bytes, ref offset);
                Nj.CommodityKey? commodity = ReadNullableCommodityKey(bytes, ref offset);
                long quantity = ReadInt64(bytes, ref offset);
                Nj.BatchKey? specificBatch = ReadNullableBatchKey(bytes, ref offset);
                int recordCount = ReadInt32(bytes, ref offset);
                if (recordCount < 0 || recordCount > bytes.Length - offset)
                {
                    throw new ArgumentException($"Invalid CarriedRecords count {recordCount}.", nameof(bytes));
                }

                var records = new List<Nj.RecordId>(recordCount);
                for (int i = 0; i < recordCount; i++)
                {
                    records.Add(ReadRecordId(bytes, ref offset));
                }

                payload = new Nj.HaulOrder(origin, destination, commodity, quantity, specificBatch, records);
                break;
            }
            case Nj.OrderKind.Trade:
            {
                Nj.PlaceKey place = ReadPlaceKey(bytes, ref offset);
                var side = (Nj.TradeSide)ReadByte(bytes, ref offset);
                Nj.CommodityKey commodity = ReadCommodityKey(bytes, ref offset);
                long quantity = ReadInt64(bytes, ref offset);
                long limitPrice = ReadInt64(bytes, ref offset);
                Nj.BatchKey? specificBatch = ReadNullableBatchKey(bytes, ref offset);
                payload = new Nj.TradeOrder(place, side, commodity, quantity, limitPrice, specificBatch);
                break;
            }
            case Nj.OrderKind.TransferOwnership:
            {
                Nj.PlaceKey place = ReadPlaceKey(bytes, ref offset);
                Nj.ActorKey newOwner = ReadActorKey(bytes, ref offset);
                Nj.OfficeKey? receivingOffice = ReadNullableOfficeKey(bytes, ref offset);
                payload = new Nj.TransferOwnershipOrder(place, newOwner, receivingOffice);
                break;
            }
            case Nj.OrderKind.ContractSettlement:
            {
                Nj.PlaceKey place = ReadPlaceKey(bytes, ref offset);
                var finalStatus = (Nj.CommitmentStatus)ReadByte(bytes, ref offset);
                Nj.ActorKey? settledBy = ReadNullableActorKey(bytes, ref offset);
                long paidAmount = ReadInt64(bytes, ref offset);
                string reasonCode = ReadString(bytes, ref offset);
                payload = new Nj.ContractSettlementOrder(place, finalStatus, settledBy, paidAmount, reasonCode);
                break;
            }
            default:
                throw new ArgumentException($"Unsupported OrderKind '{kind}'.", nameof(bytes));
        }

        if (offset != bytes.Length)
        {
            throw new ArgumentException(
                $"Trailing {bytes.Length - offset} unconsumed byte(s) in order envelope.",
                nameof(bytes));
        }

        return new AetherlightDecodedOrder(version, orderId, commitment, payload);
    }

    public static string ComputeSha256Prefixed(byte[] bytes)
    {
        if (bytes == null) throw new ArgumentNullException(nameof(bytes));
        return ComputeSha256Prefixed(bytes.AsSpan());
    }

    public static string ComputeSha256Prefixed(ReadOnlySpan<byte> bytes)
    {
        Span<byte> hash = stackalloc byte[32];
        using (SHA256 sha = SHA256.Create())
        {
            if (!sha.TryComputeHash(bytes, hash, out int written) || written != 32)
            {
                throw new InvalidOperationException("SHA256 computation failed.");
            }
        }

        var sb = new StringBuilder("sha256:", 7 + 64);
        for (int i = 0; i < hash.Length; i++)
        {
            sb.Append(hash[i].ToString("x2"));
        }

        return sb.ToString();
    }

    private static byte EncodeOrderKindTag(Nj.OrderKind kind)
    {
        switch (kind)
        {
            case Nj.OrderKind.FacilitySetting: return 1;
            case Nj.OrderKind.BuildOrRemoveGear: return 3;
            case Nj.OrderKind.PriceBand: return 4;
            case Nj.OrderKind.PostObligation: return 5;
            case Nj.OrderKind.Haul: return 6;
            case Nj.OrderKind.Trade: return 8;
            case Nj.OrderKind.TransferOwnership: return 9;
            case Nj.OrderKind.ContractSettlement: return 11;
            default: throw new ArgumentException($"Unwired OrderKind '{kind}'.", nameof(kind));
        }
    }

    private static Nj.OrderKind DecodeOrderKindTag(byte tag)
    {
        switch (tag)
        {
            case 1: return Nj.OrderKind.FacilitySetting;
            case 3: return Nj.OrderKind.BuildOrRemoveGear;
            case 4: return Nj.OrderKind.PriceBand;
            case 5: return Nj.OrderKind.PostObligation;
            case 6: return Nj.OrderKind.Haul;
            case 8: return Nj.OrderKind.Trade;
            case 9: return Nj.OrderKind.TransferOwnership;
            case 11: return Nj.OrderKind.ContractSettlement;
            default: throw new ArgumentException($"Unknown or unwired OrderKind tag {tag}.", nameof(tag));
        }
    }

    private static void WriteBool(List<byte> buf, bool value) => buf.Add(value ? (byte)1 : (byte)0);

    private static void WriteInt32(List<byte> buf, int value)
    {
        Span<byte> tmp = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(tmp, value);
        for (int i = 0; i < 4; i++) buf.Add(tmp[i]);
    }

    private static void WriteUInt32(List<byte> buf, uint value)
    {
        Span<byte> tmp = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(tmp, value);
        for (int i = 0; i < 4; i++) buf.Add(tmp[i]);
    }

    private static void WriteInt64(List<byte> buf, long value)
    {
        Span<byte> tmp = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(tmp, value);
        for (int i = 0; i < 8; i++) buf.Add(tmp[i]);
    }

    private static void WriteNullableInt32(List<byte> buf, int? value)
    {
        if (!value.HasValue)
        {
            buf.Add(0);
            return;
        }

        buf.Add(1);
        WriteInt32(buf, value.Value);
    }

    private static void WriteString(List<byte> buf, string value)
    {
        byte[] utf8 = Utf8NoBom.GetBytes(value);
        WriteInt32(buf, utf8.Length);
        buf.AddRange(utf8);
    }

    private static void WriteImportKey(List<byte> buf, Nj.ImportKey key)
    {
        WriteString(buf, key.Schema);
        WriteString(buf, key.Record);
    }

    private static void WriteTaggedKey(List<byte> buf, bool isImport, Nj.ImportKey importKey, string rawKey)
    {
        if (isImport)
        {
            buf.Add(2);
            WriteImportKey(buf, importKey);
        }
        else
        {
            buf.Add(1);
            WriteString(buf, rawKey);
        }
    }

    private static void WriteActorKey(List<byte> buf, Nj.ActorKey key) =>
        WriteTaggedKey(buf, key.IsImport, key.Import, key.RawKey);

    private static void WriteNullableActorKey(List<byte> buf, Nj.ActorKey? key)
    {
        if (!key.HasValue) { buf.Add(0); return; }
        buf.Add(1);
        WriteActorKey(buf, key.Value);
    }

    private static void WritePlaceKey(List<byte> buf, Nj.PlaceKey key) =>
        WriteTaggedKey(buf, key.IsImport, key.Import, key.RawKey);

    private static void WriteCommodityKey(List<byte> buf, Nj.CommodityKey key) =>
        WriteTaggedKey(buf, key.IsImport, key.Import, key.RawKey);

    private static void WriteNullableCommodityKey(List<byte> buf, Nj.CommodityKey? key)
    {
        if (!key.HasValue) { buf.Add(0); return; }
        buf.Add(1);
        WriteCommodityKey(buf, key.Value);
    }

    private static void WriteNullableCellKey(List<byte> buf, Nj.CellKey? key)
    {
        if (!key.HasValue) { buf.Add(0); return; }
        buf.Add(1);
        WriteString(buf, key.Value.Value);
    }

    private static void WriteOfficeKey(List<byte> buf, Nj.OfficeKey key)
    {
        WriteActorKey(buf, key.Institution);
        WriteString(buf, key.OfficeName);
    }

    private static void WriteNullableOfficeKey(List<byte> buf, Nj.OfficeKey? key)
    {
        if (!key.HasValue) { buf.Add(0); return; }
        buf.Add(1);
        WriteOfficeKey(buf, key.Value);
    }

    private static void WriteFacilitySlot(List<byte> buf, Nj.FacilitySlot slot)
    {
        WritePlaceKey(buf, slot.Place);
        WriteInt32(buf, slot.SlotOrdinal);
    }

    private static void WriteBatchKey(List<byte> buf, Nj.BatchKey batch)
    {
        WritePlaceKey(buf, batch.OriginPlace);
        WriteInt32(buf, batch.SlotOrdinal);
        WriteCommodityKey(buf, batch.Commodity);
        WriteInt32(buf, batch.Grade);
        WriteBool(buf, batch.Certified);
    }

    private static void WriteNullableBatchKey(List<byte> buf, Nj.BatchKey? batch)
    {
        if (!batch.HasValue) { buf.Add(0); return; }
        buf.Add(1);
        WriteBatchKey(buf, batch.Value);
    }

    private static void WriteCommitmentKey(List<byte> buf, Nj.CommitmentKey ck)
    {
        WriteActorKey(buf, ck.Promisor);
        WriteString(buf, ck.CommandId);
        WriteUInt32(buf, ck.Index);
    }

    private static void WriteOrderId(List<byte> buf, Nj.OrderId id)
    {
        WriteOfficeKey(buf, id.Office);
        WriteString(buf, id.EventId);
        WriteUInt32(buf, id.Index);
    }

    private static void WriteRecordId(List<byte> buf, Nj.RecordId id)
    {
        WritePlaceKey(buf, id.IssuerPlace);
        WriteInt64(buf, id.IssuedAt.Value);
        WriteUInt32(buf, id.Ordinal);
    }

    private static byte ReadByte(ReadOnlySpan<byte> buf, ref int offset)
    {
        if (offset >= buf.Length) throw new ArgumentException("Unexpected EOF in order envelope.", nameof(buf));
        return buf[offset++];
    }

    private static bool ReadBool(ReadOnlySpan<byte> buf, ref int offset)
    {
        byte b = ReadByte(buf, ref offset);
        if (b == 0) return false;
        if (b == 1) return true;
        throw new ArgumentException($"Invalid boolean byte 0x{b:X2} in order envelope.", nameof(buf));
    }

    private static int ReadInt32(ReadOnlySpan<byte> buf, ref int offset)
    {
        if (offset + 4 > buf.Length) throw new ArgumentException("Unexpected EOF reading Int32.", nameof(buf));
        int val = BinaryPrimitives.ReadInt32LittleEndian(buf.Slice(offset, 4));
        offset += 4;
        return val;
    }

    private static uint ReadUInt32(ReadOnlySpan<byte> buf, ref int offset)
    {
        if (offset + 4 > buf.Length) throw new ArgumentException("Unexpected EOF reading UInt32.", nameof(buf));
        uint val = BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(offset, 4));
        offset += 4;
        return val;
    }

    private static long ReadInt64(ReadOnlySpan<byte> buf, ref int offset)
    {
        if (offset + 8 > buf.Length) throw new ArgumentException("Unexpected EOF reading Int64.", nameof(buf));
        long val = BinaryPrimitives.ReadInt64LittleEndian(buf.Slice(offset, 8));
        offset += 8;
        return val;
    }

    private static int? ReadNullableInt32(ReadOnlySpan<byte> buf, ref int offset)
    {
        byte tag = ReadByte(buf, ref offset);
        if (tag == 0) return null;
        if (tag == 1) return ReadInt32(buf, ref offset);
        throw new ArgumentException($"Invalid nullable tag 0x{tag:X2}.", nameof(buf));
    }

    private static string ReadString(ReadOnlySpan<byte> buf, ref int offset)
    {
        int len = ReadInt32(buf, ref offset);
        if (len < 0 || offset + len > buf.Length)
        {
            throw new ArgumentException($"Invalid string length {len} in order envelope.", nameof(buf));
        }

        string value = Utf8NoBom.GetString(buf.Slice(offset, len));
        offset += len;
        return value;
    }

    private static Nj.ImportKey ReadImportKey(ReadOnlySpan<byte> buf, ref int offset)
    {
        string schema = ReadString(buf, ref offset);
        string record = ReadString(buf, ref offset);
        return new Nj.ImportKey(schema, record);
    }

    private static Nj.ActorKey ReadActorKey(ReadOnlySpan<byte> buf, ref int offset)
    {
        byte tag = ReadByte(buf, ref offset);
        if (tag == 1) return new Nj.ActorKey(ReadString(buf, ref offset));
        if (tag == 2) return new Nj.ActorKey(ReadImportKey(buf, ref offset));
        throw new ArgumentException($"Invalid ActorKey tag 0x{tag:X2}.", nameof(buf));
    }

    private static Nj.ActorKey? ReadNullableActorKey(ReadOnlySpan<byte> buf, ref int offset)
    {
        byte tag = ReadByte(buf, ref offset);
        if (tag == 0) return null;
        if (tag == 1) return ReadActorKey(buf, ref offset);
        throw new ArgumentException($"Invalid nullable ActorKey tag 0x{tag:X2}.", nameof(buf));
    }

    private static Nj.PlaceKey ReadPlaceKey(ReadOnlySpan<byte> buf, ref int offset)
    {
        byte tag = ReadByte(buf, ref offset);
        if (tag == 1) return new Nj.PlaceKey(ReadString(buf, ref offset));
        if (tag == 2) return new Nj.PlaceKey(ReadImportKey(buf, ref offset));
        throw new ArgumentException($"Invalid PlaceKey tag 0x{tag:X2}.", nameof(buf));
    }

    private static Nj.CommodityKey ReadCommodityKey(ReadOnlySpan<byte> buf, ref int offset)
    {
        byte tag = ReadByte(buf, ref offset);
        if (tag == 1) return new Nj.CommodityKey(ReadString(buf, ref offset));
        if (tag == 2) return new Nj.CommodityKey(ReadImportKey(buf, ref offset));
        throw new ArgumentException($"Invalid CommodityKey tag 0x{tag:X2}.", nameof(buf));
    }

    private static Nj.CommodityKey? ReadNullableCommodityKey(ReadOnlySpan<byte> buf, ref int offset)
    {
        byte tag = ReadByte(buf, ref offset);
        if (tag == 0) return null;
        if (tag == 1) return ReadCommodityKey(buf, ref offset);
        throw new ArgumentException($"Invalid nullable CommodityKey tag 0x{tag:X2}.", nameof(buf));
    }

    private static Nj.CellKey? ReadNullableCellKey(ReadOnlySpan<byte> buf, ref int offset)
    {
        byte tag = ReadByte(buf, ref offset);
        if (tag == 0) return null;
        if (tag == 1) return new Nj.CellKey(ReadString(buf, ref offset));
        throw new ArgumentException($"Invalid nullable CellKey tag 0x{tag:X2}.", nameof(buf));
    }

    private static Nj.OfficeKey ReadOfficeKey(ReadOnlySpan<byte> buf, ref int offset)
    {
        Nj.ActorKey inst = ReadActorKey(buf, ref offset);
        string officeName = ReadString(buf, ref offset);
        return new Nj.OfficeKey(inst, officeName);
    }

    private static Nj.OfficeKey? ReadNullableOfficeKey(ReadOnlySpan<byte> buf, ref int offset)
    {
        byte tag = ReadByte(buf, ref offset);
        if (tag == 0) return null;
        if (tag == 1) return ReadOfficeKey(buf, ref offset);
        throw new ArgumentException($"Invalid nullable OfficeKey tag 0x{tag:X2}.", nameof(buf));
    }

    private static Nj.FacilitySlot ReadFacilitySlot(ReadOnlySpan<byte> buf, ref int offset)
    {
        Nj.PlaceKey place = ReadPlaceKey(buf, ref offset);
        int slotOrdinal = ReadInt32(buf, ref offset);
        return new Nj.FacilitySlot(place, slotOrdinal);
    }

    private static Nj.BatchKey? ReadNullableBatchKey(ReadOnlySpan<byte> buf, ref int offset)
    {
        byte tag = ReadByte(buf, ref offset);
        if (tag == 0) return null;
        if (tag != 1) throw new ArgumentException($"Invalid nullable BatchKey tag 0x{tag:X2}.", nameof(buf));
        Nj.PlaceKey origin = ReadPlaceKey(buf, ref offset);
        int slotOrdinal = ReadInt32(buf, ref offset);
        Nj.CommodityKey commodity = ReadCommodityKey(buf, ref offset);
        int grade = ReadInt32(buf, ref offset);
        bool certified = ReadBool(buf, ref offset);
        return new Nj.BatchKey(origin, slotOrdinal, commodity, grade, certified);
    }

    private static Nj.CommitmentKey ReadCommitmentKey(ReadOnlySpan<byte> buf, ref int offset)
    {
        Nj.ActorKey promisor = ReadActorKey(buf, ref offset);
        string commandId = ReadString(buf, ref offset);
        uint index = ReadUInt32(buf, ref offset);
        return new Nj.CommitmentKey(promisor, commandId, index);
    }

    private static Nj.OrderId ReadOrderId(ReadOnlySpan<byte> buf, ref int offset)
    {
        Nj.OfficeKey office = ReadOfficeKey(buf, ref offset);
        string eventId = ReadString(buf, ref offset);
        uint index = ReadUInt32(buf, ref offset);
        return new Nj.OrderId(office, eventId, index);
    }

    private static Nj.RecordId ReadRecordId(ReadOnlySpan<byte> buf, ref int offset)
    {
        Nj.PlaceKey place = ReadPlaceKey(buf, ref offset);
        var issuedAt = new Nj.FictionalMinutes(ReadInt64(buf, ref offset));
        uint ordinal = ReadUInt32(buf, ref offset);
        return new Nj.RecordId(place, issuedAt, ordinal);
    }
}

public sealed class AetherlightTickBridge : Nj.IAuthorityGate, IDisposable
{
    public const uint MaxStrategicSqueezePressure = 4u;
    private const int MaxFactsBatchSize = 64;
    private const int MaxFactsBatchOps = 128;
    private const int MaxFactsBatchEvidence = 64;
    private const string RecordFactSchema = "aetheria.record";
    private const string OfficeInstitutionSchema = "aetheria.office_institution";
    private const string OfficeIncumbentSchema = "aetheria.office_incumbent";
    private const string InstallationSchema = "aetheria.installation";
    private const string FactionActorSchema = "aetheria.faction";
    private const string NpcActorSchema = "aetheria.npc";

    private static readonly Al.Role PlaceRole = new Al.Role("place");
    private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly Regex CivicNameRegex = new Regex("^[a-z][a-z0-9_]{0,47}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly (Nj.OrderKind Kind, string CivicName)[] WiredOrderSpecs =
    {
        (Nj.OrderKind.FacilitySetting, "order_facility_setting"),
        (Nj.OrderKind.BuildOrRemoveGear, "order_build_or_remove_gear"),
        (Nj.OrderKind.PriceBand, "order_price_band"),
        (Nj.OrderKind.PostObligation, "order_post_obligation"),
        (Nj.OrderKind.Haul, "order_haul"),
        (Nj.OrderKind.Trade, "order_trade"),
        (Nj.OrderKind.TransferOwnership, "order_transfer_ownership"),
        (Nj.OrderKind.ContractSettlement, "order_contract_settlement"),
    };

    private static readonly Al.AuthorityKindName[] WiredAuthorityKinds = Array.ConvertAll(
        WiredOrderSpecs,
        s => new Al.AuthorityKindName(s.CivicName));

    private sealed class PendingTransfer
    {
        public Nj.OrderId OrderId { get; }
        public Nj.PlaceKey Place { get; }
        public Nj.ActorKey Actor { get; }
        public Nj.ActorKey NewOwner { get; }
        public Nj.OfficeKey? ReceivingOffice { get; }
        public long AdmittedTick { get; }

        public PendingTransfer(
            Nj.OrderId orderId,
            Nj.PlaceKey place,
            Nj.ActorKey actor,
            Nj.ActorKey newOwner,
            Nj.OfficeKey? receivingOffice,
            long admittedTick)
        {
            OrderId = orderId;
            Place = place;
            Actor = actor;
            NewOwner = newOwner;
            ReceivingOffice = receivingOffice;
            AdmittedTick = admittedTick;
        }
    }

    private sealed class PendingSettlement
    {
        public Nj.OrderId OrderId { get; }
        public Nj.CommitmentKey Commitment { get; }
        public Nj.PlaceKey Place { get; }
        public Nj.CellKey OriginCell { get; }
        public Nj.CommitmentStatus FinalStatus { get; }
        public Al.CommitmentKey AlKey { get; }
        public long AdmittedTick { get; }

        public PendingSettlement(
            Nj.OrderId orderId,
            Nj.CommitmentKey commitment,
            Nj.PlaceKey place,
            Nj.CellKey originCell,
            Nj.CommitmentStatus finalStatus,
            Al.CommitmentKey alKey,
            long admittedTick)
        {
            OrderId = orderId;
            Commitment = commitment;
            Place = place;
            OriginCell = originCell;
            FinalStatus = finalStatus;
            AlKey = alKey;
            AdmittedTick = admittedTick;
        }
    }

    private sealed class TrackedCommitment
    {
        public Nj.CommitmentRecord Record { get; set; }
        public Al.CommitmentKey AlKey { get; }

        public TrackedCommitment(Nj.CommitmentRecord record, Al.CommitmentKey alKey)
        {
            Record = record;
            AlKey = alKey;
        }
    }

    private readonly struct CandidateOrder
    {
        public Nj.OfficeKey InvokingOffice { get; }
        public Nj.CellKey Cell { get; }
        public Al.SubjectId IncumbentId { get; }
        public Al.SubjectId FactionInstId { get; }
        public IReadOnlyList<Nj.PlaceKey> DelegatedPlaces { get; }
        public HashSet<Nj.PlaceKey> DelegatedPlaceSet { get; }
        public Nj.StrategicOrderDraft Draft { get; }
        public ulong DraftDigest { get; }

        public CandidateOrder(
            Nj.OfficeKey invokingOffice,
            Nj.CellKey cell,
            Al.SubjectId incumbentId,
            Al.SubjectId factionInstId,
            IReadOnlyList<Nj.PlaceKey> delegatedPlaces,
            HashSet<Nj.PlaceKey> delegatedPlaceSet,
            Nj.StrategicOrderDraft draft,
            ulong draftDigest)
        {
            InvokingOffice = invokingOffice;
            Cell = cell;
            IncumbentId = incumbentId;
            FactionInstId = factionInstId;
            DelegatedPlaces = delegatedPlaces;
            DelegatedPlaceSet = delegatedPlaceSet;
            Draft = draft;
            DraftDigest = draftDigest;
        }
    }

    public const int DefaultMaxRetainedStrategicRecordsPerOffice = 128;

    private Al.AetherlightSystemBridge _system;
    private Al.AetherlightRunHost _attachedHost;
    private long _logicalTick;
    private Nj.FictionalMinutes _now;
    private int _maxRetainedStrategicRecordsPerOffice = DefaultMaxRetainedStrategicRecordsPerOffice;
    private bool _inAdmit;
    private bool _disposed;

    private readonly SortedDictionary<Nj.ActorKey, Al.SubjectId> _actorSubjects = new SortedDictionary<Nj.ActorKey, Al.SubjectId>();
    private readonly SortedDictionary<Nj.OfficeKey, Al.SubjectId> _officeInstitutions = new SortedDictionary<Nj.OfficeKey, Al.SubjectId>();
    private readonly SortedDictionary<Nj.OfficeKey, Al.SubjectId> _officeIncumbents = new SortedDictionary<Nj.OfficeKey, Al.SubjectId>();
    private readonly Dictionary<Al.SubjectId, Nj.OfficeKey> _officeInstToOfficeKey = new Dictionary<Al.SubjectId, Nj.OfficeKey>();
    private readonly Dictionary<Nj.OfficeKey, string> _officeCivicNames = new Dictionary<Nj.OfficeKey, string>();
    private readonly Dictionary<Nj.OfficeKey, Nj.CellKey> _officeCells = new Dictionary<Nj.OfficeKey, Nj.CellKey>();
    private readonly SortedDictionary<Nj.PlaceKey, Al.EntityId> _placeEntities = new SortedDictionary<Nj.PlaceKey, Al.EntityId>();
    private readonly Dictionary<Al.EntityId, Nj.PlaceKey> _entityToPlace = new Dictionary<Al.EntityId, Nj.PlaceKey>();
    private readonly SortedDictionary<Nj.PlaceKey, Nj.CellKey> _placeCells = new SortedDictionary<Nj.PlaceKey, Nj.CellKey>();
    private readonly SortedDictionary<Nj.CellKey, Al.EntityId> _cellPlaces = new SortedDictionary<Nj.CellKey, Al.EntityId>();
    private readonly Dictionary<Al.EntityId, Nj.CellKey> _entityToCell = new Dictionary<Al.EntityId, Nj.CellKey>();
    private readonly Dictionary<Al.EntityId, int> _cellIncumbentCounts = new Dictionary<Al.EntityId, int>();
    private readonly Dictionary<Al.EntityId, Al.SubjectId> _stationAuthorityHolders = new Dictionary<Al.EntityId, Al.SubjectId>();
    private readonly Dictionary<Nj.PlaceKey, Nj.ActorKey> _placeOwners = new Dictionary<Nj.PlaceKey, Nj.ActorKey>();
    private readonly Dictionary<Nj.OrderKind, Al.AffordanceId> _affordancesByKind = new Dictionary<Nj.OrderKind, Al.AffordanceId>();
    private readonly HashSet<Al.AffordanceId> _bridgeOrderAffordanceIds = new HashSet<Al.AffordanceId>();

    private readonly HashSet<Nj.OrderId> _seenOrderIds = new HashSet<Nj.OrderId>();
    private readonly HashSet<Nj.CommitmentKey> _seenCommitmentKeys = new HashSet<Nj.CommitmentKey>();
    private readonly SortedDictionary<Nj.CommitmentKey, TrackedCommitment> _commitments = new SortedDictionary<Nj.CommitmentKey, TrackedCommitment>();
    private readonly Dictionary<Al.CommitmentKey, Nj.CommitmentKey> _commitmentsByAlKey = new Dictionary<Al.CommitmentKey, Nj.CommitmentKey>();
    private readonly SortedDictionary<Nj.OrderId, PendingTransfer> _pendingTransfers = new SortedDictionary<Nj.OrderId, PendingTransfer>();
    private readonly SortedDictionary<Nj.OrderId, PendingSettlement> _pendingSettlements = new SortedDictionary<Nj.OrderId, PendingSettlement>();
    private readonly HashSet<Nj.CommitmentKey> _pendingSettlementCommitments = new HashSet<Nj.CommitmentKey>();
    private readonly HashSet<Nj.RecordId> _seenRecordIds = new HashSet<Nj.RecordId>();
    private readonly Dictionary<Al.ImportKey, Nj.StrategicRecord> _recordsByFactImportKey = new Dictionary<Al.ImportKey, Nj.StrategicRecord>();
    private readonly List<AdmittedOrderProof> _admittedProofs = new List<AdmittedOrderProof>();

    public long LogicalTick => _logicalTick;
    public Nj.FictionalMinutes Now => _now;

    public int MaxRetainedStrategicRecordsPerOffice
    {
        get => _maxRetainedStrategicRecordsPerOffice;
        set
        {
            if (value <= 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(value),
                    value,
                    "MaxRetainedStrategicRecordsPerOffice must be positive.");
            }

            _maxRetainedStrategicRecordsPerOffice = value;
        }
    }
    public Al.HeadSnapshot CurrentHead
    {
        get
        {
            EnsureNotDisposed();
            return Observer.GetHead();
        }
    }

    public Al.AetherlightObserverView Observer
    {
        get
        {
            EnsureNotDisposed();
            return _attachedHost != null ? _attachedHost.Observer : _system.Observer;
        }
    }

    public IReadOnlyList<AdmittedOrderProof> AdmittedProofs => _admittedProofs;

    private AetherlightTickBridge(Al.AetherlightSystemBridge system, long logicalTick, Nj.FictionalMinutes now)
    {
        _system = system ?? throw new ArgumentNullException(nameof(system));
        _attachedHost = null;
        _logicalTick = logicalTick;
        _now = now;
    }

    private AetherlightTickBridge(Al.AetherlightRunHost attachedHost, long logicalTick, Nj.FictionalMinutes now)
    {
        _system = null;
        _attachedHost = attachedHost ?? throw new ArgumentNullException(nameof(attachedHost));
        _logicalTick = logicalTick;
        _now = now;
    }

    public static IReadOnlyList<Al.GenesisDeclaration> CreateOrderAffordanceDeclarations()
    {
        var decls = new Al.GenesisDeclaration[WiredOrderSpecs.Length];
        for (int i = 0; i < WiredOrderSpecs.Length; i++)
        {
            string civicName = WiredOrderSpecs[i].CivicName;
            decls[i] = Al.GenesisDeclaration.Affordance(
                handle: new Al.DraftHandle(civicName),
                kind: new Al.AffordanceKindName(civicName),
                roles: new[] { new Al.RoleSpec(PlaceRole, Al.RefKindSpec.Entity(Al.EntityKind.Place)) },
                preconditions: new[] { Al.Precondition.Authorized(PlaceRole, new Al.AuthorityKindName(civicName)) },
                effectSlots: null,
                outcomeBands: new[] { new Al.OutcomeBand(1) },
                carriesSpeech: false,
                carriesOrder: true);
        }

        return decls;
    }

    public static AetherlightTickBridge AttachToRunHost(
        Al.AetherlightRunHost runHost,
        AetheriaNjordrWorld world,
        Func<Faction, Alw.FactionVoiceTag> voiceForFaction = null)
    {
        if (runHost == null) throw new ArgumentNullException(nameof(runHost));
        if (world == null) throw new ArgumentNullException(nameof(world));
        if (runHost.IsClockExternallyOwned)
        {
            throw new InvalidOperationException("RunHost already has an attached external strategic clock.");
        }

        Al.HeadSnapshot head = runHost.Observer.GetHead();
        if (head.Now.Value != 0UL)
        {
            throw new InvalidOperationException(
                $"AttachToRunHost requires RunHost clock at 0m, got {head.Now.Value}m.");
        }

        var bridge = new AetherlightTickBridge(runHost, logicalTick: 0L, Nj.FictionalMinutes.Zero);
        bool boundClock = false;
        try
        {
            // Resolve all 8 wired order affordances from RunHost journal.
            ulong fromRev = 0UL;
            bool hasMore = true;
            while (hasMore)
            {
                Al.DeltaBatch batch = runHost.PullDeltas(fromRev, 256u);
                for (int c = 0; c < batch.Commits.Count; c++)
                {
                    Al.ResolvedPatch patch = null;
                    if (batch.Commits[c].Effect is Al.CommitEffect.WorldCreatedEffect created)
                    {
                        patch = created.Resolved;
                    }
                    else if (batch.Commits[c].Effect is Al.CommitEffect.PatchAdmittedEffect admitted)
                    {
                        patch = admitted.Resolved;
                    }

                    if (patch == null) continue;
                    for (int a = 0; a < patch.Affordances.Count; a++)
                    {
                        Al.ResolvedAffordance aff = patch.Affordances[a];
                        for (int k = 0; k < WiredOrderSpecs.Length; k++)
                        {
                            if (string.Equals(aff.Kind.Value, WiredOrderSpecs[k].CivicName, StringComparison.Ordinal))
                            {
                                bridge._affordancesByKind[WiredOrderSpecs[k].Kind] = aff.AffordanceId;
                                bridge._bridgeOrderAffordanceIds.Add(aff.AffordanceId);
                                break;
                            }
                        }
                    }
                }

                fromRev = batch.NextRevision;
                hasMore = batch.HasMore;
            }

            for (int k = 0; k < WiredOrderSpecs.Length; k++)
            {
                if (!bridge._affordancesByKind.ContainsKey(WiredOrderSpecs[k].Kind))
                {
                    throw new InvalidOperationException(
                        $"RunHost is missing order affordance '{WiredOrderSpecs[k].CivicName}'. Pass AetherlightTickBridge.CreateOrderAffordanceDeclarations() to CreateForRun.");
                }
            }

            // Map and validate actors against world factions in RunHost.
            IReadOnlyList<Nj.ActorKey> actors = world.GetAllActors();
            for (int i = 0; i < actors.Count; i++)
            {
                Nj.ActorKey actor = actors[i];
                Faction faction = world.GetActorFaction(actor);
                Al.SubjectId subjId = runHost.LookupFaction(world.Cache, faction);
                bridge._actorSubjects[actor] = subjId;
                if (voiceForFaction != null)
                {
                    string factionKey = world.Cache.RefOf(faction).Key.Value;
                    runHost.SetDefaultVoice(new Al.ImportKey(FactionActorSchema, factionKey), voiceForFaction(faction));
                }
            }

            // Map and validate zone container places.
            IReadOnlyList<Nj.CellKey> allCells = world.AllCells;
            for (int c = 0; c < allCells.Count; c++)
            {
                Nj.CellKey cell = allCells[c];
                int zoneIndex = world.GetCellZoneIndex(cell);
                Al.EntityId zonePlace = runHost.LookupZonePlace(zoneIndex);
                bridge._cellPlaces[cell] = zonePlace;
                bridge._entityToCell[zonePlace] = cell;
                bridge._cellIncumbentCounts[zonePlace] = 0;
            }

            // Map and validate station places.
            IReadOnlyList<Nj.PlaceKey> allPlaces = world.GetAllPlaces();
            for (int p = 0; p < allPlaces.Count; p++)
            {
                Nj.PlaceKey place = allPlaces[p];
                Nj.CellKey cell = world.GetPlaceCell(place);
                string orbitKey = world.GetStationOrbitKey(place);
                Al.EntityId stationPlace = runHost.LookupStationPlace(orbitKey);
                bridge._placeEntities[place] = stationPlace;
                bridge._entityToPlace[stationPlace] = place;
                bridge._placeCells[place] = cell;
            }

            runHost.BindExternalClock();
            boundClock = true;

            bridge.RegisterOfficesAndGrants(world, voiceForFaction);
            world.AttachCommitmentEscrowLookup(bridge.TryGetCommitmentEscrow);
            return bridge;
        }
        catch
        {
            if (boundClock)
            {
                runHost.ReleaseExternalClock();
            }
            bridge._attachedHost = null;
            bridge.Dispose();
            throw;
        }
    }

    public static AetherlightTickBridge Create(
        AetheriaNjordrWorld world,
        Al.PrincipalId owner,
        string title = "Aetheria Strategic")
    {
        if (world == null) throw new ArgumentNullException(nameof(world));
        if (string.IsNullOrWhiteSpace(title)) throw new ArgumentException("Title cannot be null or whitespace.", nameof(title));

        IReadOnlyList<Nj.ActorKey> actors = world.GetAllActors();
        if (actors.Count == 0)
        {
            throw new InvalidOperationException("World has no factions to register at genesis.");
        }

        var genesisDecls = new List<Al.GenesisDeclaration>(WiredOrderSpecs.Length + actors.Count);
        for (int i = 0; i < WiredOrderSpecs.Length; i++)
        {
            string civicName = WiredOrderSpecs[i].CivicName;
            genesisDecls.Add(Al.GenesisDeclaration.Affordance(
                handle: new Al.DraftHandle(civicName),
                kind: new Al.AffordanceKindName(civicName),
                roles: new[] { new Al.RoleSpec(PlaceRole, Al.RefKindSpec.Entity(Al.EntityKind.Place)) },
                preconditions: new[] { Al.Precondition.Authorized(PlaceRole, new Al.AuthorityKindName(civicName)) },
                effectSlots: null,
                outcomeBands: new[] { new Al.OutcomeBand(1) },
                carriesSpeech: false,
                carriesOrder: true));
        }

        // Seed up to the 64-declaration genesis cap; any overflow registers post-genesis via RegisterSubject.
        int genesisActorCap = Math.Min(actors.Count, 64 - genesisDecls.Count);
        for (int i = 0; i < genesisActorCap; i++)
        {
            Nj.ActorKey actor = actors[i];
            Al.ImportKey ik = ActorImportKey(actor);
            genesisDecls.Add(Al.GenesisDeclaration.Subject(
                handle: new Al.DraftHandle($"faction_{i}"),
                label: world.GetActorDisplayName(actor),
                kind: Al.SubjectKind.Institution,
                importKey: ik));
        }

        var genesis = new Al.GenesisRequest(owner, title, declarations: genesisDecls);
        Al.AetherlightSystemBridge system = Al.AetherlightSystemBridge.Create(genesis, out _);
        var bridge = new AetherlightTickBridge(system, logicalTick: 0L, Nj.FictionalMinutes.Zero);

        try
        {
            // Resolve genesis affordances and actors
            Al.DeltaBatch rev0 = system.PullDeltas(0, 16);
            var created = (Al.CommitEffect.WorldCreatedEffect)rev0.Commits[0].Effect;
            for (int i = 0; i < created.Resolved.Affordances.Count; i++)
            {
                Al.ResolvedAffordance aff = created.Resolved.Affordances[i];
                for (int k = 0; k < WiredOrderSpecs.Length; k++)
                {
                    if (string.Equals(aff.Kind.Value, WiredOrderSpecs[k].CivicName, StringComparison.Ordinal))
                    {
                        bridge._affordancesByKind[WiredOrderSpecs[k].Kind] = aff.AffordanceId;
                        bridge._bridgeOrderAffordanceIds.Add(aff.AffordanceId);
                        break;
                    }
                }
            }

            for (int i = 0; i < actors.Count; i++)
            {
                Nj.ActorKey actor = actors[i];
                Al.ImportKey ik = ActorImportKey(actor);
                if (i < genesisActorCap)
                {
                    var found = (Al.ImportKeyTarget.SubjectTarget)system.LookupImportKey(ik).Found;
                    bridge._actorSubjects[actor] = found.Id;
                }
                else
                {
                    bridge.SubmitCommand(Al.NarrativeCommand.RegisterSubject(
                        new Al.DraftHandle($"faction_{i}"),
                        world.GetActorDisplayName(actor),
                        Al.SubjectKind.Institution,
                        importKey: ik));
                    var found = (Al.ImportKeyTarget.SubjectTarget)system.LookupImportKey(ik).Found;
                    bridge._actorSubjects[actor] = found.Id;
                }
            }

            // Register all zone container places
            IReadOnlyList<Nj.CellKey> allCells = world.AllCells;
            for (int c = 0; c < allCells.Count; c++)
            {
                Nj.CellKey cell = allCells[c];
                string zoneInstallId = EncodeZoneInstallationId(cell);
                bridge.SubmitCommand(Al.NarrativeCommand.RegisterPlace(
                    new Al.DraftHandle($"zone_{c}"),
                    $"Zone {cell.Value}",
                    container: null,
                    key: Al.PlaceKey.Installation(zoneInstallId)));
                var found = (Al.ImportKeyTarget.PlaceTarget)system.LookupImportKey(new Al.ImportKey(InstallationSchema, zoneInstallId)).Found;
                bridge._cellPlaces[cell] = found.Id;
                bridge._entityToCell[found.Id] = cell;
                bridge._cellIncumbentCounts[found.Id] = 0;
            }

            // Register all station child places
            IReadOnlyList<Nj.PlaceKey> allPlaces = world.GetAllPlaces();
            for (int p = 0; p < allPlaces.Count; p++)
            {
                Nj.PlaceKey place = allPlaces[p];
                Nj.CellKey cell = world.GetPlaceCell(place);
                Al.EntityId containerId = bridge._cellPlaces[cell];
                string stationInstallId = EncodeStationInstallationId(place);
                bridge.SubmitCommand(Al.NarrativeCommand.RegisterPlace(
                    new Al.DraftHandle($"station_{p}"),
                    $"Station {place}",
                    container: containerId,
                    key: Al.PlaceKey.Installation(stationInstallId)));
                var found = (Al.ImportKeyTarget.PlaceTarget)system.LookupImportKey(new Al.ImportKey(InstallationSchema, stationInstallId)).Found;
                bridge._placeEntities[place] = found.Id;
                bridge._entityToPlace[found.Id] = place;
                bridge._placeCells[place] = cell;
            }

            bridge.RegisterOfficesAndGrants(world, voiceForFaction: null);
            world.AttachCommitmentEscrowLookup(bridge.TryGetCommitmentEscrow);
            return bridge;
        }
        catch
        {
            bridge.Dispose();
            throw;
        }
    }

    private void RegisterOfficesAndGrants(
        AetheriaNjordrWorld world,
        Func<Faction, Alw.FactionVoiceTag> voiceForFaction)
    {
        Al.AffordanceId[] wiredAffordanceIds = new Al.AffordanceId[WiredOrderSpecs.Length];
        for (int i = 0; i < WiredOrderSpecs.Length; i++)
        {
            wiredAffordanceIds[i] = _affordancesByKind[WiredOrderSpecs[i].Kind];
        }

        // Per (side, contestedCell): separate office Institution + OpenOffice BEFORE InstallIncumbent + Person incumbent
        IReadOnlyList<Nj.CellKey> contestedCells = world.ContestedCells;
        for (int s = 0; s < world.SideCount; s++)
        {
            Nj.ActorKey sideActor = world.GetSideActor(s);
            Faction sideFaction = world.GetSideFaction(s);
            string factionName = world.GetActorDisplayName(sideActor);
            Alw.FactionVoiceTag? factionVoice = voiceForFaction != null ? voiceForFaction(sideFaction) : (Alw.FactionVoiceTag?)null;

            for (int c = 0; c < contestedCells.Count; c++)
            {
                Nj.CellKey cell = contestedCells[c];
                Al.EntityId cellPlaceId = _cellPlaces[cell];
                int zoneIdx = world.GetCellZoneIndex(cell);
                string zoneLabel = !string.IsNullOrWhiteSpace(world.Galaxy.Zones[zoneIdx]?.Name)
                    ? world.Galaxy.Zones[zoneIdx].Name.Trim()
                    : $"Zone {zoneIdx}";
                Nj.OfficeKey officeKey = AetheriaNjordrWorld.OfficeKeyFor(sideActor, cell);
                string officeIkRecord = EncodeOfficeImportRecord(officeKey);
                string civicOfficeName = NormalizeCivicOfficeName(officeKey.OfficeName);

                var officeInstIk = new Al.ImportKey(OfficeInstitutionSchema, officeIkRecord);
                SubmitCommand(Al.NarrativeCommand.RegisterSubject(
                    new Al.DraftHandle($"office_inst_s{s}_c{c}"),
                    $"{factionName} {zoneLabel} Desk",
                    Al.SubjectKind.Institution,
                    position: cellPlaceId,
                    importKey: officeInstIk));
                Al.SubjectId officeInstId = ((Al.ImportKeyTarget.SubjectTarget)LookupImportKeyInternal(officeInstIk).Found).Id;

                SubmitCommand(Al.NarrativeCommand.OpenOffice(
                    officeInstId,
                    new Al.OfficeName(civicOfficeName),
                    WiredAuthorityKinds));

                var incumbentIk = new Al.ImportKey(OfficeIncumbentSchema, officeIkRecord);
                SubmitCommand(Al.NarrativeCommand.RegisterSubject(
                    new Al.DraftHandle($"incumbent_s{s}_c{c}"),
                    $"{factionName} {zoneLabel} Factor",
                    Al.SubjectKind.Person,
                    affordances: wiredAffordanceIds,
                    position: cellPlaceId,
                    importKey: incumbentIk));
                Al.SubjectId incumbentId = ((Al.ImportKeyTarget.SubjectTarget)LookupImportKeyInternal(incumbentIk).Found).Id;

                SubmitCommand(Al.NarrativeCommand.InstallIncumbent(
                    officeInstId,
                    new Al.OfficeName(civicOfficeName),
                    incumbentId));

                if (_attachedHost != null && factionVoice.HasValue)
                {
                    _attachedHost.SetDefaultVoice(officeInstIk, factionVoice.Value);
                    _attachedHost.SetDefaultVoice(incumbentIk, factionVoice.Value);
                }

                _officeInstitutions[officeKey] = officeInstId;
                _officeIncumbents[officeKey] = incumbentId;
                _officeInstToOfficeKey[officeInstId] = officeKey;
                _officeCivicNames[officeKey] = civicOfficeName;
                _officeCells[officeKey] = cell;
                _cellIncumbentCounts[cellPlaceId] = _cellIncumbentCounts[cellPlaceId] + 1;
            }
        }

        // Grant 8 AuthorityKinds on PlaceSubtree(stationPlace) to that cell's office Institution ONLY for side-owned stations
        IReadOnlyList<Nj.PlaceKey> allPlaces = world.GetAllPlaces();
        for (int p = 0; p < allPlaces.Count; p++)
        {
            Nj.PlaceKey place = allPlaces[p];
            Nj.ActorKey ownerActor = world.GetStationOwner(place);
            Nj.CellKey cell = _placeCells[place];
            Nj.OfficeKey officeKey = AetheriaNjordrWorld.OfficeKeyFor(ownerActor, cell);
            if (!_officeInstitutions.TryGetValue(officeKey, out Al.SubjectId officeInstId))
            {
                continue; // NPC-owned station: zero authority grants
            }

            Al.EntityId stationPlaceId = _placeEntities[place];
            for (int k = 0; k < WiredAuthorityKinds.Length; k++)
            {
                SubmitCommand(Al.NarrativeCommand.GrantAuthority(
                    officeInstId,
                    WiredAuthorityKinds[k],
                    Al.AuthorityTarget.PlaceSubtree(stationPlaceId)));
            }

            _stationAuthorityHolders[stationPlaceId] = officeInstId;
            _placeOwners[place] = ownerActor;
        }
    }

    public static AetherlightTickBridge Open(
        byte[] journalBytes,
        Al.OpenMeta meta,
        long currentTick,
        IReadOnlyDictionary<Nj.RecordId, Nj.StrategicRecord> carriedRecords,
        out Al.HeadSnapshot head)
    {
        if (journalBytes == null) throw new ArgumentNullException(nameof(journalBytes));
        if (currentTick < 0) throw new ArgumentOutOfRangeException(nameof(currentTick), currentTick, "Current tick must be non-negative.");
        if (carriedRecords == null) throw new ArgumentNullException(nameof(carriedRecords));

        Al.AetherlightSystemBridge system = Al.AetherlightSystemBridge.Open(journalBytes, meta, out head);
        var currentNow = new Nj.FictionalMinutes(checked((long)head.Now.Value));
        return OpenFromOpenedSystem(system, currentTick, currentNow, carriedRecords);
    }

    public static AetherlightTickBridge Open(
        byte[] journalBytes,
        Al.OpenMeta meta,
        long currentTick,
        Nj.FictionalMinutes currentNow,
        IReadOnlyDictionary<Nj.RecordId, Nj.StrategicRecord> carriedRecords,
        out Al.HeadSnapshot head)
    {
        if (journalBytes == null) throw new ArgumentNullException(nameof(journalBytes));
        if (currentTick < 0) throw new ArgumentOutOfRangeException(nameof(currentTick), currentTick, "Current tick must be non-negative.");
        if (currentNow.Value < 0) throw new ArgumentOutOfRangeException(nameof(currentNow), currentNow.Value, "Current now must be non-negative.");
        if (carriedRecords == null) throw new ArgumentNullException(nameof(carriedRecords));

        Al.AetherlightSystemBridge system = Al.AetherlightSystemBridge.Open(journalBytes, meta, out head);
        if ((ulong)currentNow.Value != head.Now.Value)
        {
            system.Dispose();
            throw new ArgumentException(
                $"Journal head.Now ({head.Now.Value}) does not match currentNow ({currentNow.Value}).",
                nameof(currentNow));
        }

        return OpenFromOpenedSystem(system, currentTick, currentNow, carriedRecords);
    }

    private static AetherlightTickBridge OpenFromOpenedSystem(
        Al.AetherlightSystemBridge system,
        long currentTick,
        Nj.FictionalMinutes currentNow,
        IReadOnlyDictionary<Nj.RecordId, Nj.StrategicRecord> carriedRecords)
    {
        var bridge = new AetherlightTickBridge(system, currentTick, currentNow);
        try
        {
            bridge.RebuildFromKernel(carriedRecords, world: null, expectedLogicalTick: currentTick);
            return bridge;
        }
        catch
        {
            bridge.Dispose();
            throw;
        }
    }

    public Al.HeadSnapshot ReopenSession(
        byte[] journalBytes,
        Al.OpenMeta meta,
        IReadOnlyDictionary<Nj.RecordId, Nj.StrategicRecord> carriedRecords)
    {
        EnsureNotDisposed();
        EnsureNotInAdmit();
        if (_attachedHost != null)
        {
            throw new InvalidOperationException("Cannot call ReopenSession when attached to AetherlightRunHost; use ReattachRunHost instead.");
        }
        if (journalBytes == null) throw new ArgumentNullException(nameof(journalBytes));
        if (carriedRecords == null) throw new ArgumentNullException(nameof(carriedRecords));

        AetherlightTickBridge staged = Open(journalBytes, meta, _logicalTick, _now, carriedRecords, out Al.HeadSnapshot head);
        staged._maxRetainedStrategicRecordsPerOffice = _maxRetainedStrategicRecordsPerOffice;
        try
        {
            Al.AetherlightSystemBridge oldSystem = _system;
            _system = staged.DetachSystem();
            oldSystem.Dispose();
            AdoptStateFrom(staged);
            return head;
        }
        finally
        {
            staged.Dispose();
        }
    }

    public Al.HeadSnapshot ReattachRunHost(
        Al.AetherlightRunHost reloadedHost,
        AetheriaNjordrWorld world,
        IReadOnlyDictionary<Nj.RecordId, Nj.StrategicRecord> carriedRecords,
        Func<Faction, Alw.FactionVoiceTag> voiceForFaction = null)
    {
        EnsureNotDisposed();
        EnsureNotInAdmit();
        if (_attachedHost == null)
        {
            throw new InvalidOperationException("ReattachRunHost requires an already attached AetherlightTickBridge.");
        }
        if (reloadedHost == null) throw new ArgumentNullException(nameof(reloadedHost));
        if (world == null) throw new ArgumentNullException(nameof(world));
        if (carriedRecords == null) throw new ArgumentNullException(nameof(carriedRecords));
        if (ReferenceEquals(reloadedHost, _attachedHost))
        {
            throw new ArgumentException("reloadedHost must be a distinct instance from the currently attached host.", nameof(reloadedHost));
        }
        if (reloadedHost.IsClockExternallyOwned)
        {
            throw new InvalidOperationException("reloadedHost already has an external strategic clock bound.");
        }

        Al.HeadSnapshot head = reloadedHost.Observer.GetHead();
        if (head.Now.Value != (ulong)_now.Value)
        {
            throw new InvalidOperationException(
                $"Reloaded RunHost head.Now ({head.Now.Value}) does not match bridge Now ({_now.Value}).");
        }

        var staged = new AetherlightTickBridge(reloadedHost, _logicalTick, _now);
        staged._maxRetainedStrategicRecordsPerOffice = _maxRetainedStrategicRecordsPerOffice;
        try
        {
            staged.RebuildFromKernel(carriedRecords, world, expectedLogicalTick: _logicalTick);

            if (staged._cellPlaces.Count != world.AllCells.Count)
            {
                throw new InvalidOperationException(
                    $"Journal cell count ({staged._cellPlaces.Count}) does not match world cells ({world.AllCells.Count}).");
            }
            if (staged._placeEntities.Count != world.GetAllPlaces().Count)
            {
                throw new InvalidOperationException(
                    $"Journal station count ({staged._placeEntities.Count}) does not match world stations ({world.GetAllPlaces().Count}).");
            }
            if (staged._actorSubjects.Count != world.GetAllActors().Count)
            {
                throw new InvalidOperationException(
                    $"Journal actor count ({staged._actorSubjects.Count}) does not match world actors ({world.GetAllActors().Count}).");
            }

            for (int k = 0; k < WiredOrderSpecs.Length; k++)
            {
                if (!staged._affordancesByKind.ContainsKey(WiredOrderSpecs[k].Kind))
                {
                    throw new InvalidOperationException(
                        $"Reloaded RunHost is missing order affordance '{WiredOrderSpecs[k].CivicName}'. Pass AetherlightTickBridge.CreateOrderAffordanceDeclarations() to CreateForRun.");
                }
            }

            // Atomic swap after all staging checks pass.
            Al.AetherlightRunHost oldHost = _attachedHost;
            reloadedHost.BindExternalClock();
            oldHost.ReleaseExternalClock();
            _attachedHost = reloadedHost;
            AdoptStateFrom(staged);

            if (voiceForFaction != null)
            {
                IReadOnlyList<Nj.ActorKey> actors = world.GetAllActors();
                for (int i = 0; i < actors.Count; i++)
                {
                    Faction faction = world.GetActorFaction(actors[i]);
                    string factionKey = world.Cache.RefOf(faction).Key.Value;
                    reloadedHost.SetDefaultVoice(new Al.ImportKey(FactionActorSchema, factionKey), voiceForFaction(faction));
                }

                foreach (Nj.OfficeKey ok in _officeInstitutions.Keys)
                {
                    Faction sideFaction = world.GetActorFaction(ok.Institution);
                    Alw.FactionVoiceTag voice = voiceForFaction(sideFaction);
                    string officeIkRecord = EncodeOfficeImportRecord(ok);
                    reloadedHost.SetDefaultVoice(new Al.ImportKey(OfficeInstitutionSchema, officeIkRecord), voice);
                    reloadedHost.SetDefaultVoice(new Al.ImportKey(OfficeIncumbentSchema, officeIkRecord), voice);
                }
            }

            world.AttachCommitmentEscrowLookup(TryGetCommitmentEscrow);
            return head;
        }
        finally
        {
            // Prevent Dispose from releasing reloadedHost's clock lock if staged did not win ownership.
            staged._attachedHost = null;
            staged.Dispose();
        }
    }

    private Al.AetherlightSystemBridge DetachSystem()
    {
        Al.AetherlightSystemBridge sys = _system;
        _system = null;
        return sys;
    }

    private void AdoptStateFrom(AetherlightTickBridge source)
    {
        ClearAllCaches();
        foreach (var kvp in source._actorSubjects) _actorSubjects.Add(kvp.Key, kvp.Value);
        foreach (var kvp in source._officeInstitutions) _officeInstitutions.Add(kvp.Key, kvp.Value);
        foreach (var kvp in source._officeIncumbents) _officeIncumbents.Add(kvp.Key, kvp.Value);
        foreach (var kvp in source._officeInstToOfficeKey) _officeInstToOfficeKey.Add(kvp.Key, kvp.Value);
        foreach (var kvp in source._officeCivicNames) _officeCivicNames.Add(kvp.Key, kvp.Value);
        foreach (var kvp in source._officeCells) _officeCells.Add(kvp.Key, kvp.Value);
        foreach (var kvp in source._placeEntities) _placeEntities.Add(kvp.Key, kvp.Value);
        foreach (var kvp in source._entityToPlace) _entityToPlace.Add(kvp.Key, kvp.Value);
        foreach (var kvp in source._placeCells) _placeCells.Add(kvp.Key, kvp.Value);
        foreach (var kvp in source._cellPlaces) _cellPlaces.Add(kvp.Key, kvp.Value);
        foreach (var kvp in source._entityToCell) _entityToCell.Add(kvp.Key, kvp.Value);
        foreach (var kvp in source._cellIncumbentCounts) _cellIncumbentCounts.Add(kvp.Key, kvp.Value);
        foreach (var kvp in source._stationAuthorityHolders) _stationAuthorityHolders.Add(kvp.Key, kvp.Value);
        foreach (var kvp in source._placeOwners) _placeOwners.Add(kvp.Key, kvp.Value);
        foreach (var kvp in source._affordancesByKind) _affordancesByKind.Add(kvp.Key, kvp.Value);
        foreach (var item in source._bridgeOrderAffordanceIds) _bridgeOrderAffordanceIds.Add(item);
        foreach (var item in source._seenOrderIds) _seenOrderIds.Add(item);
        foreach (var item in source._seenCommitmentKeys) _seenCommitmentKeys.Add(item);
        foreach (var kvp in source._commitments) _commitments.Add(kvp.Key, kvp.Value);
        foreach (var kvp in source._commitmentsByAlKey) _commitmentsByAlKey.Add(kvp.Key, kvp.Value);
        foreach (var kvp in source._pendingTransfers) _pendingTransfers.Add(kvp.Key, kvp.Value);
        foreach (var kvp in source._pendingSettlements) _pendingSettlements.Add(kvp.Key, kvp.Value);
        foreach (var item in source._pendingSettlementCommitments) _pendingSettlementCommitments.Add(item);
        foreach (var item in source._seenRecordIds) _seenRecordIds.Add(item);
        foreach (var kvp in source._recordsByFactImportKey) _recordsByFactImportKey.Add(kvp.Key, kvp.Value);
        _admittedProofs.AddRange(source._admittedProofs);
    }

    public long? TryGetCommitmentEscrow(Nj.CommitmentKey commitment)
    {
        EnsureNotDisposed();
        if (_commitments.TryGetValue(commitment, out TrackedCommitment tracked))
        {
            return tracked.Record.EscrowAmount;
        }

        return null;
    }

    public bool TryGetCommitment(Nj.CommitmentKey commitment, out Nj.CommitmentRecord record)
    {
        EnsureNotDisposed();
        if (_commitments.TryGetValue(commitment, out TrackedCommitment tracked))
        {
            record = tracked.Record;
            return true;
        }

        record = null;
        return false;
    }

    internal bool HasSeenRecordId(Nj.RecordId id)
    {
        EnsureNotDisposed();
        return _seenRecordIds.Contains(id);
    }

    public IReadOnlyDictionary<Nj.RecordId, Nj.StrategicRecord> SnapshotRecords()
    {
        EnsureNotDisposed();
        EnsureNotInAdmit();
        var snapshot = new SortedDictionary<Nj.RecordId, Nj.StrategicRecord>();
        foreach (Nj.StrategicRecord record in _recordsByFactImportKey.Values)
        {
            snapshot[record.Id] = record;
        }

        return snapshot;
    }

    public byte[] Export()
    {
        EnsureNotDisposed();
        EnsureNotInAdmit();
        return _attachedHost != null ? _attachedHost.ExportJournal() : _system.Export();
    }

    public Al.DeltaBatch PullDeltas(ulong fromRevision, uint maxCommits = 512)
    {
        EnsureNotDisposed();
        EnsureNotInAdmit();
        return PullDeltasInternal(fromRevision, maxCommits);
    }

    public ulong ComputeStateDigest()
    {
        EnsureNotDisposed();
        EnsureNotInAdmit();
        return FoldHeadStateDigest(Observer.GetHead().StateDigest);
    }

    public Nj.AuthorityTickResult Admit(
        Nj.OrderAdmitter admitter,
        Nj.TickMinutes tickSpan,
        IReadOnlyList<Nj.StrategicRecord> factsOut,
        IReadOnlyDictionary<Nj.OfficeKey, Nj.IStrategicBrain> brainsByOffice)
    {
        EnsureNotDisposed();
        if (_inAdmit) throw new InvalidOperationException("Re-entrant call to AetherlightTickBridge.Admit is forbidden.");
        if (admitter == null) throw new ArgumentNullException(nameof(admitter));
        if (factsOut == null) throw new ArgumentNullException(nameof(factsOut));
        if (brainsByOffice == null) throw new ArgumentNullException(nameof(brainsByOffice));
        if (tickSpan.Value < Nj.TickMinutes.MinValue || tickSpan.Value > Nj.TickMinutes.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(tickSpan), tickSpan.Value, "TickSpan out of range.");
        }

        long nextTick = checked(_logicalTick + 1);
        Nj.FictionalMinutes nextNow = _now.Add(tickSpan);

        if (admitter.Tick != nextTick)
        {
            throw new ArgumentException($"OrderAdmitter.Tick ({admitter.Tick}) does not match expected next tick ({nextTick}).", nameof(admitter));
        }

        if (admitter.Now != nextNow)
        {
            throw new ArgumentException($"OrderAdmitter.Now ({admitter.Now}) does not match expected next Now ({nextNow}).", nameof(admitter));
        }

        var validatedBrains = new SortedDictionary<Nj.OfficeKey, Nj.IStrategicBrain>();
        foreach (KeyValuePair<Nj.OfficeKey, Nj.IStrategicBrain> kvp in brainsByOffice)
        {
            if (kvp.Key.IsEmpty) throw new ArgumentException("OfficeKey cannot be empty.", nameof(brainsByOffice));
            if (kvp.Value == null) throw new ArgumentException($"Brain for office '{kvp.Key}' cannot be null.", nameof(brainsByOffice));
            validatedBrains.Add(kvp.Key, kvp.Value);
        }

        _inAdmit = true;
        try
        {
            var appliedTransfers = new List<Nj.OwnershipTransferApplied>();
            var appliedTransitions = new List<Nj.CommitmentTransitionApplied>();

            // 1. Ingest sorted F_k into DeclareFactsBatch + handle OwnershipChanged / DeliveryReceipt
            IngestFactsOut(factsOut, nextNow, appliedTransfers, appliedTransitions);

            // 2. AdvanceTime & expire unconsumed 1-tick pending transfers/settlements
            Al.SubmitReceipt advanceReceipt = SubmitCommand(Al.NarrativeCommand.AdvanceTime((uint)tickSpan.Value));
            string latestStateDigest = advanceReceipt.ResultingStateDigest;
            ExpireUnconsumedPendingEntries(nextTick);

            // 3. Invoke registered offices in OfficeKey order with strictly observer-derived StrategicFactsView
            var deniedOrders = new List<Nj.DeniedOrder>();
            var candidates = new List<CandidateOrder>();
            bool trackRetention = _recordsByFactImportKey.Count > _maxRetainedStrategicRecordsPerOffice;
            HashSet<Al.ImportKey> candidatePrunedKeys = null;
            HashSet<Al.ImportKey> stillKnownKeys = trackRetention ? new HashSet<Al.ImportKey>() : null;
            List<Nj.OfficeKey> nonBrainOffices = null;

            foreach (KeyValuePair<Nj.OfficeKey, Al.SubjectId> kvp in _officeInstitutions)
            {
                Nj.OfficeKey office = kvp.Key;
                Al.SubjectId officeInstId = kvp.Value;
                if (!validatedBrains.TryGetValue(office, out Nj.IStrategicBrain brain))
                {
                    if (trackRetention)
                    {
                        (nonBrainOffices ??= new List<Nj.OfficeKey>()).Add(office);
                    }
                    continue;
                }

                Nj.CellKey cell = _officeCells[office];
                Al.SubjectId incumbentId = _officeIncumbents[office];
                Al.SubjectId factionInstId = _actorSubjects[office.Institution];

                Al.ObserverSnapshot incumbentSnap = Observer.GetKnowledge(incumbentId);
                Al.ObserverSnapshot factionSnap = Observer.GetKnowledge(factionInstId);

                var delegatedSet = new SortedSet<Nj.PlaceKey>();
                for (int i = 0; i < incumbentSnap.OfficesHeld.Count; i++)
                {
                    Al.OfficeView ov = incumbentSnap.OfficesHeld[i];
                    if (ov.Institution != officeInstId)
                    {
                        continue;
                    }

                    for (int g = 0; g < ov.Authority.Count; g++)
                    {
                        if (ov.Authority[g].Over is Al.AuthorityTarget.PlaceSubtreeTarget pst &&
                            _entityToPlace.TryGetValue(pst.Id, out Nj.PlaceKey delegatedPlace))
                        {
                            delegatedSet.Add(delegatedPlace);
                        }
                    }
                }

                var delegatedList = new Nj.PlaceKey[delegatedSet.Count];
                delegatedSet.CopyTo(delegatedList);

                var knowledgeList = ExtractAndPruneOfficeStrategicRecords(
                    incumbentId,
                    cell,
                    incumbentSnap,
                    ref candidatePrunedKeys,
                    stillKnownKeys,
                    ref latestStateDigest);

                var activeCommitments = new List<Nj.CommitmentRecord>(factionSnap.CommitmentsOwedBySelf.Count);
                for (int i = 0; i < factionSnap.CommitmentsOwedBySelf.Count; i++)
                {
                    Al.CommitmentView cv = factionSnap.CommitmentsOwedBySelf[i];
                    if (_commitmentsByAlKey.TryGetValue(cv.Key, out Nj.CommitmentKey njCk) &&
                        _commitments.TryGetValue(njCk, out TrackedCommitment tracked) &&
                        tracked.Record.Status == Nj.CommitmentStatus.Active)
                    {
                        activeCommitments.Add(tracked.Record);
                    }
                }

                var factsView = new Nj.StrategicFactsView(
                    nextTick,
                    nextNow,
                    office.Institution,
                    office,
                    cell,
                    delegatedList,
                    knowledgeList,
                    activeCommitments);

                IReadOnlyList<Nj.StrategicOrderDraft> drafts = brain.Decide(factsView);
                if (drafts == null)
                {
                    throw new ArgumentException($"Brain '{brain.BrainKind}' for office '{office}' returned null drafts.");
                }

                var delegatedHashSet = new HashSet<Nj.PlaceKey>(delegatedList);
                for (int i = 0; i < drafts.Count; i++)
                {
                    Nj.StrategicOrderDraft draft = drafts[i];
                    if (draft == null)
                    {
                        throw new ArgumentException($"Brain '{brain.BrainKind}' for office '{office}' returned null draft element at {i}.");
                    }

                    candidates.Add(new CandidateOrder(
                        office,
                        cell,
                        incumbentId,
                        factionInstId,
                        delegatedList,
                        delegatedHashSet,
                        draft,
                        DigestOf(draft)));
                }
            }

            if (nonBrainOffices != null)
            {
                for (int i = 0; i < nonBrainOffices.Count; i++)
                {
                    Nj.OfficeKey office = nonBrainOffices[i];
                    Al.SubjectId incumbentId = _officeIncumbents[office];
                    Al.ObserverSnapshot incumbentSnap = Observer.GetKnowledge(incumbentId);
                    ExtractAndPruneOfficeStrategicRecords(
                        incumbentId,
                        _officeCells[office],
                        incumbentSnap,
                        ref candidatePrunedKeys,
                        stillKnownKeys,
                        ref latestStateDigest);
                }
            }

            if (candidatePrunedKeys != null && stillKnownKeys != null)
            {
                foreach (Al.ImportKey prunedKey in candidatePrunedKeys)
                {
                    if (!stillKnownKeys.Contains(prunedKey))
                    {
                        _recordsByFactImportKey.Remove(prunedKey);
                    }
                }
            }

            // Unknown offices are never invoked and emit UnknownOffice denials
            foreach (KeyValuePair<Nj.OfficeKey, Nj.IStrategicBrain> kvp in validatedBrains)
            {
                if (!_officeInstitutions.ContainsKey(kvp.Key))
                {
                    deniedOrders.Add(new Nj.DeniedOrder(
                        nextTick,
                        kvp.Key.Institution,
                        kvp.Key,
                        null,
                        null,
                        null,
                        Nj.OrderDenialReason.UnknownOffice,
                        "Office is not registered on this authority bridge."));
                }
            }

            // Canonical sort by (invokingOffice, draft.Id, DigestOf(draft))
            candidates.Sort((a, b) =>
            {
                int cmp = a.InvokingOffice.CompareTo(b.InvokingOffice);
                if (cmp != 0) return cmp;
                cmp = a.Draft.Id.CompareTo(b.Draft.Id);
                if (cmp != 0) return cmp;
                return a.DraftDigest.CompareTo(b.DraftDigest);
            });

            // 4. Pre-validate & Submit(Act) + CreateCommitment
            EvaluateAndAdmitOrders(
                nextTick,
                nextNow,
                candidates,
                admitter,
                deniedOrders,
                ref latestStateDigest);

            deniedOrders.Sort();
            admitter.Close();

            _logicalTick = nextTick;
            _now = nextNow;

            ulong authorityDigest = FoldHeadStateDigest(latestStateDigest);
            return new Nj.AuthorityTickResult(
                nextTick,
                nextNow,
                authorityDigest,
                deniedOrders,
                appliedTransfers,
                appliedTransitions);
        }
        finally
        {
            _inAdmit = false;
        }
    }

    private void IngestFactsOut(
        IReadOnlyList<Nj.StrategicRecord> factsOut,
        Nj.FictionalMinutes nextNow,
        List<Nj.OwnershipTransferApplied> appliedTransfers,
        List<Nj.CommitmentTransitionApplied> appliedTransitions)
    {
        var shortageOfficesThisTick = new HashSet<Nj.OfficeKey>();
        if (factsOut.Count > 0)
        {
            var sorted = new List<Nj.StrategicRecord>(factsOut.Count);
            var batchIds = new HashSet<Nj.RecordId>(factsOut.Count);
            for (int i = 0; i < factsOut.Count; i++)
            {
                Nj.StrategicRecord record = factsOut[i];
                if (record == null)
                {
                    throw new ArgumentException($"factsOut cannot contain null elements (index {i}).", nameof(factsOut));
                }

                if (record.Id.IsEmpty)
                {
                    throw new ArgumentException($"factsOut[{i}] has an empty RecordId.", nameof(factsOut));
                }

                string recordIdTextCheck = record.Id.ToString();
                if (Al.AetherlightRunHost.IsTacticalEconomyRecordKey(recordIdTextCheck))
                {
                    throw new ArgumentException(
                        $"RecordId '{recordIdTextCheck}' collides with tactical economy record key prefixes.",
                        nameof(factsOut));
                }

                if (!batchIds.Add(record.Id))
                {
                    throw new ArgumentException($"Duplicate RecordId '{record.Id}' in factsOut.", nameof(factsOut));
                }

                if (_seenRecordIds.Contains(record.Id))
                {
                    throw new ArgumentException($"RecordId '{record.Id}' has already been ingested.", nameof(factsOut));
                }

                if (record.Id.IssuedAt > nextNow || record.OriginalIssuedAt > record.Id.IssuedAt)
                {
                    throw new ArgumentOutOfRangeException(nameof(factsOut), $"Record '{record.Id}' timestamp exceeds nextNow ({nextNow}).");
                }

                if (!_placeEntities.ContainsKey(record.Id.IssuerPlace) || !_cellPlaces.ContainsKey(record.Cell))
                {
                    throw new ArgumentException($"Record '{record.Id}' references unknown IssuerPlace '{record.Id.IssuerPlace}' or Cell '{record.Cell}'.", nameof(factsOut));
                }

                sorted.Add(record);
            }

            sorted.Sort((a, b) => a.Id.CompareTo(b.Id));

            // Chunk DeclareFactsBatch by ALL 3 kernel caps: decls<=64, ops<=128, evidence<=64.
            var batchItems = new List<Al.FactBatchItem>(MaxFactsBatchSize);
            int batchOps = 0;
            int batchEvidence = 0;

            for (int i = 0; i < sorted.Count; i++)
            {
                Nj.StrategicRecord record = sorted[i];
                string recordIdText = record.Id.ToString();
                var factKey = Al.FactKey.EconomyRecord(recordIdText);
                var importKey = new Al.ImportKey(RecordFactSchema, recordIdText);

                Al.FactBatchStanding standing;
                IReadOnlyList<string> evidence = null;
                if (!record.IsCarriedCopy &&
                    (record.Source.Kind == Nj.KnowledgeSourceKind.Witnessed ||
                     record.Source.Kind == Nj.KnowledgeSourceKind.Evidenced))
                {
                    string ev = $"njordr:{recordIdText}";
                    standing = Al.FactBatchStanding.Canonical(ev);
                    evidence = new[] { ev };
                }
                else if (record.Source.By.HasValue && _actorSubjects.TryGetValue(record.Source.By.Value, out Al.SubjectId claimerId))
                {
                    standing = Al.FactBatchStanding.Claimed(claimerId);
                }
                else
                {
                    standing = Al.FactBatchStanding.Ruled;
                }

                Al.EntityId cellPlaceId = _cellPlaces[record.Cell];
                Al.EntityId? witnessAt = _cellIncumbentCounts.TryGetValue(cellPlaceId, out int incCount) && incCount >= 1
                    ? cellPlaceId
                    : (Al.EntityId?)null;

                int itemOps = witnessAt.HasValue ? 1 : 0;
                int itemEvidence = evidence != null ? evidence.Count : 0;

                if (batchItems.Count > 0 &&
                    (batchItems.Count + 1 > MaxFactsBatchSize ||
                     batchOps + itemOps > MaxFactsBatchOps ||
                     batchEvidence + itemEvidence > MaxFactsBatchEvidence))
                {
                    SubmitCommand(Al.NarrativeCommand.DeclareFactsBatch(batchItems));
                    batchItems.Clear();
                    batchOps = 0;
                    batchEvidence = 0;
                }

                bool isOwnShortage = !record.IsCarriedCopy &&
                    record.Payload is Nj.ShortageRecord &&
                    _placeOwners.TryGetValue(record.Id.IssuerPlace, out Nj.ActorKey ownerActor);

                Al.SubjectId? shortageIncumbentId = null;
                if (isOwnShortage)
                {
                    Nj.OfficeKey ownerOffice = AetheriaNjordrWorld.OfficeKeyFor(ownerActor, record.Cell);
                    if (_officeInstitutions.ContainsKey(ownerOffice))
                    {
                        shortageOfficesThisTick.Add(ownerOffice);
                        if (_officeIncumbents.TryGetValue(ownerOffice, out Al.SubjectId incId))
                        {
                            shortageIncumbentId = incId;
                        }
                    }
                }

                string factLabel = shortageIncumbentId.HasValue
                    ? $"econ-Shortage:{shortageIncumbentId.Value.Value:D}"
                    : $"econ-{record.Payload.Kind}";

                batchItems.Add(new Al.FactBatchItem(
                    label: factLabel,
                    statement: new Al.Statement(DescribeRecordNonNumeric(record.Payload.Kind)),
                    standing: standing,
                    confidence: MapConfidence(record.Confidence),
                    handle: new Al.DraftHandle($"rec_{i}"),
                    key: factKey,
                    evidence: evidence,
                    witnessAt: witnessAt));
                batchOps += itemOps;
                batchEvidence += itemEvidence;

                _seenRecordIds.Add(record.Id);
                if (witnessAt.HasValue)
                {
                    _recordsByFactImportKey[importKey] = record;
                }
            }

            if (batchItems.Count > 0)
            {
                SubmitCommand(Al.NarrativeCommand.DeclareFactsBatch(batchItems));
            }

            // Process OwnershipChanged and DeliveryReceipt records in sorted RecordId order
            HashSet<Nj.OrderId> consumedSettlementOrders = null;
            for (int i = 0; i < sorted.Count; i++)
            {
                Nj.StrategicRecord record = sorted[i];
                if (record.IsCarriedCopy)
                {
                    continue;
                }

                if (record.Payload is Nj.OwnershipChangedRecord ownership)
                {
                    ReconcileOwnershipChanged(record, ownership, appliedTransfers);
                }
                else if (record.Payload is Nj.DeliveryReceiptRecord receipt)
                {
                    consumedSettlementOrders ??= new HashSet<Nj.OrderId>();
                    ReconcileDeliveryReceipt(record, receipt, consumedSettlementOrders, appliedTransitions);
                }
            }
        }

        // Update strategic squeeze pressure per affected side office (bounded 0..4u, no unpersisted mirrors).
        foreach (KeyValuePair<Nj.OfficeKey, Al.SubjectId> kvp in _officeInstitutions)
        {
            Nj.OfficeKey officeKey = kvp.Key;
            Al.SubjectId officeInstId = kvp.Value;
            Al.SubjectId incumbentId = _officeIncumbents[officeKey];
            Al.DependencyTarget depTarget = Al.DependencyTarget.Subject(officeInstId);
            Al.PressureSource pressureSource = Al.PressureSource.Dependency(depTarget);

            if (shortageOfficesThisTick.Contains(officeKey))
            {
                if (!HasDependencyInternal(incumbentId, depTarget))
                {
                    SubmitCommand(Al.NarrativeCommand.BindDependency(incumbentId, depTarget));
                }

                uint curPressure = GetPressureInternal(incumbentId, pressureSource);
                if (curPressure < MaxStrategicSqueezePressure)
                {
                    uint delta = Math.Min(1u, MaxStrategicSqueezePressure - curPressure);
                    SubmitCommand(Al.NarrativeCommand.AdvancePressure(pressureSource, incumbentId, delta));
                }
            }
            else
            {
                uint curPressure = GetPressureInternal(incumbentId, pressureSource);
                if (curPressure > 0u)
                {
                    SubmitCommand(Al.NarrativeCommand.ReducePressure(pressureSource, incumbentId, 1u));
                }
            }
        }
    }

    private void ReconcileOwnershipChanged(
        Nj.StrategicRecord record,
        Nj.OwnershipChangedRecord ownership,
        List<Nj.OwnershipTransferApplied> appliedTransfers)
    {
        if (record.Source.Kind != Nj.KnowledgeSourceKind.Witnessed &&
            record.Source.Kind != Nj.KnowledgeSourceKind.Evidenced)
        {
            throw new ArgumentException($"OwnershipChanged record '{record.Id}' must use Witnessed or Evidenced source.", nameof(record));
        }

        if (!_placeCells.TryGetValue(ownership.Place, out Nj.CellKey placeCell) || placeCell != record.OriginCell)
        {
            throw new ArgumentException($"OwnershipChanged record '{record.Id}' OriginCell mismatch.", nameof(record));
        }

        Al.EntityId stationPlaceId = _placeEntities[ownership.Place];

        if (!ownership.PreviousOwner.HasValue)
        {
            if (_stationAuthorityHolders.ContainsKey(stationPlaceId))
            {
                throw new ArgumentException($"Genesis OwnershipChanged for '{ownership.Place}' rejected because authority is already held.", nameof(record));
            }

            Nj.OfficeKey? assigned = GrantAuthorityToCellOffice(stationPlaceId, ownership.Place, ownership.NewOwner, placeCell, explicitOffice: null);
            appliedTransfers.Add(new Nj.OwnershipTransferApplied(
                record.Id,
                ownership.Place,
                null,
                ownership.NewOwner,
                null,
                assigned));
            return;
        }

        Nj.OrderId causeOrder = ownership.CauseOrder!.Value;
        if (!_pendingTransfers.TryGetValue(causeOrder, out PendingTransfer pending))
        {
            throw new ArgumentException($"OwnershipChanged record '{record.Id}' CauseOrder '{causeOrder}' is not an unconsumed pending transfer.", nameof(record));
        }

        if (pending.Place != ownership.Place ||
            pending.NewOwner != ownership.NewOwner ||
            pending.Actor != ownership.PreviousOwner.Value)
        {
            throw new ArgumentException($"OwnershipChanged record '{record.Id}' does not match pending transfer '{causeOrder}'.", nameof(record));
        }

        _pendingTransfers.Remove(causeOrder);

        // Revoke 8 kinds from old holder ONLY if present in _stationAuthorityHolders (no NPC NoOperationEffect)
        if (_stationAuthorityHolders.TryGetValue(stationPlaceId, out Al.SubjectId oldOfficeInst))
        {
            if (ownership.PreviousOwner.Value != ownership.NewOwner &&
                _actorSubjects.TryGetValue(ownership.NewOwner, out Al.SubjectId newOwnerSubj))
            {
                Nj.OfficeKey oldOffice = AetheriaNjordrWorld.OfficeKeyFor(ownership.PreviousOwner.Value, placeCell);
                if (_officeIncumbents.TryGetValue(oldOffice, out Al.SubjectId oldIncumbent))
                {
                    Al.PressureSource aggressorSource = Al.PressureSource.Subject(newOwnerSubj);
                    uint cur = GetPressureInternal(oldIncumbent, aggressorSource);
                    uint actualBy = cur >= MaxStrategicSqueezePressure
                        ? 0u
                        : Math.Min(2u, MaxStrategicSqueezePressure - cur);
                    if (actualBy > 0u)
                    {
                        SubmitCommand(Al.NarrativeCommand.AdvancePressure(aggressorSource, oldIncumbent, actualBy));
                    }
                }
            }

            for (int k = 0; k < WiredAuthorityKinds.Length; k++)
            {
                SubmitCommand(Al.NarrativeCommand.RevokeAuthority(
                    oldOfficeInst,
                    WiredAuthorityKinds[k],
                    Al.AuthorityTarget.PlaceSubtree(stationPlaceId)));
            }

            _stationAuthorityHolders.Remove(stationPlaceId);
            _placeOwners.Remove(ownership.Place);
        }

        Nj.OfficeKey? assignedOffice = GrantAuthorityToCellOffice(
            stationPlaceId,
            ownership.Place,
            ownership.NewOwner,
            placeCell,
            pending.ReceivingOffice);

        appliedTransfers.Add(new Nj.OwnershipTransferApplied(
            record.Id,
            ownership.Place,
            ownership.PreviousOwner,
            ownership.NewOwner,
            causeOrder,
            assignedOffice));
    }

    private Nj.OfficeKey? GrantAuthorityToCellOffice(
        Al.EntityId stationPlaceId,
        Nj.PlaceKey place,
        Nj.ActorKey newOwner,
        Nj.CellKey cell,
        Nj.OfficeKey? explicitOffice)
    {
        Nj.OfficeKey targetOffice = explicitOffice ?? AetheriaNjordrWorld.OfficeKeyFor(newOwner, cell);
        if (targetOffice.Institution != newOwner ||
            !_officeCells.TryGetValue(targetOffice, out Nj.CellKey officeCell) ||
            officeCell != cell ||
            !_officeInstitutions.TryGetValue(targetOffice, out Al.SubjectId newOfficeInst))
        {
            return null;
        }

        for (int k = 0; k < WiredAuthorityKinds.Length; k++)
        {
            SubmitCommand(Al.NarrativeCommand.GrantAuthority(
                newOfficeInst,
                WiredAuthorityKinds[k],
                Al.AuthorityTarget.PlaceSubtree(stationPlaceId)));
        }

        _stationAuthorityHolders[stationPlaceId] = newOfficeInst;
        _placeOwners[place] = newOwner;
        return targetOffice;
    }

    private void ReconcileDeliveryReceipt(
        Nj.StrategicRecord record,
        Nj.DeliveryReceiptRecord receipt,
        HashSet<Nj.OrderId> consumedSettlementOrders,
        List<Nj.CommitmentTransitionApplied> appliedTransitions)
    {
        if (consumedSettlementOrders.Contains(receipt.Order))
        {
            throw new ArgumentException($"Duplicate same-tick settlement DeliveryReceipt '{record.Id}' for OrderId '{receipt.Order}'.", nameof(record));
        }

        if (!_pendingSettlements.TryGetValue(receipt.Order, out PendingSettlement pending))
        {
            return;
        }

        if (record.Source.Kind != Nj.KnowledgeSourceKind.Witnessed &&
            record.Source.Kind != Nj.KnowledgeSourceKind.Evidenced)
        {
            throw new ArgumentException($"Settlement DeliveryReceipt '{record.Id}' must use Witnessed or Evidenced source.", nameof(record));
        }

        if (record.OriginCell != pending.OriginCell || record.Id.IssuerPlace != pending.Place)
        {
            throw new ArgumentException($"Settlement DeliveryReceipt '{record.Id}' OriginCell/IssuerPlace mismatch.", nameof(record));
        }

        if (!receipt.Commitment.HasValue || receipt.Commitment.Value != pending.Commitment)
        {
            throw new ArgumentException($"Settlement DeliveryReceipt '{record.Id}' must specify matching Commitment '{pending.Commitment}'.", nameof(record));
        }

        // Single-use consumption (always consumed so failed settlements can be retried)
        _pendingSettlements.Remove(receipt.Order);
        _pendingSettlementCommitments.Remove(pending.Commitment);
        consumedSettlementOrders.Add(receipt.Order);

        if (!receipt.Succeeded)
        {
            // Leave commitment Active in both Aetherlight and bridge caches for retry
            return;
        }

        if (!_commitments.TryGetValue(pending.Commitment, out TrackedCommitment tracked) ||
            tracked.Record.Status != Nj.CommitmentStatus.Active)
        {
            throw new InvalidOperationException($"Pending settlement commitment '{pending.Commitment}' is not Active.");
        }

        Al.SubjectId factionInstId = _actorSubjects[pending.Commitment.Promisor];
        SubmitCommand(Al.NarrativeCommand.DischargeCommitment(factionInstId, tracked.AlKey));

        Nj.CommitmentRecord oldRec = tracked.Record;
        tracked.Record = new Nj.CommitmentRecord(
            oldRec.Key,
            oldRec.Kind,
            oldRec.Counterparty,
            oldRec.DueAt,
            oldRec.Period,
            oldRec.Dormancy,
            oldRec.DormancyRecipient,
            oldRec.EscrowAmount,
            oldRec.EscrowCell,
            pending.FinalStatus);

        appliedTransitions.Add(new Nj.CommitmentTransitionApplied(
            pending.Commitment,
            pending.FinalStatus,
            pending.OrderId,
            record.Id));
    }

    private void ExpireUnconsumedPendingEntries(long currentTick)
    {
        if (_pendingTransfers.Count > 0)
        {
            var expiredTransfers = new List<Nj.OrderId>();
            foreach (KeyValuePair<Nj.OrderId, PendingTransfer> kvp in _pendingTransfers)
            {
                if (kvp.Value.AdmittedTick < currentTick)
                {
                    expiredTransfers.Add(kvp.Key);
                }
            }

            for (int i = 0; i < expiredTransfers.Count; i++)
            {
                _pendingTransfers.Remove(expiredTransfers[i]);
            }
        }

        if (_pendingSettlements.Count > 0)
        {
            var expiredSettlements = new List<PendingSettlement>();
            foreach (PendingSettlement ps in _pendingSettlements.Values)
            {
                if (ps.AdmittedTick < currentTick)
                {
                    expiredSettlements.Add(ps);
                }
            }

            for (int i = 0; i < expiredSettlements.Count; i++)
            {
                _pendingSettlements.Remove(expiredSettlements[i].OrderId);
                _pendingSettlementCommitments.Remove(expiredSettlements[i].Commitment);
            }
        }
    }

    private void EvaluateAndAdmitOrders(
        long nextTick,
        Nj.FictionalMinutes nextNow,
        List<CandidateOrder> candidates,
        Nj.OrderAdmitter admitter,
        List<Nj.DeniedOrder> deniedOrders,
        ref string latestStateDigest)
    {
        var sameTickPostedCommitments = new HashSet<Nj.CommitmentKey>();

        for (int i = 0; i < candidates.Count; i++)
        {
            CandidateOrder c = candidates[i];
            Nj.OfficeKey invokingOffice = c.InvokingOffice;
            Nj.StrategicOrderDraft draft = c.Draft;

            // 1. UnknownOffice (defensive)
            if (!_officeInstitutions.TryGetValue(invokingOffice, out Al.SubjectId officeInstId))
            {
                deniedOrders.Add(MakeDenial(nextTick, invokingOffice, draft, Nj.OrderDenialReason.UnknownOffice, "Unknown office."));
                continue;
            }

            // 2. OfficeMismatch
            if (draft.Id.Office != invokingOffice || draft.Commitment.Promisor != invokingOffice.Institution)
            {
                deniedOrders.Add(MakeDenial(
                    nextTick,
                    invokingOffice,
                    draft,
                    Nj.OrderDenialReason.OfficeMismatch,
                    $"Draft office '{draft.Id.Office}' does not match invoking office '{invokingOffice}'."));
                continue;
            }

            // 3. WrongOrderKind
            if (!_affordancesByKind.TryGetValue(draft.Payload.Kind, out Al.AffordanceId affordanceId))
            {
                deniedOrders.Add(MakeDenial(
                    nextTick,
                    invokingOffice,
                    draft,
                    Nj.OrderDenialReason.WrongOrderKind,
                    $"OrderKind '{draft.Payload.Kind}' is not wired for Aetherlight admission."));
                continue;
            }

            // 4. OutsideJurisdiction
            if (!draft.Payload.ScopePlace.HasValue ||
                !_placeEntities.TryGetValue(draft.Payload.ScopePlace.Value, out Al.EntityId targetPlaceId) ||
                !c.DelegatedPlaceSet.Contains(draft.Payload.ScopePlace.Value))
            {
                deniedOrders.Add(MakeDenial(
                    nextTick,
                    invokingOffice,
                    draft,
                    Nj.OrderDenialReason.OutsideJurisdiction,
                    $"Place '{draft.Payload.ScopePlace}' is not delegated to office '{invokingOffice}'."));
                continue;
            }

            // 5-6. PostObligation pre-validation (matches both Njordr and Aetherlight CreateCommitment rules before Submit(Act))
            if (draft.Payload is Nj.PostObligationOrder post)
            {
                if (post.DueAt <= nextNow)
                {
                    deniedOrders.Add(MakeDenial(
                        nextTick,
                        invokingOffice,
                        draft,
                        Nj.OrderDenialReason.InvalidOrder,
                        $"PostObligation DueAt ({post.DueAt}) must strictly exceed Now ({nextNow}) for Aetherlight CreateCommitment."));
                    continue;
                }

                if (post.CommitmentKind == Nj.CommitmentKind.Goal && post.Counterparty.HasValue)
                {
                    deniedOrders.Add(MakeDenial(
                        nextTick,
                        invokingOffice,
                        draft,
                        Nj.OrderDenialReason.InvalidOrder,
                        "Goal commitments cannot specify a Counterparty in Aetherlight."));
                    continue;
                }

                if ((post.CommitmentKind == Nj.CommitmentKind.Routine) != post.Period.HasValue)
                {
                    deniedOrders.Add(MakeDenial(
                        nextTick,
                        invokingOffice,
                        draft,
                        Nj.OrderDenialReason.InvalidOrder,
                        "Routine commitments require a Period and non-Routine commitments forbid one."));
                    continue;
                }

                if (post.Counterparty.HasValue)
                {
                    if (post.Counterparty.Value == invokingOffice.Institution)
                    {
                        deniedOrders.Add(MakeDenial(
                            nextTick,
                            invokingOffice,
                            draft,
                            Nj.OrderDenialReason.InvalidOrder,
                            "PostObligation Counterparty cannot equal Promisor."));
                        continue;
                    }

                    if (!_actorSubjects.ContainsKey(post.Counterparty.Value))
                    {
                        deniedOrders.Add(MakeDenial(
                            nextTick,
                            invokingOffice,
                            draft,
                            Nj.OrderDenialReason.InvalidOrder,
                            $"PostObligation Counterparty '{post.Counterparty.Value}' is unknown."));
                        continue;
                    }
                }

                if (post.Dormancy == Nj.DormancyPolicy.TransferToInstitution &&
                    (!post.DormancyRecipient.HasValue || !HasRegisteredInstitutionalOffice(post.DormancyRecipient.Value)))
                {
                    deniedOrders.Add(MakeDenial(
                        nextTick,
                        invokingOffice,
                        draft,
                        Nj.OrderDenialReason.InvalidOrder,
                        $"TransferToInstitution recipient '{post.DormancyRecipient}' has no registered institutional office."));
                    continue;
                }

                string statementText = FormatCommitmentStatement(draft.Commitment);
                if (string.IsNullOrWhiteSpace(statementText) || statementText.Trim() != statementText)
                {
                    deniedOrders.Add(MakeDenial(
                        nextTick,
                        invokingOffice,
                        draft,
                        Nj.OrderDenialReason.InvalidOrder,
                        "Commitment statement is not canonical trimmed text."));
                    continue;
                }
            }

            // 7. TransferOwnership pre-validation
            if (draft.Payload is Nj.TransferOwnershipOrder transfer)
            {
                if (transfer.NewOwner == invokingOffice.Institution)
                {
                    deniedOrders.Add(MakeDenial(
                        nextTick,
                        invokingOffice,
                        draft,
                        Nj.OrderDenialReason.InvalidOrder,
                        "TransferOwnership NewOwner cannot equal current owner institution."));
                    continue;
                }

                if (!_actorSubjects.ContainsKey(transfer.NewOwner))
                {
                    deniedOrders.Add(MakeDenial(
                        nextTick,
                        invokingOffice,
                        draft,
                        Nj.OrderDenialReason.InvalidOrder,
                        $"TransferOwnership NewOwner '{transfer.NewOwner}' is unknown."));
                    continue;
                }

                if (transfer.ReceivingOffice.HasValue)
                {
                    Nj.OfficeKey recvOffice = transfer.ReceivingOffice.Value;
                    if (!_officeInstitutions.ContainsKey(recvOffice))
                    {
                        deniedOrders.Add(MakeDenial(
                            nextTick,
                            invokingOffice,
                            draft,
                            Nj.OrderDenialReason.UnknownOffice,
                            $"TransferOwnership ReceivingOffice '{recvOffice}' is not registered."));
                        continue;
                    }

                    if (recvOffice.Institution != transfer.NewOwner)
                    {
                        deniedOrders.Add(MakeDenial(
                            nextTick,
                            invokingOffice,
                            draft,
                            Nj.OrderDenialReason.InvalidOrder,
                            $"TransferOwnership ReceivingOffice '{recvOffice}' institution does not match NewOwner '{transfer.NewOwner}'."));
                        continue;
                    }

                    if (!_officeCells.TryGetValue(recvOffice, out Nj.CellKey recvCell) ||
                        !_placeCells.TryGetValue(transfer.Place, out Nj.CellKey transferPlaceCell) ||
                        recvCell != transferPlaceCell)
                    {
                        deniedOrders.Add(MakeDenial(
                            nextTick,
                            invokingOffice,
                            draft,
                            Nj.OrderDenialReason.OutsideJurisdiction,
                            $"TransferOwnership ReceivingOffice '{recvOffice}' cell does not match place '{transfer.Place}' cell."));
                        continue;
                    }
                }

                if (!_placeOwners.TryGetValue(transfer.Place, out Nj.ActorKey currentOwner) ||
                    currentOwner != invokingOffice.Institution)
                {
                    deniedOrders.Add(MakeDenial(
                        nextTick,
                        invokingOffice,
                        draft,
                        Nj.OrderDenialReason.OutsideJurisdiction,
                        $"Office '{invokingOffice}' institution does not own place '{transfer.Place}'."));
                    continue;
                }
            }

            // 8. Cross-tick DuplicateOrderId
            if (_seenOrderIds.Contains(draft.Id))
            {
                deniedOrders.Add(MakeDenial(
                    nextTick,
                    invokingOffice,
                    draft,
                    Nj.OrderDenialReason.DuplicateOrderId,
                    $"OrderId '{draft.Id}' has already been admitted."));
                continue;
            }

            // 9. Commitment rules
            if (draft.Payload is Nj.PostObligationOrder)
            {
                if (_seenCommitmentKeys.Contains(draft.Commitment))
                {
                    deniedOrders.Add(MakeDenial(
                        nextTick,
                        invokingOffice,
                        draft,
                        Nj.OrderDenialReason.InvalidCommitment,
                        $"CommitmentKey '{draft.Commitment}' has already been used."));
                    continue;
                }
            }
            else if (draft.Payload is Nj.ContractSettlementOrder)
            {
                if (sameTickPostedCommitments.Contains(draft.Commitment) ||
                    !_commitments.TryGetValue(draft.Commitment, out TrackedCommitment existing) ||
                    existing.Record.Status != Nj.CommitmentStatus.Active ||
                    _pendingSettlementCommitments.Contains(draft.Commitment))
                {
                    deniedOrders.Add(MakeDenial(
                        nextTick,
                        invokingOffice,
                        draft,
                        Nj.OrderDenialReason.InvalidCommitment,
                        $"ContractSettlement requires a pre-tick Active commitment '{draft.Commitment}' with no in-flight settlement."));
                    continue;
                }
            }

            // 10. Encode full envelope (1..=4096 B) and Submit(Act)
            byte[] payloadBytes = AetherlightOrderCodec.Encode(draft);
            string expectedDigest = AetherlightOrderCodec.ComputeSha256Prefixed(payloadBytes);

            Al.SubmitReceipt actReceipt = SubmitCommand(Al.NarrativeCommand.Act(
                actor: c.IncumbentId,
                affordance: affordanceId,
                bindings: new[] { new Al.RoleBinding(PlaceRole, Al.Target.Entity(targetPlaceId)) },
                orderPayload: payloadBytes));

            if (!string.Equals(actReceipt.OrderPayloadDigest, expectedDigest, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Aetherlight OrderPayloadDigest mismatch for OrderId '{draft.Id}': expected '{expectedDigest}', got '{actReceipt.OrderPayloadDigest}'.");
            }

            latestStateDigest = actReceipt.ResultingStateDigest;

            if (actReceipt.EventId.HasValue)
            {
                _admittedProofs.Add(new AdmittedOrderProof(
                    draft.Id,
                    draft.Commitment,
                    draft.Payload.Kind,
                    nextTick,
                    actReceipt.ResultingRevision,
                    actReceipt.EventId.Value,
                    c.IncumbentId,
                    targetPlaceId,
                    payloadBytes,
                    actReceipt.OrderPayloadDigest));
            }

            // 11. PostObligation -> Submit CreateCommitment on faction Institution
            if (draft.Payload is Nj.PostObligationOrder postAdmit)
            {
                Al.SubjectId? counterpartySubj = postAdmit.Counterparty.HasValue
                    ? _actorSubjects[postAdmit.Counterparty.Value]
                    : (Al.SubjectId?)null;

                Al.SubmitReceipt ccReceipt = SubmitCommand(Al.NarrativeCommand.CreateCommitment(
                    subject: c.FactionInstId,
                    counterparty: counterpartySubj,
                    kind: MapCommitmentKind(postAdmit.CommitmentKind),
                    due: new Al.FictionalMinutes((ulong)postAdmit.DueAt.Value),
                    period: postAdmit.Period.HasValue ? new Al.TickMinutes((uint)postAdmit.Period.Value.Value) : (Al.TickMinutes?)null,
                    checks: Array.Empty<Al.BoundPrecondition>(),
                    statement: new Al.Statement(FormatCommitmentStatement(draft.Commitment))));

                latestStateDigest = ccReceipt.ResultingStateDigest;
                var alKey = new Al.CommitmentKey(ccReceipt.CommandId, 0u);
                var rec = new Nj.CommitmentRecord(
                    draft.Commitment,
                    postAdmit.CommitmentKind,
                    postAdmit.Counterparty,
                    postAdmit.DueAt,
                    postAdmit.Period,
                    postAdmit.Dormancy,
                    postAdmit.DormancyRecipient,
                    postAdmit.EscrowReward,
                    postAdmit.EscrowCell,
                    Nj.CommitmentStatus.Active);

                _commitments[draft.Commitment] = new TrackedCommitment(rec, alKey);
                _commitmentsByAlKey[alKey] = draft.Commitment;
                _seenCommitmentKeys.Add(draft.Commitment);
                sameTickPostedCommitments.Add(draft.Commitment);
            }
            else if (draft.Payload is Nj.TransferOwnershipOrder transferAdmit)
            {
                _pendingTransfers[draft.Id] = new PendingTransfer(
                    draft.Id,
                    transferAdmit.Place,
                    invokingOffice.Institution,
                    transferAdmit.NewOwner,
                    transferAdmit.ReceivingOffice,
                    nextTick);
            }
            else if (draft.Payload is Nj.ContractSettlementOrder settleAdmit)
            {
                Al.CommitmentKey alKey = _commitments[draft.Commitment].AlKey;
                _pendingSettlements[draft.Id] = new PendingSettlement(
                    draft.Id,
                    draft.Commitment,
                    settleAdmit.Place,
                    _placeCells[settleAdmit.Place],
                    settleAdmit.FinalStatus,
                    alKey,
                    nextTick);
                _pendingSettlementCommitments.Add(draft.Commitment);
            }

            _seenOrderIds.Add(draft.Id);
            admitter.Admit(draft, invokingOffice.Institution, invokingOffice, c.Cell);
        }
    }

    private List<Nj.StrategicRecord> ExtractAndPruneOfficeStrategicRecords(
        Al.SubjectId incumbentId,
        Nj.CellKey cell,
        Al.ObserverSnapshot incumbentSnap,
        ref HashSet<Al.ImportKey> candidatePrunedKeys,
        HashSet<Al.ImportKey> stillKnownKeys,
        ref string latestStateDigest)
    {
        var entries = new List<(ulong AcquiredAt, Al.EntityId Fact, Al.ImportKey ImportKey, Nj.StrategicRecord Record)>(
            incumbentSnap.Knowledge.Count);

        for (int i = 0; i < incumbentSnap.Knowledge.Count; i++)
        {
            Al.KnowledgeView kv = incumbentSnap.Knowledge[i];
            if (!kv.ImportKey.HasValue ||
                !string.Equals(kv.ImportKey.Value.Schema, RecordFactSchema, StringComparison.Ordinal))
            {
                continue;
            }

            if (Al.AetherlightRunHost.IsTacticalEconomyRecordKey(kv.ImportKey.Value.RecordKey))
            {
                continue;
            }

            if (!_recordsByFactImportKey.TryGetValue(kv.ImportKey.Value, out Nj.StrategicRecord rec))
            {
                throw new InvalidOperationException(
                    $"Observer fact '{kv.ImportKey.Value}' known by incumbent '{incumbentId}' has no carried record.");
            }

            entries.Add((kv.AcquiredAt, kv.Fact, kv.ImportKey.Value, rec));
        }

        int startIndex = 0;
        if (entries.Count > _maxRetainedStrategicRecordsPerOffice)
        {
            entries.Sort(static (a, b) =>
            {
                int cmp = a.AcquiredAt.CompareTo(b.AcquiredAt);
                return cmp != 0 ? cmp : a.Fact.CompareTo(b.Fact);
            });

            const int MaxForgetBatchOps = 128;
            int excess = entries.Count - _maxRetainedStrategicRecordsPerOffice;
            var forgetBatch = new List<Al.EntityId>(Math.Min(excess, MaxForgetBatchOps));
            for (int e = 0; e < excess; e++)
            {
                forgetBatch.Add(entries[e].Fact);
                (candidatePrunedKeys ??= new HashSet<Al.ImportKey>()).Add(entries[e].ImportKey);
                if (forgetBatch.Count == MaxForgetBatchOps || e == excess - 1)
                {
                    Al.SubmitReceipt forgetReceipt = SubmitCommand(
                        Al.NarrativeCommand.ForgetKnowledgeBatch(incumbentId, forgetBatch.ToArray()));
                    latestStateDigest = forgetReceipt.ResultingStateDigest;
                    forgetBatch.Clear();
                }
            }

            startIndex = excess;
        }

        var knowledgeList = new List<Nj.StrategicRecord>(entries.Count - startIndex);
        for (int i = startIndex; i < entries.Count; i++)
        {
            stillKnownKeys?.Add(entries[i].ImportKey);
            if (entries[i].Record.Cell == cell)
            {
                knowledgeList.Add(entries[i].Record);
            }
        }

        return knowledgeList;
    }

    private void RebuildFromKernel(
        IReadOnlyDictionary<Nj.RecordId, Nj.StrategicRecord> carriedRecords,
        AetheriaNjordrWorld world = null,
        long expectedLogicalTick = 0L)
    {
        var carriedByImportKey = new Dictionary<Al.ImportKey, Nj.StrategicRecord>(carriedRecords.Count);
        foreach (KeyValuePair<Nj.RecordId, Nj.StrategicRecord> kvp in carriedRecords)
        {
            if (kvp.Value == null)
            {
                throw new ArgumentException("carriedRecords cannot contain null values.", nameof(carriedRecords));
            }

            carriedByImportKey[new Al.ImportKey(RecordFactSchema, kvp.Key.ToString())] = kvp.Value;
        }

        Dictionary<string, Nj.PlaceKey> worldStationsByOrbit = null;
        Dictionary<string, int> galaxyStationZoneByOrbit = null;
        Dictionary<string, Nj.ActorKey> worldActorsByFactionKey = null;
        if (world != null)
        {
            IReadOnlyList<Nj.PlaceKey> allPlaces = world.GetAllPlaces();
            worldStationsByOrbit = new Dictionary<string, Nj.PlaceKey>(allPlaces.Count, StringComparer.Ordinal);
            for (int i = 0; i < allPlaces.Count; i++)
            {
                Nj.PlaceKey pk = allPlaces[i];
                worldStationsByOrbit[world.GetStationOrbitKey(pk)] = pk;
            }

            galaxyStationZoneByOrbit = new Dictionary<string, int>(StringComparer.Ordinal);
            if (world.Galaxy?.Zones != null)
            {
                for (int z = 0; z < world.Galaxy.Zones.Length; z++)
                {
                    GalaxyZone gz = world.Galaxy.Zones[z];
                    if (gz?.Contents != null)
                    {
                        foreach (Entity e in gz.Contents.Entities)
                        {
                            if (e is OrbitalEntity st && st.OrbitData.IsSet() && !galaxyStationZoneByOrbit.ContainsKey(st.OrbitData.Value))
                            {
                                galaxyStationZoneByOrbit[st.OrbitData.Value] = z;
                            }
                        }
                    }
                    else if (gz?.PackedContents?.Entities != null)
                    {
                        for (int e = 0; e < gz.PackedContents.Entities.Count; e++)
                        {
                            if (gz.PackedContents.Entities[e] is OrbitalEntityPack stp && stp.Orbit.IsSet() && !galaxyStationZoneByOrbit.ContainsKey(stp.Orbit.Key.Value))
                            {
                                galaxyStationZoneByOrbit[stp.Orbit.Key.Value] = z;
                            }
                        }
                    }
                }
            }

            IReadOnlyList<Nj.ActorKey> allActors = world.GetAllActors();
            worldActorsByFactionKey = new Dictionary<string, Nj.ActorKey>(allActors.Count, StringComparer.Ordinal);
            for (int i = 0; i < allActors.Count; i++)
            {
                Nj.ActorKey ak = allActors[i];
                string fKey = world.Cache.RefOf(world.GetActorFaction(ak)).Key.Value;
                worldActorsByFactionKey[fKey] = ak;
            }
        }

        Al.HeadSnapshot kernelHead = Observer.GetHead();
        if ((ulong)expectedLogicalTick != kernelHead.TimeAdvanceCount)
        {
            throw new ArgumentException(
                $"Journal logical tick count ({kernelHead.TimeAdvanceCount}) does not match currentTick ({expectedLogicalTick}).",
                "currentTick");
        }

        var pendingObligationsByStmt = new Dictionary<string, (Nj.OrderId OrderId, Nj.CommitmentKey Commitment, Nj.PostObligationOrder Post)>(StringComparer.Ordinal);
        var lastSettlementStatus = new Dictionary<Nj.CommitmentKey, Nj.CommitmentStatus>();
        var placeKeysByText = new Dictionary<string, Nj.PlaceKey>(StringComparer.Ordinal);
        long replayTick = 0L;
        bool isCompactedReplay = false;
        bool sawAnyCommit = false;
        List<Al.CommitDelta> compactedBuffer = null;

        void ReplayArchivedOrders()
        {
            ulong archIdx = 0UL;
            bool archMore = true;
            while (archMore)
            {
                Al.ArchivedOrderBatch archBatch = PullArchivedOrdersInternal(archIdx, 256u);
                for (int i = 0; i < archBatch.Items.Count; i++)
                {
                    Al.ArchivedOrderAct archived = archBatch.Items[i];
                    if (archived.OrderPayload == null || archived.OrderPayload.Length == 0)
                    {
                        continue;
                    }

                    if (!_bridgeOrderAffordanceIds.Contains(archived.Affordance))
                    {
                        continue;
                    }

                    AetherlightDecodedOrder decoded = AetherlightOrderCodec.Decode(archived.OrderPayload);
                    _seenOrderIds.Add(decoded.OrderId);

                    if (decoded.Payload is Nj.PostObligationOrder post && archived.DischargedCommitments.Count > 0)
                    {
                        string expectedStmt = FormatCommitmentStatement(decoded.Commitment);
                        for (int d = 0; d < archived.DischargedCommitments.Count; d++)
                        {
                            Al.ArchivedDischargedCommitment dc = archived.DischargedCommitments[d];
                            if (!string.Equals(dc.Statement.Value, expectedStmt, StringComparison.Ordinal))
                            {
                                continue;
                            }

                            Nj.CommitmentStatus initialStatus = lastSettlementStatus.TryGetValue(decoded.Commitment, out Nj.CommitmentStatus prevStatus)
                                ? prevStatus
                                : Nj.CommitmentStatus.Discharged;
                            var rec = new Nj.CommitmentRecord(
                                decoded.Commitment,
                                post.CommitmentKind,
                                post.Counterparty,
                                post.DueAt,
                                post.Period,
                                post.Dormancy,
                                post.DormancyRecipient,
                                post.EscrowReward,
                                post.EscrowCell,
                                initialStatus);
                            _commitments[decoded.Commitment] = new TrackedCommitment(rec, dc.Key);
                            _commitmentsByAlKey[dc.Key] = decoded.Commitment;
                            _seenCommitmentKeys.Add(decoded.Commitment);
                            break;
                        }
                    }
                    else if (decoded.Payload is Nj.ContractSettlementOrder settle)
                    {
                        lastSettlementStatus[decoded.Commitment] = settle.FinalStatus;
                        if (_commitments.TryGetValue(decoded.Commitment, out TrackedCommitment tracked) &&
                            tracked.Record.Status != Nj.CommitmentStatus.Active)
                        {
                            Nj.CommitmentRecord old = tracked.Record;
                            tracked.Record = new Nj.CommitmentRecord(
                                old.Key,
                                old.Kind,
                                old.Counterparty,
                                old.DueAt,
                                old.Period,
                                old.Dormancy,
                                old.DormancyRecipient,
                                old.EscrowAmount,
                                old.EscrowCell,
                                settle.FinalStatus);
                        }
                    }
                }

                archIdx = archBatch.NextIndex;
                archMore = archBatch.HasMore;
            }
        }

        void ReplayCommit(Al.CommitDelta delta)
        {
            switch (delta.Effect)
            {
                case Al.CommitEffect.WorldCreatedEffect created:
                    ReplayResolvedPatch(
                        created.Resolved,
                        carriedByImportKey,
                        pendingObligationsByStmt,
                        lastSettlementStatus,
                        placeKeysByText,
                        world,
                        worldStationsByOrbit,
                        galaxyStationZoneByOrbit,
                        worldActorsByFactionKey);
                    break;

                case Al.CommitEffect.PatchAdmittedEffect admitted:
                    ReplayResolvedPatch(
                        admitted.Resolved,
                        carriedByImportKey,
                        pendingObligationsByStmt,
                        lastSettlementStatus,
                        placeKeysByText,
                        world,
                        worldStationsByOrbit,
                        galaxyStationZoneByOrbit,
                        worldActorsByFactionKey);
                    break;

                case Al.CommitEffect.ActedEffect acted:
                {
                    byte[] raw = acted.Invocation.OrderPayload;
                    if (raw != null && raw.Length > 0)
                    {
                        string expectedDigest = AetherlightOrderCodec.ComputeSha256Prefixed(raw);
                        if (!string.Equals(acted.OrderPayloadDigest, expectedDigest, StringComparison.Ordinal))
                        {
                            throw new InvalidOperationException(
                                $"Replay digest mismatch at revision {delta.Revision}: expected '{expectedDigest}', got '{acted.OrderPayloadDigest}'.");
                        }

                        if (!_bridgeOrderAffordanceIds.Contains(acted.Affordance))
                        {
                            break;
                        }

                        AetherlightDecodedOrder decoded = AetherlightOrderCodec.Decode(raw);
                        _seenOrderIds.Add(decoded.OrderId);

                        Al.EntityId placeEntity = default;
                        if (decoded.Payload.ScopePlace.HasValue)
                        {
                            _placeEntities.TryGetValue(decoded.Payload.ScopePlace.Value, out placeEntity);
                        }

                        _admittedProofs.Add(new AdmittedOrderProof(
                            decoded.OrderId,
                            decoded.Commitment,
                            decoded.Payload.Kind,
                            replayTick,
                            delta.Revision,
                            acted.EventId,
                            acted.Actor,
                            placeEntity,
                            raw,
                            acted.OrderPayloadDigest));

                        if (decoded.Payload is Nj.PostObligationOrder post)
                        {
                            pendingObligationsByStmt[FormatCommitmentStatement(decoded.Commitment)] = (decoded.OrderId, decoded.Commitment, post);
                        }
                        else if (decoded.Payload is Nj.TransferOwnershipOrder transfer)
                        {
                            _pendingTransfers[decoded.OrderId] = new PendingTransfer(
                                decoded.OrderId,
                                transfer.Place,
                                decoded.OrderId.Office.Institution,
                                transfer.NewOwner,
                                transfer.ReceivingOffice,
                                replayTick);
                        }
                        else if (decoded.Payload is Nj.ContractSettlementOrder settle)
                        {
                            Al.CommitmentKey alKey = _commitments.TryGetValue(decoded.Commitment, out TrackedCommitment tc)
                                ? tc.AlKey
                                : default;
                            _pendingSettlements[decoded.OrderId] = new PendingSettlement(
                                decoded.OrderId,
                                decoded.Commitment,
                                settle.Place,
                                _placeCells[settle.Place],
                                settle.FinalStatus,
                                alKey,
                                replayTick);
                            _pendingSettlementCommitments.Add(decoded.Commitment);
                            lastSettlementStatus[decoded.Commitment] = settle.FinalStatus;
                        }
                    }
                    break;
                }

                case Al.CommitEffect.TimeAdvancedEffect:
                    replayTick = checked(replayTick + 1L);
                    ExpireUnconsumedPendingEntries(replayTick);
                    break;
            }
        }

        ulong fromRev = 0UL;
        bool hasMore = true;
        while (hasMore)
        {
            Al.DeltaBatch batch = PullDeltasInternal(fromRev, 512);
            for (int c = 0; c < batch.Commits.Count; c++)
            {
                Al.CommitDelta delta = batch.Commits[c];
                if (!sawAnyCommit)
                {
                    sawAnyCommit = true;
                    if (delta.Revision > 0UL)
                    {
                        isCompactedReplay = true;
                        compactedBuffer = new List<Al.CommitDelta>();
                    }
                }

                if (isCompactedReplay)
                {
                    compactedBuffer.Add(delta);
                }
                else
                {
                    ReplayCommit(delta);
                }
            }

            fromRev = batch.NextRevision;
            hasMore = batch.HasMore;
        }

        if (isCompactedReplay)
        {
            long tailTimeAdvances = 0L;
            for (int i = 0; i < compactedBuffer.Count; i++)
            {
                if (compactedBuffer[i].Effect is Al.CommitEffect.TimeAdvancedEffect)
                {
                    tailTimeAdvances++;
                }
            }

            if (tailTimeAdvances > expectedLogicalTick)
            {
                throw new ArgumentException(
                    $"Compacted journal tail tick count ({tailTimeAdvances}) exceeds currentTick ({expectedLogicalTick}).",
                    "currentTick");
            }

            replayTick = expectedLogicalTick - tailTimeAdvances;
            if (compactedBuffer.Count > 0)
            {
                ReplayCommit(compactedBuffer[0]);
                ReplayArchivedOrders();
                for (int i = 1; i < compactedBuffer.Count; i++)
                {
                    ReplayCommit(compactedBuffer[i]);
                }
            }
        }
        else if (replayTick != expectedLogicalTick)
        {
            throw new ArgumentException(
                $"Journal logical tick count ({replayTick}) does not match currentTick ({expectedLogicalTick}).",
                "currentTick");
        }

        // Cross-check LookupImportKey and fail loud if any incumbent-known aetheria.record fact is missing from carriedRecords
        foreach (KeyValuePair<Nj.OfficeKey, Al.SubjectId> kvp in _officeIncumbents)
        {
            Al.ImportKey ik = new Al.ImportKey(OfficeIncumbentSchema, EncodeOfficeImportRecord(kvp.Key));
            Al.LookupImportKeyResult lookup = LookupImportKeyInternal(ik);
            if (!(lookup.Found is Al.ImportKeyTarget.SubjectTarget st) || st.Id != kvp.Value)
            {
                throw new InvalidOperationException($"ImportKey lookup mismatch for office incumbent '{kvp.Key}'.");
            }

            Al.ObserverSnapshot snap = Observer.GetKnowledge(kvp.Value);
            for (int i = 0; i < snap.Knowledge.Count; i++)
            {
                Al.KnowledgeView kv = snap.Knowledge[i];
                if (kv.ImportKey.HasValue &&
                    string.Equals(kv.ImportKey.Value.Schema, RecordFactSchema, StringComparison.Ordinal) &&
                    !Al.AetherlightRunHost.IsTacticalEconomyRecordKey(kv.ImportKey.Value.RecordKey) &&
                    !_recordsByFactImportKey.ContainsKey(kv.ImportKey.Value))
                {
                    throw new InvalidOperationException(
                        $"Missing carried record '{kv.ImportKey.Value}' known by incumbent '{kvp.Key}'.");
                }
            }
        }
    }

    private void ReplayResolvedPatch(
        Al.ResolvedPatch resolved,
        Dictionary<Al.ImportKey, Nj.StrategicRecord> carriedByImportKey,
        Dictionary<string, (Nj.OrderId OrderId, Nj.CommitmentKey Commitment, Nj.PostObligationOrder Post)> pendingObligationsByStmt,
        Dictionary<Nj.CommitmentKey, Nj.CommitmentStatus> lastSettlementStatus,
        Dictionary<string, Nj.PlaceKey> placeKeysByText,
        AetheriaNjordrWorld world,
        Dictionary<string, Nj.PlaceKey> worldStationsByOrbit,
        Dictionary<string, int> galaxyStationZoneByOrbit,
        Dictionary<string, Nj.ActorKey> worldActorsByFactionKey)
    {
        for (int i = 0; i < resolved.Affordances.Count; i++)
        {
            Al.ResolvedAffordance aff = resolved.Affordances[i];
            for (int k = 0; k < WiredOrderSpecs.Length; k++)
            {
                if (string.Equals(aff.Kind.Value, WiredOrderSpecs[k].CivicName, StringComparison.Ordinal))
                {
                    _affordancesByKind[WiredOrderSpecs[k].Kind] = aff.AffordanceId;
                    _bridgeOrderAffordanceIds.Add(aff.AffordanceId);
                    break;
                }
            }
        }

        for (int i = 0; i < resolved.Entities.Count; i++)
        {
            Al.ResolvedEntity ent = resolved.Entities[i];
            if (ent.Kind != Al.EntityKind.Place || !ent.ImportKey.HasValue)
            {
                continue;
            }

            Al.ImportKey ik = ent.ImportKey.Value;
            if (!string.Equals(ik.Schema, InstallationSchema, StringComparison.Ordinal))
            {
                continue;
            }

            if (ik.RecordKey.StartsWith("zone:", StringComparison.Ordinal))
            {
                Nj.CellKey cell;
                if (world != null)
                {
                    if (!int.TryParse(ik.RecordKey.Substring(5), out int zIdx) || zIdx < 0 || zIdx >= world.AllCells.Count)
                    {
                        throw new InvalidOperationException($"Journal zone installation '{ik.RecordKey}' does not match world.");
                    }
                    cell = world.AllCells[zIdx];
                }
                else
                {
                    cell = new Nj.CellKey(ik.RecordKey.Substring(5));
                }

                _cellPlaces[cell] = ent.EntityId;
                _entityToCell[ent.EntityId] = cell;
                if (!_cellIncumbentCounts.ContainsKey(ent.EntityId))
                {
                    _cellIncumbentCounts[ent.EntityId] = 0;
                }
            }
            else if (ik.RecordKey.StartsWith("station:", StringComparison.Ordinal))
            {
                if (world != null)
                {
                    string orbitKey = ik.RecordKey.Substring("station:".Length);
                    if (worldStationsByOrbit.TryGetValue(orbitKey, out Nj.PlaceKey place))
                    {
                        if (!ent.Container.HasValue ||
                            !_entityToCell.TryGetValue(ent.Container.Value, out Nj.CellKey containerCell) ||
                            containerCell != world.GetPlaceCell(place))
                        {
                            throw new InvalidOperationException($"Journal station '{ik.RecordKey}' container cell disagrees with world.");
                        }

                        _placeEntities[place] = ent.EntityId;
                        _entityToPlace[ent.EntityId] = place;
                        _placeCells[place] = containerCell;
                        placeKeysByText[place.ToString()] = place;
                    }
                    else if (galaxyStationZoneByOrbit != null && galaxyStationZoneByOrbit.TryGetValue(orbitKey, out int galaxyZoneIdx))
                    {
                        if (!ent.Container.HasValue ||
                            !_entityToCell.TryGetValue(ent.Container.Value, out Nj.CellKey containerCell) ||
                            containerCell != world.AllCells[galaxyZoneIdx])
                        {
                            throw new InvalidOperationException($"Journal galaxy orbital '{ik.RecordKey}' container cell disagrees with world.");
                        }
                    }
                    else
                    {
                        throw new InvalidOperationException($"Journal station installation '{ik.RecordKey}' does not exist in world.");
                    }
                }
                else
                {
                    Nj.PlaceKey place = ParseStationPlaceKey(ik.RecordKey);
                    _placeEntities[place] = ent.EntityId;
                    _entityToPlace[ent.EntityId] = place;
                    placeKeysByText[place.ToString()] = place;
                    if (ent.Container.HasValue && _entityToCell.TryGetValue(ent.Container.Value, out Nj.CellKey cell))
                    {
                        _placeCells[place] = cell;
                    }
                }
            }
        }

        for (int i = 0; i < resolved.Subjects.Count; i++)
        {
            Al.ResolvedSubject subj = resolved.Subjects[i];
            if (!subj.ImportKey.HasValue)
            {
                continue;
            }

            Al.ImportKey ik = subj.ImportKey.Value;
            if (string.Equals(ik.Schema, FactionActorSchema, StringComparison.Ordinal) ||
                string.Equals(ik.Schema, NpcActorSchema, StringComparison.Ordinal))
            {
                if (world != null)
                {
                    if (!worldActorsByFactionKey.TryGetValue(ik.RecordKey, out Nj.ActorKey worldActor))
                    {
                        throw new InvalidOperationException($"Journal faction '{ik}' does not match world.");
                    }
                    _actorSubjects[worldActor] = subj.SubjectId;
                }
                else
                {
                    _actorSubjects[new Nj.ActorKey(new Nj.ImportKey(ik.Schema, ik.RecordKey))] = subj.SubjectId;
                }
            }
            else if (string.Equals(ik.Schema, OfficeInstitutionSchema, StringComparison.Ordinal))
            {
                Nj.OfficeKey officeKey = ParseOfficeKeyFromImportRecord(ik.RecordKey);
                _officeInstitutions[officeKey] = subj.SubjectId;
                _officeInstToOfficeKey[subj.SubjectId] = officeKey;
            }
            else if (string.Equals(ik.Schema, OfficeIncumbentSchema, StringComparison.Ordinal))
            {
                Nj.OfficeKey officeKey = ParseOfficeKeyFromImportRecord(ik.RecordKey);
                _officeIncumbents[officeKey] = subj.SubjectId;
                if (subj.Position.HasValue)
                {
                    _cellIncumbentCounts.TryGetValue(subj.Position.Value, out int cur);
                    _cellIncumbentCounts[subj.Position.Value] = cur + 1;
                    if (_entityToCell.TryGetValue(subj.Position.Value, out Nj.CellKey cell))
                    {
                        _officeCells[officeKey] = cell;
                    }
                }
            }
        }

        for (int i = 0; i < resolved.Facts.Count; i++)
        {
            Al.ResolvedFact rf = resolved.Facts[i];
            if (!rf.ImportKey.HasValue ||
                !string.Equals(rf.ImportKey.Value.Schema, RecordFactSchema, StringComparison.Ordinal) ||
                Al.AetherlightRunHost.IsTacticalEconomyRecordKey(rf.ImportKey.Value.RecordKey))
            {
                continue;
            }

            if (carriedByImportKey.TryGetValue(rf.ImportKey.Value, out Nj.StrategicRecord rec))
            {
                _recordsByFactImportKey[rf.ImportKey.Value] = rec;
                _seenRecordIds.Add(rec.Id);

                if (!rec.IsCarriedCopy)
                {
                    if (rec.Payload is Nj.OwnershipChangedRecord ownership &&
                        ownership.PreviousOwner.HasValue &&
                        ownership.CauseOrder.HasValue)
                    {
                        _pendingTransfers.Remove(ownership.CauseOrder.Value);
                    }
                    else if (rec.Payload is Nj.DeliveryReceiptRecord receipt &&
                             _pendingSettlements.TryGetValue(receipt.Order, out PendingSettlement ps))
                    {
                        _pendingSettlements.Remove(receipt.Order);
                        _pendingSettlementCommitments.Remove(ps.Commitment);
                    }
                }
            }
            else if (TryParseRecordIdFromKey(rf.ImportKey.Value.RecordKey, placeKeysByText, out Nj.RecordId parsedId))
            {
                _seenRecordIds.Add(parsedId);
            }
        }

        for (int i = 0; i < resolved.Operations.Count; i++)
        {
            switch (resolved.Operations[i])
            {
                case Al.ResolvedOp.OpenOfficeOp openOp:
                    if (_officeInstToOfficeKey.TryGetValue(openOp.Institution, out Nj.OfficeKey ok))
                    {
                        _officeCivicNames[ok] = openOp.Office.Value;
                    }
                    break;

                case Al.ResolvedOp.GrantAuthorityOp grantOp:
                    if (grantOp.Grant.Over is Al.AuthorityTarget.PlaceSubtreeTarget grantTarget &&
                        _officeInstToOfficeKey.TryGetValue(grantOp.Holder, out Nj.OfficeKey grantOk))
                    {
                        _stationAuthorityHolders[grantTarget.Id] = grantOp.Holder;
                        if (_entityToPlace.TryGetValue(grantTarget.Id, out Nj.PlaceKey grantedPlace))
                        {
                            _placeOwners[grantedPlace] = grantOk.Institution;
                        }
                    }
                    break;

                case Al.ResolvedOp.RevokeAuthorityOp revokeOp:
                    if (revokeOp.Grant.Over is Al.AuthorityTarget.PlaceSubtreeTarget revokeTarget)
                    {
                        _stationAuthorityHolders.Remove(revokeTarget.Id);
                        if (_entityToPlace.TryGetValue(revokeTarget.Id, out Nj.PlaceKey revokedPlace))
                        {
                            _placeOwners.Remove(revokedPlace);
                        }
                    }
                    break;

                case Al.ResolvedOp.CreateCommitmentOp ccOp:
                    if (pendingObligationsByStmt.TryGetValue(ccOp.Statement.Value, out var ob))
                    {
                        pendingObligationsByStmt.Remove(ccOp.Statement.Value);
                        Nj.CommitmentKey njCk = ob.Commitment;
                        var rec = new Nj.CommitmentRecord(
                            njCk,
                            ob.Post.CommitmentKind,
                            ob.Post.Counterparty,
                            ob.Post.DueAt,
                            ob.Post.Period,
                            ob.Post.Dormancy,
                            ob.Post.DormancyRecipient,
                            ob.Post.EscrowReward,
                            ob.Post.EscrowCell,
                            Nj.CommitmentStatus.Active);
                        _commitments[njCk] = new TrackedCommitment(rec, ccOp.Key);
                        _commitmentsByAlKey[ccOp.Key] = njCk;
                        _seenCommitmentKeys.Add(njCk);
                    }
                    break;

                case Al.ResolvedOp.DischargeCommitmentOp dcOp:
                    if (_commitmentsByAlKey.TryGetValue(dcOp.Key, out Nj.CommitmentKey disCk) &&
                        _commitments.TryGetValue(disCk, out TrackedCommitment tracked))
                    {
                        Nj.CommitmentStatus finalStatus = lastSettlementStatus.TryGetValue(disCk, out Nj.CommitmentStatus fs)
                            ? fs
                            : Nj.CommitmentStatus.Discharged;
                        Nj.CommitmentRecord old = tracked.Record;
                        tracked.Record = new Nj.CommitmentRecord(
                            old.Key,
                            old.Kind,
                            old.Counterparty,
                            old.DueAt,
                            old.Period,
                            old.Dormancy,
                            old.DormancyRecipient,
                            old.EscrowAmount,
                            old.EscrowCell,
                            finalStatus);
                        _pendingSettlementCommitments.Remove(disCk);
                        if (_pendingSettlements.Count > 0)
                        {
                            List<Nj.OrderId> settledOrders = null;
                            foreach (KeyValuePair<Nj.OrderId, PendingSettlement> psKvp in _pendingSettlements)
                            {
                                if (psKvp.Value.Commitment == disCk)
                                {
                                    (settledOrders ??= new List<Nj.OrderId>()).Add(psKvp.Key);
                                }
                            }
                            if (settledOrders != null)
                            {
                                for (int s = 0; s < settledOrders.Count; s++)
                                {
                                    _pendingSettlements.Remove(settledOrders[s]);
                                }
                            }
                        }
                    }
                    break;
            }
        }
    }

    private void ClearAllCaches()
    {
        _actorSubjects.Clear();
        _officeInstitutions.Clear();
        _officeIncumbents.Clear();
        _officeInstToOfficeKey.Clear();
        _officeCivicNames.Clear();
        _officeCells.Clear();
        _placeEntities.Clear();
        _entityToPlace.Clear();
        _placeCells.Clear();
        _cellPlaces.Clear();
        _entityToCell.Clear();
        _cellIncumbentCounts.Clear();
        _stationAuthorityHolders.Clear();
        _placeOwners.Clear();
        _affordancesByKind.Clear();
        _bridgeOrderAffordanceIds.Clear();
        _seenOrderIds.Clear();
        _seenCommitmentKeys.Clear();
        _commitments.Clear();
        _commitmentsByAlKey.Clear();
        _pendingTransfers.Clear();
        _pendingSettlements.Clear();
        _pendingSettlementCommitments.Clear();
        _seenRecordIds.Clear();
        _recordsByFactImportKey.Clear();
        _admittedProofs.Clear();
    }

    private Al.SubmitReceipt SubmitCommand(Al.NarrativeCommand command)
    {
        if (_attachedHost != null)
        {
            if (command is Al.NarrativeCommand.AdvanceTimeCommand adv)
            {
                return _attachedHost.AdvanceExternalClock(adv.Minutes);
            }

            return _attachedHost.SubmitPlay(command);
        }

        ulong rev = _system.Observer.GetHead().Revision;
        return _system.Submit(rev, command);
    }

    private Al.DeltaBatch PullDeltasInternal(ulong fromRevision, uint maxCommits)
    {
        return _attachedHost != null
            ? _attachedHost.PullDeltas(fromRevision, maxCommits)
            : _system.PullDeltas(fromRevision, maxCommits);
    }

    private Al.ArchivedOrderBatch PullArchivedOrdersInternal(ulong fromIndex, uint maxItems)
    {
        return _attachedHost != null
            ? _attachedHost.PullArchivedOrders(fromIndex, maxItems)
            : _system.PullArchivedOrders(fromIndex, maxItems);
    }

    private static bool TryParseRecordIdFromKey(
        string recordKey,
        Dictionary<string, Nj.PlaceKey> placeKeysByText,
        out Nj.RecordId recordId)
    {
        recordId = default;
        if (string.IsNullOrEmpty(recordKey))
        {
            return false;
        }

        int hashIdx = recordKey.LastIndexOf('#');
        if (hashIdx <= 0 || hashIdx + 1 >= recordKey.Length)
        {
            return false;
        }

        int atIdx = recordKey.LastIndexOf('@', hashIdx - 1);
        if (atIdx <= 0 || atIdx + 1 >= hashIdx)
        {
            return false;
        }

        if (!uint.TryParse(recordKey.Substring(hashIdx + 1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out uint ordinal))
        {
            return false;
        }

        if (!long.TryParse(recordKey.Substring(atIdx + 1, hashIdx - atIdx - 1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out long issuedAt))
        {
            return false;
        }

        string placeText = recordKey.Substring(0, atIdx);
        if (!placeKeysByText.TryGetValue(placeText, out Nj.PlaceKey placeKey))
        {
            int colon = placeText.IndexOf(':');
            placeKey = colon > 0 && colon + 1 < placeText.Length
                ? new Nj.PlaceKey(new Nj.ImportKey(placeText.Substring(0, colon), placeText.Substring(colon + 1)))
                : new Nj.PlaceKey(placeText);
        }

        recordId = new Nj.RecordId(placeKey, new Nj.FictionalMinutes(issuedAt), ordinal);
        return true;
    }

    private Al.LookupImportKeyResult LookupImportKeyInternal(Al.ImportKey key)
    {
        return _attachedHost != null
            ? _attachedHost.LookupImportKey(key)
            : _system.LookupImportKey(key);
    }

    private bool HasDependencyInternal(Al.SubjectId subject, Al.DependencyTarget target)
    {
        if (_attachedHost != null)
        {
            return _attachedHost.HasDependency(subject, Als.DependencyTargetKey.FromWire(target));
        }

        Als.DependencyTargetKey targetKey = Als.DependencyTargetKey.FromWire(target);
        Al.ObserverSnapshot snap = _system.Observer.GetKnowledge(subject);
        for (int i = 0; i < snap.Dependencies.Count; i++)
        {
            if (Als.DependencyTargetKey.FromWire(snap.Dependencies[i]).Equals(targetKey))
            {
                return true;
            }
        }

        return false;
    }

    private uint GetPressureInternal(Al.SubjectId target, Al.PressureSource source)
    {
        if (_attachedHost != null)
        {
            return _attachedHost.GetPressure(target, Als.PressureSourceKey.FromWire(source));
        }

        Als.PressureSourceKey sourceKey = Als.PressureSourceKey.FromWire(source);
        Al.ObserverSnapshot snap = _system.Observer.GetKnowledge(target);
        for (int i = 0; i < snap.Pressures.Count; i++)
        {
            if (Als.PressureSourceKey.FromWire(snap.Pressures[i].Source).Equals(sourceKey))
            {
                return snap.Pressures[i].Magnitude.Value;
            }
        }

        return 0u;
    }

    private bool HasRegisteredInstitutionalOffice(Nj.ActorKey institution)
    {
        foreach (Nj.OfficeKey ok in _officeInstitutions.Keys)
        {
            if (ok.Institution == institution)
            {
                return true;
            }
        }

        return false;
    }

    private static Al.CommitmentKind MapCommitmentKind(Nj.CommitmentKind kind)
    {
        switch (kind)
        {
            case Nj.CommitmentKind.Routine: return Al.CommitmentKind.Routine;
            case Nj.CommitmentKind.Obligation: return Al.CommitmentKind.Obligation;
            case Nj.CommitmentKind.Goal: return Al.CommitmentKind.Goal;
            default: throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unsupported Njordr CommitmentKind.");
        }
    }

    private static Al.Confidence MapConfidence(double confidence)
    {
        if (confidence >= 0.9) return Al.Confidence.Certain;
        if (confidence >= 0.4) return Al.Confidence.Believed;
        return Al.Confidence.Doubted;
    }

    private static string DescribeRecordNonNumeric(Nj.RecordPayloadKind kind)
    {
        switch (kind)
        {
            case Nj.RecordPayloadKind.MarketReport: return "Economy market report recorded.";
            case Nj.RecordPayloadKind.Shortage: return "Economy shortage recorded.";
            case Nj.RecordPayloadKind.DeliveryReceipt: return "Economy delivery receipt recorded.";
            case Nj.RecordPayloadKind.PopulationReport: return "Economy population report recorded.";
            case Nj.RecordPayloadKind.ExtractionTally: return "Economy extraction tally recorded.";
            case Nj.RecordPayloadKind.CertificationTally: return "Economy certification tally recorded.";
            case Nj.RecordPayloadKind.OwnershipChanged: return "Economy ownership change recorded.";
            case Nj.RecordPayloadKind.CarriedInstrument: return "Economy carried instrument recorded.";
            case Nj.RecordPayloadKind.CapacityChanged: return "Economy capacity change recorded.";
            case Nj.RecordPayloadKind.RouteStatusChanged: return "Economy route status change recorded.";
            case Nj.RecordPayloadKind.AuditFinding: return "Economy audit finding recorded.";
            default: return "Economy record recorded.";
        }
    }

    private static Al.ImportKey ActorImportKey(Nj.ActorKey actor)
    {
        if (actor.IsImport)
        {
            return new Al.ImportKey(actor.Import.Schema, actor.Import.Record);
        }

        return new Al.ImportKey(FactionActorSchema, actor.RawKey);
    }

    private static string EncodeZoneInstallationId(Nj.CellKey cell)
    {
        string id = $"zone:{cell.Value}";
        if (Utf8NoBom.GetByteCount(id) > 200)
        {
            throw new InvalidOperationException($"Zone installation id '{id}' exceeds 200 UTF-8 bytes.");
        }

        return id;
    }

    private static string EncodeStationInstallationId(Nj.PlaceKey place)
    {
        string id = place.IsImport
            ? $"station:{place.Import.Schema}:{place.Import.Record}"
            : $"station:raw:{place.RawKey}";
        if (Utf8NoBom.GetByteCount(id) > 200)
        {
            throw new InvalidOperationException($"Station installation id '{id}' exceeds 200 UTF-8 bytes.");
        }

        return id;
    }

    private static Nj.PlaceKey ParseStationPlaceKey(string installId)
    {
        if (installId.StartsWith("station:raw:", StringComparison.Ordinal))
        {
            return new Nj.PlaceKey(installId.Substring("station:raw:".Length));
        }

        if (installId.StartsWith("station:", StringComparison.Ordinal))
        {
            int sep = installId.IndexOf(':', "station:".Length);
            if (sep > "station:".Length && sep + 1 < installId.Length)
            {
                string schema = installId.Substring("station:".Length, sep - "station:".Length);
                string rec = installId.Substring(sep + 1);
                return new Nj.PlaceKey(new Nj.ImportKey(schema, rec));
            }
        }

        throw new InvalidOperationException($"Invalid station installation id '{installId}'.");
    }

    private static string EncodeOfficeImportRecord(Nj.OfficeKey office)
    {
        string text = office.ToString();
        if (Utf8NoBom.GetByteCount(text) > 200)
        {
            throw new InvalidOperationException($"Office import record '{text}' exceeds 200 UTF-8 bytes.");
        }

        return text;
    }

    private static Nj.OfficeKey ParseOfficeKeyFromImportRecord(string record)
    {
        int slash = record.LastIndexOf('/');
        if (slash <= 0 || slash + 1 >= record.Length)
        {
            throw new InvalidOperationException($"Invalid office import record '{record}'.");
        }

        string instText = record.Substring(0, slash);
        string officeName = record.Substring(slash + 1);
        return new Nj.OfficeKey(ParseActorKeyFromString(instText), officeName);
    }

    private static Nj.ActorKey ParseActorKeyFromString(string text)
    {
        int colon = text.IndexOf(':');
        if (colon > 0 && colon + 1 < text.Length)
        {
            return new Nj.ActorKey(new Nj.ImportKey(text.Substring(0, colon), text.Substring(colon + 1)));
        }

        return new Nj.ActorKey(text);
    }

    private static readonly string[] CharterRegions =
    {
        "north", "south", "east", "west", "inner", "outer", "high", "low",
        "far", "near", "mid", "deep", "open", "upper", "lower", "free",
    };

    private static readonly string[] CharterRoutes =
    {
        "berth", "quay", "beacon", "channel", "transit", "harbor", "lock", "lane",
        "convoy", "wharf", "basin", "shoal", "point", "reach", "strait", "gate",
    };

    private static readonly string[] CharterMaterials =
    {
        "ore", "hull", "iron", "amber", "silver", "copper", "steel", "timber",
        "alloy", "grain", "fuel", "water", "cobalt", "carbon", "nickel", "resin",
    };

    private static readonly string[] CharterKinds =
    {
        "charter", "covenant", "accord", "guarantee", "pledge", "compact", "indenture", "retainer",
        "settlement", "dispatch", "voucher", "warrant", "lease", "bond", "stipend", "trust",
    };

    private static string FormatCommitmentStatement(Nj.CommitmentKey ck)
    {
        byte[] utf8 = Utf8NoBom.GetBytes(ck.ToString());
        Span<byte> hash = stackalloc byte[32];
        using (SHA256 sha = SHA256.Create())
        {
            if (!sha.TryComputeHash(utf8, hash, out int written) || written != 32)
            {
                throw new InvalidOperationException("SHA256 computation failed.");
            }
        }

        string region = CharterRegions[hash[0] & 0x0F];
        string route = CharterRoutes[hash[1] & 0x0F];
        string mat = CharterMaterials[hash[2] & 0x0F];
        string kind = CharterKinds[hash[3] & 0x0F];
        string clause = ck.Index == 0 ? string.Empty : $" clause {ck.Index + 1}";
        return $"{region} {route} {mat} {kind}{clause}";
    }

    private static string NormalizeCivicOfficeName(string rawOfficeName)
    {
        if (string.IsNullOrWhiteSpace(rawOfficeName))
        {
            throw new ArgumentException("Office name cannot be empty.", nameof(rawOfficeName));
        }

        var sb = new StringBuilder(Math.Min(48, rawOfficeName.Length + 2));
        for (int i = 0; i < rawOfficeName.Length && sb.Length < 48; i++)
        {
            char ch = char.ToLowerInvariant(rawOfficeName[i]);
            if ((ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9') || ch == '_')
            {
                sb.Append(ch);
            }
            else
            {
                sb.Append('_');
            }
        }

        if (sb.Length == 0 || sb[0] < 'a' || sb[0] > 'z')
        {
            sb.Insert(0, 'o');
            if (sb.Length > 48) sb.Length = 48;
        }

        string candidate = sb.ToString();
        if (!CivicNameRegex.IsMatch(candidate))
        {
            throw new InvalidOperationException($"Normalized office name '{candidate}' failed civic-name regex.");
        }

        return candidate;
    }

    private static Nj.DeniedOrder MakeDenial(
        long tick,
        Nj.OfficeKey invokingOffice,
        Nj.StrategicOrderDraft draft,
        Nj.OrderDenialReason reason,
        string detail)
    {
        return new Nj.DeniedOrder(
            tick,
            invokingOffice.Institution,
            invokingOffice,
            draft.Id,
            draft.Payload.Kind,
            draft.Payload.ScopePlace,
            reason,
            detail);
    }

    private static ulong FoldHeadStateDigest(string stateDigest)
    {
        Nj.NjordrDigest digest = Nj.NjordrDigest.Create("aetheria.aetherlight-gate.v1");
        digest.WriteString(stateDigest ?? string.Empty);
        return digest.Finish();
    }

    private static ulong DigestOf<T>(T value) where T : Nj.INjordrDigestible
    {
        Nj.NjordrDigest digest = Nj.NjordrDigest.Create();
        value.WriteTo(ref digest);
        return digest.Finish();
    }

    private void EnsureNotDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(AetherlightTickBridge));
    }

    private void EnsureNotInAdmit()
    {
        if (_inAdmit) throw new InvalidOperationException("Operation is forbidden while Admit is in progress.");
    }

    // Internal test helpers for negative authorization & direct-Act verification
    internal Al.SubmitReceipt SubmitRawActForTest(
        Al.SubjectId actor,
        Al.AffordanceId affordance,
        Al.EntityId placeEntity,
        byte[] orderPayload)
    {
        EnsureNotDisposed();
        EnsureNotInAdmit();
        return SubmitCommand(Al.NarrativeCommand.Act(
            actor,
            affordance,
            bindings: new[] { new Al.RoleBinding(PlaceRole, Al.Target.Entity(placeEntity)) },
            orderPayload: orderPayload));
    }

    internal Al.SubmitReceipt SubmitCommandForTest(Al.NarrativeCommand command)
    {
        EnsureNotDisposed();
        EnsureNotInAdmit();
        return SubmitCommand(command);
    }

    internal Al.ImportKeyTarget LookupImportKeyForTest(Al.ImportKey key)
    {
        EnsureNotDisposed();
        EnsureNotInAdmit();
        return LookupImportKeyInternal(key).Found;
    }

    internal bool TryGetOfficeIncumbent(Nj.OfficeKey office, out Al.SubjectId incumbent) =>
        _officeIncumbents.TryGetValue(office, out incumbent);

    internal bool TryGetOfficeInstitution(Nj.OfficeKey office, out Al.SubjectId institution) =>
        _officeInstitutions.TryGetValue(office, out institution);

    internal bool TryGetPlaceEntity(Nj.PlaceKey place, out Al.EntityId entity) =>
        _placeEntities.TryGetValue(place, out entity);

    internal bool TryGetCellPlace(Nj.CellKey cell, out Al.EntityId entity) =>
        _cellPlaces.TryGetValue(cell, out entity);

    internal bool TryGetActorSubject(Nj.ActorKey actor, out Al.SubjectId subject) =>
        _actorSubjects.TryGetValue(actor, out subject);

    internal bool TryGetAffordance(Nj.OrderKind kind, out Al.AffordanceId affordance) =>
        _affordancesByKind.TryGetValue(kind, out affordance);

    internal bool TryGetStationAuthorityHolder(Nj.PlaceKey place, out Al.SubjectId holder)
    {
        if (_placeEntities.TryGetValue(place, out Al.EntityId entity))
        {
            return _stationAuthorityHolders.TryGetValue(entity, out holder);
        }

        holder = default;
        return false;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_attachedHost != null)
        {
            _attachedHost.ReleaseExternalClock();
            _attachedHost = null;
        }
        _system?.Dispose();
    }
}
