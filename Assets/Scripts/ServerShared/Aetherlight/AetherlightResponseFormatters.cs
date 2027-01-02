using System;
using System.Buffers;
using System.Collections.Generic;
using MessagePack;
using MessagePack.Formatters;

namespace Aetheria.Aetherlight
{
    public sealed partial class AetherlightResolver
    {
        internal static partial class AetherlightResolverMap
        {
            static partial void RegisterResponseFormatters(Dictionary<Type, object> map)
            {
                RegisterClass(map, new ErrorDtoFormatter());
                RegisterClass(map, new PatchSiteFormatter());
                RegisterClass(map, new PatchRefKindFormatter());
                RegisterClass(map, new PatchRefNameFormatter());
                RegisterClass(map, new PatchReferentFormatter());
                RegisterClass(map, new PatchMismatchFormatter());
                RegisterClass(map, new ActionMismatchFormatter());

                RegisterClass(map, new CreationReceiptFormatter());
                RegisterClass(map, new SubmitReceiptFormatter());
                RegisterClass(map, new HeadSnapshotFormatter());

                RegisterClass(map, new ObserverAffordanceFormatter());
                RegisterClass(map, new RouteViewFormatter());
                RegisterClass(map, new ChannelViewFormatter());
                RegisterClass(map, new HoldingViewFormatter());
                RegisterClass(map, new AuthorityGrantViewFormatter());
                RegisterClass(map, new OfficeViewFormatter());
                RegisterClass(map, new ForumViewFormatter());
                RegisterClass(map, new CommitmentViewFormatter());
                RegisterClass(map, new FavorViewFormatter());
                RegisterClass(map, new PressureViewFormatter());
                RegisterClass(map, new FactStandingViewFormatter());
                RegisterClass(map, new KnowledgeSourceViewFormatter());
                RegisterClass(map, new KnowledgeViewFormatter());
                RegisterClass(map, new ObserverSnapshotFormatter());

                RegisterClass(map, new InvocationViewFormatter());
                RegisterClass(map, new RoutineFulfilledFormatter());
                RegisterClass(map, new PressureWrittenFormatter());
                RegisterClass(map, new ResolvedSubjectFormatter());
                RegisterClass(map, new ResolvedEntityFormatter());
                RegisterClass(map, new ResolvedRouteFormatter());
                RegisterClass(map, new ResolvedAffordanceFormatter());
                RegisterClass(map, new ResolvedFactFormatter());
                RegisterClass(map, new ResolvedChannelFormatter());
                RegisterClass(map, new ResolvedOpFormatter());
                RegisterClass(map, new ResolvedPatchFormatter());
                RegisterClass(map, new CommitEffectFormatter());
                RegisterClass(map, new CommitDeltaFormatter());
                RegisterClass(map, new DeltaBatchFormatter());
                RegisterClass(map, new ArchivedDischargedCommitmentFormatter());
                RegisterClass(map, new ArchivedOrderActFormatter());
                RegisterClass(map, new ArchivedOrderBatchFormatter());

                RegisterClass(map, new SubjectsAtPlaceFormatter());
                RegisterClass(map, new ImportKeyTargetFormatter());
                RegisterClass(map, new LookupImportKeyResultFormatter());
                RegisterClass(map, new GateCheckResultFormatter());
                RegisterClass(map, new AffordanceCheckResultFormatter());
            }
        }
    }

    internal sealed class ErrorDtoFormatter : IMessagePackFormatter<ErrorDto>
    {
        public void Serialize(ref MessagePackWriter writer, ErrorDto value, MessagePackSerializerOptions options)
        {
            if (value == null) { writer.WriteNil(); return; }
            int count = 3
                + (value.PatchMismatches.Count > 0 ? 1 : 0)
                + (value.ActionMismatches.Count > 0 ? 1 : 0);
            writer.WriteMapHeader(count);
            writer.Write("status"); writer.Write(value.Status);
            writer.Write("code"); writer.Write(value.Code);
            writer.Write("message"); writer.Write(value.Message);
            if (value.PatchMismatches.Count > 0)
            {
                writer.Write("patch_mismatches");
                MsgPackMap.WriteArray(ref writer, value.PatchMismatches, options.Resolver.GetFormatterWithVerify<PatchMismatch>(), options);
            }
            if (value.ActionMismatches.Count > 0)
            {
                writer.Write("action_mismatches");
                MsgPackMap.WriteArray(ref writer, value.ActionMismatches, options.Resolver.GetFormatterWithVerify<ActionMismatch>(), options);
            }
        }

        public ErrorDto Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            int status = 0; bool hasStatus = false;
            string code = null;
            string message = null;
            PatchMismatch[] patchMismatches = Array.Empty<PatchMismatch>();
            ActionMismatch[] actionMismatches = Array.Empty<ActionMismatch>();

            var map = new MsgPackMapReader(ref reader);
            while (map.TryReadKey(ref reader, out string key))
            {
                switch (key)
                {
                    case "status": status = reader.ReadInt32(); hasStatus = true; break;
                    case "code": code = MsgPackMap.ReadStringRequired(ref reader, "code"); break;
                    case "message": message = MsgPackMap.ReadStringRequired(ref reader, "message"); break;
                    case "patch_mismatches":
                        if (!reader.TryReadNil())
                        {
                            patchMismatches = MsgPackMap.ReadArray(ref reader, options.Resolver.GetFormatterWithVerify<PatchMismatch>(), options);
                        }
                        break;
                    case "action_mismatches":
                        if (!reader.TryReadNil())
                        {
                            actionMismatches = MsgPackMap.ReadArray(ref reader, options.Resolver.GetFormatterWithVerify<ActionMismatch>(), options);
                        }
                        break;
                    default: reader.Skip(); break;
                }
            }

            MsgPackMap.Require(hasStatus, "status");
            MsgPackMap.Require(code != null, "code");
            MsgPackMap.Require(message != null, "message");
            return new ErrorDto(status, code, message, patchMismatches, actionMismatches);
        }
    }

    internal sealed class PatchSiteFormatter : IMessagePackFormatter<PatchSite>
    {
        public void Serialize(ref MessagePackWriter writer, PatchSite value, MessagePackSerializerOptions options)
        {
            if (value == null) { writer.WriteNil(); return; }
            switch (value)
            {
                case PatchSite.DeclarationSite decl:
                    writer.WriteMapHeader(2);
                    writer.Write("site"); writer.Write("declaration");
                    writer.Write("at"); writer.Write(decl.At.Value);
                    break;
                case PatchSite.OperationSite op:
                    writer.WriteMapHeader(2);
                    writer.Write("site"); writer.Write("operation");
                    writer.Write("at"); writer.Write(op.At);
                    break;
                default:
                    throw new MessagePackSerializationException($"Unsupported PatchSite '{value.GetType().Name}'.");
            }
        }

        public PatchSite Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            string site = null;
            ReadOnlySequence<byte> atBytes = default;
            bool hasAt = false;

            var map = new MsgPackMapReader(ref reader);
            while (map.TryReadKey(ref reader, out string key))
            {
                switch (key)
                {
                    case "site": site = MsgPackMap.ReadStringRequired(ref reader, "site"); break;
                    case "at": atBytes = reader.ReadRaw(); hasAt = true; break;
                    default: throw new MessagePackSerializationException($"Unexpected key '{key}' in PatchSite.");
                }
            }

            MsgPackMap.Require(site != null, "site");
            MsgPackMap.Require(hasAt, "at");
            var atReader = new MessagePackReader(atBytes);
            switch (site)
            {
                case "declaration":
                    return PatchSite.Declaration(new DraftHandle(MsgPackMap.ReadStringRequired(ref atReader, "at")));
                case "operation":
                    return PatchSite.Operation(atReader.ReadUInt32());
                default:
                    throw new MessagePackSerializationException($"Unknown PatchSite variant '{site}'.");
            }
        }
    }

    internal sealed class PatchRefKindFormatter : IMessagePackFormatter<PatchRefKind>
    {
        public void Serialize(ref MessagePackWriter writer, PatchRefKind value, MessagePackSerializerOptions options)
        {
            if (value == null) { writer.WriteNil(); return; }
            switch (value)
            {
                case PatchRefKind.SubjectRefKind s:
                    writer.WriteMapHeader(2);
                    writer.Write("namespace"); writer.Write("subject");
                    writer.Write("kind");
                    MsgPackMap.WriteNullableStruct(ref writer, s.Kind, options.Resolver.GetFormatterWithVerify<SubjectKind>(), options);
                    break;
                case PatchRefKind.EntityRefKind e:
                    writer.WriteMapHeader(2);
                    writer.Write("namespace"); writer.Write("entity");
                    writer.Write("kind");
                    options.Resolver.GetFormatterWithVerify<EntityKind>().Serialize(ref writer, e.Kind, options);
                    break;
                case PatchRefKind.EdgeRefKind edge:
                    writer.WriteMapHeader(2);
                    writer.Write("namespace"); writer.Write("edge");
                    writer.Write("kind");
                    options.Resolver.GetFormatterWithVerify<EdgeKind>().Serialize(ref writer, edge.Kind, options);
                    break;
                case PatchRefKind.AffordanceRefKind _:
                    writer.WriteMapHeader(1);
                    writer.Write("namespace"); writer.Write("affordance");
                    break;
                default:
                    throw new MessagePackSerializationException($"Unsupported PatchRefKind '{value.GetType().Name}'.");
            }
        }

        public PatchRefKind Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            string ns = null;
            ReadOnlySequence<byte> kindBytes = default;
            bool hasKind = false;

            var map = new MsgPackMapReader(ref reader);
            while (map.TryReadKey(ref reader, out string key))
            {
                switch (key)
                {
                    case "namespace": ns = MsgPackMap.ReadStringRequired(ref reader, "namespace"); break;
                    case "kind": kindBytes = reader.ReadRaw(); hasKind = true; break;
                    default: throw new MessagePackSerializationException($"Unexpected key '{key}' in PatchRefKind.");
                }
            }

            MsgPackMap.Require(ns != null, "namespace");
            switch (ns)
            {
                case "affordance":
                    if (hasKind)
                    {
                        var kr = new MessagePackReader(kindBytes);
                        if (!kr.TryReadNil())
                        {
                            throw new MessagePackSerializationException("PatchRefKind 'affordance' must not carry non-nil 'kind'.");
                        }
                    }
                    return PatchRefKind.Affordance;
                case "subject":
                {
                    MsgPackMap.Require(hasKind, "kind");
                    var kr = new MessagePackReader(kindBytes);
                    SubjectKind? sk = MsgPackMap.ReadNullableStruct(ref kr, options.Resolver.GetFormatterWithVerify<SubjectKind>(), options);
                    return PatchRefKind.Subject(sk);
                }
                case "entity":
                {
                    MsgPackMap.Require(hasKind, "kind");
                    var kr = new MessagePackReader(kindBytes);
                    EntityKind ek = options.Resolver.GetFormatterWithVerify<EntityKind>().Deserialize(ref kr, options);
                    return PatchRefKind.Entity(ek);
                }
                case "edge":
                {
                    MsgPackMap.Require(hasKind, "kind");
                    var kr = new MessagePackReader(kindBytes);
                    EdgeKind edgeKind = options.Resolver.GetFormatterWithVerify<EdgeKind>().Deserialize(ref kr, options);
                    return PatchRefKind.Edge(edgeKind);
                }
                default:
                    throw new MessagePackSerializationException($"Unknown PatchRefKind namespace '{ns}'.");
            }
        }
    }

    internal sealed class PatchRefNameFormatter : IMessagePackFormatter<PatchRefName>
    {
        public void Serialize(ref MessagePackWriter writer, PatchRefName value, MessagePackSerializerOptions options)
        {
            if (value == null) { writer.WriteNil(); return; }
            writer.WriteMapHeader(2);
            writer.Write("namespace");
            switch (value)
            {
                case PatchRefName.SubjectRef s:
                    writer.Write("subject");
                    writer.Write("ref");
                    WritePatchRef(ref writer, s.Ref, id => id.Value);
                    break;
                case PatchRefName.EntityRef e:
                    writer.Write("entity");
                    writer.Write("ref");
                    WritePatchRef(ref writer, e.Ref, id => id.Value);
                    break;
                case PatchRefName.EdgeRef edge:
                    writer.Write("edge");
                    writer.Write("ref");
                    WritePatchRef(ref writer, edge.Ref, id => id.Value);
                    break;
                case PatchRefName.AffordanceRef aff:
                    writer.Write("affordance");
                    writer.Write("ref");
                    WritePatchRef(ref writer, aff.Ref, id => id.Value);
                    break;
                default:
                    throw new MessagePackSerializationException($"Unsupported PatchRefName '{value.GetType().Name}'.");
            }
        }

        public PatchRefName Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            string ns = null;
            ReadOnlySequence<byte> refBytes = default;
            bool hasRef = false;

            var map = new MsgPackMapReader(ref reader);
            while (map.TryReadKey(ref reader, out string key))
            {
                switch (key)
                {
                    case "namespace": ns = MsgPackMap.ReadStringRequired(ref reader, "namespace"); break;
                    case "ref": refBytes = reader.ReadRaw(); hasRef = true; break;
                    default: throw new MessagePackSerializationException($"Unexpected key '{key}' in PatchRefName.");
                }
            }

            MsgPackMap.Require(ns != null, "namespace");
            MsgPackMap.Require(hasRef, "ref");
            var rr = new MessagePackReader(refBytes);
            switch (ns)
            {
                case "subject":
                    return PatchRefName.Subject(ReadPatchRef(ref rr, g => new SubjectId(g)));
                case "entity":
                    return PatchRefName.Entity(ReadPatchRef(ref rr, g => new EntityId(g)));
                case "edge":
                    return PatchRefName.Edge(ReadPatchRef(ref rr, g => new EdgeId(g)));
                case "affordance":
                    return PatchRefName.Affordance(ReadPatchRef(ref rr, g => new AffordanceId(g)));
                default:
                    throw new MessagePackSerializationException($"Unknown PatchRefName namespace '{ns}'.");
            }
        }

        private static void WritePatchRef<TId>(ref MessagePackWriter writer, Ref<TId> value, Func<TId, Guid> unwrap)
        {
            writer.WriteMapHeader(2);
            writer.Write("ref");
            if (value.IsDraft)
            {
                writer.Write("draft");
                writer.Write("value");
                writer.Write(value.DraftHandle.Value);
            }
            else
            {
                writer.Write("existing");
                writer.Write("value");
                Rfc4122Guid.Write(ref writer, unwrap(value.ExistingId));
            }
        }

        private static Ref<TId> ReadPatchRef<TId>(ref MessagePackReader reader, Func<Guid, TId> wrap)
        {
            string tag = null;
            ReadOnlySequence<byte> valueBytes = default;
            bool hasValue = false;

            var map = new MsgPackMapReader(ref reader);
            while (map.TryReadKey(ref reader, out string key))
            {
                switch (key)
                {
                    case "ref": tag = MsgPackMap.ReadStringRequired(ref reader, "ref"); break;
                    case "value": valueBytes = reader.ReadRaw(); hasValue = true; break;
                    default: throw new MessagePackSerializationException($"Unexpected key '{key}' in Ref.");
                }
            }

            MsgPackMap.Require(tag != null, "ref");
            MsgPackMap.Require(hasValue, "value");
            var vr = new MessagePackReader(valueBytes);
            switch (tag)
            {
                case "draft":
                    return Ref<TId>.Draft(new DraftHandle(MsgPackMap.ReadStringRequired(ref vr, "value")));
                case "existing":
                    return Ref<TId>.Existing(wrap(Rfc4122Guid.Read(ref vr)));
                default:
                    throw new MessagePackSerializationException($"Unknown Ref tag '{tag}'.");
            }
        }
    }

    internal sealed class PatchReferentFormatter : IMessagePackFormatter<PatchReferent>
    {
        public void Serialize(ref MessagePackWriter writer, PatchReferent value, MessagePackSerializerOptions options)
        {
            if (value == null) { writer.WriteNil(); return; }
            switch (value)
            {
                case PatchReferent.DraftReferent d:
                    writer.Write(d.Handle.Value);
                    break;
                case PatchReferent.CanonicalReferent c:
                    options.Resolver.GetFormatterWithVerify<PatchRefName>().Serialize(ref writer, c.Name, options);
                    break;
                default:
                    throw new MessagePackSerializationException($"Unsupported PatchReferent '{value.GetType().Name}'.");
            }
        }

        public PatchReferent Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            switch (reader.NextMessagePackType)
            {
                case MessagePackType.String:
                    return PatchReferent.Draft(new DraftHandle(reader.ReadString()));
                case MessagePackType.Map:
                    return PatchReferent.Canonical(
                        options.Resolver.GetFormatterWithVerify<PatchRefName>().Deserialize(ref reader, options));
                default:
                    throw new MessagePackSerializationException(
                        $"PatchReferent expected DraftHandle string or PatchRefName map, got {reader.NextMessagePackType}.");
            }
        }
    }

    internal sealed class PatchMismatchFormatter : IMessagePackFormatter<PatchMismatch>
    {
        public void Serialize(ref MessagePackWriter writer, PatchMismatch value, MessagePackSerializerOptions options)
        {
            if (value == null) { writer.WriteNil(); return; }
            int count = 1
                + (value.Handle.HasValue ? 1 : 0)
                + (value.Position.HasValue ? 1 : 0)
                + (value.Operation.HasValue ? 1 : 0)
                + (value.Site != null ? 1 : 0)
                + (value.Role.HasValue ? 1 : 0)
                + (value.Slot.HasValue ? 1 : 0)
                + (value.Band.HasValue ? 1 : 0)
                + (value.Referent != null ? 1 : 0)
                + (value.Resource != null ? 1 : 0)
                + (value.Expected != null ? 1 : 0)
                + (value.Actual != null ? 1 : 0);

            writer.WriteMapHeader(count);
            writer.Write("mismatch"); writer.Write(value.Kind);
            if (value.Handle.HasValue) { writer.Write("handle"); writer.Write(value.Handle.Value.Value); }
            if (value.Position.HasValue) { writer.Write("position"); writer.Write(value.Position.Value); }
            if (value.Operation.HasValue) { writer.Write("operation"); writer.Write(value.Operation.Value); }
            if (value.Site != null) { writer.Write("site"); options.Resolver.GetFormatterWithVerify<PatchSite>().Serialize(ref writer, value.Site, options); }
            if (value.Role.HasValue) { writer.Write("role"); writer.Write(value.Role.Value.Value); }
            if (value.Slot.HasValue) { writer.Write("slot"); writer.Write(value.Slot.Value); }
            if (value.Band.HasValue) { writer.Write("band"); writer.Write(value.Band.Value); }
            if (value.Referent != null) { writer.Write("referent"); options.Resolver.GetFormatterWithVerify<PatchReferent>().Serialize(ref writer, value.Referent, options); }
            if (value.Resource != null) { writer.Write("resource"); options.Resolver.GetFormatterWithVerify<PatchReferent>().Serialize(ref writer, value.Resource, options); }
            if (value.Expected != null) { writer.Write("expected"); options.Resolver.GetFormatterWithVerify<PatchRefKind>().Serialize(ref writer, value.Expected, options); }
            if (value.Actual != null) { writer.Write("actual"); options.Resolver.GetFormatterWithVerify<PatchRefKind>().Serialize(ref writer, value.Actual, options); }
        }

        public PatchMismatch Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            ReadOnlySequence<byte> raw = reader.ReadRaw();
            string detailJson = MessagePackSerializer.ConvertToJson(raw, options);

            var r = new MessagePackReader(raw);
            string kind = null;
            DraftHandle? handle = null;
            uint? position = null;
            uint? operation = null;
            PatchSite site = null;
            Role? role = null;
            uint? slot = null;
            uint? band = null;
            PatchReferent referent = null;
            PatchReferent resource = null;
            PatchRefKind expected = null;
            PatchRefKind actual = null;

            var map = new MsgPackMapReader(ref r);
            while (map.TryReadKey(ref r, out string key))
            {
                switch (key)
                {
                    case "mismatch": kind = MsgPackMap.ReadStringRequired(ref r, "mismatch"); break;
                    case "handle": handle = new DraftHandle(MsgPackMap.ReadStringRequired(ref r, "handle")); break;
                    case "position": position = r.ReadUInt32(); break;
                    case "operation": operation = r.ReadUInt32(); break;
                    case "site": site = options.Resolver.GetFormatterWithVerify<PatchSite>().Deserialize(ref r, options); break;
                    case "role": role = new Role(MsgPackMap.ReadStringRequired(ref r, "role")); break;
                    case "slot": slot = r.ReadUInt32(); break;
                    case "band": band = r.ReadUInt32(); break;
                    case "referent": referent = options.Resolver.GetFormatterWithVerify<PatchReferent>().Deserialize(ref r, options); break;
                    case "resource": resource = options.Resolver.GetFormatterWithVerify<PatchReferent>().Deserialize(ref r, options); break;
                    case "expected": expected = options.Resolver.GetFormatterWithVerify<PatchRefKind>().Deserialize(ref r, options); break;
                    case "actual": actual = options.Resolver.GetFormatterWithVerify<PatchRefKind>().Deserialize(ref r, options); break;
                    default: r.Skip(); break;
                }
            }

            MsgPackMap.Require(kind != null, "mismatch");
            return new PatchMismatch(
                kind,
                handle,
                position,
                operation,
                site,
                role,
                slot,
                band,
                referent,
                resource,
                expected,
                actual,
                detailJson);
        }
    }

    internal sealed class ActionMismatchFormatter : IMessagePackFormatter<ActionMismatch>
    {
        public void Serialize(ref MessagePackWriter writer, ActionMismatch value, MessagePackSerializerOptions options)
        {
            if (value == null) { writer.WriteNil(); return; }
            switch (value.Kind)
            {
                case ActionMismatchKind.UnboundRole: WriteRole(ref writer, "unbound_role", value.Role.Value); break;
                case ActionMismatchKind.UnknownRole: WriteRole(ref writer, "unknown_role", value.Role.Value); break;
                case ActionMismatchKind.DuplicateRoleBinding: WriteRole(ref writer, "duplicate_role_binding", value.Role.Value); break;
                case ActionMismatchKind.UnknownTarget: WriteRole(ref writer, "unknown_target", value.Role.Value); break;
                case ActionMismatchKind.TargetKindMismatch:
                    MsgPackTagged.WriteHeader(ref writer, "target_kind_mismatch");
                    writer.WriteMapHeader(3);
                    writer.Write("role"); writer.Write(value.Role.Value.Value);
                    writer.Write("expected"); options.Resolver.GetFormatterWithVerify<RefKindSpec>().Serialize(ref writer, value.Expected, options);
                    writer.Write("actual"); options.Resolver.GetFormatterWithVerify<RefKindSpec>().Serialize(ref writer, value.Actual, options);
                    break;
                case ActionMismatchKind.ActorNotPresent: WritePrecondition(ref writer, "actor_not_present", value.Precondition.Value); break;
                case ActionMismatchKind.TargetUnreachable: WritePrecondition(ref writer, "target_unreachable", value.Precondition.Value); break;
                case ActionMismatchKind.InsufficientHolding: WritePrecondition(ref writer, "insufficient_holding", value.Precondition.Value); break;
                case ActionMismatchKind.SlotNotProposed: WriteSlot(ref writer, "slot_not_proposed", value.Slot.Value); break;
                case ActionMismatchKind.UnknownSlot: WriteSlot(ref writer, "unknown_slot", value.Slot.Value); break;
                case ActionMismatchKind.DuplicateSlotProposal: WriteSlot(ref writer, "duplicate_slot_proposal", value.Slot.Value); break;
                case ActionMismatchKind.MagnitudeShapeMismatch: WriteSlot(ref writer, "magnitude_shape_mismatch", value.Slot.Value); break;
                case ActionMismatchKind.MagnitudeOverCeiling: WriteSlot(ref writer, "magnitude_over_ceiling", value.Slot.Value); break;
                case ActionMismatchKind.ZeroMagnitude: WriteSlot(ref writer, "zero_magnitude", value.Slot.Value); break;
                case ActionMismatchKind.SpeechRequired: MsgPackTagged.WriteUnit(ref writer, "speech_required"); break;
                case ActionMismatchKind.SpeechNotCarried: MsgPackTagged.WriteUnit(ref writer, "speech_not_carried"); break;
                case ActionMismatchKind.EmptySpeech: MsgPackTagged.WriteUnit(ref writer, "empty_speech"); break;
                case ActionMismatchKind.EmptyDisplay: MsgPackTagged.WriteUnit(ref writer, "empty_display"); break;
                case ActionMismatchKind.OrderNotCarried: MsgPackTagged.WriteUnit(ref writer, "order_not_carried"); break;
                case ActionMismatchKind.OrderRequired: MsgPackTagged.WriteUnit(ref writer, "order_required"); break;
                case ActionMismatchKind.EmptyOrderPayload: MsgPackTagged.WriteUnit(ref writer, "empty_order_payload"); break;
                case ActionMismatchKind.OrderPayloadTooLarge: MsgPackTagged.WriteUnit(ref writer, "order_payload_too_large"); break;
                case ActionMismatchKind.NotAuthorized: WritePrecondition(ref writer, "not_authorized", value.Precondition.Value); break;
                case ActionMismatchKind.NoStanding: WritePrecondition(ref writer, "no_standing", value.Precondition.Value); break;
                case ActionMismatchKind.ActorRoleBound: MsgPackTagged.WriteUnit(ref writer, "actor_role_bound"); break;
                case ActionMismatchKind.DelegationNotMonotone: WriteSlot(ref writer, "delegation_not_monotone", value.Slot.Value); break;
                case ActionMismatchKind.FactUnknown: WritePrecondition(ref writer, "fact_unknown", value.Precondition.Value); break;
                case ActionMismatchKind.NoAudience: WritePrecondition(ref writer, "no_audience", value.Precondition.Value); break;
                case ActionMismatchKind.CannotReach: WritePrecondition(ref writer, "cannot_reach", value.Precondition.Value); break;
                case ActionMismatchKind.NotCommitted: WritePrecondition(ref writer, "not_committed", value.Precondition.Value); break;
                default:
                    throw new MessagePackSerializationException($"Unsupported ActionMismatchKind '{value.Kind}'.");
            }
        }

        public ActionMismatch Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            MsgPackTagged.ReadEnvelope(ref reader, out string tag, out var dataBytes, out bool hasData);
            switch (tag)
            {
                case "unbound_role": return ActionMismatch.UnboundRole(ReadRole(tag, hasData, dataBytes));
                case "unknown_role": return ActionMismatch.UnknownRole(ReadRole(tag, hasData, dataBytes));
                case "duplicate_role_binding": return ActionMismatch.DuplicateRoleBinding(ReadRole(tag, hasData, dataBytes));
                case "unknown_target": return ActionMismatch.UnknownTarget(ReadRole(tag, hasData, dataBytes));
                case "target_kind_mismatch":
                {
                    MessagePackReader data = MsgPackTagged.EnsureData(tag, hasData, dataBytes);
                    string role = null; RefKindSpec expected = null; RefKindSpec actual = null;
                    var map = new MsgPackMapReader(ref data);
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "role": role = MsgPackMap.ReadStringRequired(ref data, "role"); break;
                            case "expected": expected = options.Resolver.GetFormatterWithVerify<RefKindSpec>().Deserialize(ref data, options); break;
                            case "actual": actual = options.Resolver.GetFormatterWithVerify<RefKindSpec>().Deserialize(ref data, options); break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(role != null, "role");
                    MsgPackMap.Require(expected != null, "expected");
                    MsgPackMap.Require(actual != null, "actual");
                    return ActionMismatch.TargetKindMismatch(new Role(role), expected, actual);
                }
                case "actor_not_present": return ActionMismatch.ActorNotPresent(ReadIndex(tag, "precondition", hasData, dataBytes));
                case "target_unreachable": return ActionMismatch.TargetUnreachable(ReadIndex(tag, "precondition", hasData, dataBytes));
                case "insufficient_holding": return ActionMismatch.InsufficientHolding(ReadIndex(tag, "precondition", hasData, dataBytes));
                case "slot_not_proposed": return ActionMismatch.SlotNotProposed(ReadIndex(tag, "slot", hasData, dataBytes));
                case "unknown_slot": return ActionMismatch.UnknownSlot(ReadIndex(tag, "slot", hasData, dataBytes));
                case "duplicate_slot_proposal": return ActionMismatch.DuplicateSlotProposal(ReadIndex(tag, "slot", hasData, dataBytes));
                case "magnitude_shape_mismatch": return ActionMismatch.MagnitudeShapeMismatch(ReadIndex(tag, "slot", hasData, dataBytes));
                case "magnitude_over_ceiling": return ActionMismatch.MagnitudeOverCeiling(ReadIndex(tag, "slot", hasData, dataBytes));
                case "zero_magnitude": return ActionMismatch.ZeroMagnitude(ReadIndex(tag, "slot", hasData, dataBytes));
                case "speech_required": MsgPackTagged.EnsureUnit(tag, hasData, dataBytes); return ActionMismatch.SpeechRequired;
                case "speech_not_carried": MsgPackTagged.EnsureUnit(tag, hasData, dataBytes); return ActionMismatch.SpeechNotCarried;
                case "empty_speech": MsgPackTagged.EnsureUnit(tag, hasData, dataBytes); return ActionMismatch.EmptySpeech;
                case "empty_display": MsgPackTagged.EnsureUnit(tag, hasData, dataBytes); return ActionMismatch.EmptyDisplay;
                case "order_not_carried": MsgPackTagged.EnsureUnit(tag, hasData, dataBytes); return ActionMismatch.OrderNotCarried;
                case "order_required": MsgPackTagged.EnsureUnit(tag, hasData, dataBytes); return ActionMismatch.OrderRequired;
                case "empty_order_payload": MsgPackTagged.EnsureUnit(tag, hasData, dataBytes); return ActionMismatch.EmptyOrderPayload;
                case "order_payload_too_large": MsgPackTagged.EnsureUnit(tag, hasData, dataBytes); return ActionMismatch.OrderPayloadTooLarge;
                case "not_authorized": return ActionMismatch.NotAuthorized(ReadIndex(tag, "precondition", hasData, dataBytes));
                case "no_standing": return ActionMismatch.NoStanding(ReadIndex(tag, "precondition", hasData, dataBytes));
                case "actor_role_bound": MsgPackTagged.EnsureUnit(tag, hasData, dataBytes); return ActionMismatch.ActorRoleBound;
                case "delegation_not_monotone": return ActionMismatch.DelegationNotMonotone(ReadIndex(tag, "slot", hasData, dataBytes));
                case "fact_unknown": return ActionMismatch.FactUnknown(ReadIndex(tag, "precondition", hasData, dataBytes));
                case "no_audience": return ActionMismatch.NoAudience(ReadIndex(tag, "precondition", hasData, dataBytes));
                case "cannot_reach": return ActionMismatch.CannotReach(ReadIndex(tag, "precondition", hasData, dataBytes));
                case "not_committed": return ActionMismatch.NotCommitted(ReadIndex(tag, "precondition", hasData, dataBytes));
                default:
                    throw MsgPackTagged.UnknownVariant("ActionMismatch", tag);
            }
        }

        private static void WriteRole(ref MessagePackWriter writer, string tag, Role role)
        {
            MsgPackTagged.WriteHeader(ref writer, tag);
            writer.WriteMapHeader(1);
            writer.Write("role"); writer.Write(role.Value);
        }

        private static void WritePrecondition(ref MessagePackWriter writer, string tag, uint precondition)
        {
            MsgPackTagged.WriteHeader(ref writer, tag);
            writer.WriteMapHeader(1);
            writer.Write("precondition"); writer.Write(precondition);
        }

        private static void WriteSlot(ref MessagePackWriter writer, string tag, uint slot)
        {
            MsgPackTagged.WriteHeader(ref writer, tag);
            writer.WriteMapHeader(1);
            writer.Write("slot"); writer.Write(slot);
        }

        private static Role ReadRole(string tag, bool hasData, ReadOnlySequence<byte> dataBytes)
        {
            MessagePackReader data = MsgPackTagged.EnsureData(tag, hasData, dataBytes);
            string role = null;
            var map = new MsgPackMapReader(ref data);
            while (map.TryReadKey(ref data, out string key))
            {
                if (key == "role") role = MsgPackMap.ReadStringRequired(ref data, "role");
                else data.Skip();
            }
            MsgPackMap.Require(role != null, "role");
            return new Role(role);
        }

        private static uint ReadIndex(string tag, string fieldName, bool hasData, ReadOnlySequence<byte> dataBytes)
        {
            MessagePackReader data = MsgPackTagged.EnsureData(tag, hasData, dataBytes);
            uint index = 0; bool hasIndex = false;
            var map = new MsgPackMapReader(ref data);
            while (map.TryReadKey(ref data, out string key))
            {
                if (key == fieldName) { index = data.ReadUInt32(); hasIndex = true; }
                else data.Skip();
            }
            MsgPackMap.Require(hasIndex, fieldName);
            return index;
        }
    }

    internal sealed class CreationReceiptFormatter : IMessagePackFormatter<CreationReceipt>
    {
        public void Serialize(ref MessagePackWriter writer, CreationReceipt value, MessagePackSerializerOptions options)
        {
            if (value == null) { writer.WriteNil(); return; }
            writer.WriteMapHeader(4);
            writer.Write("command_id"); Rfc4122Guid.Write(ref writer, value.CommandId.Value);
            writer.Write("world_id"); Rfc4122Guid.Write(ref writer, value.WorldId.Value);
            writer.Write("resulting_state_digest"); writer.Write(value.ResultingStateDigest);
            writer.Write("commit_digest"); writer.Write(value.CommitDigest);
        }

        public CreationReceipt Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            CommandId commandId = default; bool hasCmd = false;
            WorldId worldId = default; bool hasWorld = false;
            string stateDigest = null;
            string commitDigest = null;

            var map = new MsgPackMapReader(ref reader);
            while (map.TryReadKey(ref reader, out string key))
            {
                switch (key)
                {
                    case "command_id": commandId = new CommandId(Rfc4122Guid.Read(ref reader)); hasCmd = true; break;
                    case "world_id": worldId = new WorldId(Rfc4122Guid.Read(ref reader)); hasWorld = true; break;
                    case "resulting_state_digest": stateDigest = MsgPackMap.ReadStringRequired(ref reader, "resulting_state_digest"); break;
                    case "commit_digest": commitDigest = MsgPackMap.ReadStringRequired(ref reader, "commit_digest"); break;
                    default: reader.Skip(); break;
                }
            }

            MsgPackMap.Require(hasCmd, "command_id");
            MsgPackMap.Require(hasWorld, "world_id");
            MsgPackMap.Require(stateDigest != null, "resulting_state_digest");
            MsgPackMap.Require(commitDigest != null, "commit_digest");
            return new CreationReceipt(commandId, worldId, stateDigest, commitDigest);
        }
    }

    internal sealed class SubmitReceiptFormatter : IMessagePackFormatter<SubmitReceipt>
    {
        public void Serialize(ref MessagePackWriter writer, SubmitReceipt value, MessagePackSerializerOptions options)
        {
            if (value == null) { writer.WriteNil(); return; }
            int count = 4
                + (value.EventId.HasValue ? 1 : 0)
                + (value.OrderPayloadDigest != null ? 1 : 0);
            writer.WriteMapHeader(count);
            writer.Write("command_id"); Rfc4122Guid.Write(ref writer, value.CommandId.Value);
            writer.Write("resulting_revision"); writer.Write(value.ResultingRevision);
            writer.Write("resulting_state_digest"); writer.Write(value.ResultingStateDigest);
            writer.Write("commit_digest"); writer.Write(value.CommitDigest);
            if (value.EventId.HasValue) { writer.Write("event_id"); Rfc4122Guid.Write(ref writer, value.EventId.Value.Value); }
            if (value.OrderPayloadDigest != null) { writer.Write("order_payload_digest"); writer.Write(value.OrderPayloadDigest); }
        }

        public SubmitReceipt Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            CommandId commandId = default; bool hasCmd = false;
            ulong resultingRevision = 0; bool hasRev = false;
            string stateDigest = null;
            string commitDigest = null;
            EventId? eventId = null;
            string orderPayloadDigest = null;

            var map = new MsgPackMapReader(ref reader);
            while (map.TryReadKey(ref reader, out string key))
            {
                switch (key)
                {
                    case "command_id": commandId = new CommandId(Rfc4122Guid.Read(ref reader)); hasCmd = true; break;
                    case "resulting_revision": resultingRevision = reader.ReadUInt64(); hasRev = true; break;
                    case "resulting_state_digest": stateDigest = MsgPackMap.ReadStringRequired(ref reader, "resulting_state_digest"); break;
                    case "commit_digest": commitDigest = MsgPackMap.ReadStringRequired(ref reader, "commit_digest"); break;
                    case "event_id":
                        eventId = reader.TryReadNil() ? (EventId?)null : new EventId(Rfc4122Guid.Read(ref reader));
                        break;
                    case "order_payload_digest":
                        orderPayloadDigest = reader.TryReadNil() ? null : MsgPackMap.ReadStringRequired(ref reader, "order_payload_digest");
                        break;
                    default: reader.Skip(); break;
                }
            }

            MsgPackMap.Require(hasCmd, "command_id");
            MsgPackMap.Require(hasRev, "resulting_revision");
            MsgPackMap.Require(stateDigest != null, "resulting_state_digest");
            MsgPackMap.Require(commitDigest != null, "commit_digest");
            return new SubmitReceipt(commandId, resultingRevision, stateDigest, commitDigest, eventId, orderPayloadDigest);
        }
    }

    internal sealed class HeadSnapshotFormatter : IMessagePackFormatter<HeadSnapshot>
    {
        public void Serialize(ref MessagePackWriter writer, HeadSnapshot value, MessagePackSerializerOptions options)
        {
            if (value == null) { writer.WriteNil(); return; }
            writer.WriteMapHeader(6);
            writer.Write("world_id"); Rfc4122Guid.Write(ref writer, value.WorldId.Value);
            writer.Write("revision"); writer.Write(value.Revision);
            writer.Write("now"); writer.Write(value.Now.Value);
            writer.Write("state_digest"); writer.Write(value.StateDigest);
            writer.Write("last_commit_digest");
            if (value.LastCommitDigest == null) writer.WriteNil(); else writer.Write(value.LastCommitDigest);
            writer.Write("time_advance_count"); writer.Write(value.TimeAdvanceCount);
        }

        public HeadSnapshot Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            WorldId worldId = default; bool hasWorld = false;
            ulong revision = 0; bool hasRev = false;
            FictionalMinutes now = default; bool hasNow = false;
            string stateDigest = null;
            string lastCommitDigest = null; bool hasLast = false;
            ulong timeAdvanceCount = 0;

            var map = new MsgPackMapReader(ref reader);
            while (map.TryReadKey(ref reader, out string key))
            {
                switch (key)
                {
                    case "world_id": worldId = new WorldId(Rfc4122Guid.Read(ref reader)); hasWorld = true; break;
                    case "revision": revision = reader.ReadUInt64(); hasRev = true; break;
                    case "now": now = new FictionalMinutes(reader.ReadUInt64()); hasNow = true; break;
                    case "state_digest": stateDigest = MsgPackMap.ReadStringRequired(ref reader, "state_digest"); break;
                    case "last_commit_digest":
                        lastCommitDigest = reader.TryReadNil() ? null : MsgPackMap.ReadStringRequired(ref reader, "last_commit_digest");
                        hasLast = true;
                        break;
                    case "time_advance_count": timeAdvanceCount = reader.ReadUInt64(); break;
                    default: reader.Skip(); break;
                }
            }

            MsgPackMap.Require(hasWorld, "world_id");
            MsgPackMap.Require(hasRev, "revision");
            MsgPackMap.Require(hasNow, "now");
            MsgPackMap.Require(stateDigest != null, "state_digest");
            MsgPackMap.Require(hasLast, "last_commit_digest");
            return new HeadSnapshot(worldId, revision, now, stateDigest, lastCommitDigest, timeAdvanceCount);
        }
    }

    internal sealed class ObserverAffordanceFormatter : IMessagePackFormatter<ObserverAffordance>
    {
        public void Serialize(ref MessagePackWriter writer, ObserverAffordance value, MessagePackSerializerOptions options)
        {
            if (value == null) { writer.WriteNil(); return; }
            writer.WriteMapHeader(6);
            writer.Write("id"); Rfc4122Guid.Write(ref writer, value.Id.Value);
            writer.Write("kind"); writer.Write(value.Kind.Value);
            writer.Write("roles"); MsgPackMap.WriteArray(ref writer, value.Roles, options.Resolver.GetFormatterWithVerify<RoleSpec>(), options);
            writer.Write("carries_speech"); writer.Write(value.CarriesSpeech);
            writer.Write("carries_order"); writer.Write(value.CarriesOrder);
            writer.Write("render_path"); MsgPackMap.WriteNullableStruct(ref writer, value.RenderPath, options.Resolver.GetFormatterWithVerify<VerseRenderPath>(), options);
        }

        public ObserverAffordance Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            AffordanceId id = default; bool hasId = false;
            string kind = null;
            RoleSpec[] roles = null;
            bool carriesSpeech = false; bool hasSpeech = false;
            bool carriesOrder = false; bool hasOrder = false;
            VerseRenderPath? renderPath = null; bool hasRenderPath = false;

            var map = new MsgPackMapReader(ref reader);
            while (map.TryReadKey(ref reader, out string key))
            {
                switch (key)
                {
                    case "id": id = new AffordanceId(Rfc4122Guid.Read(ref reader)); hasId = true; break;
                    case "kind": kind = MsgPackMap.ReadStringRequired(ref reader, "kind"); break;
                    case "roles": roles = MsgPackMap.ReadArray(ref reader, options.Resolver.GetFormatterWithVerify<RoleSpec>(), options); break;
                    case "carries_speech": carriesSpeech = reader.ReadBoolean(); hasSpeech = true; break;
                    case "carries_order": carriesOrder = reader.ReadBoolean(); hasOrder = true; break;
                    case "render_path":
                        renderPath = MsgPackMap.ReadNullableStruct(ref reader, options.Resolver.GetFormatterWithVerify<VerseRenderPath>(), options);
                        hasRenderPath = true;
                        break;
                    default: reader.Skip(); break;
                }
            }

            MsgPackMap.Require(hasId, "id");
            MsgPackMap.Require(kind != null, "kind");
            MsgPackMap.Require(roles != null, "roles");
            MsgPackMap.Require(hasSpeech, "carries_speech");
            MsgPackMap.Require(hasOrder, "carries_order");
            MsgPackMap.Require(hasRenderPath, "render_path");
            return new ObserverAffordance(id, new AffordanceKindName(kind), roles, carriesSpeech, carriesOrder, renderPath);
        }
    }

    internal sealed class RouteViewFormatter : IMessagePackFormatter<RouteView>
    {
        public void Serialize(ref MessagePackWriter writer, RouteView value, MessagePackSerializerOptions options)
        {
            if (value == null) { writer.WriteNil(); return; }
            writer.WriteMapHeader(7);
            writer.Write("id"); Rfc4122Guid.Write(ref writer, value.Id.Value);
            writer.Write("label"); writer.Write(value.Label);
            writer.Write("from"); Rfc4122Guid.Write(ref writer, value.From.Value);
            writer.Write("to"); Rfc4122Guid.Write(ref writer, value.To.Value);
            writer.Write("access"); options.Resolver.GetFormatterWithVerify<AccessKind>().Serialize(ref writer, value.Access, options);
            writer.Write("cost"); writer.Write(value.Cost.Value);
            writer.Write("open"); writer.Write(value.Open);
        }

        public RouteView Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            EdgeId id = default; bool hasId = false;
            string label = null;
            EntityId from = default; bool hasFrom = false;
            EntityId to = default; bool hasTo = false;
            AccessKind access = null;
            Cost cost = default; bool hasCost = false;
            bool open = false; bool hasOpen = false;

            var map = new MsgPackMapReader(ref reader);
            while (map.TryReadKey(ref reader, out string key))
            {
                switch (key)
                {
                    case "id": id = new EdgeId(Rfc4122Guid.Read(ref reader)); hasId = true; break;
                    case "label": label = MsgPackMap.ReadStringRequired(ref reader, "label"); break;
                    case "from": from = new EntityId(Rfc4122Guid.Read(ref reader)); hasFrom = true; break;
                    case "to": to = new EntityId(Rfc4122Guid.Read(ref reader)); hasTo = true; break;
                    case "access": access = options.Resolver.GetFormatterWithVerify<AccessKind>().Deserialize(ref reader, options); break;
                    case "cost": cost = new Cost(reader.ReadUInt32()); hasCost = true; break;
                    case "open": open = reader.ReadBoolean(); hasOpen = true; break;
                    default: reader.Skip(); break;
                }
            }

            MsgPackMap.Require(hasId, "id");
            MsgPackMap.Require(label != null, "label");
            MsgPackMap.Require(hasFrom, "from");
            MsgPackMap.Require(hasTo, "to");
            MsgPackMap.Require(access != null, "access");
            MsgPackMap.Require(hasCost, "cost");
            MsgPackMap.Require(hasOpen, "open");
            return new RouteView(id, label, from, to, access, cost, open);
        }
    }

    internal sealed class ChannelViewFormatter : IMessagePackFormatter<ChannelView>
    {
        public void Serialize(ref MessagePackWriter writer, ChannelView value, MessagePackSerializerOptions options)
        {
            if (value == null) { writer.WriteNil(); return; }
            writer.WriteMapHeader(3);
            writer.Write("id"); Rfc4122Guid.Write(ref writer, value.Id.Value);
            writer.Write("reach"); options.Resolver.GetFormatterWithVerify<ChannelReach>().Serialize(ref writer, value.Reach, options);
            writer.Write("controller"); MsgPackMap.WriteNullableStruct(ref writer, value.Controller, options.Resolver.GetFormatterWithVerify<SubjectId>(), options);
        }

        public ChannelView Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            EntityId id = default; bool hasId = false;
            ChannelReach reach = null;
            SubjectId? controller = null; bool hasController = false;

            var map = new MsgPackMapReader(ref reader);
            while (map.TryReadKey(ref reader, out string key))
            {
                switch (key)
                {
                    case "id": id = new EntityId(Rfc4122Guid.Read(ref reader)); hasId = true; break;
                    case "reach": reach = options.Resolver.GetFormatterWithVerify<ChannelReach>().Deserialize(ref reader, options); break;
                    case "controller":
                        controller = MsgPackMap.ReadNullableStruct(ref reader, options.Resolver.GetFormatterWithVerify<SubjectId>(), options);
                        hasController = true;
                        break;
                    default: reader.Skip(); break;
                }
            }

            MsgPackMap.Require(hasId, "id");
            MsgPackMap.Require(reach != null, "reach");
            MsgPackMap.Require(hasController, "controller");
            return new ChannelView(id, reach, controller);
        }
    }

    internal sealed class HoldingViewFormatter : IMessagePackFormatter<HoldingView>
    {
        public void Serialize(ref MessagePackWriter writer, HoldingView value, MessagePackSerializerOptions options)
        {
            if (value == null) { writer.WriteNil(); return; }
            writer.WriteMapHeader(2);
            writer.Write("resource"); Rfc4122Guid.Write(ref writer, value.Resource.Value);
            writer.Write("quantity"); writer.Write(value.Quantity.Value);
        }

        public HoldingView Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            EntityId resource = default; bool hasRes = false;
            Quantity quantity = default; bool hasQty = false;

            var map = new MsgPackMapReader(ref reader);
            while (map.TryReadKey(ref reader, out string key))
            {
                switch (key)
                {
                    case "resource": resource = new EntityId(Rfc4122Guid.Read(ref reader)); hasRes = true; break;
                    case "quantity": quantity = new Quantity(reader.ReadUInt64()); hasQty = true; break;
                    default: reader.Skip(); break;
                }
            }

            MsgPackMap.Require(hasRes, "resource");
            MsgPackMap.Require(hasQty, "quantity");
            return new HoldingView(resource, quantity);
        }
    }

    internal sealed class AuthorityGrantViewFormatter : IMessagePackFormatter<AuthorityGrantView>
    {
        public void Serialize(ref MessagePackWriter writer, AuthorityGrantView value, MessagePackSerializerOptions options)
        {
            if (value == null) { writer.WriteNil(); return; }
            writer.WriteMapHeader(2);
            writer.Write("kind"); writer.Write(value.Kind.Value);
            writer.Write("over"); options.Resolver.GetFormatterWithVerify<AuthorityTarget>().Serialize(ref writer, value.Over, options);
        }

        public AuthorityGrantView Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            string kind = null;
            AuthorityTarget over = null;

            var map = new MsgPackMapReader(ref reader);
            while (map.TryReadKey(ref reader, out string key))
            {
                switch (key)
                {
                    case "kind": kind = MsgPackMap.ReadStringRequired(ref reader, "kind"); break;
                    case "over": over = options.Resolver.GetFormatterWithVerify<AuthorityTarget>().Deserialize(ref reader, options); break;
                    default: reader.Skip(); break;
                }
            }

            MsgPackMap.Require(kind != null, "kind");
            MsgPackMap.Require(over != null, "over");
            return new AuthorityGrantView(new AuthorityKindName(kind), over);
        }
    }

    internal sealed class OfficeViewFormatter : IMessagePackFormatter<OfficeView>
    {
        public void Serialize(ref MessagePackWriter writer, OfficeView value, MessagePackSerializerOptions options)
        {
            if (value == null) { writer.WriteNil(); return; }
            writer.WriteMapHeader(4);
            writer.Write("institution"); Rfc4122Guid.Write(ref writer, value.Institution.Value);
            writer.Write("office"); writer.Write(value.Office.Value);
            writer.Write("incumbent"); MsgPackMap.WriteNullableStruct(ref writer, value.Incumbent, options.Resolver.GetFormatterWithVerify<SubjectId>(), options);
            writer.Write("authority"); MsgPackMap.WriteArray(ref writer, value.Authority, options.Resolver.GetFormatterWithVerify<AuthorityGrantView>(), options);
        }

        public OfficeView Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            SubjectId institution = default; bool hasInst = false;
            string office = null;
            SubjectId? incumbent = null; bool hasInc = false;
            AuthorityGrantView[] authority = null;

            var map = new MsgPackMapReader(ref reader);
            while (map.TryReadKey(ref reader, out string key))
            {
                switch (key)
                {
                    case "institution": institution = new SubjectId(Rfc4122Guid.Read(ref reader)); hasInst = true; break;
                    case "office": office = MsgPackMap.ReadStringRequired(ref reader, "office"); break;
                    case "incumbent":
                        incumbent = MsgPackMap.ReadNullableStruct(ref reader, options.Resolver.GetFormatterWithVerify<SubjectId>(), options);
                        hasInc = true;
                        break;
                    case "authority": authority = MsgPackMap.ReadArray(ref reader, options.Resolver.GetFormatterWithVerify<AuthorityGrantView>(), options); break;
                    default: reader.Skip(); break;
                }
            }

            MsgPackMap.Require(hasInst, "institution");
            MsgPackMap.Require(office != null, "office");
            MsgPackMap.Require(hasInc, "incumbent");
            MsgPackMap.Require(authority != null, "authority");
            return new OfficeView(institution, new OfficeName(office), incumbent, authority);
        }
    }

    internal sealed class ForumViewFormatter : IMessagePackFormatter<ForumView>
    {
        public void Serialize(ref MessagePackWriter writer, ForumView value, MessagePackSerializerOptions options)
        {
            if (value == null) { writer.WriteNil(); return; }
            writer.WriteMapHeader(2);
            writer.Write("grievance"); writer.Write(value.Grievance.Value);
            writer.Write("forum"); Rfc4122Guid.Write(ref writer, value.Forum.Value);
        }

        public ForumView Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            string grievance = null;
            SubjectId forum = default; bool hasForum = false;

            var map = new MsgPackMapReader(ref reader);
            while (map.TryReadKey(ref reader, out string key))
            {
                switch (key)
                {
                    case "grievance": grievance = MsgPackMap.ReadStringRequired(ref reader, "grievance"); break;
                    case "forum": forum = new SubjectId(Rfc4122Guid.Read(ref reader)); hasForum = true; break;
                    default: reader.Skip(); break;
                }
            }

            MsgPackMap.Require(grievance != null, "grievance");
            MsgPackMap.Require(hasForum, "forum");
            return new ForumView(new GrievanceKindName(grievance), forum);
        }
    }

    internal sealed class CommitmentViewFormatter : IMessagePackFormatter<CommitmentView>
    {
        public void Serialize(ref MessagePackWriter writer, CommitmentView value, MessagePackSerializerOptions options)
        {
            if (value == null) { writer.WriteNil(); return; }
            writer.WriteMapHeader(7);
            writer.Write("key"); options.Resolver.GetFormatterWithVerify<CommitmentKey>().Serialize(ref writer, value.Key, options);
            writer.Write("kind"); options.Resolver.GetFormatterWithVerify<CommitmentKind>().Serialize(ref writer, value.Kind, options);
            writer.Write("counterparty"); MsgPackMap.WriteNullableStruct(ref writer, value.Counterparty, options.Resolver.GetFormatterWithVerify<SubjectId>(), options);
            writer.Write("due"); writer.Write(value.Due.Value);
            writer.Write("period"); MsgPackMap.WriteNullableStruct(ref writer, value.Period, options.Resolver.GetFormatterWithVerify<TickMinutes>(), options);
            writer.Write("statement"); writer.Write(value.Statement.Value);
            writer.Write("past_due"); writer.Write(value.PastDue);
        }

        public CommitmentView Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            CommitmentKey keyVal = default; bool hasKey = false;
            CommitmentKind kind = default; bool hasKind = false;
            SubjectId? counterparty = null; bool hasCounterparty = false;
            FictionalMinutes due = default; bool hasDue = false;
            TickMinutes? period = null; bool hasPeriod = false;
            string statement = null;
            bool pastDue = false; bool hasPastDue = false;

            var map = new MsgPackMapReader(ref reader);
            while (map.TryReadKey(ref reader, out string key))
            {
                switch (key)
                {
                    case "key": keyVal = options.Resolver.GetFormatterWithVerify<CommitmentKey>().Deserialize(ref reader, options); hasKey = true; break;
                    case "kind": kind = options.Resolver.GetFormatterWithVerify<CommitmentKind>().Deserialize(ref reader, options); hasKind = true; break;
                    case "counterparty":
                        counterparty = MsgPackMap.ReadNullableStruct(ref reader, options.Resolver.GetFormatterWithVerify<SubjectId>(), options);
                        hasCounterparty = true;
                        break;
                    case "due": due = new FictionalMinutes(reader.ReadUInt64()); hasDue = true; break;
                    case "period":
                        period = MsgPackMap.ReadNullableStruct(ref reader, options.Resolver.GetFormatterWithVerify<TickMinutes>(), options);
                        hasPeriod = true;
                        break;
                    case "statement": statement = MsgPackMap.ReadStringRequired(ref reader, "statement"); break;
                    case "past_due": pastDue = reader.ReadBoolean(); hasPastDue = true; break;
                    default: reader.Skip(); break;
                }
            }

            MsgPackMap.Require(hasKey, "key");
            MsgPackMap.Require(hasKind, "kind");
            MsgPackMap.Require(hasCounterparty, "counterparty");
            MsgPackMap.Require(hasDue, "due");
            MsgPackMap.Require(hasPeriod, "period");
            MsgPackMap.Require(statement != null, "statement");
            MsgPackMap.Require(hasPastDue, "past_due");
            return new CommitmentView(keyVal, kind, counterparty, due, period, new Statement(statement), pastDue);
        }
    }

    internal sealed class FavorViewFormatter : IMessagePackFormatter<FavorView>
    {
        public void Serialize(ref MessagePackWriter writer, FavorView value, MessagePackSerializerOptions options)
        {
            if (value == null) { writer.WriteNil(); return; }
            writer.WriteMapHeader(7);
            writer.Write("promisor"); Rfc4122Guid.Write(ref writer, value.Promisor.Value);
            writer.Write("key"); options.Resolver.GetFormatterWithVerify<CommitmentKey>().Serialize(ref writer, value.Key, options);
            writer.Write("kind"); options.Resolver.GetFormatterWithVerify<CommitmentKind>().Serialize(ref writer, value.Kind, options);
            writer.Write("due"); writer.Write(value.Due.Value);
            writer.Write("period"); MsgPackMap.WriteNullableStruct(ref writer, value.Period, options.Resolver.GetFormatterWithVerify<TickMinutes>(), options);
            writer.Write("statement"); writer.Write(value.Statement.Value);
            writer.Write("past_due"); writer.Write(value.PastDue);
        }

        public FavorView Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            SubjectId promisor = default; bool hasPromisor = false;
            CommitmentKey keyVal = default; bool hasKey = false;
            CommitmentKind kind = default; bool hasKind = false;
            FictionalMinutes due = default; bool hasDue = false;
            TickMinutes? period = null; bool hasPeriod = false;
            string statement = null;
            bool pastDue = false; bool hasPastDue = false;

            var map = new MsgPackMapReader(ref reader);
            while (map.TryReadKey(ref reader, out string key))
            {
                switch (key)
                {
                    case "promisor": promisor = new SubjectId(Rfc4122Guid.Read(ref reader)); hasPromisor = true; break;
                    case "key": keyVal = options.Resolver.GetFormatterWithVerify<CommitmentKey>().Deserialize(ref reader, options); hasKey = true; break;
                    case "kind": kind = options.Resolver.GetFormatterWithVerify<CommitmentKind>().Deserialize(ref reader, options); hasKind = true; break;
                    case "due": due = new FictionalMinutes(reader.ReadUInt64()); hasDue = true; break;
                    case "period":
                        period = MsgPackMap.ReadNullableStruct(ref reader, options.Resolver.GetFormatterWithVerify<TickMinutes>(), options);
                        hasPeriod = true;
                        break;
                    case "statement": statement = MsgPackMap.ReadStringRequired(ref reader, "statement"); break;
                    case "past_due": pastDue = reader.ReadBoolean(); hasPastDue = true; break;
                    default: reader.Skip(); break;
                }
            }

            MsgPackMap.Require(hasPromisor, "promisor");
            MsgPackMap.Require(hasKey, "key");
            MsgPackMap.Require(hasKind, "kind");
            MsgPackMap.Require(hasDue, "due");
            MsgPackMap.Require(hasPeriod, "period");
            MsgPackMap.Require(statement != null, "statement");
            MsgPackMap.Require(hasPastDue, "past_due");
            return new FavorView(promisor, keyVal, kind, due, period, new Statement(statement), pastDue);
        }
    }

    internal sealed class PressureViewFormatter : IMessagePackFormatter<PressureView>
    {
        public void Serialize(ref MessagePackWriter writer, PressureView value, MessagePackSerializerOptions options)
        {
            if (value == null) { writer.WriteNil(); return; }
            writer.WriteMapHeader(2);
            writer.Write("source"); options.Resolver.GetFormatterWithVerify<PressureSource>().Serialize(ref writer, value.Source, options);
            writer.Write("magnitude"); writer.Write(value.Magnitude.Value);
        }

        public PressureView Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            PressureSource source = null;
            PressureMagnitude magnitude = default; bool hasMag = false;

            var map = new MsgPackMapReader(ref reader);
            while (map.TryReadKey(ref reader, out string key))
            {
                switch (key)
                {
                    case "source": source = options.Resolver.GetFormatterWithVerify<PressureSource>().Deserialize(ref reader, options); break;
                    case "magnitude": magnitude = new PressureMagnitude(reader.ReadUInt32()); hasMag = true; break;
                    default: reader.Skip(); break;
                }
            }

            MsgPackMap.Require(source != null, "source");
            MsgPackMap.Require(hasMag, "magnitude");
            return new PressureView(source, magnitude);
        }
    }

    internal sealed class FactStandingViewFormatter : IMessagePackFormatter<FactStandingView>
    {
        public void Serialize(ref MessagePackWriter writer, FactStandingView value, MessagePackSerializerOptions options)
        {
            switch (value)
            {
                case FactStandingView.CanonicalStanding _:
                    MsgPackTagged.WriteUnit(ref writer, "canonical");
                    break;
                case FactStandingView.ClaimedStanding claimed:
                    MsgPackTagged.WriteHeader(ref writer, "claimed");
                    writer.WriteMapHeader(1);
                    writer.Write("by"); Rfc4122Guid.Write(ref writer, claimed.By.Value);
                    break;
                case FactStandingView.RuledStanding _:
                    MsgPackTagged.WriteUnit(ref writer, "ruled");
                    break;
                default:
                    throw new MessagePackSerializationException($"Unsupported FactStandingView '{value?.GetType().Name}'.");
            }
        }

        public FactStandingView Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            MsgPackTagged.ReadEnvelope(ref reader, out string tag, out var dataBytes, out bool hasData);
            switch (tag)
            {
                case "canonical":
                    MsgPackTagged.EnsureUnit(tag, hasData, dataBytes);
                    return FactStandingView.Canonical;
                case "ruled":
                    MsgPackTagged.EnsureUnit(tag, hasData, dataBytes);
                    return FactStandingView.Ruled;
                case "claimed":
                {
                    MessagePackReader data = MsgPackTagged.EnsureData(tag, hasData, dataBytes);
                    SubjectId by = default; bool hasBy = false;
                    var map = new MsgPackMapReader(ref data);
                    while (map.TryReadKey(ref data, out string key))
                    {
                        if (key == "by") { by = new SubjectId(Rfc4122Guid.Read(ref data)); hasBy = true; }
                        else data.Skip();
                    }
                    MsgPackMap.Require(hasBy, "by");
                    return FactStandingView.Claimed(by);
                }
                default:
                    throw MsgPackTagged.UnknownVariant("FactStandingView", tag);
            }
        }
    }

    internal sealed class KnowledgeSourceViewFormatter : IMessagePackFormatter<KnowledgeSourceView>
    {
        public void Serialize(ref MessagePackWriter writer, KnowledgeSourceView value, MessagePackSerializerOptions options)
        {
            switch (value)
            {
                case KnowledgeSourceView.WitnessedSource _:
                    MsgPackTagged.WriteUnit(ref writer, "witnessed");
                    break;
                case KnowledgeSourceView.ToldSource told:
                    MsgPackTagged.WriteHeader(ref writer, "told");
                    writer.WriteMapHeader(2);
                    writer.Write("by"); Rfc4122Guid.Write(ref writer, told.By.Value);
                    writer.Write("via"); MsgPackMap.WriteNullableStruct(ref writer, told.Via, options.Resolver.GetFormatterWithVerify<EntityId>(), options);
                    break;
                case KnowledgeSourceView.SeenSource seen:
                    MsgPackTagged.WriteHeader(ref writer, "seen");
                    writer.WriteMapHeader(1);
                    writer.Write("by"); Rfc4122Guid.Write(ref writer, seen.By.Value);
                    break;
                case KnowledgeSourceView.EvidencedSource _:
                    MsgPackTagged.WriteUnit(ref writer, "evidenced");
                    break;
                default:
                    throw new MessagePackSerializationException($"Unsupported KnowledgeSourceView '{value?.GetType().Name}'.");
            }
        }

        public KnowledgeSourceView Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            MsgPackTagged.ReadEnvelope(ref reader, out string tag, out var dataBytes, out bool hasData);
            switch (tag)
            {
                case "witnessed":
                    MsgPackTagged.EnsureUnit(tag, hasData, dataBytes);
                    return KnowledgeSourceView.Witnessed;
                case "evidenced":
                    MsgPackTagged.EnsureUnit(tag, hasData, dataBytes);
                    return KnowledgeSourceView.Evidenced;
                case "told":
                {
                    MessagePackReader data = MsgPackTagged.EnsureData(tag, hasData, dataBytes);
                    SubjectId by = default; bool hasBy = false;
                    EntityId? via = null; bool hasVia = false;
                    var map = new MsgPackMapReader(ref data);
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "by": by = new SubjectId(Rfc4122Guid.Read(ref data)); hasBy = true; break;
                            case "via":
                                via = MsgPackMap.ReadNullableStruct(ref data, options.Resolver.GetFormatterWithVerify<EntityId>(), options);
                                hasVia = true;
                                break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(hasBy, "by");
                    MsgPackMap.Require(hasVia, "via");
                    return KnowledgeSourceView.Told(by, via);
                }
                case "seen":
                {
                    MessagePackReader data = MsgPackTagged.EnsureData(tag, hasData, dataBytes);
                    SubjectId by = default; bool hasBy = false;
                    var map = new MsgPackMapReader(ref data);
                    while (map.TryReadKey(ref data, out string key))
                    {
                        if (key == "by") { by = new SubjectId(Rfc4122Guid.Read(ref data)); hasBy = true; }
                        else data.Skip();
                    }
                    MsgPackMap.Require(hasBy, "by");
                    return KnowledgeSourceView.Seen(by);
                }
                default:
                    throw MsgPackTagged.UnknownVariant("KnowledgeSourceView", tag);
            }
        }
    }

    internal sealed class KnowledgeViewFormatter : IMessagePackFormatter<KnowledgeView>
    {
        public void Serialize(ref MessagePackWriter writer, KnowledgeView value, MessagePackSerializerOptions options)
        {
            if (value == null) { writer.WriteNil(); return; }
            writer.WriteMapHeader(8);
            writer.Write("fact"); Rfc4122Guid.Write(ref writer, value.Fact.Value);
            writer.Write("import_key"); MsgPackMap.WriteNullableStruct(ref writer, value.ImportKey, options.Resolver.GetFormatterWithVerify<ImportKey>(), options);
            writer.Write("statement"); writer.Write(value.Statement.Value);
            writer.Write("standing"); options.Resolver.GetFormatterWithVerify<FactStandingView>().Serialize(ref writer, value.Standing, options);
            writer.Write("confidence"); options.Resolver.GetFormatterWithVerify<Confidence>().Serialize(ref writer, value.Confidence, options);
            writer.Write("source"); options.Resolver.GetFormatterWithVerify<KnowledgeSourceView>().Serialize(ref writer, value.Source, options);
            writer.Write("minted_at"); MsgPackMap.WriteNullableStruct(ref writer, value.MintedAt, UInt64Formatter.Instance, options);
            writer.Write("acquired_at"); writer.Write(value.AcquiredAt);
        }

        public KnowledgeView Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            EntityId fact = default; bool hasFact = false;
            ImportKey? importKey = null; bool hasImportKey = false;
            string statement = null;
            FactStandingView standing = null;
            Confidence confidence = default; bool hasConf = false;
            KnowledgeSourceView source = null;
            ulong? mintedAt = null; bool hasMintedAt = false;
            ulong acquiredAt = 0; bool hasAcquiredAt = false;

            var map = new MsgPackMapReader(ref reader);
            while (map.TryReadKey(ref reader, out string key))
            {
                switch (key)
                {
                    case "fact": fact = new EntityId(Rfc4122Guid.Read(ref reader)); hasFact = true; break;
                    case "import_key":
                        importKey = MsgPackMap.ReadNullableStruct(ref reader, options.Resolver.GetFormatterWithVerify<ImportKey>(), options);
                        hasImportKey = true;
                        break;
                    case "statement": statement = MsgPackMap.ReadStringRequired(ref reader, "statement"); break;
                    case "standing": standing = options.Resolver.GetFormatterWithVerify<FactStandingView>().Deserialize(ref reader, options); break;
                    case "confidence": confidence = options.Resolver.GetFormatterWithVerify<Confidence>().Deserialize(ref reader, options); hasConf = true; break;
                    case "source": source = options.Resolver.GetFormatterWithVerify<KnowledgeSourceView>().Deserialize(ref reader, options); break;
                    case "minted_at":
                        mintedAt = MsgPackMap.ReadNullableStruct(ref reader, UInt64Formatter.Instance, options);
                        hasMintedAt = true;
                        break;
                    case "acquired_at": acquiredAt = reader.ReadUInt64(); hasAcquiredAt = true; break;
                    default: reader.Skip(); break;
                }
            }

            MsgPackMap.Require(hasFact, "fact");
            MsgPackMap.Require(hasImportKey, "import_key");
            MsgPackMap.Require(statement != null, "statement");
            MsgPackMap.Require(standing != null, "standing");
            MsgPackMap.Require(hasConf, "confidence");
            MsgPackMap.Require(source != null, "source");
            MsgPackMap.Require(hasMintedAt, "minted_at");
            MsgPackMap.Require(hasAcquiredAt, "acquired_at");
            return new KnowledgeView(fact, importKey, new Statement(statement), standing, confidence, source, mintedAt, acquiredAt);
        }
    }

    internal sealed class ObserverSnapshotFormatter : IMessagePackFormatter<ObserverSnapshot>
    {
        public void Serialize(ref MessagePackWriter writer, ObserverSnapshot value, MessagePackSerializerOptions options)
        {
            if (value == null) { writer.WriteNil(); return; }
            writer.WriteMapHeader(24);
            writer.Write("world_id"); Rfc4122Guid.Write(ref writer, value.WorldId.Value);
            writer.Write("revision"); writer.Write(value.Revision);
            writer.Write("now"); writer.Write(value.Now.Value);
            writer.Write("state_digest"); writer.Write(value.StateDigest);
            writer.Write("subject_id"); Rfc4122Guid.Write(ref writer, value.SubjectId.Value);
            writer.Write("label"); writer.Write(value.Label);
            writer.Write("kind"); options.Resolver.GetFormatterWithVerify<SubjectKind>().Serialize(ref writer, value.Kind, options);
            writer.Write("import_key"); MsgPackMap.WriteNullableStruct(ref writer, value.ImportKey, options.Resolver.GetFormatterWithVerify<ImportKey>(), options);
            writer.Write("retired"); writer.Write(value.Retired);
            writer.Write("position"); MsgPackMap.WriteNullableStruct(ref writer, value.Position, options.Resolver.GetFormatterWithVerify<EntityId>(), options);
            writer.Write("last_acted_at"); MsgPackMap.WriteNullableStruct(ref writer, value.LastActedAt, UInt64Formatter.Instance, options);
            writer.Write("affordances"); MsgPackMap.WriteArray(ref writer, value.Affordances, options.Resolver.GetFormatterWithVerify<ObserverAffordance>(), options);
            writer.Write("routes"); MsgPackMap.WriteArray(ref writer, value.Routes, options.Resolver.GetFormatterWithVerify<RouteView>(), options);
            writer.Write("controls"); MsgPackMap.WriteArray(ref writer, value.Controls, options.Resolver.GetFormatterWithVerify<ChannelView>(), options);
            writer.Write("holdings"); MsgPackMap.WriteArray(ref writer, value.Holdings, options.Resolver.GetFormatterWithVerify<HoldingView>(), options);
            writer.Write("dependencies"); MsgPackMap.WriteArray(ref writer, value.Dependencies, options.Resolver.GetFormatterWithVerify<DependencyTarget>(), options);
            writer.Write("authority"); MsgPackMap.WriteArray(ref writer, value.Authority, options.Resolver.GetFormatterWithVerify<AuthorityGrantView>(), options);
            writer.Write("offices_held"); MsgPackMap.WriteArray(ref writer, value.OfficesHeld, options.Resolver.GetFormatterWithVerify<OfficeView>(), options);
            writer.Write("offices_granted"); MsgPackMap.WriteArray(ref writer, value.OfficesGranted, options.Resolver.GetFormatterWithVerify<OfficeView>(), options);
            writer.Write("redress"); MsgPackMap.WriteArray(ref writer, value.Redress, options.Resolver.GetFormatterWithVerify<ForumView>(), options);
            writer.Write("commitments_owed_by_self"); MsgPackMap.WriteArray(ref writer, value.CommitmentsOwedBySelf, options.Resolver.GetFormatterWithVerify<CommitmentView>(), options);
            writer.Write("favors_owed_to_self"); MsgPackMap.WriteArray(ref writer, value.FavorsOwedToSelf, options.Resolver.GetFormatterWithVerify<FavorView>(), options);
            writer.Write("pressures"); MsgPackMap.WriteArray(ref writer, value.Pressures, options.Resolver.GetFormatterWithVerify<PressureView>(), options);
            writer.Write("knowledge"); MsgPackMap.WriteArray(ref writer, value.Knowledge, options.Resolver.GetFormatterWithVerify<KnowledgeView>(), options);
        }

        public ObserverSnapshot Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            WorldId worldId = default; bool hasWorld = false;
            ulong revision = 0; bool hasRev = false;
            FictionalMinutes now = default; bool hasNow = false;
            string stateDigest = null;
            SubjectId subjectId = default; bool hasSubject = false;
            string label = null;
            SubjectKind kind = default; bool hasKind = false;
            ImportKey? importKey = null; bool hasImportKey = false;
            bool retired = false; bool hasRetired = false;
            EntityId? position = null; bool hasPosition = false;
            ulong? lastActedAt = null; bool hasLastActed = false;
            ObserverAffordance[] affordances = null;
            RouteView[] routes = null;
            ChannelView[] controls = null;
            HoldingView[] holdings = null;
            DependencyTarget[] dependencies = null;
            AuthorityGrantView[] authority = null;
            OfficeView[] officesHeld = null;
            OfficeView[] officesGranted = null;
            ForumView[] redress = null;
            CommitmentView[] commitments = null;
            FavorView[] favors = null;
            PressureView[] pressures = null;
            KnowledgeView[] knowledge = null;

            var map = new MsgPackMapReader(ref reader);
            while (map.TryReadKey(ref reader, out string key))
            {
                switch (key)
                {
                    case "world_id": worldId = new WorldId(Rfc4122Guid.Read(ref reader)); hasWorld = true; break;
                    case "revision": revision = reader.ReadUInt64(); hasRev = true; break;
                    case "now": now = new FictionalMinutes(reader.ReadUInt64()); hasNow = true; break;
                    case "state_digest": stateDigest = MsgPackMap.ReadStringRequired(ref reader, "state_digest"); break;
                    case "subject_id": subjectId = new SubjectId(Rfc4122Guid.Read(ref reader)); hasSubject = true; break;
                    case "label": label = MsgPackMap.ReadStringRequired(ref reader, "label"); break;
                    case "kind": kind = options.Resolver.GetFormatterWithVerify<SubjectKind>().Deserialize(ref reader, options); hasKind = true; break;
                    case "import_key": importKey = MsgPackMap.ReadNullableStruct(ref reader, options.Resolver.GetFormatterWithVerify<ImportKey>(), options); hasImportKey = true; break;
                    case "retired": retired = reader.ReadBoolean(); hasRetired = true; break;
                    case "position": position = MsgPackMap.ReadNullableStruct(ref reader, options.Resolver.GetFormatterWithVerify<EntityId>(), options); hasPosition = true; break;
                    case "last_acted_at": lastActedAt = MsgPackMap.ReadNullableStruct(ref reader, UInt64Formatter.Instance, options); hasLastActed = true; break;
                    case "affordances": affordances = MsgPackMap.ReadArray(ref reader, options.Resolver.GetFormatterWithVerify<ObserverAffordance>(), options); break;
                    case "routes": routes = MsgPackMap.ReadArray(ref reader, options.Resolver.GetFormatterWithVerify<RouteView>(), options); break;
                    case "controls": controls = MsgPackMap.ReadArray(ref reader, options.Resolver.GetFormatterWithVerify<ChannelView>(), options); break;
                    case "holdings": holdings = MsgPackMap.ReadArray(ref reader, options.Resolver.GetFormatterWithVerify<HoldingView>(), options); break;
                    case "dependencies": dependencies = MsgPackMap.ReadArray(ref reader, options.Resolver.GetFormatterWithVerify<DependencyTarget>(), options); break;
                    case "authority": authority = MsgPackMap.ReadArray(ref reader, options.Resolver.GetFormatterWithVerify<AuthorityGrantView>(), options); break;
                    case "offices_held": officesHeld = MsgPackMap.ReadArray(ref reader, options.Resolver.GetFormatterWithVerify<OfficeView>(), options); break;
                    case "offices_granted": officesGranted = MsgPackMap.ReadArray(ref reader, options.Resolver.GetFormatterWithVerify<OfficeView>(), options); break;
                    case "redress": redress = MsgPackMap.ReadArray(ref reader, options.Resolver.GetFormatterWithVerify<ForumView>(), options); break;
                    case "commitments_owed_by_self": commitments = MsgPackMap.ReadArray(ref reader, options.Resolver.GetFormatterWithVerify<CommitmentView>(), options); break;
                    case "favors_owed_to_self": favors = MsgPackMap.ReadArray(ref reader, options.Resolver.GetFormatterWithVerify<FavorView>(), options); break;
                    case "pressures": pressures = MsgPackMap.ReadArray(ref reader, options.Resolver.GetFormatterWithVerify<PressureView>(), options); break;
                    case "knowledge": knowledge = MsgPackMap.ReadArray(ref reader, options.Resolver.GetFormatterWithVerify<KnowledgeView>(), options); break;
                    default: reader.Skip(); break;
                }
            }

            MsgPackMap.Require(hasWorld, "world_id");
            MsgPackMap.Require(hasRev, "revision");
            MsgPackMap.Require(hasNow, "now");
            MsgPackMap.Require(stateDigest != null, "state_digest");
            MsgPackMap.Require(hasSubject, "subject_id");
            MsgPackMap.Require(label != null, "label");
            MsgPackMap.Require(hasKind, "kind");
            MsgPackMap.Require(hasImportKey, "import_key");
            MsgPackMap.Require(hasRetired, "retired");
            MsgPackMap.Require(hasPosition, "position");
            MsgPackMap.Require(hasLastActed, "last_acted_at");
            MsgPackMap.Require(affordances != null, "affordances");
            MsgPackMap.Require(routes != null, "routes");
            MsgPackMap.Require(controls != null, "controls");
            MsgPackMap.Require(holdings != null, "holdings");
            MsgPackMap.Require(dependencies != null, "dependencies");
            MsgPackMap.Require(authority != null, "authority");
            MsgPackMap.Require(officesHeld != null, "offices_held");
            MsgPackMap.Require(officesGranted != null, "offices_granted");
            MsgPackMap.Require(redress != null, "redress");
            MsgPackMap.Require(commitments != null, "commitments_owed_by_self");
            MsgPackMap.Require(favors != null, "favors_owed_to_self");
            MsgPackMap.Require(pressures != null, "pressures");
            MsgPackMap.Require(knowledge != null, "knowledge");

            return new ObserverSnapshot(
                worldId,
                revision,
                now,
                stateDigest,
                subjectId,
                label,
                kind,
                importKey,
                retired,
                position,
                lastActedAt,
                affordances,
                routes,
                controls,
                holdings,
                dependencies,
                authority,
                officesHeld,
                officesGranted,
                redress,
                commitments,
                favors,
                pressures,
                knowledge);
        }
    }

    internal sealed class InvocationViewFormatter : IMessagePackFormatter<InvocationView>
    {
        public void Serialize(ref MessagePackWriter writer, InvocationView value, MessagePackSerializerOptions options)
        {
            if (value == null) { writer.WriteNil(); return; }
            int count = 5 + (value.OrderPayload != null ? 1 : 0);
            writer.WriteMapHeader(count);
            writer.Write("affordance"); Rfc4122Guid.Write(ref writer, value.Affordance.Value);
            writer.Write("bindings"); MsgPackMap.WriteArray(ref writer, value.Bindings, options.Resolver.GetFormatterWithVerify<RoleBinding>(), options);
            writer.Write("proposed"); MsgPackMap.WriteArray(ref writer, value.Proposed, options.Resolver.GetFormatterWithVerify<ProposedEffect>(), options);
            writer.Write("speech"); MsgPackMap.WriteNullableStruct(ref writer, value.Speech, options.Resolver.GetFormatterWithVerify<Statement>(), options);
            writer.Write("display"); MsgPackMap.WriteNullableStruct(ref writer, value.Display, options.Resolver.GetFormatterWithVerify<Statement>(), options);
            if (value.OrderPayload != null)
            {
                writer.Write("order_payload");
                writer.Write(value.OrderPayload);
            }
        }

        public InvocationView Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            AffordanceId affordance = default; bool hasAff = false;
            RoleBinding[] bindings = null;
            ProposedEffect[] proposed = null;
            Statement? speech = null; bool hasSpeech = false;
            Statement? display = null; bool hasDisplay = false;
            byte[] orderPayload = null;

            var map = new MsgPackMapReader(ref reader);
            while (map.TryReadKey(ref reader, out string key))
            {
                switch (key)
                {
                    case "affordance": affordance = new AffordanceId(Rfc4122Guid.Read(ref reader)); hasAff = true; break;
                    case "bindings": bindings = MsgPackMap.ReadArray(ref reader, options.Resolver.GetFormatterWithVerify<RoleBinding>(), options); break;
                    case "proposed": proposed = MsgPackMap.ReadArray(ref reader, options.Resolver.GetFormatterWithVerify<ProposedEffect>(), options); break;
                    case "speech":
                        speech = MsgPackMap.ReadNullableStruct(ref reader, options.Resolver.GetFormatterWithVerify<Statement>(), options);
                        hasSpeech = true;
                        break;
                    case "display":
                        display = MsgPackMap.ReadNullableStruct(ref reader, options.Resolver.GetFormatterWithVerify<Statement>(), options);
                        hasDisplay = true;
                        break;
                    case "order_payload":
                        if (reader.TryReadNil())
                        {
                            orderPayload = null;
                        }
                        else if (reader.NextMessagePackType == MessagePackType.Binary)
                        {
                            orderPayload = ByteArrayFormatter.Instance.Deserialize(ref reader, options);
                        }
                        else
                        {
                            throw new MessagePackSerializationException(
                                $"InvocationView.order_payload must be MessagePack bin or nil, got {reader.NextMessagePackType}.");
                        }
                        break;
                    default: reader.Skip(); break;
                }
            }

            MsgPackMap.Require(hasAff, "affordance");
            MsgPackMap.Require(bindings != null, "bindings");
            MsgPackMap.Require(proposed != null, "proposed");
            MsgPackMap.Require(hasSpeech, "speech");
            MsgPackMap.Require(hasDisplay, "display");
            return new InvocationView(affordance, bindings, proposed, speech, display, orderPayload);
        }
    }

    internal sealed class RoutineFulfilledFormatter : IMessagePackFormatter<RoutineFulfilled>
    {
        public void Serialize(ref MessagePackWriter writer, RoutineFulfilled value, MessagePackSerializerOptions options)
        {
            if (value == null) { writer.WriteNil(); return; }
            writer.WriteMapHeader(3);
            writer.Write("subject"); Rfc4122Guid.Write(ref writer, value.Subject.Value);
            writer.Write("key"); options.Resolver.GetFormatterWithVerify<CommitmentKey>().Serialize(ref writer, value.Key, options);
            writer.Write("next_due"); writer.Write(value.NextDue.Value);
        }

        public RoutineFulfilled Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            SubjectId subject = default; bool hasSub = false;
            CommitmentKey keyVal = default; bool hasKey = false;
            FictionalMinutes nextDue = default; bool hasDue = false;

            var map = new MsgPackMapReader(ref reader);
            while (map.TryReadKey(ref reader, out string key))
            {
                switch (key)
                {
                    case "subject": subject = new SubjectId(Rfc4122Guid.Read(ref reader)); hasSub = true; break;
                    case "key": keyVal = options.Resolver.GetFormatterWithVerify<CommitmentKey>().Deserialize(ref reader, options); hasKey = true; break;
                    case "next_due": nextDue = new FictionalMinutes(reader.ReadUInt64()); hasDue = true; break;
                    default: reader.Skip(); break;
                }
            }

            MsgPackMap.Require(hasSub, "subject");
            MsgPackMap.Require(hasKey, "key");
            MsgPackMap.Require(hasDue, "next_due");
            return new RoutineFulfilled(subject, keyVal, nextDue);
        }
    }

    internal sealed class PressureWrittenFormatter : IMessagePackFormatter<PressureWritten>
    {
        public void Serialize(ref MessagePackWriter writer, PressureWritten value, MessagePackSerializerOptions options)
        {
            if (value == null) { writer.WriteNil(); return; }
            writer.WriteMapHeader(3);
            writer.Write("target"); Rfc4122Guid.Write(ref writer, value.Target.Value);
            writer.Write("source"); options.Resolver.GetFormatterWithVerify<PressureSource>().Serialize(ref writer, value.Source, options);
            writer.Write("magnitude"); writer.Write(value.Magnitude.Value);
        }

        public PressureWritten Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            SubjectId target = default; bool hasTarget = false;
            PressureSource source = null;
            PressureMagnitude magnitude = default; bool hasMag = false;

            var map = new MsgPackMapReader(ref reader);
            while (map.TryReadKey(ref reader, out string key))
            {
                switch (key)
                {
                    case "target": target = new SubjectId(Rfc4122Guid.Read(ref reader)); hasTarget = true; break;
                    case "source": source = options.Resolver.GetFormatterWithVerify<PressureSource>().Deserialize(ref reader, options); break;
                    case "magnitude": magnitude = new PressureMagnitude(reader.ReadUInt32()); hasMag = true; break;
                    default: reader.Skip(); break;
                }
            }

            MsgPackMap.Require(hasTarget, "target");
            MsgPackMap.Require(source != null, "source");
            MsgPackMap.Require(hasMag, "magnitude");
            return new PressureWritten(target, source, magnitude);
        }
    }

    internal sealed class ResolvedSubjectFormatter : IMessagePackFormatter<ResolvedSubject>
    {
        public void Serialize(ref MessagePackWriter writer, ResolvedSubject value, MessagePackSerializerOptions options)
        {
            if (value == null) { writer.WriteNil(); return; }
            writer.WriteMapHeader(6);
            writer.Write("subject_id"); Rfc4122Guid.Write(ref writer, value.SubjectId.Value);
            writer.Write("label"); writer.Write(value.Label);
            writer.Write("kind"); options.Resolver.GetFormatterWithVerify<SubjectKind>().Serialize(ref writer, value.Kind, options);
            writer.Write("import_key"); MsgPackMap.WriteNullableStruct(ref writer, value.ImportKey, options.Resolver.GetFormatterWithVerify<ImportKey>(), options);
            writer.Write("affordances"); MsgPackMap.WriteArray(ref writer, value.Affordances, options.Resolver.GetFormatterWithVerify<AffordanceId>(), options);
            writer.Write("position"); MsgPackMap.WriteNullableStruct(ref writer, value.Position, options.Resolver.GetFormatterWithVerify<EntityId>(), options);
        }

        public ResolvedSubject Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            SubjectId subjectId = default; bool hasSub = false;
            string label = null;
            SubjectKind kind = default; bool hasKind = false;
            ImportKey? importKey = null; bool hasIk = false;
            AffordanceId[] affordances = null;
            EntityId? position = null; bool hasPos = false;

            var map = new MsgPackMapReader(ref reader);
            while (map.TryReadKey(ref reader, out string key))
            {
                switch (key)
                {
                    case "subject_id": subjectId = new SubjectId(Rfc4122Guid.Read(ref reader)); hasSub = true; break;
                    case "label": label = MsgPackMap.ReadStringRequired(ref reader, "label"); break;
                    case "kind": kind = options.Resolver.GetFormatterWithVerify<SubjectKind>().Deserialize(ref reader, options); hasKind = true; break;
                    case "import_key": importKey = MsgPackMap.ReadNullableStruct(ref reader, options.Resolver.GetFormatterWithVerify<ImportKey>(), options); hasIk = true; break;
                    case "affordances": affordances = MsgPackMap.ReadArray(ref reader, options.Resolver.GetFormatterWithVerify<AffordanceId>(), options); break;
                    case "position": position = MsgPackMap.ReadNullableStruct(ref reader, options.Resolver.GetFormatterWithVerify<EntityId>(), options); hasPos = true; break;
                    default: reader.Skip(); break;
                }
            }

            MsgPackMap.Require(hasSub, "subject_id");
            MsgPackMap.Require(label != null, "label");
            MsgPackMap.Require(hasKind, "kind");
            MsgPackMap.Require(hasIk, "import_key");
            MsgPackMap.Require(affordances != null, "affordances");
            MsgPackMap.Require(hasPos, "position");
            return new ResolvedSubject(subjectId, label, kind, importKey, affordances, position);
        }
    }

    internal sealed class ResolvedEntityFormatter : IMessagePackFormatter<ResolvedEntity>
    {
        public void Serialize(ref MessagePackWriter writer, ResolvedEntity value, MessagePackSerializerOptions options)
        {
            if (value == null) { writer.WriteNil(); return; }
            writer.WriteMapHeader(5);
            writer.Write("entity_id"); Rfc4122Guid.Write(ref writer, value.EntityId.Value);
            writer.Write("label"); writer.Write(value.Label);
            writer.Write("kind"); options.Resolver.GetFormatterWithVerify<EntityKind>().Serialize(ref writer, value.Kind, options);
            writer.Write("container"); MsgPackMap.WriteNullableStruct(ref writer, value.Container, options.Resolver.GetFormatterWithVerify<EntityId>(), options);
            writer.Write("import_key"); MsgPackMap.WriteNullableStruct(ref writer, value.ImportKey, options.Resolver.GetFormatterWithVerify<ImportKey>(), options);
        }

        public ResolvedEntity Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            EntityId entityId = default; bool hasId = false;
            string label = null;
            EntityKind kind = default; bool hasKind = false;
            EntityId? container = null; bool hasContainer = false;
            ImportKey? importKey = null; bool hasIk = false;

            var map = new MsgPackMapReader(ref reader);
            while (map.TryReadKey(ref reader, out string key))
            {
                switch (key)
                {
                    case "entity_id": entityId = new EntityId(Rfc4122Guid.Read(ref reader)); hasId = true; break;
                    case "label": label = MsgPackMap.ReadStringRequired(ref reader, "label"); break;
                    case "kind": kind = options.Resolver.GetFormatterWithVerify<EntityKind>().Deserialize(ref reader, options); hasKind = true; break;
                    case "container": container = MsgPackMap.ReadNullableStruct(ref reader, options.Resolver.GetFormatterWithVerify<EntityId>(), options); hasContainer = true; break;
                    case "import_key": importKey = MsgPackMap.ReadNullableStruct(ref reader, options.Resolver.GetFormatterWithVerify<ImportKey>(), options); hasIk = true; break;
                    default: reader.Skip(); break;
                }
            }

            MsgPackMap.Require(hasId, "entity_id");
            MsgPackMap.Require(label != null, "label");
            MsgPackMap.Require(hasKind, "kind");
            MsgPackMap.Require(hasContainer, "container");
            MsgPackMap.Require(hasIk, "import_key");
            return new ResolvedEntity(entityId, label, kind, container, importKey);
        }
    }

    internal sealed class ResolvedRouteFormatter : IMessagePackFormatter<ResolvedRoute>
    {
        public void Serialize(ref MessagePackWriter writer, ResolvedRoute value, MessagePackSerializerOptions options)
        {
            if (value == null) { writer.WriteNil(); return; }
            writer.WriteMapHeader(7);
            writer.Write("edge_id"); Rfc4122Guid.Write(ref writer, value.EdgeId.Value);
            writer.Write("label"); writer.Write(value.Label);
            writer.Write("from"); Rfc4122Guid.Write(ref writer, value.From.Value);
            writer.Write("to"); Rfc4122Guid.Write(ref writer, value.To.Value);
            writer.Write("access"); options.Resolver.GetFormatterWithVerify<AccessKind>().Serialize(ref writer, value.Access, options);
            writer.Write("cost"); writer.Write(value.Cost.Value);
            writer.Write("open"); writer.Write(value.Open);
        }

        public ResolvedRoute Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            EdgeId edgeId = default; bool hasId = false;
            string label = null;
            EntityId from = default; bool hasFrom = false;
            EntityId to = default; bool hasTo = false;
            AccessKind access = null;
            Cost cost = default; bool hasCost = false;
            bool open = false; bool hasOpen = false;

            var map = new MsgPackMapReader(ref reader);
            while (map.TryReadKey(ref reader, out string key))
            {
                switch (key)
                {
                    case "edge_id": edgeId = new EdgeId(Rfc4122Guid.Read(ref reader)); hasId = true; break;
                    case "label": label = MsgPackMap.ReadStringRequired(ref reader, "label"); break;
                    case "from": from = new EntityId(Rfc4122Guid.Read(ref reader)); hasFrom = true; break;
                    case "to": to = new EntityId(Rfc4122Guid.Read(ref reader)); hasTo = true; break;
                    case "access": access = options.Resolver.GetFormatterWithVerify<AccessKind>().Deserialize(ref reader, options); break;
                    case "cost": cost = new Cost(reader.ReadUInt32()); hasCost = true; break;
                    case "open": open = reader.ReadBoolean(); hasOpen = true; break;
                    default: reader.Skip(); break;
                }
            }

            MsgPackMap.Require(hasId, "edge_id");
            MsgPackMap.Require(label != null, "label");
            MsgPackMap.Require(hasFrom, "from");
            MsgPackMap.Require(hasTo, "to");
            MsgPackMap.Require(access != null, "access");
            MsgPackMap.Require(hasCost, "cost");
            MsgPackMap.Require(hasOpen, "open");
            return new ResolvedRoute(edgeId, label, from, to, access, cost, open);
        }
    }

    internal sealed class ResolvedAffordanceFormatter : IMessagePackFormatter<ResolvedAffordance>
    {
        public void Serialize(ref MessagePackWriter writer, ResolvedAffordance value, MessagePackSerializerOptions options)
        {
            if (value == null) { writer.WriteNil(); return; }
            writer.WriteMapHeader(4);
            writer.Write("affordance_id"); Rfc4122Guid.Write(ref writer, value.AffordanceId.Value);
            writer.Write("kind"); writer.Write(value.Kind.Value);
            writer.Write("carries_speech"); writer.Write(value.CarriesSpeech);
            writer.Write("carries_order"); writer.Write(value.CarriesOrder);
        }

        public ResolvedAffordance Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            AffordanceId affId = default; bool hasId = false;
            string kind = null;
            bool carriesSpeech = false; bool hasSpeech = false;
            bool carriesOrder = false; bool hasOrder = false;

            var map = new MsgPackMapReader(ref reader);
            while (map.TryReadKey(ref reader, out string key))
            {
                switch (key)
                {
                    case "affordance_id": affId = new AffordanceId(Rfc4122Guid.Read(ref reader)); hasId = true; break;
                    case "kind": kind = MsgPackMap.ReadStringRequired(ref reader, "kind"); break;
                    case "carries_speech": carriesSpeech = reader.ReadBoolean(); hasSpeech = true; break;
                    case "carries_order": carriesOrder = reader.ReadBoolean(); hasOrder = true; break;
                    default: reader.Skip(); break;
                }
            }

            MsgPackMap.Require(hasId, "affordance_id");
            MsgPackMap.Require(kind != null, "kind");
            MsgPackMap.Require(hasSpeech, "carries_speech");
            MsgPackMap.Require(hasOrder, "carries_order");
            return new ResolvedAffordance(affId, new AffordanceKindName(kind), carriesSpeech, carriesOrder);
        }
    }

    internal sealed class ResolvedFactFormatter : IMessagePackFormatter<ResolvedFact>
    {
        public void Serialize(ref MessagePackWriter writer, ResolvedFact value, MessagePackSerializerOptions options)
        {
            if (value == null) { writer.WriteNil(); return; }
            writer.WriteMapHeader(5);
            writer.Write("entity_id"); Rfc4122Guid.Write(ref writer, value.EntityId.Value);
            writer.Write("label"); writer.Write(value.Label);
            writer.Write("import_key"); MsgPackMap.WriteNullableStruct(ref writer, value.ImportKey, options.Resolver.GetFormatterWithVerify<ImportKey>(), options);
            writer.Write("statement"); writer.Write(value.Statement.Value);
            writer.Write("standing"); options.Resolver.GetFormatterWithVerify<FactStandingView>().Serialize(ref writer, value.Standing, options);
        }

        public ResolvedFact Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            EntityId entityId = default; bool hasId = false;
            string label = null;
            ImportKey? importKey = null; bool hasIk = false;
            string statement = null;
            FactStandingView standing = null;

            var map = new MsgPackMapReader(ref reader);
            while (map.TryReadKey(ref reader, out string key))
            {
                switch (key)
                {
                    case "entity_id": entityId = new EntityId(Rfc4122Guid.Read(ref reader)); hasId = true; break;
                    case "label": label = MsgPackMap.ReadStringRequired(ref reader, "label"); break;
                    case "import_key": importKey = MsgPackMap.ReadNullableStruct(ref reader, options.Resolver.GetFormatterWithVerify<ImportKey>(), options); hasIk = true; break;
                    case "statement": statement = MsgPackMap.ReadStringRequired(ref reader, "statement"); break;
                    case "standing": standing = options.Resolver.GetFormatterWithVerify<FactStandingView>().Deserialize(ref reader, options); break;
                    default: reader.Skip(); break;
                }
            }

            MsgPackMap.Require(hasId, "entity_id");
            MsgPackMap.Require(label != null, "label");
            MsgPackMap.Require(hasIk, "import_key");
            MsgPackMap.Require(statement != null, "statement");
            MsgPackMap.Require(standing != null, "standing");
            return new ResolvedFact(entityId, label, importKey, new Statement(statement), standing);
        }
    }

    internal sealed class ResolvedChannelFormatter : IMessagePackFormatter<ResolvedChannel>
    {
        public void Serialize(ref MessagePackWriter writer, ResolvedChannel value, MessagePackSerializerOptions options)
        {
            if (value == null) { writer.WriteNil(); return; }
            writer.WriteMapHeader(4);
            writer.Write("entity_id"); Rfc4122Guid.Write(ref writer, value.EntityId.Value);
            writer.Write("label"); writer.Write(value.Label);
            writer.Write("reach"); options.Resolver.GetFormatterWithVerify<ChannelReach>().Serialize(ref writer, value.Reach, options);
            writer.Write("controller"); MsgPackMap.WriteNullableStruct(ref writer, value.Controller, options.Resolver.GetFormatterWithVerify<SubjectId>(), options);
        }

        public ResolvedChannel Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            EntityId entityId = default; bool hasId = false;
            string label = null;
            ChannelReach reach = null;
            SubjectId? controller = null; bool hasCtrl = false;

            var map = new MsgPackMapReader(ref reader);
            while (map.TryReadKey(ref reader, out string key))
            {
                switch (key)
                {
                    case "entity_id": entityId = new EntityId(Rfc4122Guid.Read(ref reader)); hasId = true; break;
                    case "label": label = MsgPackMap.ReadStringRequired(ref reader, "label"); break;
                    case "reach": reach = options.Resolver.GetFormatterWithVerify<ChannelReach>().Deserialize(ref reader, options); break;
                    case "controller": controller = MsgPackMap.ReadNullableStruct(ref reader, options.Resolver.GetFormatterWithVerify<SubjectId>(), options); hasCtrl = true; break;
                    default: reader.Skip(); break;
                }
            }

            MsgPackMap.Require(hasId, "entity_id");
            MsgPackMap.Require(label != null, "label");
            MsgPackMap.Require(reach != null, "reach");
            MsgPackMap.Require(hasCtrl, "controller");
            return new ResolvedChannel(entityId, label, reach, controller);
        }
    }

    internal sealed class ResolvedOpFormatter : IMessagePackFormatter<ResolvedOp>
    {
        public void Serialize(ref MessagePackWriter writer, ResolvedOp value, MessagePackSerializerOptions options)
        {
            switch (value)
            {
                case ResolvedOp.RelocateOp op:
                    MsgPackTagged.WriteHeader(ref writer, "relocate");
                    writer.WriteMapHeader(2);
                    writer.Write("subject_id"); Rfc4122Guid.Write(ref writer, op.SubjectId.Value);
                    writer.Write("edge_id"); Rfc4122Guid.Write(ref writer, op.EdgeId.Value);
                    break;
                case ResolvedOp.OpenRouteOp op:
                    MsgPackTagged.WriteHeader(ref writer, "open_route");
                    writer.WriteMapHeader(1);
                    writer.Write("edge_id"); Rfc4122Guid.Write(ref writer, op.EdgeId.Value);
                    break;
                case ResolvedOp.CloseRouteOp op:
                    MsgPackTagged.WriteHeader(ref writer, "close_route");
                    writer.WriteMapHeader(1);
                    writer.Write("edge_id"); Rfc4122Guid.Write(ref writer, op.EdgeId.Value);
                    break;
                case ResolvedOp.AlterCostOp op:
                    MsgPackTagged.WriteHeader(ref writer, "alter_cost");
                    writer.WriteMapHeader(2);
                    writer.Write("edge_id"); Rfc4122Guid.Write(ref writer, op.EdgeId.Value);
                    writer.Write("cost"); writer.Write(op.Cost.Value);
                    break;
                case ResolvedOp.TransferOp op:
                    MsgPackTagged.WriteHeader(ref writer, "transfer");
                    writer.WriteMapHeader(4);
                    writer.Write("from"); Rfc4122Guid.Write(ref writer, op.From.Value);
                    writer.Write("to"); Rfc4122Guid.Write(ref writer, op.To.Value);
                    writer.Write("resource"); Rfc4122Guid.Write(ref writer, op.Resource.Value);
                    writer.Write("qty"); writer.Write(op.Qty.Value);
                    break;
                case ResolvedOp.TransformOp op:
                    MsgPackTagged.WriteHeader(ref writer, "transform");
                    writer.WriteMapHeader(4);
                    writer.Write("holder"); Rfc4122Guid.Write(ref writer, op.Holder.Value);
                    writer.Write("from_resource"); Rfc4122Guid.Write(ref writer, op.FromResource.Value);
                    writer.Write("into_resource"); Rfc4122Guid.Write(ref writer, op.IntoResource.Value);
                    writer.Write("qty"); writer.Write(op.Qty.Value);
                    break;
                case ResolvedOp.ConsumeOp op:
                    MsgPackTagged.WriteHeader(ref writer, "consume");
                    writer.WriteMapHeader(3);
                    writer.Write("holder"); Rfc4122Guid.Write(ref writer, op.Holder.Value);
                    writer.Write("resource"); Rfc4122Guid.Write(ref writer, op.Resource.Value);
                    writer.Write("qty"); writer.Write(op.Qty.Value);
                    break;
                case ResolvedOp.AdmitOp op:
                    MsgPackTagged.WriteHeader(ref writer, "admit");
                    writer.WriteMapHeader(3);
                    writer.Write("holder"); Rfc4122Guid.Write(ref writer, op.Holder.Value);
                    writer.Write("resource"); Rfc4122Guid.Write(ref writer, op.Resource.Value);
                    writer.Write("qty"); writer.Write(op.Qty.Value);
                    break;
                case ResolvedOp.MintOp op:
                    MsgPackTagged.WriteHeader(ref writer, "mint");
                    writer.WriteMapHeader(3);
                    writer.Write("holder"); Rfc4122Guid.Write(ref writer, op.Holder.Value);
                    writer.Write("resource"); Rfc4122Guid.Write(ref writer, op.Resource.Value);
                    writer.Write("qty"); writer.Write(op.Qty.Value);
                    break;
                case ResolvedOp.BindOp op:
                    MsgPackTagged.WriteHeader(ref writer, "bind");
                    writer.WriteMapHeader(2);
                    writer.Write("subject"); Rfc4122Guid.Write(ref writer, op.Subject.Value);
                    writer.Write("target"); options.Resolver.GetFormatterWithVerify<DependencyTarget>().Serialize(ref writer, op.Target, options);
                    break;
                case ResolvedOp.ReleaseOp op:
                    MsgPackTagged.WriteHeader(ref writer, "release");
                    writer.WriteMapHeader(2);
                    writer.Write("subject"); Rfc4122Guid.Write(ref writer, op.Subject.Value);
                    writer.Write("target"); options.Resolver.GetFormatterWithVerify<DependencyTarget>().Serialize(ref writer, op.Target, options);
                    break;
                case ResolvedOp.GrantAuthorityOp op:
                    MsgPackTagged.WriteHeader(ref writer, "grant_authority");
                    writer.WriteMapHeader(2);
                    writer.Write("holder"); Rfc4122Guid.Write(ref writer, op.Holder.Value);
                    writer.Write("grant"); options.Resolver.GetFormatterWithVerify<AuthorityGrantView>().Serialize(ref writer, op.Grant, options);
                    break;
                case ResolvedOp.RevokeAuthorityOp op:
                    MsgPackTagged.WriteHeader(ref writer, "revoke_authority");
                    writer.WriteMapHeader(2);
                    writer.Write("holder"); Rfc4122Guid.Write(ref writer, op.Holder.Value);
                    writer.Write("grant"); options.Resolver.GetFormatterWithVerify<AuthorityGrantView>().Serialize(ref writer, op.Grant, options);
                    break;
                case ResolvedOp.OpenOfficeOp op:
                    MsgPackTagged.WriteHeader(ref writer, "open_office");
                    writer.WriteMapHeader(3);
                    writer.Write("institution"); Rfc4122Guid.Write(ref writer, op.Institution.Value);
                    writer.Write("office"); writer.Write(op.Office.Value);
                    writer.Write("delegated"); MsgPackMap.WriteArray(ref writer, op.Delegated, options.Resolver.GetFormatterWithVerify<AuthorityKindName>(), options);
                    break;
                case ResolvedOp.CloseOfficeOp op:
                    MsgPackTagged.WriteHeader(ref writer, "close_office");
                    writer.WriteMapHeader(2);
                    writer.Write("institution"); Rfc4122Guid.Write(ref writer, op.Institution.Value);
                    writer.Write("office"); writer.Write(op.Office.Value);
                    break;
                case ResolvedOp.InstallIncumbentOp op:
                    MsgPackTagged.WriteHeader(ref writer, "install_incumbent");
                    writer.WriteMapHeader(3);
                    writer.Write("institution"); Rfc4122Guid.Write(ref writer, op.Institution.Value);
                    writer.Write("office"); writer.Write(op.Office.Value);
                    writer.Write("incumbent"); Rfc4122Guid.Write(ref writer, op.Incumbent.Value);
                    break;
                case ResolvedOp.VacateOfficeOp op:
                    MsgPackTagged.WriteHeader(ref writer, "vacate_office");
                    writer.WriteMapHeader(2);
                    writer.Write("institution"); Rfc4122Guid.Write(ref writer, op.Institution.Value);
                    writer.Write("office"); writer.Write(op.Office.Value);
                    break;
                case ResolvedOp.OpenForumOp op:
                    MsgPackTagged.WriteHeader(ref writer, "open_forum");
                    writer.WriteMapHeader(3);
                    writer.Write("grievance"); writer.Write(op.Grievance.Value);
                    writer.Write("forum"); Rfc4122Guid.Write(ref writer, op.Forum.Value);
                    writer.Write("standing"); options.Resolver.GetFormatterWithVerify<AuthorityTarget>().Serialize(ref writer, op.Standing, options);
                    break;
                case ResolvedOp.CloseForumOp op:
                    MsgPackTagged.WriteHeader(ref writer, "close_forum");
                    writer.WriteMapHeader(1);
                    writer.Write("grievance"); writer.Write(op.Grievance.Value);
                    break;
                case ResolvedOp.AcquireKnowledgeOp op:
                    MsgPackTagged.WriteHeader(ref writer, "acquire_knowledge");
                    writer.WriteMapHeader(4);
                    writer.Write("subject"); Rfc4122Guid.Write(ref writer, op.Subject.Value);
                    writer.Write("fact"); Rfc4122Guid.Write(ref writer, op.Fact.Value);
                    writer.Write("source"); options.Resolver.GetFormatterWithVerify<AuthoredSource>().Serialize(ref writer, op.Source, options);
                    writer.Write("confidence"); options.Resolver.GetFormatterWithVerify<Confidence>().Serialize(ref writer, op.Confidence, options);
                    break;
                case ResolvedOp.CommunicateOp op:
                    MsgPackTagged.WriteHeader(ref writer, "communicate");
                    writer.WriteMapHeader(3);
                    writer.Write("speaker"); Rfc4122Guid.Write(ref writer, op.Speaker.Value);
                    writer.Write("fact"); Rfc4122Guid.Write(ref writer, op.Fact.Value);
                    writer.Write("to"); options.Resolver.GetFormatterWithVerify<Audience>().Serialize(ref writer, op.To, options);
                    break;
                case ResolvedOp.DisplayOp op:
                    MsgPackTagged.WriteHeader(ref writer, "display");
                    writer.WriteMapHeader(2);
                    writer.Write("actor"); Rfc4122Guid.Write(ref writer, op.Actor.Value);
                    writer.Write("fact"); Rfc4122Guid.Write(ref writer, op.Fact.Value);
                    break;
                case ResolvedOp.WitnessOp op:
                    MsgPackTagged.WriteHeader(ref writer, "witness");
                    writer.WriteMapHeader(3);
                    writer.Write("fact"); Rfc4122Guid.Write(ref writer, op.Fact.Value);
                    writer.Write("place"); Rfc4122Guid.Write(ref writer, op.Place.Value);
                    writer.Write("confidence"); options.Resolver.GetFormatterWithVerify<Confidence>().Serialize(ref writer, op.Confidence, options);
                    break;
                case ResolvedOp.ForgetOp op:
                    MsgPackTagged.WriteHeader(ref writer, "forget");
                    writer.WriteMapHeader(2);
                    writer.Write("subject"); Rfc4122Guid.Write(ref writer, op.Subject.Value);
                    writer.Write("fact"); Rfc4122Guid.Write(ref writer, op.Fact.Value);
                    break;
                case ResolvedOp.SetReachOp op:
                    MsgPackTagged.WriteHeader(ref writer, "set_reach");
                    writer.WriteMapHeader(2);
                    writer.Write("channel"); Rfc4122Guid.Write(ref writer, op.Channel.Value);
                    writer.Write("reach"); options.Resolver.GetFormatterWithVerify<ChannelReach>().Serialize(ref writer, op.Reach, options);
                    break;
                case ResolvedOp.SetControllerOp op:
                    MsgPackTagged.WriteHeader(ref writer, "set_controller");
                    writer.WriteMapHeader(2);
                    writer.Write("channel"); Rfc4122Guid.Write(ref writer, op.Channel.Value);
                    writer.Write("controller"); MsgPackMap.WriteNullableStruct(ref writer, op.Controller, options.Resolver.GetFormatterWithVerify<SubjectId>(), options);
                    break;
                case ResolvedOp.AssertClaimOp op:
                    MsgPackTagged.WriteHeader(ref writer, "assert_claim");
                    writer.WriteMapHeader(3);
                    writer.Write("fact"); Rfc4122Guid.Write(ref writer, op.Fact.Value);
                    writer.Write("statement"); writer.Write(op.Statement.Value);
                    writer.Write("by"); Rfc4122Guid.Write(ref writer, op.By.Value);
                    break;
                case ResolvedOp.CreateCommitmentOp op:
                    MsgPackTagged.WriteHeader(ref writer, "create_commitment");
                    writer.WriteMapHeader(op.CreatedAtRevision.HasValue ? 8 : 7);
                    writer.Write("subject"); Rfc4122Guid.Write(ref writer, op.Subject.Value);
                    writer.Write("key"); options.Resolver.GetFormatterWithVerify<CommitmentKey>().Serialize(ref writer, op.Key, options);
                    writer.Write("kind"); options.Resolver.GetFormatterWithVerify<CommitmentKind>().Serialize(ref writer, op.Kind, options);
                    writer.Write("counterparty"); MsgPackMap.WriteNullableStruct(ref writer, op.Counterparty, options.Resolver.GetFormatterWithVerify<SubjectId>(), options);
                    writer.Write("due"); writer.Write(op.Due.Value);
                    writer.Write("period"); MsgPackMap.WriteNullableStruct(ref writer, op.Period, options.Resolver.GetFormatterWithVerify<TickMinutes>(), options);
                    writer.Write("statement"); writer.Write(op.Statement.Value);
                    if (op.CreatedAtRevision.HasValue)
                    {
                        writer.Write("created_at_revision"); writer.Write(op.CreatedAtRevision.Value);
                    }
                    break;
                case ResolvedOp.DischargeCommitmentOp op:
                    MsgPackTagged.WriteHeader(ref writer, "discharge_commitment");
                    writer.WriteMapHeader(2);
                    writer.Write("subject"); Rfc4122Guid.Write(ref writer, op.Subject.Value);
                    writer.Write("key"); options.Resolver.GetFormatterWithVerify<CommitmentKey>().Serialize(ref writer, op.Key, options);
                    break;
                case ResolvedOp.AdvancePressureOp op:
                    MsgPackTagged.WriteHeader(ref writer, "advance_pressure");
                    writer.WriteMapHeader(3);
                    writer.Write("source"); options.Resolver.GetFormatterWithVerify<PressureSource>().Serialize(ref writer, op.Source, options);
                    writer.Write("target"); Rfc4122Guid.Write(ref writer, op.Target.Value);
                    writer.Write("by"); writer.Write(op.By.Value);
                    break;
                case ResolvedOp.ReducePressureOp op:
                    MsgPackTagged.WriteHeader(ref writer, "reduce_pressure");
                    writer.WriteMapHeader(3);
                    writer.Write("source"); options.Resolver.GetFormatterWithVerify<PressureSource>().Serialize(ref writer, op.Source, options);
                    writer.Write("target"); Rfc4122Guid.Write(ref writer, op.Target.Value);
                    writer.Write("by"); writer.Write(op.By.Value);
                    break;
                case ResolvedOp.ResolvePressureOp op:
                    MsgPackTagged.WriteHeader(ref writer, "resolve_pressure");
                    writer.WriteMapHeader(2);
                    writer.Write("source"); options.Resolver.GetFormatterWithVerify<PressureSource>().Serialize(ref writer, op.Source, options);
                    writer.Write("target"); Rfc4122Guid.Write(ref writer, op.Target.Value);
                    break;
                case ResolvedOp.RetireOp op:
                    MsgPackTagged.WriteHeader(ref writer, "retire");
                    writer.WriteMapHeader(1);
                    writer.Write("subject"); Rfc4122Guid.Write(ref writer, op.Subject.Value);
                    break;
                case ResolvedOp.GrantAffordanceOp op:
                    MsgPackTagged.WriteHeader(ref writer, "grant_affordance");
                    writer.WriteMapHeader(2);
                    writer.Write("subject"); Rfc4122Guid.Write(ref writer, op.Subject.Value);
                    writer.Write("affordance"); Rfc4122Guid.Write(ref writer, op.Affordance.Value);
                    break;
                case ResolvedOp.RevokeAffordanceOp op:
                    MsgPackTagged.WriteHeader(ref writer, "revoke_affordance");
                    writer.WriteMapHeader(2);
                    writer.Write("subject"); Rfc4122Guid.Write(ref writer, op.Subject.Value);
                    writer.Write("affordance"); Rfc4122Guid.Write(ref writer, op.Affordance.Value);
                    break;
                default:
                    throw new MessagePackSerializationException($"Unsupported ResolvedOp '{value?.GetType().Name}'.");
            }
        }

        public ResolvedOp Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            MsgPackTagged.ReadEnvelope(ref reader, out string tag, out var dataBytes, out bool hasData);
            MessagePackReader data = MsgPackTagged.EnsureData(tag, hasData, dataBytes);
            var map = new MsgPackMapReader(ref data);

            switch (tag)
            {
                case "relocate":
                {
                    SubjectId sub = default; bool hasSub = false; EdgeId edge = default; bool hasEdge = false;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "subject_id": sub = new SubjectId(Rfc4122Guid.Read(ref data)); hasSub = true; break;
                            case "edge_id": edge = new EdgeId(Rfc4122Guid.Read(ref data)); hasEdge = true; break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(hasSub, "subject_id"); MsgPackMap.Require(hasEdge, "edge_id");
                    return new ResolvedOp.RelocateOp(sub, edge);
                }
                case "open_route":
                    return new ResolvedOp.OpenRouteOp(ReadSingleEdge(ref data, ref map));
                case "close_route":
                    return new ResolvedOp.CloseRouteOp(ReadSingleEdge(ref data, ref map));
                case "alter_cost":
                {
                    EdgeId edge = default; bool hasEdge = false; Cost cost = default; bool hasCost = false;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "edge_id": edge = new EdgeId(Rfc4122Guid.Read(ref data)); hasEdge = true; break;
                            case "cost": cost = new Cost(data.ReadUInt32()); hasCost = true; break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(hasEdge, "edge_id"); MsgPackMap.Require(hasCost, "cost");
                    return new ResolvedOp.AlterCostOp(edge, cost);
                }
                case "transfer":
                {
                    SubjectId from = default; bool hasFrom = false;
                    SubjectId to = default; bool hasTo = false;
                    EntityId res = default; bool hasRes = false;
                    Quantity qty = default; bool hasQty = false;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "from": from = new SubjectId(Rfc4122Guid.Read(ref data)); hasFrom = true; break;
                            case "to": to = new SubjectId(Rfc4122Guid.Read(ref data)); hasTo = true; break;
                            case "resource": res = new EntityId(Rfc4122Guid.Read(ref data)); hasRes = true; break;
                            case "qty": qty = new Quantity(data.ReadUInt64()); hasQty = true; break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(hasFrom, "from"); MsgPackMap.Require(hasTo, "to");
                    MsgPackMap.Require(hasRes, "resource"); MsgPackMap.Require(hasQty, "qty");
                    return new ResolvedOp.TransferOp(from, to, res, qty);
                }
                case "transform":
                {
                    SubjectId holder = default; bool hasHolder = false;
                    EntityId fromRes = default; bool hasFrom = false;
                    EntityId intoRes = default; bool hasInto = false;
                    Quantity qty = default; bool hasQty = false;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "holder": holder = new SubjectId(Rfc4122Guid.Read(ref data)); hasHolder = true; break;
                            case "from_resource": fromRes = new EntityId(Rfc4122Guid.Read(ref data)); hasFrom = true; break;
                            case "into_resource": intoRes = new EntityId(Rfc4122Guid.Read(ref data)); hasInto = true; break;
                            case "qty": qty = new Quantity(data.ReadUInt64()); hasQty = true; break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(hasHolder, "holder"); MsgPackMap.Require(hasFrom, "from_resource");
                    MsgPackMap.Require(hasInto, "into_resource"); MsgPackMap.Require(hasQty, "qty");
                    return new ResolvedOp.TransformOp(holder, fromRes, intoRes, qty);
                }
                case "consume":
                {
                    ReadHolderResourceQty(ref data, ref map, out SubjectId h, out EntityId r, out Quantity q);
                    return new ResolvedOp.ConsumeOp(h, r, q);
                }
                case "admit":
                {
                    ReadHolderResourceQty(ref data, ref map, out SubjectId h, out EntityId r, out Quantity q);
                    return new ResolvedOp.AdmitOp(h, r, q);
                }
                case "mint":
                {
                    ReadHolderResourceQty(ref data, ref map, out SubjectId h, out EntityId r, out Quantity q);
                    return new ResolvedOp.MintOp(h, r, q);
                }
                case "bind":
                {
                    ReadSubjectDependency(ref data, ref map, options, out SubjectId s, out DependencyTarget t);
                    return new ResolvedOp.BindOp(s, t);
                }
                case "release":
                {
                    ReadSubjectDependency(ref data, ref map, options, out SubjectId s, out DependencyTarget t);
                    return new ResolvedOp.ReleaseOp(s, t);
                }
                case "grant_authority":
                {
                    ReadHolderGrant(ref data, ref map, options, out SubjectId h, out AuthorityGrantView g);
                    return new ResolvedOp.GrantAuthorityOp(h, g);
                }
                case "revoke_authority":
                {
                    ReadHolderGrant(ref data, ref map, options, out SubjectId h, out AuthorityGrantView g);
                    return new ResolvedOp.RevokeAuthorityOp(h, g);
                }
                case "open_office":
                {
                    SubjectId inst = default; bool hasInst = false;
                    string office = null;
                    AuthorityKindName[] delegated = null;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "institution": inst = new SubjectId(Rfc4122Guid.Read(ref data)); hasInst = true; break;
                            case "office": office = MsgPackMap.ReadStringRequired(ref data, "office"); break;
                            case "delegated": delegated = MsgPackMap.ReadArray(ref data, options.Resolver.GetFormatterWithVerify<AuthorityKindName>(), options); break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(hasInst, "institution"); MsgPackMap.Require(office != null, "office"); MsgPackMap.Require(delegated != null, "delegated");
                    return new ResolvedOp.OpenOfficeOp(inst, new OfficeName(office), delegated);
                }
                case "close_office":
                {
                    SubjectId inst = default; bool hasInst = false; string office = null;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "institution": inst = new SubjectId(Rfc4122Guid.Read(ref data)); hasInst = true; break;
                            case "office": office = MsgPackMap.ReadStringRequired(ref data, "office"); break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(hasInst, "institution"); MsgPackMap.Require(office != null, "office");
                    return new ResolvedOp.CloseOfficeOp(inst, new OfficeName(office));
                }
                case "install_incumbent":
                {
                    SubjectId inst = default; bool hasInst = false; string office = null; SubjectId inc = default; bool hasInc = false;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "institution": inst = new SubjectId(Rfc4122Guid.Read(ref data)); hasInst = true; break;
                            case "office": office = MsgPackMap.ReadStringRequired(ref data, "office"); break;
                            case "incumbent": inc = new SubjectId(Rfc4122Guid.Read(ref data)); hasInc = true; break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(hasInst, "institution"); MsgPackMap.Require(office != null, "office"); MsgPackMap.Require(hasInc, "incumbent");
                    return new ResolvedOp.InstallIncumbentOp(inst, new OfficeName(office), inc);
                }
                case "vacate_office":
                {
                    SubjectId inst = default; bool hasInst = false; string office = null;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "institution": inst = new SubjectId(Rfc4122Guid.Read(ref data)); hasInst = true; break;
                            case "office": office = MsgPackMap.ReadStringRequired(ref data, "office"); break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(hasInst, "institution"); MsgPackMap.Require(office != null, "office");
                    return new ResolvedOp.VacateOfficeOp(inst, new OfficeName(office));
                }
                case "open_forum":
                {
                    string grievance = null; SubjectId forum = default; bool hasForum = false; AuthorityTarget standing = null;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "grievance": grievance = MsgPackMap.ReadStringRequired(ref data, "grievance"); break;
                            case "forum": forum = new SubjectId(Rfc4122Guid.Read(ref data)); hasForum = true; break;
                            case "standing": standing = options.Resolver.GetFormatterWithVerify<AuthorityTarget>().Deserialize(ref data, options); break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(grievance != null, "grievance"); MsgPackMap.Require(hasForum, "forum"); MsgPackMap.Require(standing != null, "standing");
                    return new ResolvedOp.OpenForumOp(new GrievanceKindName(grievance), forum, standing);
                }
                case "close_forum":
                {
                    string grievance = null;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        if (key == "grievance") grievance = MsgPackMap.ReadStringRequired(ref data, "grievance");
                        else data.Skip();
                    }
                    MsgPackMap.Require(grievance != null, "grievance");
                    return new ResolvedOp.CloseForumOp(new GrievanceKindName(grievance));
                }
                case "acquire_knowledge":
                {
                    SubjectId sub = default; bool hasSub = false;
                    EntityId fact = default; bool hasFact = false;
                    AuthoredSource source = null;
                    Confidence conf = default; bool hasConf = false;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "subject": sub = new SubjectId(Rfc4122Guid.Read(ref data)); hasSub = true; break;
                            case "fact": fact = new EntityId(Rfc4122Guid.Read(ref data)); hasFact = true; break;
                            case "source": source = options.Resolver.GetFormatterWithVerify<AuthoredSource>().Deserialize(ref data, options); break;
                            case "confidence": conf = options.Resolver.GetFormatterWithVerify<Confidence>().Deserialize(ref data, options); hasConf = true; break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(hasSub, "subject"); MsgPackMap.Require(hasFact, "fact");
                    MsgPackMap.Require(source != null, "source"); MsgPackMap.Require(hasConf, "confidence");
                    return new ResolvedOp.AcquireKnowledgeOp(sub, fact, source, conf);
                }
                case "communicate":
                {
                    SubjectId speaker = default; bool hasSpk = false;
                    EntityId fact = default; bool hasFact = false;
                    Audience to = null;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "speaker": speaker = new SubjectId(Rfc4122Guid.Read(ref data)); hasSpk = true; break;
                            case "fact": fact = new EntityId(Rfc4122Guid.Read(ref data)); hasFact = true; break;
                            case "to": to = options.Resolver.GetFormatterWithVerify<Audience>().Deserialize(ref data, options); break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(hasSpk, "speaker"); MsgPackMap.Require(hasFact, "fact"); MsgPackMap.Require(to != null, "to");
                    return new ResolvedOp.CommunicateOp(speaker, fact, to);
                }
                case "display":
                {
                    SubjectId actor = default; bool hasActor = false; EntityId fact = default; bool hasFact = false;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "actor": actor = new SubjectId(Rfc4122Guid.Read(ref data)); hasActor = true; break;
                            case "fact": fact = new EntityId(Rfc4122Guid.Read(ref data)); hasFact = true; break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(hasActor, "actor"); MsgPackMap.Require(hasFact, "fact");
                    return new ResolvedOp.DisplayOp(actor, fact);
                }
                case "witness":
                {
                    EntityId fact = default; bool hasFact = false;
                    EntityId place = default; bool hasPlace = false;
                    Confidence conf = default; bool hasConf = false;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "fact": fact = new EntityId(Rfc4122Guid.Read(ref data)); hasFact = true; break;
                            case "place": place = new EntityId(Rfc4122Guid.Read(ref data)); hasPlace = true; break;
                            case "confidence": conf = options.Resolver.GetFormatterWithVerify<Confidence>().Deserialize(ref data, options); hasConf = true; break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(hasFact, "fact"); MsgPackMap.Require(hasPlace, "place"); MsgPackMap.Require(hasConf, "confidence");
                    return new ResolvedOp.WitnessOp(fact, place, conf);
                }
                case "forget":
                {
                    SubjectId sub = default; bool hasSub = false; EntityId fact = default; bool hasFact = false;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "subject": sub = new SubjectId(Rfc4122Guid.Read(ref data)); hasSub = true; break;
                            case "fact": fact = new EntityId(Rfc4122Guid.Read(ref data)); hasFact = true; break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(hasSub, "subject"); MsgPackMap.Require(hasFact, "fact");
                    return new ResolvedOp.ForgetOp(sub, fact);
                }
                case "set_reach":
                {
                    EntityId ch = default; bool hasCh = false; ChannelReach reach = null;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "channel": ch = new EntityId(Rfc4122Guid.Read(ref data)); hasCh = true; break;
                            case "reach": reach = options.Resolver.GetFormatterWithVerify<ChannelReach>().Deserialize(ref data, options); break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(hasCh, "channel"); MsgPackMap.Require(reach != null, "reach");
                    return new ResolvedOp.SetReachOp(ch, reach);
                }
                case "set_controller":
                {
                    EntityId ch = default; bool hasCh = false; SubjectId? ctrl = null; bool hasCtrl = false;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "channel": ch = new EntityId(Rfc4122Guid.Read(ref data)); hasCh = true; break;
                            case "controller": ctrl = MsgPackMap.ReadNullableStruct(ref data, options.Resolver.GetFormatterWithVerify<SubjectId>(), options); hasCtrl = true; break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(hasCh, "channel"); MsgPackMap.Require(hasCtrl, "controller");
                    return new ResolvedOp.SetControllerOp(ch, ctrl);
                }
                case "assert_claim":
                {
                    EntityId fact = default; bool hasFact = false; string stmt = null; SubjectId by = default; bool hasBy = false;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "fact": fact = new EntityId(Rfc4122Guid.Read(ref data)); hasFact = true; break;
                            case "statement": stmt = MsgPackMap.ReadStringRequired(ref data, "statement"); break;
                            case "by": by = new SubjectId(Rfc4122Guid.Read(ref data)); hasBy = true; break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(hasFact, "fact"); MsgPackMap.Require(stmt != null, "statement"); MsgPackMap.Require(hasBy, "by");
                    return new ResolvedOp.AssertClaimOp(fact, new Statement(stmt), by);
                }
                case "create_commitment":
                {
                    SubjectId sub = default; bool hasSub = false;
                    CommitmentKey keyVal = default; bool hasKey = false;
                    CommitmentKind kind = default; bool hasKind = false;
                    SubjectId? cp = null; bool hasCp = false;
                    FictionalMinutes due = default; bool hasDue = false;
                    TickMinutes? period = null; bool hasPeriod = false;
                    string stmt = null;
                    ulong? createdAtRev = null;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "subject": sub = new SubjectId(Rfc4122Guid.Read(ref data)); hasSub = true; break;
                            case "key": keyVal = options.Resolver.GetFormatterWithVerify<CommitmentKey>().Deserialize(ref data, options); hasKey = true; break;
                            case "kind": kind = options.Resolver.GetFormatterWithVerify<CommitmentKind>().Deserialize(ref data, options); hasKind = true; break;
                            case "counterparty": cp = MsgPackMap.ReadNullableStruct(ref data, options.Resolver.GetFormatterWithVerify<SubjectId>(), options); hasCp = true; break;
                            case "due": due = new FictionalMinutes(data.ReadUInt64()); hasDue = true; break;
                            case "period": period = MsgPackMap.ReadNullableStruct(ref data, options.Resolver.GetFormatterWithVerify<TickMinutes>(), options); hasPeriod = true; break;
                            case "statement": stmt = MsgPackMap.ReadStringRequired(ref data, "statement"); break;
                            case "created_at_revision":
                                createdAtRev = data.TryReadNil() ? (ulong?)null : data.ReadUInt64();
                                break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(hasSub, "subject"); MsgPackMap.Require(hasKey, "key");
                    MsgPackMap.Require(hasKind, "kind"); MsgPackMap.Require(hasCp, "counterparty");
                    MsgPackMap.Require(hasDue, "due"); MsgPackMap.Require(hasPeriod, "period");
                    MsgPackMap.Require(stmt != null, "statement");
                    return new ResolvedOp.CreateCommitmentOp(sub, keyVal, kind, cp, due, period, new Statement(stmt), createdAtRev);
                }
                case "discharge_commitment":
                {
                    SubjectId sub = default; bool hasSub = false; CommitmentKey keyVal = default; bool hasKey = false;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "subject": sub = new SubjectId(Rfc4122Guid.Read(ref data)); hasSub = true; break;
                            case "key": keyVal = options.Resolver.GetFormatterWithVerify<CommitmentKey>().Deserialize(ref data, options); hasKey = true; break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(hasSub, "subject"); MsgPackMap.Require(hasKey, "key");
                    return new ResolvedOp.DischargeCommitmentOp(sub, keyVal);
                }
                case "advance_pressure":
                {
                    ReadPressureStep(ref data, ref map, options, out PressureSource src, out SubjectId target, out PressureMagnitude by);
                    return new ResolvedOp.AdvancePressureOp(src, target, by);
                }
                case "reduce_pressure":
                {
                    ReadPressureStep(ref data, ref map, options, out PressureSource src, out SubjectId target, out PressureMagnitude by);
                    return new ResolvedOp.ReducePressureOp(src, target, by);
                }
                case "resolve_pressure":
                {
                    PressureSource src = null; SubjectId target = default; bool hasTarget = false;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "source": src = options.Resolver.GetFormatterWithVerify<PressureSource>().Deserialize(ref data, options); break;
                            case "target": target = new SubjectId(Rfc4122Guid.Read(ref data)); hasTarget = true; break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(src != null, "source"); MsgPackMap.Require(hasTarget, "target");
                    return new ResolvedOp.ResolvePressureOp(src, target);
                }
                case "retire":
                {
                    SubjectId sub = default; bool hasSub = false;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        if (key == "subject") { sub = new SubjectId(Rfc4122Guid.Read(ref data)); hasSub = true; }
                        else data.Skip();
                    }
                    MsgPackMap.Require(hasSub, "subject");
                    return new ResolvedOp.RetireOp(sub);
                }
                case "grant_affordance":
                {
                    ReadSubjectAffordance(ref data, ref map, out SubjectId sub, out AffordanceId aff);
                    return new ResolvedOp.GrantAffordanceOp(sub, aff);
                }
                case "revoke_affordance":
                {
                    ReadSubjectAffordance(ref data, ref map, out SubjectId sub, out AffordanceId aff);
                    return new ResolvedOp.RevokeAffordanceOp(sub, aff);
                }
                default:
                    throw MsgPackTagged.UnknownVariant("ResolvedOp", tag);
            }
        }

        private static EdgeId ReadSingleEdge(ref MessagePackReader data, ref MsgPackMapReader map)
        {
            EdgeId edge = default; bool hasEdge = false;
            while (map.TryReadKey(ref data, out string key))
            {
                if (key == "edge_id") { edge = new EdgeId(Rfc4122Guid.Read(ref data)); hasEdge = true; }
                else data.Skip();
            }
            MsgPackMap.Require(hasEdge, "edge_id");
            return edge;
        }

        private static void ReadHolderResourceQty(
            ref MessagePackReader data,
            ref MsgPackMapReader map,
            out SubjectId holder,
            out EntityId resource,
            out Quantity qty)
        {
            holder = default; bool hasH = false;
            resource = default; bool hasR = false;
            qty = default; bool hasQ = false;
            while (map.TryReadKey(ref data, out string key))
            {
                switch (key)
                {
                    case "holder": holder = new SubjectId(Rfc4122Guid.Read(ref data)); hasH = true; break;
                    case "resource": resource = new EntityId(Rfc4122Guid.Read(ref data)); hasR = true; break;
                    case "qty": qty = new Quantity(data.ReadUInt64()); hasQ = true; break;
                    default: data.Skip(); break;
                }
            }
            MsgPackMap.Require(hasH, "holder"); MsgPackMap.Require(hasR, "resource"); MsgPackMap.Require(hasQ, "qty");
        }

        private static void ReadSubjectDependency(
            ref MessagePackReader data,
            ref MsgPackMapReader map,
            MessagePackSerializerOptions options,
            out SubjectId subject,
            out DependencyTarget target)
        {
            subject = default; bool hasS = false; target = null;
            while (map.TryReadKey(ref data, out string key))
            {
                switch (key)
                {
                    case "subject": subject = new SubjectId(Rfc4122Guid.Read(ref data)); hasS = true; break;
                    case "target": target = options.Resolver.GetFormatterWithVerify<DependencyTarget>().Deserialize(ref data, options); break;
                    default: data.Skip(); break;
                }
            }
            MsgPackMap.Require(hasS, "subject"); MsgPackMap.Require(target != null, "target");
        }

        private static void ReadHolderGrant(
            ref MessagePackReader data,
            ref MsgPackMapReader map,
            MessagePackSerializerOptions options,
            out SubjectId holder,
            out AuthorityGrantView grant)
        {
            holder = default; bool hasH = false; grant = null;
            while (map.TryReadKey(ref data, out string key))
            {
                switch (key)
                {
                    case "holder": holder = new SubjectId(Rfc4122Guid.Read(ref data)); hasH = true; break;
                    case "grant": grant = options.Resolver.GetFormatterWithVerify<AuthorityGrantView>().Deserialize(ref data, options); break;
                    default: data.Skip(); break;
                }
            }
            MsgPackMap.Require(hasH, "holder"); MsgPackMap.Require(grant != null, "grant");
        }

        private static void ReadPressureStep(
            ref MessagePackReader data,
            ref MsgPackMapReader map,
            MessagePackSerializerOptions options,
            out PressureSource source,
            out SubjectId target,
            out PressureMagnitude by)
        {
            source = null; target = default; bool hasT = false; by = default; bool hasB = false;
            while (map.TryReadKey(ref data, out string key))
            {
                switch (key)
                {
                    case "source": source = options.Resolver.GetFormatterWithVerify<PressureSource>().Deserialize(ref data, options); break;
                    case "target": target = new SubjectId(Rfc4122Guid.Read(ref data)); hasT = true; break;
                    case "by": by = new PressureMagnitude(data.ReadUInt32()); hasB = true; break;
                    default: data.Skip(); break;
                }
            }
            MsgPackMap.Require(source != null, "source"); MsgPackMap.Require(hasT, "target"); MsgPackMap.Require(hasB, "by");
        }

        private static void ReadSubjectAffordance(
            ref MessagePackReader data,
            ref MsgPackMapReader map,
            out SubjectId subject,
            out AffordanceId affordance)
        {
            subject = default; bool hasS = false; affordance = default; bool hasA = false;
            while (map.TryReadKey(ref data, out string key))
            {
                switch (key)
                {
                    case "subject": subject = new SubjectId(Rfc4122Guid.Read(ref data)); hasS = true; break;
                    case "affordance": affordance = new AffordanceId(Rfc4122Guid.Read(ref data)); hasA = true; break;
                    default: data.Skip(); break;
                }
            }
            MsgPackMap.Require(hasS, "subject"); MsgPackMap.Require(hasA, "affordance");
        }
    }

    internal sealed class ResolvedPatchFormatter : IMessagePackFormatter<ResolvedPatch>
    {
        public void Serialize(ref MessagePackWriter writer, ResolvedPatch value, MessagePackSerializerOptions options)
        {
            if (value == null) { writer.WriteNil(); return; }
            writer.WriteMapHeader(7);
            writer.Write("subjects"); MsgPackMap.WriteArray(ref writer, value.Subjects, options.Resolver.GetFormatterWithVerify<ResolvedSubject>(), options);
            writer.Write("entities"); MsgPackMap.WriteArray(ref writer, value.Entities, options.Resolver.GetFormatterWithVerify<ResolvedEntity>(), options);
            writer.Write("routes"); MsgPackMap.WriteArray(ref writer, value.Routes, options.Resolver.GetFormatterWithVerify<ResolvedRoute>(), options);
            writer.Write("affordances"); MsgPackMap.WriteArray(ref writer, value.Affordances, options.Resolver.GetFormatterWithVerify<ResolvedAffordance>(), options);
            writer.Write("facts"); MsgPackMap.WriteArray(ref writer, value.Facts, options.Resolver.GetFormatterWithVerify<ResolvedFact>(), options);
            writer.Write("channels"); MsgPackMap.WriteArray(ref writer, value.Channels, options.Resolver.GetFormatterWithVerify<ResolvedChannel>(), options);
            writer.Write("operations"); MsgPackMap.WriteArray(ref writer, value.Operations, options.Resolver.GetFormatterWithVerify<ResolvedOp>(), options);
        }

        public ResolvedPatch Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            ResolvedSubject[] subjects = null;
            ResolvedEntity[] entities = null;
            ResolvedRoute[] routes = null;
            ResolvedAffordance[] affordances = null;
            ResolvedFact[] facts = null;
            ResolvedChannel[] channels = null;
            ResolvedOp[] operations = null;

            var map = new MsgPackMapReader(ref reader);
            while (map.TryReadKey(ref reader, out string key))
            {
                switch (key)
                {
                    case "subjects": subjects = MsgPackMap.ReadArray(ref reader, options.Resolver.GetFormatterWithVerify<ResolvedSubject>(), options); break;
                    case "entities": entities = MsgPackMap.ReadArray(ref reader, options.Resolver.GetFormatterWithVerify<ResolvedEntity>(), options); break;
                    case "routes": routes = MsgPackMap.ReadArray(ref reader, options.Resolver.GetFormatterWithVerify<ResolvedRoute>(), options); break;
                    case "affordances": affordances = MsgPackMap.ReadArray(ref reader, options.Resolver.GetFormatterWithVerify<ResolvedAffordance>(), options); break;
                    case "facts": facts = MsgPackMap.ReadArray(ref reader, options.Resolver.GetFormatterWithVerify<ResolvedFact>(), options); break;
                    case "channels": channels = MsgPackMap.ReadArray(ref reader, options.Resolver.GetFormatterWithVerify<ResolvedChannel>(), options); break;
                    case "operations": operations = MsgPackMap.ReadArray(ref reader, options.Resolver.GetFormatterWithVerify<ResolvedOp>(), options); break;
                    default: reader.Skip(); break;
                }
            }

            MsgPackMap.Require(subjects != null, "subjects");
            MsgPackMap.Require(entities != null, "entities");
            MsgPackMap.Require(routes != null, "routes");
            MsgPackMap.Require(affordances != null, "affordances");
            MsgPackMap.Require(facts != null, "facts");
            MsgPackMap.Require(channels != null, "channels");
            MsgPackMap.Require(operations != null, "operations");
            return new ResolvedPatch(subjects, entities, routes, affordances, facts, channels, operations);
        }
    }

    internal sealed class CommitEffectFormatter : IMessagePackFormatter<CommitEffect>
    {
        public void Serialize(ref MessagePackWriter writer, CommitEffect value, MessagePackSerializerOptions options)
        {
            switch (value)
            {
                case CommitEffect.WorldCreatedEffect wc:
                    MsgPackTagged.WriteHeader(ref writer, "world_created");
                    writer.WriteMapHeader(3);
                    writer.Write("owner"); writer.Write(wc.Owner.Value);
                    writer.Write("title"); writer.Write(wc.Title);
                    writer.Write("resolved"); options.Resolver.GetFormatterWithVerify<ResolvedPatch>().Serialize(ref writer, wc.Resolved, options);
                    break;
                case CommitEffect.PatchAdmittedEffect pa:
                    MsgPackTagged.WriteHeader(ref writer, "patch_admitted");
                    writer.WriteMapHeader(1);
                    writer.Write("resolved"); options.Resolver.GetFormatterWithVerify<ResolvedPatch>().Serialize(ref writer, pa.Resolved, options);
                    break;
                case CommitEffect.ActedEffect act:
                    MsgPackTagged.WriteHeader(ref writer, "acted");
                    writer.WriteMapHeader(10);
                    writer.Write("actor"); Rfc4122Guid.Write(ref writer, act.Actor.Value);
                    writer.Write("affordance"); Rfc4122Guid.Write(ref writer, act.Affordance.Value);
                    writer.Write("affordance_kind"); MsgPackMap.WriteNullableStruct(ref writer, act.AffordanceKind, options.Resolver.GetFormatterWithVerify<AffordanceKindName>(), options);
                    writer.Write("event_id"); Rfc4122Guid.Write(ref writer, act.EventId.Value);
                    writer.Write("band"); writer.Write(act.Band);
                    writer.Write("speech"); MsgPackMap.WriteNullableStruct(ref writer, act.Speech, options.Resolver.GetFormatterWithVerify<EntityId>(), options);
                    writer.Write("display"); MsgPackMap.WriteNullableStruct(ref writer, act.Display, options.Resolver.GetFormatterWithVerify<EntityId>(), options);
                    writer.Write("order_payload_digest");
                    if (act.OrderPayloadDigest == null) writer.WriteNil(); else writer.Write(act.OrderPayloadDigest);
                    writer.Write("invocation"); options.Resolver.GetFormatterWithVerify<InvocationView>().Serialize(ref writer, act.Invocation, options);
                    writer.Write("effects"); MsgPackMap.WriteArray(ref writer, act.Effects, options.Resolver.GetFormatterWithVerify<ResolvedOp>(), options);
                    break;
                case CommitEffect.TimeAdvancedEffect ta:
                    MsgPackTagged.WriteHeader(ref writer, "time_advanced");
                    writer.WriteMapHeader(4);
                    writer.Write("minutes"); writer.Write(ta.Minutes);
                    writer.Write("to"); writer.Write(ta.To.Value);
                    writer.Write("fulfilled"); MsgPackMap.WriteArray(ref writer, ta.Fulfilled, options.Resolver.GetFormatterWithVerify<RoutineFulfilled>(), options);
                    writer.Write("pressed"); MsgPackMap.WriteArray(ref writer, ta.Pressed, options.Resolver.GetFormatterWithVerify<PressureWritten>(), options);
                    break;
                default:
                    throw new MessagePackSerializationException($"Unsupported CommitEffect '{value?.GetType().Name}'.");
            }
        }

        public CommitEffect Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            MsgPackTagged.ReadEnvelope(ref reader, out string tag, out var dataBytes, out bool hasData);
            MessagePackReader data = MsgPackTagged.EnsureData(tag, hasData, dataBytes);
            var map = new MsgPackMapReader(ref data);

            switch (tag)
            {
                case "world_created":
                {
                    string owner = null; string title = null; ResolvedPatch resolved = null;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "owner": owner = MsgPackMap.ReadStringRequired(ref data, "owner"); break;
                            case "title": title = MsgPackMap.ReadStringRequired(ref data, "title"); break;
                            case "resolved": resolved = options.Resolver.GetFormatterWithVerify<ResolvedPatch>().Deserialize(ref data, options); break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(owner != null, "owner"); MsgPackMap.Require(title != null, "title"); MsgPackMap.Require(resolved != null, "resolved");
                    return new CommitEffect.WorldCreatedEffect(new PrincipalId(owner), title, resolved);
                }
                case "patch_admitted":
                {
                    ResolvedPatch resolved = null;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        if (key == "resolved") resolved = options.Resolver.GetFormatterWithVerify<ResolvedPatch>().Deserialize(ref data, options);
                        else data.Skip();
                    }
                    MsgPackMap.Require(resolved != null, "resolved");
                    return new CommitEffect.PatchAdmittedEffect(resolved);
                }
                case "acted":
                {
                    SubjectId actor = default; bool hasActor = false;
                    AffordanceId aff = default; bool hasAff = false;
                    AffordanceKindName? affKind = null; bool hasAffKind = false;
                    EventId eventId = default; bool hasEvent = false;
                    uint band = 0; bool hasBand = false;
                    EntityId? speech = null; bool hasSpeech = false;
                    EntityId? display = null; bool hasDisplay = false;
                    string orderDigest = null; bool hasOrderDigest = false;
                    InvocationView invocation = null;
                    ResolvedOp[] effects = null;

                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "actor": actor = new SubjectId(Rfc4122Guid.Read(ref data)); hasActor = true; break;
                            case "affordance": aff = new AffordanceId(Rfc4122Guid.Read(ref data)); hasAff = true; break;
                            case "affordance_kind": affKind = MsgPackMap.ReadNullableStruct(ref data, options.Resolver.GetFormatterWithVerify<AffordanceKindName>(), options); hasAffKind = true; break;
                            case "event_id": eventId = new EventId(Rfc4122Guid.Read(ref data)); hasEvent = true; break;
                            case "band": band = data.ReadUInt32(); hasBand = true; break;
                            case "speech": speech = MsgPackMap.ReadNullableStruct(ref data, options.Resolver.GetFormatterWithVerify<EntityId>(), options); hasSpeech = true; break;
                            case "display": display = MsgPackMap.ReadNullableStruct(ref data, options.Resolver.GetFormatterWithVerify<EntityId>(), options); hasDisplay = true; break;
                            case "order_payload_digest":
                                orderDigest = data.TryReadNil() ? null : MsgPackMap.ReadStringRequired(ref data, "order_payload_digest");
                                hasOrderDigest = true;
                                break;
                            case "invocation": invocation = options.Resolver.GetFormatterWithVerify<InvocationView>().Deserialize(ref data, options); break;
                            case "effects": effects = MsgPackMap.ReadArray(ref data, options.Resolver.GetFormatterWithVerify<ResolvedOp>(), options); break;
                            default: data.Skip(); break;
                        }
                    }

                    MsgPackMap.Require(hasActor, "actor");
                    MsgPackMap.Require(hasAff, "affordance");
                    MsgPackMap.Require(hasAffKind, "affordance_kind");
                    MsgPackMap.Require(hasEvent, "event_id");
                    MsgPackMap.Require(hasBand, "band");
                    MsgPackMap.Require(hasSpeech, "speech");
                    MsgPackMap.Require(hasDisplay, "display");
                    MsgPackMap.Require(hasOrderDigest, "order_payload_digest");
                    MsgPackMap.Require(invocation != null, "invocation");
                    MsgPackMap.Require(effects != null, "effects");
                    return new CommitEffect.ActedEffect(actor, aff, affKind, eventId, band, speech, display, orderDigest, invocation, effects);
                }
                case "time_advanced":
                {
                    uint minutes = 0; bool hasMin = false;
                    FictionalMinutes to = default; bool hasTo = false;
                    RoutineFulfilled[] fulfilled = null;
                    PressureWritten[] pressed = null;

                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "minutes": minutes = data.ReadUInt32(); hasMin = true; break;
                            case "to": to = new FictionalMinutes(data.ReadUInt64()); hasTo = true; break;
                            case "fulfilled": fulfilled = MsgPackMap.ReadArray(ref data, options.Resolver.GetFormatterWithVerify<RoutineFulfilled>(), options); break;
                            case "pressed": pressed = MsgPackMap.ReadArray(ref data, options.Resolver.GetFormatterWithVerify<PressureWritten>(), options); break;
                            default: data.Skip(); break;
                        }
                    }

                    MsgPackMap.Require(hasMin, "minutes");
                    MsgPackMap.Require(hasTo, "to");
                    MsgPackMap.Require(fulfilled != null, "fulfilled");
                    MsgPackMap.Require(pressed != null, "pressed");
                    return new CommitEffect.TimeAdvancedEffect(minutes, to, fulfilled, pressed);
                }
                default:
                    throw MsgPackTagged.UnknownVariant("CommitEffect", tag);
            }
        }
    }

    internal sealed class CommitDeltaFormatter : IMessagePackFormatter<CommitDelta>
    {
        public void Serialize(ref MessagePackWriter writer, CommitDelta value, MessagePackSerializerOptions options)
        {
            if (value == null) { writer.WriteNil(); return; }
            writer.WriteMapHeader(5);
            writer.Write("revision"); writer.Write(value.Revision);
            writer.Write("world_id"); Rfc4122Guid.Write(ref writer, value.WorldId.Value);
            writer.Write("state_digest"); writer.Write(value.StateDigest);
            writer.Write("commit_digest"); writer.Write(value.CommitDigest);
            writer.Write("effect"); options.Resolver.GetFormatterWithVerify<CommitEffect>().Serialize(ref writer, value.Effect, options);
        }

        public CommitDelta Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            ulong revision = 0; bool hasRev = false;
            WorldId worldId = default; bool hasWorld = false;
            string stateDigest = null;
            string commitDigest = null;
            CommitEffect effect = null;

            var map = new MsgPackMapReader(ref reader);
            while (map.TryReadKey(ref reader, out string key))
            {
                switch (key)
                {
                    case "revision": revision = reader.ReadUInt64(); hasRev = true; break;
                    case "world_id": worldId = new WorldId(Rfc4122Guid.Read(ref reader)); hasWorld = true; break;
                    case "state_digest": stateDigest = MsgPackMap.ReadStringRequired(ref reader, "state_digest"); break;
                    case "commit_digest": commitDigest = MsgPackMap.ReadStringRequired(ref reader, "commit_digest"); break;
                    case "effect": effect = options.Resolver.GetFormatterWithVerify<CommitEffect>().Deserialize(ref reader, options); break;
                    default: reader.Skip(); break;
                }
            }

            MsgPackMap.Require(hasRev, "revision");
            MsgPackMap.Require(hasWorld, "world_id");
            MsgPackMap.Require(stateDigest != null, "state_digest");
            MsgPackMap.Require(commitDigest != null, "commit_digest");
            MsgPackMap.Require(effect != null, "effect");
            return new CommitDelta(revision, worldId, stateDigest, commitDigest, effect);
        }
    }

    internal sealed class DeltaBatchFormatter : IMessagePackFormatter<DeltaBatch>
    {
        public void Serialize(ref MessagePackWriter writer, DeltaBatch value, MessagePackSerializerOptions options)
        {
            if (value == null) { writer.WriteNil(); return; }
            writer.WriteMapHeader(3);
            writer.Write("commits"); MsgPackMap.WriteArray(ref writer, value.Commits, options.Resolver.GetFormatterWithVerify<CommitDelta>(), options);
            writer.Write("next_revision"); writer.Write(value.NextRevision);
            writer.Write("has_more"); writer.Write(value.HasMore);
        }

        public DeltaBatch Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            CommitDelta[] commits = null;
            ulong nextRev = 0; bool hasNext = false;
            bool hasMore = false; bool hasMoreKey = false;

            var map = new MsgPackMapReader(ref reader);
            while (map.TryReadKey(ref reader, out string key))
            {
                switch (key)
                {
                    case "commits": commits = MsgPackMap.ReadArray(ref reader, options.Resolver.GetFormatterWithVerify<CommitDelta>(), options); break;
                    case "next_revision": nextRev = reader.ReadUInt64(); hasNext = true; break;
                    case "has_more": hasMore = reader.ReadBoolean(); hasMoreKey = true; break;
                    default: reader.Skip(); break;
                }
            }

            MsgPackMap.Require(commits != null, "commits");
            MsgPackMap.Require(hasNext, "next_revision");
            MsgPackMap.Require(hasMoreKey, "has_more");
            return new DeltaBatch(commits, nextRev, hasMore);
        }
    }

    internal sealed class ArchivedDischargedCommitmentFormatter : IMessagePackFormatter<ArchivedDischargedCommitment>
    {
        public void Serialize(ref MessagePackWriter writer, ArchivedDischargedCommitment value, MessagePackSerializerOptions options)
        {
            if (value == null) { writer.WriteNil(); return; }
            writer.WriteMapHeader(3);
            writer.Write("subject"); Rfc4122Guid.Write(ref writer, value.Subject.Value);
            writer.Write("key"); options.Resolver.GetFormatterWithVerify<CommitmentKey>().Serialize(ref writer, value.Key, options);
            writer.Write("statement"); writer.Write(value.Statement.Value);
        }

        public ArchivedDischargedCommitment Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            SubjectId subject = default; bool hasSubject = false;
            CommitmentKey keyVal = default; bool hasKey = false;
            string stmt = null;

            var map = new MsgPackMapReader(ref reader);
            while (map.TryReadKey(ref reader, out string key))
            {
                switch (key)
                {
                    case "subject": subject = new SubjectId(Rfc4122Guid.Read(ref reader)); hasSubject = true; break;
                    case "key": keyVal = options.Resolver.GetFormatterWithVerify<CommitmentKey>().Deserialize(ref reader, options); hasKey = true; break;
                    case "statement": stmt = MsgPackMap.ReadStringRequired(ref reader, "statement"); break;
                    default: reader.Skip(); break;
                }
            }

            MsgPackMap.Require(hasSubject, "subject");
            MsgPackMap.Require(hasKey, "key");
            MsgPackMap.Require(stmt != null, "statement");
            return new ArchivedDischargedCommitment(subject, keyVal, new Statement(stmt));
        }
    }

    internal sealed class ArchivedOrderActFormatter : IMessagePackFormatter<ArchivedOrderAct>
    {
        public void Serialize(ref MessagePackWriter writer, ArchivedOrderAct value, MessagePackSerializerOptions options)
        {
            if (value == null) { writer.WriteNil(); return; }
            writer.WriteMapHeader(5);
            writer.Write("revision"); writer.Write(value.Revision);
            writer.Write("actor"); Rfc4122Guid.Write(ref writer, value.Actor.Value);
            writer.Write("affordance"); Rfc4122Guid.Write(ref writer, value.Affordance.Value);
            writer.Write("order_payload"); writer.Write(value.OrderPayload);
            writer.Write("discharged_commitments");
            MsgPackMap.WriteArray(ref writer, value.DischargedCommitments, options.Resolver.GetFormatterWithVerify<ArchivedDischargedCommitment>(), options);
        }

        public ArchivedOrderAct Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            ulong revision = 0; bool hasRev = false;
            SubjectId actor = default; bool hasActor = false;
            AffordanceId affordance = default; bool hasAff = false;
            byte[] payload = null;
            ArchivedDischargedCommitment[] discharged = Array.Empty<ArchivedDischargedCommitment>();

            var map = new MsgPackMapReader(ref reader);
            while (map.TryReadKey(ref reader, out string key))
            {
                switch (key)
                {
                    case "revision": revision = reader.ReadUInt64(); hasRev = true; break;
                    case "actor": actor = new SubjectId(Rfc4122Guid.Read(ref reader)); hasActor = true; break;
                    case "affordance": affordance = new AffordanceId(Rfc4122Guid.Read(ref reader)); hasAff = true; break;
                    case "order_payload":
                        if (reader.NextMessagePackType == MessagePackType.Binary)
                        {
                            payload = ByteArrayFormatter.Instance.Deserialize(ref reader, options);
                        }
                        else
                        {
                            throw new MessagePackSerializationException(
                                $"order_payload must be MessagePack bin, got {reader.NextMessagePackType}.");
                        }
                        break;
                    case "discharged_commitments":
                        discharged = MsgPackMap.ReadArray(ref reader, options.Resolver.GetFormatterWithVerify<ArchivedDischargedCommitment>(), options);
                        break;
                    default: reader.Skip(); break;
                }
            }

            MsgPackMap.Require(hasRev, "revision");
            MsgPackMap.Require(hasActor, "actor");
            MsgPackMap.Require(hasAff, "affordance");
            MsgPackMap.Require(payload != null, "order_payload");
            return new ArchivedOrderAct(revision, actor, affordance, payload, discharged);
        }
    }

    internal sealed class ArchivedOrderBatchFormatter : IMessagePackFormatter<ArchivedOrderBatch>
    {
        public void Serialize(ref MessagePackWriter writer, ArchivedOrderBatch value, MessagePackSerializerOptions options)
        {
            if (value == null) { writer.WriteNil(); return; }
            writer.WriteMapHeader(3);
            writer.Write("items"); MsgPackMap.WriteArray(ref writer, value.Items, options.Resolver.GetFormatterWithVerify<ArchivedOrderAct>(), options);
            writer.Write("next_index"); writer.Write(value.NextIndex);
            writer.Write("has_more"); writer.Write(value.HasMore);
        }

        public ArchivedOrderBatch Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            ArchivedOrderAct[] items = null;
            ulong nextIndex = 0; bool hasNext = false;
            bool hasMore = false; bool hasMoreKey = false;

            var map = new MsgPackMapReader(ref reader);
            while (map.TryReadKey(ref reader, out string key))
            {
                switch (key)
                {
                    case "items": items = MsgPackMap.ReadArray(ref reader, options.Resolver.GetFormatterWithVerify<ArchivedOrderAct>(), options); break;
                    case "next_index": nextIndex = reader.ReadUInt64(); hasNext = true; break;
                    case "has_more": hasMore = reader.ReadBoolean(); hasMoreKey = true; break;
                    default: reader.Skip(); break;
                }
            }

            MsgPackMap.Require(items != null, "items");
            MsgPackMap.Require(hasNext, "next_index");
            MsgPackMap.Require(hasMoreKey, "has_more");
            return new ArchivedOrderBatch(items, nextIndex, hasMore);
        }
    }

    internal sealed class SubjectsAtPlaceFormatter : IMessagePackFormatter<SubjectsAtPlace>
    {
        public void Serialize(ref MessagePackWriter writer, SubjectsAtPlace value, MessagePackSerializerOptions options)
        {
            if (value == null) { writer.WriteNil(); return; }
            writer.WriteMapHeader(2);
            writer.Write("place"); Rfc4122Guid.Write(ref writer, value.Place.Value);
            writer.Write("subjects"); MsgPackMap.WriteArray(ref writer, value.Subjects, options.Resolver.GetFormatterWithVerify<SubjectId>(), options);
        }

        public SubjectsAtPlace Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            EntityId place = default; bool hasPlace = false;
            SubjectId[] subjects = null;

            var map = new MsgPackMapReader(ref reader);
            while (map.TryReadKey(ref reader, out string key))
            {
                switch (key)
                {
                    case "place": place = new EntityId(Rfc4122Guid.Read(ref reader)); hasPlace = true; break;
                    case "subjects": subjects = MsgPackMap.ReadArray(ref reader, options.Resolver.GetFormatterWithVerify<SubjectId>(), options); break;
                    default: reader.Skip(); break;
                }
            }

            MsgPackMap.Require(hasPlace, "place");
            MsgPackMap.Require(subjects != null, "subjects");
            return new SubjectsAtPlace(place, subjects);
        }
    }

    internal sealed class ImportKeyTargetFormatter : IMessagePackFormatter<ImportKeyTarget>
    {
        public void Serialize(ref MessagePackWriter writer, ImportKeyTarget value, MessagePackSerializerOptions options)
        {
            switch (value)
            {
                case ImportKeyTarget.SubjectTarget s:
                    MsgPackTagged.WriteHeader(ref writer, "subject");
                    writer.WriteMapHeader(1);
                    writer.Write("id"); Rfc4122Guid.Write(ref writer, s.Id.Value);
                    break;
                case ImportKeyTarget.PlaceTarget p:
                    MsgPackTagged.WriteHeader(ref writer, "place");
                    writer.WriteMapHeader(1);
                    writer.Write("id"); Rfc4122Guid.Write(ref writer, p.Id.Value);
                    break;
                case ImportKeyTarget.FactTarget f:
                    MsgPackTagged.WriteHeader(ref writer, "fact");
                    writer.WriteMapHeader(1);
                    writer.Write("id"); Rfc4122Guid.Write(ref writer, f.Id.Value);
                    break;
                default:
                    throw new MessagePackSerializationException($"Unsupported ImportKeyTarget '{value?.GetType().Name}'.");
            }
        }

        public ImportKeyTarget Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            MsgPackTagged.ReadEnvelope(ref reader, out string tag, out var dataBytes, out bool hasData);
            MessagePackReader data = MsgPackTagged.EnsureData(tag, hasData, dataBytes);
            Guid id = default; bool hasId = false;
            var map = new MsgPackMapReader(ref data);
            while (map.TryReadKey(ref data, out string key))
            {
                if (key == "id") { id = Rfc4122Guid.Read(ref data); hasId = true; }
                else data.Skip();
            }
            MsgPackMap.Require(hasId, "id");
            switch (tag)
            {
                case "subject": return ImportKeyTarget.Subject(new SubjectId(id));
                case "place": return ImportKeyTarget.Place(new EntityId(id));
                case "fact": return ImportKeyTarget.Fact(new EntityId(id));
                default: throw MsgPackTagged.UnknownVariant("ImportKeyTarget", tag);
            }
        }
    }

    internal sealed class LookupImportKeyResultFormatter : IMessagePackFormatter<LookupImportKeyResult>
    {
        public void Serialize(ref MessagePackWriter writer, LookupImportKeyResult value, MessagePackSerializerOptions options)
        {
            if (value == null) { writer.WriteNil(); return; }
            writer.WriteMapHeader(1);
            writer.Write("found");
            MsgPackMap.WriteNullableClass(ref writer, value.Found, options.Resolver.GetFormatterWithVerify<ImportKeyTarget>(), options);
        }

        public LookupImportKeyResult Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            ImportKeyTarget found = null; bool hasFound = false;
            var map = new MsgPackMapReader(ref reader);
            while (map.TryReadKey(ref reader, out string key))
            {
                if (key == "found")
                {
                    found = MsgPackMap.ReadNullableClass(ref reader, options.Resolver.GetFormatterWithVerify<ImportKeyTarget>(), options);
                    hasFound = true;
                }
                else reader.Skip();
            }
            MsgPackMap.Require(hasFound, "found");
            return new LookupImportKeyResult(found);
        }
    }

    internal sealed class GateCheckResultFormatter : IMessagePackFormatter<GateCheckResult>
    {
        public void Serialize(ref MessagePackWriter writer, GateCheckResult value, MessagePackSerializerOptions options)
        {
            if (value == null) { writer.WriteNil(); return; }
            writer.WriteMapHeader(2);
            writer.Write("holds"); writer.Write(value.Holds);
            writer.Write("failures"); MsgPackMap.WriteArray(ref writer, value.Failures, options.Resolver.GetFormatterWithVerify<ActionMismatch>(), options);
        }

        public GateCheckResult Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            bool holds = false; bool hasHolds = false;
            ActionMismatch[] failures = null;

            var map = new MsgPackMapReader(ref reader);
            while (map.TryReadKey(ref reader, out string key))
            {
                switch (key)
                {
                    case "holds": holds = reader.ReadBoolean(); hasHolds = true; break;
                    case "failures": failures = MsgPackMap.ReadArray(ref reader, options.Resolver.GetFormatterWithVerify<ActionMismatch>(), options); break;
                    default: reader.Skip(); break;
                }
            }

            MsgPackMap.Require(hasHolds, "holds");
            MsgPackMap.Require(failures != null, "failures");
            return new GateCheckResult(holds, failures);
        }
    }

    internal sealed class AffordanceCheckResultFormatter : IMessagePackFormatter<AffordanceCheckResult>
    {
        public void Serialize(ref MessagePackWriter writer, AffordanceCheckResult value, MessagePackSerializerOptions options)
        {
            if (value == null) { writer.WriteNil(); return; }
            writer.WriteMapHeader(3);
            writer.Write("granted"); writer.Write(value.Granted);
            writer.Write("holds"); writer.Write(value.Holds);
            writer.Write("failures"); MsgPackMap.WriteArray(ref writer, value.Failures, options.Resolver.GetFormatterWithVerify<ActionMismatch>(), options);
        }

        public AffordanceCheckResult Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            bool granted = false; bool hasGranted = false;
            bool holds = false; bool hasHolds = false;
            ActionMismatch[] failures = null;

            var map = new MsgPackMapReader(ref reader);
            while (map.TryReadKey(ref reader, out string key))
            {
                switch (key)
                {
                    case "granted": granted = reader.ReadBoolean(); hasGranted = true; break;
                    case "holds": holds = reader.ReadBoolean(); hasHolds = true; break;
                    case "failures": failures = MsgPackMap.ReadArray(ref reader, options.Resolver.GetFormatterWithVerify<ActionMismatch>(), options); break;
                    default: reader.Skip(); break;
                }
            }

            MsgPackMap.Require(hasGranted, "granted");
            MsgPackMap.Require(hasHolds, "holds");
            MsgPackMap.Require(failures != null, "failures");
            return new AffordanceCheckResult(granted, holds, failures);
        }
    }
}
