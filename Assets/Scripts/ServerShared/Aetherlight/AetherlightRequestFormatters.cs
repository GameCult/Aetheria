using System;
using System.Collections.Generic;
using MessagePack;
using MessagePack.Formatters;

namespace Aetheria.Aetherlight
{
    public sealed partial class AetherlightResolver
    {
        internal static partial class AetherlightResolverMap
        {
            static partial void RegisterRequestFormatters(Dictionary<Type, object> map)
            {
                RegisterClass(map, new ExpectedHeadFormatter());
                RegisterClass(map, new OpenMetaFormatter());
                RegisterStruct(map, new GrammarRoleFormatter());
                RegisterClass(map, new GrammarVerbFormatter());
                RegisterClass(map, new GrammarVerbTableBoxFormatter());
                RegisterClass(map, new GrammarBindingFormatter());

                RegisterClass(map, new RefFormatter<SubjectId>());
                RegisterClass(map, new RefFormatter<EntityId>());
                RegisterClass(map, new RefFormatter<EdgeId>());
                RegisterClass(map, new RefFormatter<AffordanceId>());

                RegisterClass(map, new PlaceKeyFormatter());
                RegisterClass(map, new FactKeyFormatter());
                RegisterClass(map, new AccessKindFormatter());
                RegisterClass(map, new ChannelReachFormatter());
                RegisterClass(map, new AuthorityTargetFormatter());
                RegisterClass(map, new DependencyTargetFormatter());
                RegisterClass(map, new PressureSourceFormatter());
                RegisterClass(map, new AuthoredSourceFormatter());
                RegisterClass(map, new AudienceFormatter());
                RegisterClass(map, new TargetFormatter());
                RegisterStruct(map, new RoleBindingFormatter());
                RegisterClass(map, new MagnitudeFormatter());
                RegisterStruct(map, new ProposedEffectFormatter());
                RegisterClass(map, new BoundPreconditionFormatter());

                RegisterClass(map, new RefKindSpecFormatter());
                RegisterClass(map, new RoleSpecFormatter());
                RegisterClass(map, new AudienceSpecFormatter());
                RegisterClass(map, new PreconditionFormatter());
                RegisterClass(map, new ComponentOpKindFormatter());
                RegisterClass(map, new BoundsFormatter());
                RegisterClass(map, new EffectSlotFormatter());
                RegisterClass(map, new OutcomeBandFormatter());

                RegisterClass(map, new GenesisReachFormatter());
                RegisterClass(map, new GenesisAuthorityTargetFormatter());
                RegisterClass(map, new GenesisDependencyTargetFormatter());
                RegisterClass(map, new GenesisAudienceFormatter());
                RegisterClass(map, new GenesisPreconditionRefFormatter());
                RegisterClass(map, new GenesisFactStandingFormatter());
                RegisterClass(map, new GenesisDeclarationFormatter());
                RegisterClass(map, new GenesisOpFormatter());
                RegisterClass(map, new GenesisRequestFormatter());

                RegisterClass(map, new FactBatchStandingFormatter());
                RegisterClass(map, new FactBatchItemFormatter());
                RegisterClass(map, new NarrativeCommandFormatter());
                RegisterClass(map, new SubmitRequestFormatter());

                RegisterClass(map, new ObserverQueryFormatter());
                RegisterClass(map, new SystemQueryFormatter());
                RegisterClass(map, new QueryRequestFormatter());
            }
        }
    }

    internal sealed class ExpectedHeadFormatter : IMessagePackFormatter<ExpectedHead>
    {
        public void Serialize(ref MessagePackWriter writer, ExpectedHead value, MessagePackSerializerOptions options)
        {
            if (value == null) { writer.WriteNil(); return; }
            writer.WriteMapHeader(2);
            writer.Write("revision");
            writer.Write(value.Revision);
            writer.Write("state_digest");
            writer.Write(value.StateDigest);
        }

        public ExpectedHead Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            ulong revision = 0;
            bool hasRevision = false;
            string digest = null;

            var map = new MsgPackMapReader(ref reader);
            while (map.TryReadKey(ref reader, out string key))
            {
                switch (key)
                {
                    case "revision": revision = reader.ReadUInt64(); hasRevision = true; break;
                    case "state_digest": digest = MsgPackMap.ReadStringRequired(ref reader, "state_digest"); break;
                    default: reader.Skip(); break;
                }
            }

            MsgPackMap.Require(hasRevision, "revision");
            MsgPackMap.Require(digest != null, "state_digest");
            return new ExpectedHead(revision, digest);
        }
    }

    internal sealed class OpenMetaFormatter : IMessagePackFormatter<OpenMeta>
    {
        public void Serialize(ref MessagePackWriter writer, OpenMeta value, MessagePackSerializerOptions options)
        {
            if (value == null) { writer.WriteNil(); return; }
            writer.WriteMapHeader(1);
            writer.Write("expected_head");
            MsgPackMap.WriteNullableClass(ref writer, value.ExpectedHead, options.Resolver.GetFormatterWithVerify<ExpectedHead>(), options);
        }

        public OpenMeta Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            ExpectedHead head = null;
            var map = new MsgPackMapReader(ref reader);
            while (map.TryReadKey(ref reader, out string key))
            {
                switch (key)
                {
                    case "expected_head":
                        head = MsgPackMap.ReadNullableClass(ref reader, options.Resolver.GetFormatterWithVerify<ExpectedHead>(), options);
                        break;
                    default: reader.Skip(); break;
                }
            }

            return new OpenMeta(head);
        }
    }

    internal sealed class GrammarRoleFormatter : IMessagePackFormatter<GrammarRole>
    {
        public void Serialize(ref MessagePackWriter writer, GrammarRole value, MessagePackSerializerOptions options)
        {
            writer.WriteMapHeader(2);
            writer.Write("role");
            writer.Write(value.Role.Value);
            writer.Write("referent");
            options.Resolver.GetFormatterWithVerify<VerseReferentKind>().Serialize(ref writer, value.Referent, options);
        }

        public GrammarRole Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            string role = null;
            VerseReferentKind referent = default;
            bool hasReferent = false;

            var map = new MsgPackMapReader(ref reader);
            while (map.TryReadKey(ref reader, out string key))
            {
                switch (key)
                {
                    case "role": role = MsgPackMap.ReadStringRequired(ref reader, "role"); break;
                    case "referent":
                        referent = options.Resolver.GetFormatterWithVerify<VerseReferentKind>().Deserialize(ref reader, options);
                        hasReferent = true;
                        break;
                    default: reader.Skip(); break;
                }
            }

            MsgPackMap.Require(role != null, "role");
            MsgPackMap.Require(hasReferent, "referent");
            return new GrammarRole(new Role(role), referent);
        }
    }

    internal sealed class GrammarVerbFormatter : IMessagePackFormatter<GrammarVerb>
    {
        public void Serialize(ref MessagePackWriter writer, GrammarVerb value, MessagePackSerializerOptions options)
        {
            if (value == null) { writer.WriteNil(); return; }
            writer.WriteMapHeader(2);
            writer.Write("render_path");
            options.Resolver.GetFormatterWithVerify<VerseRenderPath>().Serialize(ref writer, value.RenderPath, options);
            writer.Write("roles");
            MsgPackMap.WriteArray(ref writer, value.Roles, options.Resolver.GetFormatterWithVerify<GrammarRole>(), options);
        }

        public GrammarVerb Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            VerseRenderPath renderPath = default;
            bool hasRenderPath = false;
            GrammarRole[] roles = Array.Empty<GrammarRole>();

            var map = new MsgPackMapReader(ref reader);
            while (map.TryReadKey(ref reader, out string key))
            {
                switch (key)
                {
                    case "render_path":
                        renderPath = options.Resolver.GetFormatterWithVerify<VerseRenderPath>().Deserialize(ref reader, options);
                        hasRenderPath = true;
                        break;
                    case "roles":
                        roles = MsgPackMap.ReadArray(ref reader, options.Resolver.GetFormatterWithVerify<GrammarRole>(), options);
                        break;
                    default: reader.Skip(); break;
                }
            }

            MsgPackMap.Require(hasRenderPath, "render_path");
            return new GrammarVerb(renderPath, roles);
        }
    }

    internal sealed class GrammarVerbTableBoxFormatter : IMessagePackFormatter<GrammarVerbTableBox>
    {
        public void Serialize(ref MessagePackWriter writer, GrammarVerbTableBox value, MessagePackSerializerOptions options)
        {
            WriteSortedVerbs(ref writer, value?.Verbs, options);
        }

        public GrammarVerbTableBox Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            return new GrammarVerbTableBox(ReadVerbs(ref reader, options));
        }

        internal static void WriteSortedVerbs(
            ref MessagePackWriter writer,
            IReadOnlyDictionary<string, GrammarVerb> verbs,
            MessagePackSerializerOptions options)
        {
            if (verbs == null || verbs.Count == 0)
            {
                writer.WriteMapHeader(0);
                return;
            }

            var keys = new string[verbs.Count];
            int idx = 0;
            foreach (string k in verbs.Keys)
            {
                keys[idx++] = k;
            }

            Array.Sort(keys, StringComparer.Ordinal);
            var verbFormatter = options.Resolver.GetFormatterWithVerify<GrammarVerb>();
            writer.WriteMapHeader(keys.Length);
            for (int i = 0; i < keys.Length; i++)
            {
                string key = keys[i];
                writer.Write(key);
                verbFormatter.Serialize(ref writer, verbs[key], options);
            }
        }

        internal static Dictionary<string, GrammarVerb> ReadVerbs(
            ref MessagePackReader reader,
            MessagePackSerializerOptions options)
        {
            var dict = new Dictionary<string, GrammarVerb>(StringComparer.Ordinal);
            var verbFormatter = options.Resolver.GetFormatterWithVerify<GrammarVerb>();
            var map = new MsgPackMapReader(ref reader);
            while (map.TryReadKey(ref reader, out string key))
            {
                dict[key] = verbFormatter.Deserialize(ref reader, options);
            }

            return dict;
        }
    }

    internal sealed class GrammarBindingFormatter : IMessagePackFormatter<GrammarBinding>
    {
        public void Serialize(ref MessagePackWriter writer, GrammarBinding value, MessagePackSerializerOptions options)
        {
            if (value == null) { writer.WriteNil(); return; }
            writer.WriteMapHeader(4);
            writer.Write("schema_id");
            writer.Write(value.SchemaId);
            writer.Write("revision");
            writer.Write(value.Revision);
            writer.Write("digest");
            writer.Write(value.Digest);
            writer.Write("verbs");
            GrammarVerbTableBoxFormatter.WriteSortedVerbs(ref writer, value.Verbs, options);
        }

        public GrammarBinding Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            string schemaId = null;
            uint revision = 0;
            bool hasRevision = false;
            string digest = null;
            Dictionary<string, GrammarVerb> verbs = null;

            var map = new MsgPackMapReader(ref reader);
            while (map.TryReadKey(ref reader, out string key))
            {
                switch (key)
                {
                    case "schema_id": schemaId = MsgPackMap.ReadStringRequired(ref reader, "schema_id"); break;
                    case "revision": revision = reader.ReadUInt32(); hasRevision = true; break;
                    case "digest": digest = MsgPackMap.ReadStringRequired(ref reader, "digest"); break;
                    case "verbs": verbs = GrammarVerbTableBoxFormatter.ReadVerbs(ref reader, options); break;
                    default: reader.Skip(); break;
                }
            }

            MsgPackMap.Require(schemaId != null, "schema_id");
            MsgPackMap.Require(hasRevision, "revision");
            MsgPackMap.Require(digest != null, "digest");
            MsgPackMap.Require(verbs != null, "verbs");
            return new GrammarBinding(schemaId, revision, digest, verbs);
        }
    }

    internal sealed class RefFormatter<TId> : IMessagePackFormatter<Ref<TId>>
    {
        public void Serialize(ref MessagePackWriter writer, Ref<TId> value, MessagePackSerializerOptions options)
        {
            if (value == null) { writer.WriteNil(); return; }
            if (value.IsDraft)
            {
                MsgPackTagged.WriteHeader(ref writer, "draft");
                writer.WriteMapHeader(1);
                writer.Write("handle");
                writer.Write(value.DraftHandle.Value);
            }
            else
            {
                MsgPackTagged.WriteHeader(ref writer, "existing");
                writer.WriteMapHeader(1);
                writer.Write("id");
                options.Resolver.GetFormatterWithVerify<TId>().Serialize(ref writer, value.ExistingId, options);
            }
        }

        public Ref<TId> Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            MsgPackTagged.ReadEnvelope(ref reader, out string tag, out var dataBytes, out bool hasData);
            MessagePackReader data = MsgPackTagged.EnsureData(tag, hasData, dataBytes);
            var map = new MsgPackMapReader(ref data);

            switch (tag)
            {
                case "draft":
                {
                    string handle = null;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        if (key == "handle") handle = MsgPackMap.ReadStringRequired(ref data, "handle");
                        else data.Skip();
                    }
                    MsgPackMap.Require(handle != null, "handle");
                    return Ref<TId>.Draft(new DraftHandle(handle));
                }
                case "existing":
                {
                    TId id = default;
                    bool hasId = false;
                    var idFormatter = options.Resolver.GetFormatterWithVerify<TId>();
                    while (map.TryReadKey(ref data, out string key))
                    {
                        if (key == "id") { id = idFormatter.Deserialize(ref data, options); hasId = true; }
                        else data.Skip();
                    }
                    MsgPackMap.Require(hasId, "id");
                    return Ref<TId>.Existing(id);
                }
                default:
                    throw MsgPackTagged.UnknownVariant("Ref", tag);
            }
        }
    }

    internal sealed class PlaceKeyFormatter : IMessagePackFormatter<PlaceKey>
    {
        public void Serialize(ref MessagePackWriter writer, PlaceKey value, MessagePackSerializerOptions options)
        {
            switch (value)
            {
                case null:
                case PlaceKey.NoneKey _:
                    MsgPackTagged.WriteUnit(ref writer, "none");
                    break;
                case PlaceKey.InstallationKey inst:
                    MsgPackTagged.WriteHeader(ref writer, "installation");
                    writer.WriteMapHeader(1);
                    writer.Write("installation_id");
                    writer.Write(inst.InstallationId);
                    break;
                case PlaceKey.CustodyKey cust:
                    MsgPackTagged.WriteHeader(ref writer, "custody");
                    writer.WriteMapHeader(2);
                    writer.Write("subject_key");
                    writer.Write(cust.SubjectKey);
                    writer.Write("slot");
                    options.Resolver.GetFormatterWithVerify<CustodySlot>().Serialize(ref writer, cust.Slot, options);
                    break;
                default:
                    throw new MessagePackSerializationException($"Unsupported PlaceKey '{value.GetType().Name}'.");
            }
        }

        public PlaceKey Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            MsgPackTagged.ReadEnvelope(ref reader, out string tag, out var dataBytes, out bool hasData);
            switch (tag)
            {
                case "none":
                    MsgPackTagged.EnsureUnit(tag, hasData, dataBytes);
                    return PlaceKey.None;
                case "installation":
                {
                    MessagePackReader data = MsgPackTagged.EnsureData(tag, hasData, dataBytes);
                    string id = null;
                    var map = new MsgPackMapReader(ref data);
                    while (map.TryReadKey(ref data, out string key))
                    {
                        if (key == "installation_id") id = MsgPackMap.ReadStringRequired(ref data, "installation_id");
                        else data.Skip();
                    }
                    MsgPackMap.Require(id != null, "installation_id");
                    return PlaceKey.Installation(id);
                }
                case "custody":
                {
                    MessagePackReader data = MsgPackTagged.EnsureData(tag, hasData, dataBytes);
                    string subjectKey = null;
                    CustodySlot slot = default;
                    bool hasSlot = false;
                    var map = new MsgPackMapReader(ref data);
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "subject_key": subjectKey = MsgPackMap.ReadStringRequired(ref data, "subject_key"); break;
                            case "slot":
                                slot = options.Resolver.GetFormatterWithVerify<CustodySlot>().Deserialize(ref data, options);
                                hasSlot = true;
                                break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(subjectKey != null, "subject_key");
                    MsgPackMap.Require(hasSlot, "slot");
                    return PlaceKey.Custody(subjectKey, slot);
                }
                default:
                    throw MsgPackTagged.UnknownVariant("PlaceKey", tag);
            }
        }
    }

    internal sealed class FactKeyFormatter : IMessagePackFormatter<FactKey>
    {
        public void Serialize(ref MessagePackWriter writer, FactKey value, MessagePackSerializerOptions options)
        {
            switch (value)
            {
                case null:
                case FactKey.NoneKey _:
                    MsgPackTagged.WriteUnit(ref writer, "none");
                    break;
                case FactKey.EconomyRecordKey econ:
                    MsgPackTagged.WriteHeader(ref writer, "economy_record");
                    writer.WriteMapHeader(1);
                    writer.Write("record_id");
                    writer.Write(econ.RecordId);
                    break;
                case FactKey.TriggerKey trig:
                    MsgPackTagged.WriteHeader(ref writer, "trigger");
                    writer.WriteMapHeader(1);
                    writer.Write("definition_id");
                    writer.Write(trig.DefinitionId);
                    break;
                case FactKey.ReputationKey rep:
                    MsgPackTagged.WriteHeader(ref writer, "reputation");
                    writer.WriteMapHeader(3);
                    writer.Write("subject");
                    Rfc4122Guid.Write(ref writer, rep.Subject.Value);
                    writer.Write("aspect");
                    options.Resolver.GetFormatterWithVerify<ReputationAspect>().Serialize(ref writer, rep.Aspect, options);
                    writer.Write("event_ref");
                    writer.Write(rep.EventRef);
                    break;
                default:
                    throw new MessagePackSerializationException($"Unsupported FactKey '{value.GetType().Name}'.");
            }
        }

        public FactKey Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            MsgPackTagged.ReadEnvelope(ref reader, out string tag, out var dataBytes, out bool hasData);
            switch (tag)
            {
                case "none":
                    MsgPackTagged.EnsureUnit(tag, hasData, dataBytes);
                    return FactKey.None;
                case "economy_record":
                {
                    MessagePackReader data = MsgPackTagged.EnsureData(tag, hasData, dataBytes);
                    string recordId = null;
                    var map = new MsgPackMapReader(ref data);
                    while (map.TryReadKey(ref data, out string key))
                    {
                        if (key == "record_id") recordId = MsgPackMap.ReadStringRequired(ref data, "record_id");
                        else data.Skip();
                    }
                    MsgPackMap.Require(recordId != null, "record_id");
                    return FactKey.EconomyRecord(recordId);
                }
                case "trigger":
                {
                    MessagePackReader data = MsgPackTagged.EnsureData(tag, hasData, dataBytes);
                    string defId = null;
                    var map = new MsgPackMapReader(ref data);
                    while (map.TryReadKey(ref data, out string key))
                    {
                        if (key == "definition_id") defId = MsgPackMap.ReadStringRequired(ref data, "definition_id");
                        else data.Skip();
                    }
                    MsgPackMap.Require(defId != null, "definition_id");
                    return FactKey.Trigger(defId);
                }
                case "reputation":
                {
                    MessagePackReader data = MsgPackTagged.EnsureData(tag, hasData, dataBytes);
                    SubjectId subject = default;
                    bool hasSubject = false;
                    ReputationAspect aspect = default;
                    bool hasAspect = false;
                    string eventRef = null;
                    var map = new MsgPackMapReader(ref data);
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "subject": subject = new SubjectId(Rfc4122Guid.Read(ref data)); hasSubject = true; break;
                            case "aspect":
                                aspect = options.Resolver.GetFormatterWithVerify<ReputationAspect>().Deserialize(ref data, options);
                                hasAspect = true;
                                break;
                            case "event_ref": eventRef = MsgPackMap.ReadStringRequired(ref data, "event_ref"); break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(hasSubject, "subject");
                    MsgPackMap.Require(hasAspect, "aspect");
                    MsgPackMap.Require(eventRef != null, "event_ref");
                    return FactKey.Reputation(subject, aspect, eventRef);
                }
                default:
                    throw MsgPackTagged.UnknownVariant("FactKey", tag);
            }
        }
    }

    internal sealed class AccessKindFormatter : IMessagePackFormatter<AccessKind>
    {
        public void Serialize(ref MessagePackWriter writer, AccessKind value, MessagePackSerializerOptions options)
        {
            switch (value)
            {
                case AccessKind.PublicAccess _:
                    MsgPackTagged.WriteUnit(ref writer, "public");
                    break;
                case AccessKind.RestrictedAccess restricted:
                    MsgPackTagged.WriteHeader(ref writer, "restricted");
                    writer.WriteMapHeader(1);
                    writer.Write("requires");
                    writer.Write(restricted.Requires.Value);
                    break;
                default:
                    throw new MessagePackSerializationException($"Unsupported AccessKind '{value?.GetType().Name}'.");
            }
        }

        public AccessKind Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            MsgPackTagged.ReadEnvelope(ref reader, out string tag, out var dataBytes, out bool hasData);
            switch (tag)
            {
                case "public":
                    MsgPackTagged.EnsureUnit(tag, hasData, dataBytes);
                    return AccessKind.Public;
                case "restricted":
                {
                    MessagePackReader data = MsgPackTagged.EnsureData(tag, hasData, dataBytes);
                    string requires = null;
                    var map = new MsgPackMapReader(ref data);
                    while (map.TryReadKey(ref data, out string key))
                    {
                        if (key == "requires") requires = MsgPackMap.ReadStringRequired(ref data, "requires");
                        else data.Skip();
                    }
                    MsgPackMap.Require(requires != null, "requires");
                    return AccessKind.Restricted(new AuthorityKindName(requires));
                }
                default:
                    throw MsgPackTagged.UnknownVariant("AccessKind", tag);
            }
        }
    }

    internal sealed class ChannelReachFormatter : IMessagePackFormatter<ChannelReach>
    {
        public void Serialize(ref MessagePackWriter writer, ChannelReach value, MessagePackSerializerOptions options)
        {
            switch (value)
            {
                case ChannelReach.SubjectsReach subjects:
                    MsgPackTagged.WriteHeader(ref writer, "subjects");
                    writer.WriteMapHeader(1);
                    writer.Write("members");
                    MsgPackMap.WriteArray(ref writer, subjects.Members, options.Resolver.GetFormatterWithVerify<SubjectId>(), options);
                    break;
                case ChannelReach.PlaceReach place:
                    MsgPackTagged.WriteHeader(ref writer, "place");
                    writer.WriteMapHeader(1);
                    writer.Write("place");
                    Rfc4122Guid.Write(ref writer, place.PlaceId.Value);
                    break;
                default:
                    throw new MessagePackSerializationException($"Unsupported ChannelReach '{value?.GetType().Name}'.");
            }
        }

        public ChannelReach Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            MsgPackTagged.ReadEnvelope(ref reader, out string tag, out var dataBytes, out bool hasData);
            MessagePackReader data = MsgPackTagged.EnsureData(tag, hasData, dataBytes);
            var map = new MsgPackMapReader(ref data);

            switch (tag)
            {
                case "subjects":
                {
                    SubjectId[] members = null;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        if (key == "members") members = MsgPackMap.ReadArray(ref data, options.Resolver.GetFormatterWithVerify<SubjectId>(), options);
                        else data.Skip();
                    }
                    MsgPackMap.Require(members != null, "members");
                    return ChannelReach.Subjects(members);
                }
                case "place":
                {
                    EntityId placeId = default;
                    bool hasPlace = false;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        if (key == "place") { placeId = new EntityId(Rfc4122Guid.Read(ref data)); hasPlace = true; }
                        else data.Skip();
                    }
                    MsgPackMap.Require(hasPlace, "place");
                    return ChannelReach.Place(placeId);
                }
                default:
                    throw MsgPackTagged.UnknownVariant("ChannelReach", tag);
            }
        }
    }

    internal sealed class AuthorityTargetFormatter : IMessagePackFormatter<AuthorityTarget>
    {
        public void Serialize(ref MessagePackWriter writer, AuthorityTarget value, MessagePackSerializerOptions options)
        {
            switch (value)
            {
                case AuthorityTarget.SubjectTarget subject:
                    MsgPackTagged.WriteHeader(ref writer, "subject");
                    writer.WriteMapHeader(1);
                    writer.Write("id");
                    Rfc4122Guid.Write(ref writer, subject.Id.Value);
                    break;
                case AuthorityTarget.PlaceSubtreeTarget place:
                    MsgPackTagged.WriteHeader(ref writer, "place_subtree");
                    writer.WriteMapHeader(1);
                    writer.Write("id");
                    Rfc4122Guid.Write(ref writer, place.Id.Value);
                    break;
                default:
                    throw new MessagePackSerializationException($"Unsupported AuthorityTarget '{value?.GetType().Name}'.");
            }
        }

        public AuthorityTarget Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            MsgPackTagged.ReadEnvelope(ref reader, out string tag, out var dataBytes, out bool hasData);
            MessagePackReader data = MsgPackTagged.EnsureData(tag, hasData, dataBytes);
            var map = new MsgPackMapReader(ref data);

            Guid id = default;
            bool hasId = false;
            while (map.TryReadKey(ref data, out string key))
            {
                if (key == "id") { id = Rfc4122Guid.Read(ref data); hasId = true; }
                else data.Skip();
            }
            MsgPackMap.Require(hasId, "id");

            switch (tag)
            {
                case "subject": return AuthorityTarget.Subject(new SubjectId(id));
                case "place_subtree": return AuthorityTarget.PlaceSubtree(new EntityId(id));
                default: throw MsgPackTagged.UnknownVariant("AuthorityTarget", tag);
            }
        }
    }

    internal sealed class DependencyTargetFormatter : IMessagePackFormatter<DependencyTarget>
    {
        public void Serialize(ref MessagePackWriter writer, DependencyTarget value, MessagePackSerializerOptions options)
        {
            switch (value)
            {
                case DependencyTarget.ResourceTarget resource:
                    MsgPackTagged.WriteHeader(ref writer, "resource");
                    writer.WriteMapHeader(1);
                    writer.Write("id");
                    Rfc4122Guid.Write(ref writer, resource.Id.Value);
                    break;
                case DependencyTarget.RouteTarget route:
                    MsgPackTagged.WriteHeader(ref writer, "route");
                    writer.WriteMapHeader(1);
                    writer.Write("id");
                    Rfc4122Guid.Write(ref writer, route.Id.Value);
                    break;
                case DependencyTarget.SubjectTarget subject:
                    MsgPackTagged.WriteHeader(ref writer, "subject");
                    writer.WriteMapHeader(1);
                    writer.Write("id");
                    Rfc4122Guid.Write(ref writer, subject.Id.Value);
                    break;
                default:
                    throw new MessagePackSerializationException($"Unsupported DependencyTarget '{value?.GetType().Name}'.");
            }
        }

        public DependencyTarget Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            MsgPackTagged.ReadEnvelope(ref reader, out string tag, out var dataBytes, out bool hasData);
            MessagePackReader data = MsgPackTagged.EnsureData(tag, hasData, dataBytes);
            var map = new MsgPackMapReader(ref data);

            Guid id = default;
            bool hasId = false;
            while (map.TryReadKey(ref data, out string key))
            {
                if (key == "id") { id = Rfc4122Guid.Read(ref data); hasId = true; }
                else data.Skip();
            }
            MsgPackMap.Require(hasId, "id");

            switch (tag)
            {
                case "resource": return DependencyTarget.Resource(new EntityId(id));
                case "route": return DependencyTarget.Route(new EdgeId(id));
                case "subject": return DependencyTarget.Subject(new SubjectId(id));
                default: throw MsgPackTagged.UnknownVariant("DependencyTarget", tag);
            }
        }
    }

    internal sealed class PressureSourceFormatter : IMessagePackFormatter<PressureSource>
    {
        public void Serialize(ref MessagePackWriter writer, PressureSource value, MessagePackSerializerOptions options)
        {
            switch (value)
            {
                case PressureSource.CommitmentSource comm:
                    MsgPackTagged.WriteHeader(ref writer, "commitment");
                    writer.WriteMapHeader(2);
                    writer.Write("subject");
                    Rfc4122Guid.Write(ref writer, comm.Subject.Value);
                    writer.Write("key");
                    options.Resolver.GetFormatterWithVerify<CommitmentKey>().Serialize(ref writer, comm.Key, options);
                    break;
                case PressureSource.DependencySource dep:
                    MsgPackTagged.WriteHeader(ref writer, "dependency");
                    writer.WriteMapHeader(1);
                    writer.Write("target");
                    options.Resolver.GetFormatterWithVerify<DependencyTarget>().Serialize(ref writer, dep.Target, options);
                    break;
                case PressureSource.SubjectSource sub:
                    MsgPackTagged.WriteHeader(ref writer, "subject");
                    writer.WriteMapHeader(1);
                    writer.Write("id");
                    Rfc4122Guid.Write(ref writer, sub.Id.Value);
                    break;
                default:
                    throw new MessagePackSerializationException($"Unsupported PressureSource '{value?.GetType().Name}'.");
            }
        }

        public PressureSource Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            MsgPackTagged.ReadEnvelope(ref reader, out string tag, out var dataBytes, out bool hasData);
            MessagePackReader data = MsgPackTagged.EnsureData(tag, hasData, dataBytes);
            var map = new MsgPackMapReader(ref data);

            switch (tag)
            {
                case "commitment":
                {
                    SubjectId subject = default;
                    bool hasSubject = false;
                    CommitmentKey commKey = default;
                    bool hasKey = false;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "subject": subject = new SubjectId(Rfc4122Guid.Read(ref data)); hasSubject = true; break;
                            case "key":
                                commKey = options.Resolver.GetFormatterWithVerify<CommitmentKey>().Deserialize(ref data, options);
                                hasKey = true;
                                break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(hasSubject, "subject");
                    MsgPackMap.Require(hasKey, "key");
                    return PressureSource.Commitment(subject, commKey);
                }
                case "dependency":
                {
                    DependencyTarget target = null;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        if (key == "target") target = options.Resolver.GetFormatterWithVerify<DependencyTarget>().Deserialize(ref data, options);
                        else data.Skip();
                    }
                    MsgPackMap.Require(target != null, "target");
                    return PressureSource.Dependency(target);
                }
                case "subject":
                {
                    SubjectId id = default;
                    bool hasId = false;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        if (key == "id") { id = new SubjectId(Rfc4122Guid.Read(ref data)); hasId = true; }
                        else data.Skip();
                    }
                    MsgPackMap.Require(hasId, "id");
                    return PressureSource.Subject(id);
                }
                default:
                    throw MsgPackTagged.UnknownVariant("PressureSource", tag);
            }
        }
    }

    internal sealed class AuthoredSourceFormatter : IMessagePackFormatter<AuthoredSource>
    {
        public void Serialize(ref MessagePackWriter writer, AuthoredSource value, MessagePackSerializerOptions options)
        {
            switch (value)
            {
                case AuthoredSource.WitnessedSource _:
                    MsgPackTagged.WriteUnit(ref writer, "witnessed");
                    break;
                case AuthoredSource.EvidencedSource _:
                    MsgPackTagged.WriteUnit(ref writer, "evidenced");
                    break;
                default:
                    throw new MessagePackSerializationException($"Unsupported AuthoredSource '{value?.GetType().Name}'.");
            }
        }

        public AuthoredSource Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            MsgPackTagged.ReadEnvelope(ref reader, out string tag, out var dataBytes, out bool hasData);
            MsgPackTagged.EnsureUnit(tag, hasData, dataBytes);
            switch (tag)
            {
                case "witnessed": return AuthoredSource.Witnessed;
                case "evidenced": return AuthoredSource.Evidenced;
                default: throw MsgPackTagged.UnknownVariant("AuthoredSource", tag);
            }
        }
    }

    internal sealed class AudienceFormatter : IMessagePackFormatter<Audience>
    {
        public void Serialize(ref MessagePackWriter writer, Audience value, MessagePackSerializerOptions options)
        {
            switch (value)
            {
                case Audience.ColocatedAudience _:
                    MsgPackTagged.WriteUnit(ref writer, "colocated");
                    break;
                case Audience.ChannelAudience channel:
                    MsgPackTagged.WriteHeader(ref writer, "channel");
                    writer.WriteMapHeader(1);
                    writer.Write("id");
                    Rfc4122Guid.Write(ref writer, channel.Id.Value);
                    break;
                default:
                    throw new MessagePackSerializationException($"Unsupported Audience '{value?.GetType().Name}'.");
            }
        }

        public Audience Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            MsgPackTagged.ReadEnvelope(ref reader, out string tag, out var dataBytes, out bool hasData);
            switch (tag)
            {
                case "colocated":
                    MsgPackTagged.EnsureUnit(tag, hasData, dataBytes);
                    return Audience.Colocated;
                case "channel":
                {
                    MessagePackReader data = MsgPackTagged.EnsureData(tag, hasData, dataBytes);
                    EntityId id = default;
                    bool hasId = false;
                    var map = new MsgPackMapReader(ref data);
                    while (map.TryReadKey(ref data, out string key))
                    {
                        if (key == "id") { id = new EntityId(Rfc4122Guid.Read(ref data)); hasId = true; }
                        else data.Skip();
                    }
                    MsgPackMap.Require(hasId, "id");
                    return Audience.Channel(id);
                }
                default:
                    throw MsgPackTagged.UnknownVariant("Audience", tag);
            }
        }
    }

    internal sealed class TargetFormatter : IMessagePackFormatter<Target>
    {
        public void Serialize(ref MessagePackWriter writer, Target value, MessagePackSerializerOptions options)
        {
            switch (value)
            {
                case Target.SubjectTarget subject:
                    MsgPackTagged.WriteHeader(ref writer, "subject");
                    writer.WriteMapHeader(1);
                    writer.Write("id");
                    Rfc4122Guid.Write(ref writer, subject.Id.Value);
                    break;
                case Target.EntityTarget entity:
                    MsgPackTagged.WriteHeader(ref writer, "entity");
                    writer.WriteMapHeader(1);
                    writer.Write("id");
                    Rfc4122Guid.Write(ref writer, entity.Id.Value);
                    break;
                case Target.EdgeTarget edge:
                    MsgPackTagged.WriteHeader(ref writer, "edge");
                    writer.WriteMapHeader(1);
                    writer.Write("id");
                    Rfc4122Guid.Write(ref writer, edge.Id.Value);
                    break;
                default:
                    throw new MessagePackSerializationException($"Unsupported Target '{value?.GetType().Name}'.");
            }
        }

        public Target Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            MsgPackTagged.ReadEnvelope(ref reader, out string tag, out var dataBytes, out bool hasData);
            MessagePackReader data = MsgPackTagged.EnsureData(tag, hasData, dataBytes);
            var map = new MsgPackMapReader(ref data);

            Guid id = default;
            bool hasId = false;
            while (map.TryReadKey(ref data, out string key))
            {
                if (key == "id") { id = Rfc4122Guid.Read(ref data); hasId = true; }
                else data.Skip();
            }
            MsgPackMap.Require(hasId, "id");

            switch (tag)
            {
                case "subject": return Target.Subject(new SubjectId(id));
                case "entity": return Target.Entity(new EntityId(id));
                case "edge": return Target.Edge(new EdgeId(id));
                default: throw MsgPackTagged.UnknownVariant("Target", tag);
            }
        }
    }

    internal sealed class RoleBindingFormatter : IMessagePackFormatter<RoleBinding>
    {
        public void Serialize(ref MessagePackWriter writer, RoleBinding value, MessagePackSerializerOptions options)
        {
            writer.WriteMapHeader(2);
            writer.Write("role");
            writer.Write(value.Role.Value);
            writer.Write("target");
            options.Resolver.GetFormatterWithVerify<Target>().Serialize(ref writer, value.Target, options);
        }

        public RoleBinding Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            string role = null;
            Target target = null;
            var map = new MsgPackMapReader(ref reader);
            while (map.TryReadKey(ref reader, out string key))
            {
                switch (key)
                {
                    case "role": role = MsgPackMap.ReadStringRequired(ref reader, "role"); break;
                    case "target": target = options.Resolver.GetFormatterWithVerify<Target>().Deserialize(ref reader, options); break;
                    default: reader.Skip(); break;
                }
            }
            MsgPackMap.Require(role != null, "role");
            MsgPackMap.Require(target != null, "target");
            return new RoleBinding(new Role(role), target);
        }
    }

    internal sealed class MagnitudeFormatter : IMessagePackFormatter<Magnitude>
    {
        public void Serialize(ref MessagePackWriter writer, Magnitude value, MessagePackSerializerOptions options)
        {
            switch (value)
            {
                case Magnitude.NoneMagnitude _:
                    MsgPackTagged.WriteUnit(ref writer, "none");
                    break;
                case Magnitude.QuantityMagnitude qty:
                    MsgPackTagged.WriteHeader(ref writer, "quantity");
                    writer.WriteMapHeader(1);
                    writer.Write("value");
                    writer.Write(qty.Value);
                    break;
                case Magnitude.CostMagnitude cost:
                    MsgPackTagged.WriteHeader(ref writer, "cost");
                    writer.WriteMapHeader(1);
                    writer.Write("value");
                    writer.Write(cost.Value);
                    break;
                default:
                    throw new MessagePackSerializationException($"Unsupported Magnitude '{value?.GetType().Name}'.");
            }
        }

        public Magnitude Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            MsgPackTagged.ReadEnvelope(ref reader, out string tag, out var dataBytes, out bool hasData);
            switch (tag)
            {
                case "none":
                    MsgPackTagged.EnsureUnit(tag, hasData, dataBytes);
                    return Magnitude.None;
                case "quantity":
                {
                    MessagePackReader data = MsgPackTagged.EnsureData(tag, hasData, dataBytes);
                    ulong val = 0;
                    bool hasVal = false;
                    var map = new MsgPackMapReader(ref data);
                    while (map.TryReadKey(ref data, out string key))
                    {
                        if (key == "value") { val = data.ReadUInt64(); hasVal = true; }
                        else data.Skip();
                    }
                    MsgPackMap.Require(hasVal, "value");
                    return Magnitude.Quantity(val);
                }
                case "cost":
                {
                    MessagePackReader data = MsgPackTagged.EnsureData(tag, hasData, dataBytes);
                    uint val = 0;
                    bool hasVal = false;
                    var map = new MsgPackMapReader(ref data);
                    while (map.TryReadKey(ref data, out string key))
                    {
                        if (key == "value") { val = data.ReadUInt32(); hasVal = true; }
                        else data.Skip();
                    }
                    MsgPackMap.Require(hasVal, "value");
                    return Magnitude.Cost(val);
                }
                default:
                    throw MsgPackTagged.UnknownVariant("Magnitude", tag);
            }
        }
    }

    internal sealed class ProposedEffectFormatter : IMessagePackFormatter<ProposedEffect>
    {
        public void Serialize(ref MessagePackWriter writer, ProposedEffect value, MessagePackSerializerOptions options)
        {
            writer.WriteMapHeader(2);
            writer.Write("slot");
            writer.Write(value.Slot);
            writer.Write("magnitude");
            options.Resolver.GetFormatterWithVerify<Magnitude>().Serialize(ref writer, value.Magnitude, options);
        }

        public ProposedEffect Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            uint slot = 0;
            bool hasSlot = false;
            Magnitude mag = null;
            var map = new MsgPackMapReader(ref reader);
            while (map.TryReadKey(ref reader, out string key))
            {
                switch (key)
                {
                    case "slot": slot = reader.ReadUInt32(); hasSlot = true; break;
                    case "magnitude": mag = options.Resolver.GetFormatterWithVerify<Magnitude>().Deserialize(ref reader, options); break;
                    default: reader.Skip(); break;
                }
            }
            MsgPackMap.Require(hasSlot, "slot");
            MsgPackMap.Require(mag != null, "magnitude");
            return new ProposedEffect(slot, mag);
        }
    }

    internal sealed class BoundPreconditionFormatter : IMessagePackFormatter<BoundPrecondition>
    {
        public void Serialize(ref MessagePackWriter writer, BoundPrecondition value, MessagePackSerializerOptions options)
        {
            switch (value)
            {
                case BoundPrecondition.PresentPrecondition p:
                    MsgPackTagged.WriteHeader(ref writer, "present");
                    writer.WriteMapHeader(1);
                    writer.Write("at");
                    Rfc4122Guid.Write(ref writer, p.At.Value);
                    break;
                case BoundPrecondition.ReachablePrecondition r:
                    MsgPackTagged.WriteHeader(ref writer, "reachable");
                    writer.WriteMapHeader(2);
                    writer.Write("to");
                    Rfc4122Guid.Write(ref writer, r.To.Value);
                    writer.Write("within");
                    writer.Write(r.Within);
                    break;
                case BoundPrecondition.HoldsPrecondition h:
                    MsgPackTagged.WriteHeader(ref writer, "holds");
                    writer.WriteMapHeader(2);
                    writer.Write("resource");
                    Rfc4122Guid.Write(ref writer, h.Resource.Value);
                    writer.Write("at_least");
                    writer.Write(h.AtLeast);
                    break;
                case BoundPrecondition.AuthorizedPrecondition a:
                    MsgPackTagged.WriteHeader(ref writer, "authorized");
                    writer.WriteMapHeader(2);
                    writer.Write("over");
                    options.Resolver.GetFormatterWithVerify<Target>().Serialize(ref writer, a.Over, options);
                    writer.Write("kind");
                    writer.Write(a.Kind.Value);
                    break;
                case BoundPrecondition.HasStandingPrecondition s:
                    MsgPackTagged.WriteHeader(ref writer, "has_standing");
                    writer.WriteMapHeader(1);
                    writer.Write("grievance");
                    writer.Write(s.Grievance.Value);
                    break;
                case BoundPrecondition.KnowsPrecondition k:
                    MsgPackTagged.WriteHeader(ref writer, "knows");
                    writer.WriteMapHeader(2);
                    writer.Write("fact");
                    Rfc4122Guid.Write(ref writer, k.Fact.Value);
                    writer.Write("at_least");
                    options.Resolver.GetFormatterWithVerify<Confidence>().Serialize(ref writer, k.AtLeast, options);
                    break;
                case BoundPrecondition.CanBroadcastPrecondition cb:
                    MsgPackTagged.WriteHeader(ref writer, "can_broadcast");
                    writer.WriteMapHeader(1);
                    writer.Write("via");
                    options.Resolver.GetFormatterWithVerify<Audience>().Serialize(ref writer, cb.Via, options);
                    break;
                case BoundPrecondition.CanReachPrecondition cr:
                    MsgPackTagged.WriteHeader(ref writer, "can_reach");
                    writer.WriteMapHeader(2);
                    writer.Write("subject");
                    Rfc4122Guid.Write(ref writer, cr.Subject.Value);
                    writer.Write("via");
                    options.Resolver.GetFormatterWithVerify<Audience>().Serialize(ref writer, cr.Via, options);
                    break;
                case BoundPrecondition.CommittedPrecondition cm:
                    MsgPackTagged.WriteHeader(ref writer, "committed");
                    writer.WriteMapHeader(2);
                    writer.Write("to");
                    Rfc4122Guid.Write(ref writer, cm.To.Value);
                    writer.Write("kind");
                    options.Resolver.GetFormatterWithVerify<CommitmentKind>().Serialize(ref writer, cm.Kind, options);
                    break;
                default:
                    throw new MessagePackSerializationException($"Unsupported BoundPrecondition '{value?.GetType().Name}'.");
            }
        }

        public BoundPrecondition Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            MsgPackTagged.ReadEnvelope(ref reader, out string tag, out var dataBytes, out bool hasData);
            MessagePackReader data = MsgPackTagged.EnsureData(tag, hasData, dataBytes);
            var map = new MsgPackMapReader(ref data);

            switch (tag)
            {
                case "present":
                {
                    EntityId at = default; bool hasAt = false;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        if (key == "at") { at = new EntityId(Rfc4122Guid.Read(ref data)); hasAt = true; }
                        else data.Skip();
                    }
                    MsgPackMap.Require(hasAt, "at");
                    return BoundPrecondition.Present(at);
                }
                case "reachable":
                {
                    EntityId to = default; bool hasTo = false;
                    uint within = 0; bool hasWithin = false;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "to": to = new EntityId(Rfc4122Guid.Read(ref data)); hasTo = true; break;
                            case "within": within = data.ReadUInt32(); hasWithin = true; break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(hasTo, "to");
                    MsgPackMap.Require(hasWithin, "within");
                    return BoundPrecondition.Reachable(to, within);
                }
                case "holds":
                {
                    EntityId resource = default; bool hasResource = false;
                    ulong atLeast = 0; bool hasAtLeast = false;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "resource": resource = new EntityId(Rfc4122Guid.Read(ref data)); hasResource = true; break;
                            case "at_least": atLeast = data.ReadUInt64(); hasAtLeast = true; break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(hasResource, "resource");
                    MsgPackMap.Require(hasAtLeast, "at_least");
                    return BoundPrecondition.Holds(resource, atLeast);
                }
                case "authorized":
                {
                    Target over = null; string kind = null;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "over": over = options.Resolver.GetFormatterWithVerify<Target>().Deserialize(ref data, options); break;
                            case "kind": kind = MsgPackMap.ReadStringRequired(ref data, "kind"); break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(over != null, "over");
                    MsgPackMap.Require(kind != null, "kind");
                    return BoundPrecondition.Authorized(over, new AuthorityKindName(kind));
                }
                case "has_standing":
                {
                    string grievance = null;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        if (key == "grievance") grievance = MsgPackMap.ReadStringRequired(ref data, "grievance");
                        else data.Skip();
                    }
                    MsgPackMap.Require(grievance != null, "grievance");
                    return BoundPrecondition.HasStanding(new GrievanceKindName(grievance));
                }
                case "knows":
                {
                    EntityId fact = default; bool hasFact = false;
                    Confidence atLeast = default; bool hasAtLeast = false;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "fact": fact = new EntityId(Rfc4122Guid.Read(ref data)); hasFact = true; break;
                            case "at_least": atLeast = options.Resolver.GetFormatterWithVerify<Confidence>().Deserialize(ref data, options); hasAtLeast = true; break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(hasFact, "fact");
                    MsgPackMap.Require(hasAtLeast, "at_least");
                    return BoundPrecondition.Knows(fact, atLeast);
                }
                case "can_broadcast":
                {
                    Audience via = null;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        if (key == "via") via = options.Resolver.GetFormatterWithVerify<Audience>().Deserialize(ref data, options);
                        else data.Skip();
                    }
                    MsgPackMap.Require(via != null, "via");
                    return BoundPrecondition.CanBroadcast(via);
                }
                case "can_reach":
                {
                    SubjectId subject = default; bool hasSubject = false;
                    Audience via = null;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "subject": subject = new SubjectId(Rfc4122Guid.Read(ref data)); hasSubject = true; break;
                            case "via": via = options.Resolver.GetFormatterWithVerify<Audience>().Deserialize(ref data, options); break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(hasSubject, "subject");
                    MsgPackMap.Require(via != null, "via");
                    return BoundPrecondition.CanReach(subject, via);
                }
                case "committed":
                {
                    SubjectId to = default; bool hasTo = false;
                    CommitmentKind kind = default; bool hasKind = false;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "to": to = new SubjectId(Rfc4122Guid.Read(ref data)); hasTo = true; break;
                            case "kind": kind = options.Resolver.GetFormatterWithVerify<CommitmentKind>().Deserialize(ref data, options); hasKind = true; break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(hasTo, "to");
                    MsgPackMap.Require(hasKind, "kind");
                    return BoundPrecondition.Committed(to, kind);
                }
                default:
                    throw MsgPackTagged.UnknownVariant("BoundPrecondition", tag);
            }
        }
    }

    internal sealed class RefKindSpecFormatter : IMessagePackFormatter<RefKindSpec>
    {
        public void Serialize(ref MessagePackWriter writer, RefKindSpec value, MessagePackSerializerOptions options)
        {
            switch (value)
            {
                case RefKindSpec.SubjectSpec subject:
                    MsgPackTagged.WriteHeader(ref writer, "subject");
                    writer.WriteMapHeader(1);
                    writer.Write("kind");
                    MsgPackMap.WriteNullableStruct(ref writer, subject.Kind, options.Resolver.GetFormatterWithVerify<SubjectKind>(), options);
                    break;
                case RefKindSpec.EntitySpec entity:
                    MsgPackTagged.WriteHeader(ref writer, "entity");
                    writer.WriteMapHeader(1);
                    writer.Write("kind");
                    options.Resolver.GetFormatterWithVerify<EntityKind>().Serialize(ref writer, entity.Kind, options);
                    break;
                case RefKindSpec.EdgeSpec edge:
                    MsgPackTagged.WriteHeader(ref writer, "edge");
                    writer.WriteMapHeader(1);
                    writer.Write("kind");
                    options.Resolver.GetFormatterWithVerify<EdgeKind>().Serialize(ref writer, edge.Kind, options);
                    break;
                case RefKindSpec.AffordanceSpec _:
                    MsgPackTagged.WriteUnit(ref writer, "affordance");
                    break;
                default:
                    throw new MessagePackSerializationException($"Unsupported RefKindSpec '{value?.GetType().Name}'.");
            }
        }

        public RefKindSpec Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            MsgPackTagged.ReadEnvelope(ref reader, out string tag, out var dataBytes, out bool hasData);
            switch (tag)
            {
                case "affordance":
                    MsgPackTagged.EnsureUnit(tag, hasData, dataBytes);
                    return RefKindSpec.Affordance;
                case "subject":
                {
                    MessagePackReader data = MsgPackTagged.EnsureData(tag, hasData, dataBytes);
                    SubjectKind? kind = null; bool hasKind = false;
                    var map = new MsgPackMapReader(ref data);
                    while (map.TryReadKey(ref data, out string key))
                    {
                        if (key == "kind")
                        {
                            kind = MsgPackMap.ReadNullableStruct(ref data, options.Resolver.GetFormatterWithVerify<SubjectKind>(), options);
                            hasKind = true;
                        }
                        else data.Skip();
                    }
                    MsgPackMap.Require(hasKind, "kind");
                    return RefKindSpec.Subject(kind);
                }
                case "entity":
                {
                    MessagePackReader data = MsgPackTagged.EnsureData(tag, hasData, dataBytes);
                    EntityKind kind = default; bool hasKind = false;
                    var map = new MsgPackMapReader(ref data);
                    while (map.TryReadKey(ref data, out string key))
                    {
                        if (key == "kind") { kind = options.Resolver.GetFormatterWithVerify<EntityKind>().Deserialize(ref data, options); hasKind = true; }
                        else data.Skip();
                    }
                    MsgPackMap.Require(hasKind, "kind");
                    return RefKindSpec.Entity(kind);
                }
                case "edge":
                {
                    MessagePackReader data = MsgPackTagged.EnsureData(tag, hasData, dataBytes);
                    EdgeKind kind = default; bool hasKind = false;
                    var map = new MsgPackMapReader(ref data);
                    while (map.TryReadKey(ref data, out string key))
                    {
                        if (key == "kind") { kind = options.Resolver.GetFormatterWithVerify<EdgeKind>().Deserialize(ref data, options); hasKind = true; }
                        else data.Skip();
                    }
                    MsgPackMap.Require(hasKind, "kind");
                    return RefKindSpec.Edge(kind);
                }
                default:
                    throw MsgPackTagged.UnknownVariant("RefKindSpec", tag);
            }
        }
    }

    internal sealed class RoleSpecFormatter : IMessagePackFormatter<RoleSpec>
    {
        public void Serialize(ref MessagePackWriter writer, RoleSpec value, MessagePackSerializerOptions options)
        {
            if (value == null) { writer.WriteNil(); return; }
            writer.WriteMapHeader(2);
            writer.Write("role");
            writer.Write(value.Role.Value);
            writer.Write("kind");
            options.Resolver.GetFormatterWithVerify<RefKindSpec>().Serialize(ref writer, value.Kind, options);
        }

        public RoleSpec Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            string role = null;
            RefKindSpec kind = null;
            var map = new MsgPackMapReader(ref reader);
            while (map.TryReadKey(ref reader, out string key))
            {
                switch (key)
                {
                    case "role": role = MsgPackMap.ReadStringRequired(ref reader, "role"); break;
                    case "kind": kind = options.Resolver.GetFormatterWithVerify<RefKindSpec>().Deserialize(ref reader, options); break;
                    default: reader.Skip(); break;
                }
            }
            MsgPackMap.Require(role != null, "role");
            MsgPackMap.Require(kind != null, "kind");
            return new RoleSpec(new Role(role), kind);
        }
    }

    internal sealed class AudienceSpecFormatter : IMessagePackFormatter<AudienceSpec>
    {
        public void Serialize(ref MessagePackWriter writer, AudienceSpec value, MessagePackSerializerOptions options)
        {
            switch (value)
            {
                case AudienceSpec.ColocatedSpec _:
                    MsgPackTagged.WriteUnit(ref writer, "colocated");
                    break;
                case AudienceSpec.ChannelSpec channel:
                    MsgPackTagged.WriteHeader(ref writer, "channel");
                    writer.WriteMapHeader(1);
                    writer.Write("role");
                    writer.Write(channel.Role.Value);
                    break;
                default:
                    throw new MessagePackSerializationException($"Unsupported AudienceSpec '{value?.GetType().Name}'.");
            }
        }

        public AudienceSpec Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            MsgPackTagged.ReadEnvelope(ref reader, out string tag, out var dataBytes, out bool hasData);
            switch (tag)
            {
                case "colocated":
                    MsgPackTagged.EnsureUnit(tag, hasData, dataBytes);
                    return AudienceSpec.Colocated;
                case "channel":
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
                    return AudienceSpec.Channel(new Role(role));
                }
                default:
                    throw MsgPackTagged.UnknownVariant("AudienceSpec", tag);
            }
        }
    }

    internal sealed class PreconditionFormatter : IMessagePackFormatter<Precondition>
    {
        public void Serialize(ref MessagePackWriter writer, Precondition value, MessagePackSerializerOptions options)
        {
            switch (value)
            {
                case Precondition.PresentCondition p:
                    MsgPackTagged.WriteHeader(ref writer, "present");
                    writer.WriteMapHeader(1);
                    writer.Write("at");
                    writer.Write(p.At.Value);
                    break;
                case Precondition.ReachableCondition r:
                    MsgPackTagged.WriteHeader(ref writer, "reachable");
                    writer.WriteMapHeader(2);
                    writer.Write("to");
                    writer.Write(r.To.Value);
                    writer.Write("within");
                    writer.Write(r.Within);
                    break;
                case Precondition.HoldsCondition h:
                    MsgPackTagged.WriteHeader(ref writer, "holds");
                    writer.WriteMapHeader(2);
                    writer.Write("resource");
                    writer.Write(h.Resource.Value);
                    writer.Write("at_least");
                    writer.Write(h.AtLeast);
                    break;
                case Precondition.AuthorizedCondition a:
                    MsgPackTagged.WriteHeader(ref writer, "authorized");
                    writer.WriteMapHeader(2);
                    writer.Write("over");
                    writer.Write(a.Over.Value);
                    writer.Write("kind");
                    writer.Write(a.Kind.Value);
                    break;
                case Precondition.HasStandingCondition s:
                    MsgPackTagged.WriteHeader(ref writer, "has_standing");
                    writer.WriteMapHeader(1);
                    writer.Write("grievance");
                    writer.Write(s.Grievance.Value);
                    break;
                case Precondition.KnowsCondition k:
                    MsgPackTagged.WriteHeader(ref writer, "knows");
                    writer.WriteMapHeader(2);
                    writer.Write("fact");
                    writer.Write(k.Fact.Value);
                    writer.Write("at_least");
                    options.Resolver.GetFormatterWithVerify<Confidence>().Serialize(ref writer, k.AtLeast, options);
                    break;
                case Precondition.CanBroadcastCondition cb:
                    MsgPackTagged.WriteHeader(ref writer, "can_broadcast");
                    writer.WriteMapHeader(1);
                    writer.Write("via");
                    options.Resolver.GetFormatterWithVerify<AudienceSpec>().Serialize(ref writer, cb.Via, options);
                    break;
                case Precondition.CanReachCondition cr:
                    MsgPackTagged.WriteHeader(ref writer, "can_reach");
                    writer.WriteMapHeader(2);
                    writer.Write("subject");
                    writer.Write(cr.Subject.Value);
                    writer.Write("via");
                    options.Resolver.GetFormatterWithVerify<AudienceSpec>().Serialize(ref writer, cr.Via, options);
                    break;
                case Precondition.CommittedCondition cm:
                    MsgPackTagged.WriteHeader(ref writer, "committed");
                    writer.WriteMapHeader(2);
                    writer.Write("to");
                    writer.Write(cm.To.Value);
                    writer.Write("kind");
                    options.Resolver.GetFormatterWithVerify<CommitmentKind>().Serialize(ref writer, cm.Kind, options);
                    break;
                default:
                    throw new MessagePackSerializationException($"Unsupported Precondition '{value?.GetType().Name}'.");
            }
        }

        public Precondition Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            MsgPackTagged.ReadEnvelope(ref reader, out string tag, out var dataBytes, out bool hasData);
            MessagePackReader data = MsgPackTagged.EnsureData(tag, hasData, dataBytes);
            var map = new MsgPackMapReader(ref data);

            switch (tag)
            {
                case "present":
                {
                    string at = null;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        if (key == "at") at = MsgPackMap.ReadStringRequired(ref data, "at");
                        else data.Skip();
                    }
                    MsgPackMap.Require(at != null, "at");
                    return Precondition.Present(new Role(at));
                }
                case "reachable":
                {
                    string to = null; uint within = 0; bool hasWithin = false;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "to": to = MsgPackMap.ReadStringRequired(ref data, "to"); break;
                            case "within": within = data.ReadUInt32(); hasWithin = true; break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(to != null, "to");
                    MsgPackMap.Require(hasWithin, "within");
                    return Precondition.Reachable(new Role(to), within);
                }
                case "holds":
                {
                    string resource = null; ulong atLeast = 0; bool hasAtLeast = false;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "resource": resource = MsgPackMap.ReadStringRequired(ref data, "resource"); break;
                            case "at_least": atLeast = data.ReadUInt64(); hasAtLeast = true; break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(resource != null, "resource");
                    MsgPackMap.Require(hasAtLeast, "at_least");
                    return Precondition.Holds(new Role(resource), atLeast);
                }
                case "authorized":
                {
                    string over = null; string kind = null;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "over": over = MsgPackMap.ReadStringRequired(ref data, "over"); break;
                            case "kind": kind = MsgPackMap.ReadStringRequired(ref data, "kind"); break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(over != null, "over");
                    MsgPackMap.Require(kind != null, "kind");
                    return Precondition.Authorized(new Role(over), new AuthorityKindName(kind));
                }
                case "has_standing":
                {
                    string grievance = null;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        if (key == "grievance") grievance = MsgPackMap.ReadStringRequired(ref data, "grievance");
                        else data.Skip();
                    }
                    MsgPackMap.Require(grievance != null, "grievance");
                    return Precondition.HasStanding(new GrievanceKindName(grievance));
                }
                case "knows":
                {
                    string fact = null; Confidence atLeast = default; bool hasAtLeast = false;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "fact": fact = MsgPackMap.ReadStringRequired(ref data, "fact"); break;
                            case "at_least": atLeast = options.Resolver.GetFormatterWithVerify<Confidence>().Deserialize(ref data, options); hasAtLeast = true; break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(fact != null, "fact");
                    MsgPackMap.Require(hasAtLeast, "at_least");
                    return Precondition.Knows(new Role(fact), atLeast);
                }
                case "can_broadcast":
                {
                    AudienceSpec via = null;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        if (key == "via") via = options.Resolver.GetFormatterWithVerify<AudienceSpec>().Deserialize(ref data, options);
                        else data.Skip();
                    }
                    MsgPackMap.Require(via != null, "via");
                    return Precondition.CanBroadcast(via);
                }
                case "can_reach":
                {
                    string subject = null; AudienceSpec via = null;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "subject": subject = MsgPackMap.ReadStringRequired(ref data, "subject"); break;
                            case "via": via = options.Resolver.GetFormatterWithVerify<AudienceSpec>().Deserialize(ref data, options); break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(subject != null, "subject");
                    MsgPackMap.Require(via != null, "via");
                    return Precondition.CanReach(new Role(subject), via);
                }
                case "committed":
                {
                    string to = null; CommitmentKind kind = default; bool hasKind = false;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "to": to = MsgPackMap.ReadStringRequired(ref data, "to"); break;
                            case "kind": kind = options.Resolver.GetFormatterWithVerify<CommitmentKind>().Deserialize(ref data, options); hasKind = true; break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(to != null, "to");
                    MsgPackMap.Require(hasKind, "kind");
                    return Precondition.Committed(new Role(to), kind);
                }
                default:
                    throw MsgPackTagged.UnknownVariant("Precondition", tag);
            }
        }
    }

    internal sealed class ComponentOpKindFormatter : IMessagePackFormatter<ComponentOpKind>
    {
        public void Serialize(ref MessagePackWriter writer, ComponentOpKind value, MessagePackSerializerOptions options)
        {
            switch (value)
            {
                case ComponentOpKind.UnitOp unit:
                    MsgPackTagged.WriteUnit(ref writer, unit.WireTag);
                    break;
                case ComponentOpKind.GrantAuthorityOp ga:
                    MsgPackTagged.WriteHeader(ref writer, "grant_authority");
                    writer.WriteMapHeader(1);
                    writer.Write("kind");
                    writer.Write(ga.Kind.Value);
                    break;
                case ComponentOpKind.RevokeAuthorityOp ra:
                    MsgPackTagged.WriteHeader(ref writer, "revoke_authority");
                    writer.WriteMapHeader(1);
                    writer.Write("kind");
                    writer.Write(ra.Kind.Value);
                    break;
                case ComponentOpKind.InstallIncumbentOp ii:
                    MsgPackTagged.WriteHeader(ref writer, "install_incumbent");
                    writer.WriteMapHeader(1);
                    writer.Write("office");
                    writer.Write(ii.Office.Value);
                    break;
                case ComponentOpKind.VacateOfficeOp vo:
                    MsgPackTagged.WriteHeader(ref writer, "vacate_office");
                    writer.WriteMapHeader(1);
                    writer.Write("office");
                    writer.Write(vo.Office.Value);
                    break;
                case ComponentOpKind.AcquireKnowledgeOp ak:
                    MsgPackTagged.WriteHeader(ref writer, "acquire_knowledge");
                    writer.WriteMapHeader(1);
                    writer.Write("confidence");
                    options.Resolver.GetFormatterWithVerify<Confidence>().Serialize(ref writer, ak.Confidence, options);
                    break;
                case ComponentOpKind.WitnessOp w:
                    MsgPackTagged.WriteHeader(ref writer, "witness");
                    writer.WriteMapHeader(1);
                    writer.Write("confidence");
                    options.Resolver.GetFormatterWithVerify<Confidence>().Serialize(ref writer, w.Confidence, options);
                    break;
                case ComponentOpKind.CreateCommitmentOp cc:
                    MsgPackTagged.WriteHeader(ref writer, "create_commitment");
                    writer.WriteMapHeader(3);
                    writer.Write("kind");
                    options.Resolver.GetFormatterWithVerify<CommitmentKind>().Serialize(ref writer, cc.Kind, options);
                    writer.Write("horizon");
                    writer.Write(cc.Horizon.Value);
                    writer.Write("period");
                    MsgPackMap.WriteNullableStruct(ref writer, cc.Period, options.Resolver.GetFormatterWithVerify<TickMinutes>(), options);
                    break;
                case ComponentOpKind.AdvancePressureOp ap:
                    MsgPackTagged.WriteHeader(ref writer, "advance_pressure");
                    writer.WriteMapHeader(1);
                    writer.Write("by");
                    writer.Write(ap.By);
                    break;
                case ComponentOpKind.ReducePressureOp rp:
                    MsgPackTagged.WriteHeader(ref writer, "reduce_pressure");
                    writer.WriteMapHeader(1);
                    writer.Write("by");
                    writer.Write(rp.By);
                    break;
                default:
                    throw new MessagePackSerializationException($"Unsupported ComponentOpKind '{value?.GetType().Name}'.");
            }
        }

        public ComponentOpKind Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            MsgPackTagged.ReadEnvelope(ref reader, out string tag, out var dataBytes, out bool hasData);
            switch (tag)
            {
                case "relocate": MsgPackTagged.EnsureUnit(tag, hasData, dataBytes); return ComponentOpKind.Relocate;
                case "open_route": MsgPackTagged.EnsureUnit(tag, hasData, dataBytes); return ComponentOpKind.OpenRoute;
                case "close_route": MsgPackTagged.EnsureUnit(tag, hasData, dataBytes); return ComponentOpKind.CloseRoute;
                case "alter_cost": MsgPackTagged.EnsureUnit(tag, hasData, dataBytes); return ComponentOpKind.AlterCost;
                case "transfer": MsgPackTagged.EnsureUnit(tag, hasData, dataBytes); return ComponentOpKind.Transfer;
                case "transform": MsgPackTagged.EnsureUnit(tag, hasData, dataBytes); return ComponentOpKind.Transform;
                case "consume": MsgPackTagged.EnsureUnit(tag, hasData, dataBytes); return ComponentOpKind.Consume;
                case "bind": MsgPackTagged.EnsureUnit(tag, hasData, dataBytes); return ComponentOpKind.Bind;
                case "release": MsgPackTagged.EnsureUnit(tag, hasData, dataBytes); return ComponentOpKind.Release;
                case "forget": MsgPackTagged.EnsureUnit(tag, hasData, dataBytes); return ComponentOpKind.Forget;
                case "resolve_pressure": MsgPackTagged.EnsureUnit(tag, hasData, dataBytes); return ComponentOpKind.ResolvePressure;
                case "grant_authority":
                    return ComponentOpKind.GrantAuthority(new AuthorityKindName(ReadSingleStringField(tag, hasData, dataBytes, "kind")));
                case "revoke_authority":
                    return ComponentOpKind.RevokeAuthority(new AuthorityKindName(ReadSingleStringField(tag, hasData, dataBytes, "kind")));
                case "install_incumbent":
                    return ComponentOpKind.InstallIncumbent(new OfficeName(ReadSingleStringField(tag, hasData, dataBytes, "office")));
                case "vacate_office":
                    return ComponentOpKind.VacateOffice(new OfficeName(ReadSingleStringField(tag, hasData, dataBytes, "office")));
                case "acquire_knowledge":
                    return ComponentOpKind.AcquireKnowledge(ReadSingleConfidenceField(tag, hasData, dataBytes, options));
                case "witness":
                    return ComponentOpKind.Witness(ReadSingleConfidenceField(tag, hasData, dataBytes, options));
                case "advance_pressure":
                    return ComponentOpKind.AdvancePressure(ReadSingleUInt32Field(tag, hasData, dataBytes, "by"));
                case "reduce_pressure":
                    return ComponentOpKind.ReducePressure(ReadSingleUInt32Field(tag, hasData, dataBytes, "by"));
                case "create_commitment":
                {
                    MessagePackReader data = MsgPackTagged.EnsureData(tag, hasData, dataBytes);
                    CommitmentKind kind = default; bool hasKind = false;
                    uint horizon = 0; bool hasHorizon = false;
                    TickMinutes? period = null;
                    var map = new MsgPackMapReader(ref data);
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "kind": kind = options.Resolver.GetFormatterWithVerify<CommitmentKind>().Deserialize(ref data, options); hasKind = true; break;
                            case "horizon": horizon = data.ReadUInt32(); hasHorizon = true; break;
                            case "period": period = MsgPackMap.ReadNullableStruct(ref data, options.Resolver.GetFormatterWithVerify<TickMinutes>(), options); break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(hasKind, "kind");
                    MsgPackMap.Require(hasHorizon, "horizon");
                    return ComponentOpKind.CreateCommitment(kind, new TickMinutes(horizon), period);
                }
                default:
                    throw MsgPackTagged.UnknownVariant("ComponentOpKind", tag);
            }
        }

        private static string ReadSingleStringField(string tag, bool hasData, System.Buffers.ReadOnlySequence<byte> dataBytes, string fieldName)
        {
            MessagePackReader data = MsgPackTagged.EnsureData(tag, hasData, dataBytes);
            string val = null;
            var map = new MsgPackMapReader(ref data);
            while (map.TryReadKey(ref data, out string key))
            {
                if (key == fieldName) val = MsgPackMap.ReadStringRequired(ref data, fieldName);
                else data.Skip();
            }
            MsgPackMap.Require(val != null, fieldName);
            return val;
        }

        private static Confidence ReadSingleConfidenceField(string tag, bool hasData, System.Buffers.ReadOnlySequence<byte> dataBytes, MessagePackSerializerOptions options)
        {
            MessagePackReader data = MsgPackTagged.EnsureData(tag, hasData, dataBytes);
            Confidence val = default; bool hasVal = false;
            var map = new MsgPackMapReader(ref data);
            while (map.TryReadKey(ref data, out string key))
            {
                if (key == "confidence") { val = options.Resolver.GetFormatterWithVerify<Confidence>().Deserialize(ref data, options); hasVal = true; }
                else data.Skip();
            }
            MsgPackMap.Require(hasVal, "confidence");
            return val;
        }

        private static uint ReadSingleUInt32Field(string tag, bool hasData, System.Buffers.ReadOnlySequence<byte> dataBytes, string fieldName)
        {
            MessagePackReader data = MsgPackTagged.EnsureData(tag, hasData, dataBytes);
            uint val = 0; bool hasVal = false;
            var map = new MsgPackMapReader(ref data);
            while (map.TryReadKey(ref data, out string key))
            {
                if (key == fieldName) { val = data.ReadUInt32(); hasVal = true; }
                else data.Skip();
            }
            MsgPackMap.Require(hasVal, fieldName);
            return val;
        }
    }

    internal sealed class BoundsFormatter : IMessagePackFormatter<Bounds>
    {
        public void Serialize(ref MessagePackWriter writer, Bounds value, MessagePackSerializerOptions options)
        {
            switch (value)
            {
                case null:
                case Bounds.NoneBounds _:
                    MsgPackTagged.WriteUnit(ref writer, "none");
                    break;
                case Bounds.QuantityBounds qty:
                    MsgPackTagged.WriteHeader(ref writer, "quantity");
                    writer.WriteMapHeader(1);
                    writer.Write("max");
                    writer.Write(qty.Max);
                    break;
                case Bounds.CostBounds cost:
                    MsgPackTagged.WriteHeader(ref writer, "cost");
                    writer.WriteMapHeader(1);
                    writer.Write("max");
                    writer.Write(cost.Max);
                    break;
                default:
                    throw new MessagePackSerializationException($"Unsupported Bounds '{value.GetType().Name}'.");
            }
        }

        public Bounds Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            MsgPackTagged.ReadEnvelope(ref reader, out string tag, out var dataBytes, out bool hasData);
            switch (tag)
            {
                case "none":
                    MsgPackTagged.EnsureUnit(tag, hasData, dataBytes);
                    return Bounds.None;
                case "quantity":
                {
                    MessagePackReader data = MsgPackTagged.EnsureData(tag, hasData, dataBytes);
                    ulong max = 0; bool hasMax = false;
                    var map = new MsgPackMapReader(ref data);
                    while (map.TryReadKey(ref data, out string key))
                    {
                        if (key == "max") { max = data.ReadUInt64(); hasMax = true; }
                        else data.Skip();
                    }
                    MsgPackMap.Require(hasMax, "max");
                    return Bounds.Quantity(max);
                }
                case "cost":
                {
                    MessagePackReader data = MsgPackTagged.EnsureData(tag, hasData, dataBytes);
                    uint max = 0; bool hasMax = false;
                    var map = new MsgPackMapReader(ref data);
                    while (map.TryReadKey(ref data, out string key))
                    {
                        if (key == "max") { max = data.ReadUInt32(); hasMax = true; }
                        else data.Skip();
                    }
                    MsgPackMap.Require(hasMax, "max");
                    return Bounds.Cost(max);
                }
                default:
                    throw MsgPackTagged.UnknownVariant("Bounds", tag);
            }
        }
    }

    internal sealed class EffectSlotFormatter : IMessagePackFormatter<EffectSlot>
    {
        public void Serialize(ref MessagePackWriter writer, EffectSlot value, MessagePackSerializerOptions options)
        {
            if (value == null) { writer.WriteNil(); return; }
            writer.WriteMapHeader(3);
            writer.Write("op_kind");
            options.Resolver.GetFormatterWithVerify<ComponentOpKind>().Serialize(ref writer, value.OpKind, options);
            writer.Write("roles");
            MsgPackMap.WriteArray(ref writer, value.Roles, options.Resolver.GetFormatterWithVerify<Role>(), options);
            writer.Write("bounds");
            options.Resolver.GetFormatterWithVerify<Bounds>().Serialize(ref writer, value.Bounds, options);
        }

        public EffectSlot Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            ComponentOpKind opKind = null;
            Role[] roles = Array.Empty<Role>();
            Bounds bounds = null;

            var map = new MsgPackMapReader(ref reader);
            while (map.TryReadKey(ref reader, out string key))
            {
                switch (key)
                {
                    case "op_kind": opKind = options.Resolver.GetFormatterWithVerify<ComponentOpKind>().Deserialize(ref reader, options); break;
                    case "roles": roles = MsgPackMap.ReadArray(ref reader, options.Resolver.GetFormatterWithVerify<Role>(), options); break;
                    case "bounds": bounds = options.Resolver.GetFormatterWithVerify<Bounds>().Deserialize(ref reader, options); break;
                    default: reader.Skip(); break;
                }
            }

            MsgPackMap.Require(opKind != null, "op_kind");
            MsgPackMap.Require(bounds != null, "bounds");
            return new EffectSlot(opKind, roles, bounds);
        }
    }

    internal sealed class OutcomeBandFormatter : IMessagePackFormatter<OutcomeBand>
    {
        public void Serialize(ref MessagePackWriter writer, OutcomeBand value, MessagePackSerializerOptions options)
        {
            if (value == null) { writer.WriteNil(); return; }
            writer.WriteMapHeader(2);
            writer.Write("weight");
            writer.Write(value.Weight);
            writer.Write("effects");
            MsgPackMap.WriteUInt32Array(ref writer, value.Effects);
        }

        public OutcomeBand Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            uint weight = 0; bool hasWeight = false;
            uint[] effects = Array.Empty<uint>();
            var map = new MsgPackMapReader(ref reader);
            while (map.TryReadKey(ref reader, out string key))
            {
                switch (key)
                {
                    case "weight": weight = reader.ReadUInt32(); hasWeight = true; break;
                    case "effects": effects = MsgPackMap.ReadUInt32Array(ref reader); break;
                    default: reader.Skip(); break;
                }
            }

            MsgPackMap.Require(hasWeight, "weight");
            return new OutcomeBand(weight, effects);
        }
    }

    internal sealed class GenesisReachFormatter : IMessagePackFormatter<GenesisReach>
    {
        public void Serialize(ref MessagePackWriter writer, GenesisReach value, MessagePackSerializerOptions options)
        {
            switch (value)
            {
                case GenesisReach.SubjectsReach subjects:
                    MsgPackTagged.WriteHeader(ref writer, "subjects");
                    writer.WriteMapHeader(1);
                    writer.Write("members");
                    MsgPackMap.WriteArray(ref writer, subjects.Members, options.Resolver.GetFormatterWithVerify<Ref<SubjectId>>(), options);
                    break;
                case GenesisReach.PlaceReach place:
                    MsgPackTagged.WriteHeader(ref writer, "place");
                    writer.WriteMapHeader(1);
                    writer.Write("place");
                    options.Resolver.GetFormatterWithVerify<Ref<EntityId>>().Serialize(ref writer, place.PlaceRef, options);
                    break;
                default:
                    throw new MessagePackSerializationException($"Unsupported GenesisReach '{value?.GetType().Name}'.");
            }
        }

        public GenesisReach Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            MsgPackTagged.ReadEnvelope(ref reader, out string tag, out var dataBytes, out bool hasData);
            MessagePackReader data = MsgPackTagged.EnsureData(tag, hasData, dataBytes);
            var map = new MsgPackMapReader(ref data);

            switch (tag)
            {
                case "subjects":
                {
                    Ref<SubjectId>[] members = null;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        if (key == "members") members = MsgPackMap.ReadArray(ref data, options.Resolver.GetFormatterWithVerify<Ref<SubjectId>>(), options);
                        else data.Skip();
                    }
                    MsgPackMap.Require(members != null, "members");
                    return GenesisReach.Subjects(members);
                }
                case "place":
                {
                    Ref<EntityId> place = null;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        if (key == "place") place = options.Resolver.GetFormatterWithVerify<Ref<EntityId>>().Deserialize(ref data, options);
                        else data.Skip();
                    }
                    MsgPackMap.Require(place != null, "place");
                    return GenesisReach.Place(place);
                }
                default:
                    throw MsgPackTagged.UnknownVariant("GenesisReach", tag);
            }
        }
    }

    internal sealed class GenesisAuthorityTargetFormatter : IMessagePackFormatter<GenesisAuthorityTarget>
    {
        public void Serialize(ref MessagePackWriter writer, GenesisAuthorityTarget value, MessagePackSerializerOptions options)
        {
            switch (value)
            {
                case GenesisAuthorityTarget.SubjectTarget sub:
                    MsgPackTagged.WriteHeader(ref writer, "subject");
                    writer.WriteMapHeader(1);
                    writer.Write("subject");
                    options.Resolver.GetFormatterWithVerify<Ref<SubjectId>>().Serialize(ref writer, sub.SubjectRef, options);
                    break;
                case GenesisAuthorityTarget.PlaceSubtreeTarget place:
                    MsgPackTagged.WriteHeader(ref writer, "place_subtree");
                    writer.WriteMapHeader(1);
                    writer.Write("place");
                    options.Resolver.GetFormatterWithVerify<Ref<EntityId>>().Serialize(ref writer, place.PlaceRef, options);
                    break;
                default:
                    throw new MessagePackSerializationException($"Unsupported GenesisAuthorityTarget '{value?.GetType().Name}'.");
            }
        }

        public GenesisAuthorityTarget Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            MsgPackTagged.ReadEnvelope(ref reader, out string tag, out var dataBytes, out bool hasData);
            MessagePackReader data = MsgPackTagged.EnsureData(tag, hasData, dataBytes);
            var map = new MsgPackMapReader(ref data);

            switch (tag)
            {
                case "subject":
                {
                    Ref<SubjectId> subject = null;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        if (key == "subject") subject = options.Resolver.GetFormatterWithVerify<Ref<SubjectId>>().Deserialize(ref data, options);
                        else data.Skip();
                    }
                    MsgPackMap.Require(subject != null, "subject");
                    return GenesisAuthorityTarget.Subject(subject);
                }
                case "place_subtree":
                {
                    Ref<EntityId> place = null;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        if (key == "place") place = options.Resolver.GetFormatterWithVerify<Ref<EntityId>>().Deserialize(ref data, options);
                        else data.Skip();
                    }
                    MsgPackMap.Require(place != null, "place");
                    return GenesisAuthorityTarget.PlaceSubtree(place);
                }
                default:
                    throw MsgPackTagged.UnknownVariant("GenesisAuthorityTarget", tag);
            }
        }
    }

    internal sealed class GenesisDependencyTargetFormatter : IMessagePackFormatter<GenesisDependencyTarget>
    {
        public void Serialize(ref MessagePackWriter writer, GenesisDependencyTarget value, MessagePackSerializerOptions options)
        {
            switch (value)
            {
                case GenesisDependencyTarget.ResourceTarget res:
                    MsgPackTagged.WriteHeader(ref writer, "resource");
                    writer.WriteMapHeader(1);
                    writer.Write("resource");
                    options.Resolver.GetFormatterWithVerify<Ref<EntityId>>().Serialize(ref writer, res.ResourceRef, options);
                    break;
                case GenesisDependencyTarget.RouteTarget route:
                    MsgPackTagged.WriteHeader(ref writer, "route");
                    writer.WriteMapHeader(1);
                    writer.Write("route");
                    options.Resolver.GetFormatterWithVerify<Ref<EdgeId>>().Serialize(ref writer, route.RouteRef, options);
                    break;
                case GenesisDependencyTarget.SubjectTarget sub:
                    MsgPackTagged.WriteHeader(ref writer, "subject");
                    writer.WriteMapHeader(1);
                    writer.Write("subject");
                    options.Resolver.GetFormatterWithVerify<Ref<SubjectId>>().Serialize(ref writer, sub.SubjectRef, options);
                    break;
                default:
                    throw new MessagePackSerializationException($"Unsupported GenesisDependencyTarget '{value?.GetType().Name}'.");
            }
        }

        public GenesisDependencyTarget Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            MsgPackTagged.ReadEnvelope(ref reader, out string tag, out var dataBytes, out bool hasData);
            MessagePackReader data = MsgPackTagged.EnsureData(tag, hasData, dataBytes);
            var map = new MsgPackMapReader(ref data);

            switch (tag)
            {
                case "resource":
                {
                    Ref<EntityId> res = null;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        if (key == "resource") res = options.Resolver.GetFormatterWithVerify<Ref<EntityId>>().Deserialize(ref data, options);
                        else data.Skip();
                    }
                    MsgPackMap.Require(res != null, "resource");
                    return GenesisDependencyTarget.Resource(res);
                }
                case "route":
                {
                    Ref<EdgeId> route = null;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        if (key == "route") route = options.Resolver.GetFormatterWithVerify<Ref<EdgeId>>().Deserialize(ref data, options);
                        else data.Skip();
                    }
                    MsgPackMap.Require(route != null, "route");
                    return GenesisDependencyTarget.Route(route);
                }
                case "subject":
                {
                    Ref<SubjectId> sub = null;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        if (key == "subject") sub = options.Resolver.GetFormatterWithVerify<Ref<SubjectId>>().Deserialize(ref data, options);
                        else data.Skip();
                    }
                    MsgPackMap.Require(sub != null, "subject");
                    return GenesisDependencyTarget.Subject(sub);
                }
                default:
                    throw MsgPackTagged.UnknownVariant("GenesisDependencyTarget", tag);
            }
        }
    }

    internal sealed class GenesisAudienceFormatter : IMessagePackFormatter<GenesisAudience>
    {
        public void Serialize(ref MessagePackWriter writer, GenesisAudience value, MessagePackSerializerOptions options)
        {
            switch (value)
            {
                case GenesisAudience.ColocatedAudience _:
                    MsgPackTagged.WriteUnit(ref writer, "colocated");
                    break;
                case GenesisAudience.ChannelAudience ch:
                    MsgPackTagged.WriteHeader(ref writer, "channel");
                    writer.WriteMapHeader(1);
                    writer.Write("channel");
                    options.Resolver.GetFormatterWithVerify<Ref<EntityId>>().Serialize(ref writer, ch.ChannelRef, options);
                    break;
                default:
                    throw new MessagePackSerializationException($"Unsupported GenesisAudience '{value?.GetType().Name}'.");
            }
        }

        public GenesisAudience Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            MsgPackTagged.ReadEnvelope(ref reader, out string tag, out var dataBytes, out bool hasData);
            switch (tag)
            {
                case "colocated":
                    MsgPackTagged.EnsureUnit(tag, hasData, dataBytes);
                    return GenesisAudience.Colocated;
                case "channel":
                {
                    MessagePackReader data = MsgPackTagged.EnsureData(tag, hasData, dataBytes);
                    Ref<EntityId> channel = null;
                    var map = new MsgPackMapReader(ref data);
                    while (map.TryReadKey(ref data, out string key))
                    {
                        if (key == "channel") channel = options.Resolver.GetFormatterWithVerify<Ref<EntityId>>().Deserialize(ref data, options);
                        else data.Skip();
                    }
                    MsgPackMap.Require(channel != null, "channel");
                    return GenesisAudience.Channel(channel);
                }
                default:
                    throw MsgPackTagged.UnknownVariant("GenesisAudience", tag);
            }
        }
    }

    internal sealed class GenesisPreconditionRefFormatter : IMessagePackFormatter<GenesisPreconditionRef>
    {
        public void Serialize(ref MessagePackWriter writer, GenesisPreconditionRef value, MessagePackSerializerOptions options)
        {
            switch (value)
            {
                case GenesisPreconditionRef.PresentRef p:
                    MsgPackTagged.WriteHeader(ref writer, "present");
                    writer.WriteMapHeader(1);
                    writer.Write("at");
                    options.Resolver.GetFormatterWithVerify<Ref<EntityId>>().Serialize(ref writer, p.At, options);
                    break;
                case GenesisPreconditionRef.ReachableRef r:
                    MsgPackTagged.WriteHeader(ref writer, "reachable");
                    writer.WriteMapHeader(2);
                    writer.Write("to");
                    options.Resolver.GetFormatterWithVerify<Ref<EntityId>>().Serialize(ref writer, r.To, options);
                    writer.Write("within");
                    writer.Write(r.Within);
                    break;
                case GenesisPreconditionRef.HoldsRef h:
                    MsgPackTagged.WriteHeader(ref writer, "holds");
                    writer.WriteMapHeader(2);
                    writer.Write("resource");
                    options.Resolver.GetFormatterWithVerify<Ref<EntityId>>().Serialize(ref writer, h.Resource, options);
                    writer.Write("at_least");
                    writer.Write(h.AtLeast);
                    break;
                case GenesisPreconditionRef.AuthorizedRef a:
                    MsgPackTagged.WriteHeader(ref writer, "authorized");
                    writer.WriteMapHeader(2);
                    writer.Write("over");
                    options.Resolver.GetFormatterWithVerify<GenesisAuthorityTarget>().Serialize(ref writer, a.Over, options);
                    writer.Write("kind");
                    writer.Write(a.Kind.Value);
                    break;
                case GenesisPreconditionRef.HasStandingRef s:
                    MsgPackTagged.WriteHeader(ref writer, "has_standing");
                    writer.WriteMapHeader(1);
                    writer.Write("grievance");
                    writer.Write(s.Grievance.Value);
                    break;
                case GenesisPreconditionRef.KnowsRef k:
                    MsgPackTagged.WriteHeader(ref writer, "knows");
                    writer.WriteMapHeader(2);
                    writer.Write("fact");
                    options.Resolver.GetFormatterWithVerify<Ref<EntityId>>().Serialize(ref writer, k.Fact, options);
                    writer.Write("at_least");
                    options.Resolver.GetFormatterWithVerify<Confidence>().Serialize(ref writer, k.AtLeast, options);
                    break;
                case GenesisPreconditionRef.CanBroadcastRef cb:
                    MsgPackTagged.WriteHeader(ref writer, "can_broadcast");
                    writer.WriteMapHeader(1);
                    writer.Write("via");
                    options.Resolver.GetFormatterWithVerify<GenesisAudience>().Serialize(ref writer, cb.Via, options);
                    break;
                case GenesisPreconditionRef.CanReachRef cr:
                    MsgPackTagged.WriteHeader(ref writer, "can_reach");
                    writer.WriteMapHeader(2);
                    writer.Write("subject");
                    options.Resolver.GetFormatterWithVerify<Ref<SubjectId>>().Serialize(ref writer, cr.Subject, options);
                    writer.Write("via");
                    options.Resolver.GetFormatterWithVerify<GenesisAudience>().Serialize(ref writer, cr.Via, options);
                    break;
                case GenesisPreconditionRef.CommittedRef cm:
                    MsgPackTagged.WriteHeader(ref writer, "committed");
                    writer.WriteMapHeader(2);
                    writer.Write("to");
                    options.Resolver.GetFormatterWithVerify<Ref<SubjectId>>().Serialize(ref writer, cm.To, options);
                    writer.Write("kind");
                    options.Resolver.GetFormatterWithVerify<CommitmentKind>().Serialize(ref writer, cm.Kind, options);
                    break;
                default:
                    throw new MessagePackSerializationException($"Unsupported GenesisPreconditionRef '{value?.GetType().Name}'.");
            }
        }

        public GenesisPreconditionRef Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            MsgPackTagged.ReadEnvelope(ref reader, out string tag, out var dataBytes, out bool hasData);
            MessagePackReader data = MsgPackTagged.EnsureData(tag, hasData, dataBytes);
            var map = new MsgPackMapReader(ref data);

            switch (tag)
            {
                case "present":
                {
                    Ref<EntityId> at = null;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        if (key == "at") at = options.Resolver.GetFormatterWithVerify<Ref<EntityId>>().Deserialize(ref data, options);
                        else data.Skip();
                    }
                    MsgPackMap.Require(at != null, "at");
                    return GenesisPreconditionRef.Present(at);
                }
                case "reachable":
                {
                    Ref<EntityId> to = null; uint within = 0; bool hasWithin = false;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "to": to = options.Resolver.GetFormatterWithVerify<Ref<EntityId>>().Deserialize(ref data, options); break;
                            case "within": within = data.ReadUInt32(); hasWithin = true; break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(to != null, "to");
                    MsgPackMap.Require(hasWithin, "within");
                    return GenesisPreconditionRef.Reachable(to, within);
                }
                case "holds":
                {
                    Ref<EntityId> resource = null; ulong atLeast = 0; bool hasAtLeast = false;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "resource": resource = options.Resolver.GetFormatterWithVerify<Ref<EntityId>>().Deserialize(ref data, options); break;
                            case "at_least": atLeast = data.ReadUInt64(); hasAtLeast = true; break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(resource != null, "resource");
                    MsgPackMap.Require(hasAtLeast, "at_least");
                    return GenesisPreconditionRef.Holds(resource, atLeast);
                }
                case "authorized":
                {
                    GenesisAuthorityTarget over = null; string kind = null;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "over": over = options.Resolver.GetFormatterWithVerify<GenesisAuthorityTarget>().Deserialize(ref data, options); break;
                            case "kind": kind = MsgPackMap.ReadStringRequired(ref data, "kind"); break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(over != null, "over");
                    MsgPackMap.Require(kind != null, "kind");
                    return GenesisPreconditionRef.Authorized(over, new AuthorityKindName(kind));
                }
                case "has_standing":
                {
                    string grievance = null;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        if (key == "grievance") grievance = MsgPackMap.ReadStringRequired(ref data, "grievance");
                        else data.Skip();
                    }
                    MsgPackMap.Require(grievance != null, "grievance");
                    return GenesisPreconditionRef.HasStanding(new GrievanceKindName(grievance));
                }
                case "knows":
                {
                    Ref<EntityId> fact = null; Confidence atLeast = default; bool hasAtLeast = false;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "fact": fact = options.Resolver.GetFormatterWithVerify<Ref<EntityId>>().Deserialize(ref data, options); break;
                            case "at_least": atLeast = options.Resolver.GetFormatterWithVerify<Confidence>().Deserialize(ref data, options); hasAtLeast = true; break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(fact != null, "fact");
                    MsgPackMap.Require(hasAtLeast, "at_least");
                    return GenesisPreconditionRef.Knows(fact, atLeast);
                }
                case "can_broadcast":
                {
                    GenesisAudience via = null;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        if (key == "via") via = options.Resolver.GetFormatterWithVerify<GenesisAudience>().Deserialize(ref data, options);
                        else data.Skip();
                    }
                    MsgPackMap.Require(via != null, "via");
                    return GenesisPreconditionRef.CanBroadcast(via);
                }
                case "can_reach":
                {
                    Ref<SubjectId> subject = null; GenesisAudience via = null;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "subject": subject = options.Resolver.GetFormatterWithVerify<Ref<SubjectId>>().Deserialize(ref data, options); break;
                            case "via": via = options.Resolver.GetFormatterWithVerify<GenesisAudience>().Deserialize(ref data, options); break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(subject != null, "subject");
                    MsgPackMap.Require(via != null, "via");
                    return GenesisPreconditionRef.CanReach(subject, via);
                }
                case "committed":
                {
                    Ref<SubjectId> to = null; CommitmentKind kind = default; bool hasKind = false;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "to": to = options.Resolver.GetFormatterWithVerify<Ref<SubjectId>>().Deserialize(ref data, options); break;
                            case "kind": kind = options.Resolver.GetFormatterWithVerify<CommitmentKind>().Deserialize(ref data, options); hasKind = true; break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(to != null, "to");
                    MsgPackMap.Require(hasKind, "kind");
                    return GenesisPreconditionRef.Committed(to, kind);
                }
                default:
                    throw MsgPackTagged.UnknownVariant("GenesisPreconditionRef", tag);
            }
        }
    }

    internal sealed class GenesisFactStandingFormatter : IMessagePackFormatter<GenesisFactStanding>
    {
        public void Serialize(ref MessagePackWriter writer, GenesisFactStanding value, MessagePackSerializerOptions options)
        {
            switch (value)
            {
                case GenesisFactStanding.CanonicalStanding canonical:
                    MsgPackTagged.WriteHeader(ref writer, "canonical");
                    writer.WriteMapHeader(1);
                    writer.Write("evidence");
                    writer.Write(canonical.Evidence);
                    break;
                case GenesisFactStanding.ClaimedStanding claimed:
                    MsgPackTagged.WriteHeader(ref writer, "claimed");
                    writer.WriteMapHeader(1);
                    writer.Write("by");
                    options.Resolver.GetFormatterWithVerify<Ref<SubjectId>>().Serialize(ref writer, claimed.By, options);
                    break;
                case GenesisFactStanding.RuledStanding _:
                    MsgPackTagged.WriteUnit(ref writer, "ruled");
                    break;
                default:
                    throw new MessagePackSerializationException($"Unsupported GenesisFactStanding '{value?.GetType().Name}'.");
            }
        }

        public GenesisFactStanding Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            MsgPackTagged.ReadEnvelope(ref reader, out string tag, out var dataBytes, out bool hasData);
            switch (tag)
            {
                case "ruled":
                    MsgPackTagged.EnsureUnit(tag, hasData, dataBytes);
                    return GenesisFactStanding.Ruled;
                case "canonical":
                {
                    MessagePackReader data = MsgPackTagged.EnsureData(tag, hasData, dataBytes);
                    string evidence = null;
                    var map = new MsgPackMapReader(ref data);
                    while (map.TryReadKey(ref data, out string key))
                    {
                        if (key == "evidence") evidence = MsgPackMap.ReadStringRequired(ref data, "evidence");
                        else data.Skip();
                    }
                    MsgPackMap.Require(evidence != null, "evidence");
                    return GenesisFactStanding.Canonical(evidence);
                }
                case "claimed":
                {
                    MessagePackReader data = MsgPackTagged.EnsureData(tag, hasData, dataBytes);
                    Ref<SubjectId> by = null;
                    var map = new MsgPackMapReader(ref data);
                    while (map.TryReadKey(ref data, out string key))
                    {
                        if (key == "by") by = options.Resolver.GetFormatterWithVerify<Ref<SubjectId>>().Deserialize(ref data, options);
                        else data.Skip();
                    }
                    MsgPackMap.Require(by != null, "by");
                    return GenesisFactStanding.Claimed(by);
                }
                default:
                    throw MsgPackTagged.UnknownVariant("GenesisFactStanding", tag);
            }
        }
    }

    internal sealed class GenesisDeclarationFormatter : IMessagePackFormatter<GenesisDeclaration>
    {
        public void Serialize(ref MessagePackWriter writer, GenesisDeclaration value, MessagePackSerializerOptions options)
        {
            switch (value)
            {
                case GenesisDeclaration.PlaceDeclaration p:
                    MsgPackTagged.WriteHeader(ref writer, "place");
                    writer.WriteMapHeader(4);
                    writer.Write("handle"); writer.Write(p.Handle.Value);
                    writer.Write("label"); writer.Write(p.Label);
                    writer.Write("container");
                    MsgPackMap.WriteNullableClass(ref writer, p.Container, options.Resolver.GetFormatterWithVerify<Ref<EntityId>>(), options);
                    writer.Write("key");
                    options.Resolver.GetFormatterWithVerify<PlaceKey>().Serialize(ref writer, p.Key, options);
                    break;
                case GenesisDeclaration.ResourceDeclaration r:
                    MsgPackTagged.WriteHeader(ref writer, "resource");
                    writer.WriteMapHeader(2);
                    writer.Write("handle"); writer.Write(r.Handle.Value);
                    writer.Write("label"); writer.Write(r.Label);
                    break;
                case GenesisDeclaration.RouteDeclaration rt:
                    MsgPackTagged.WriteHeader(ref writer, "route");
                    writer.WriteMapHeader(6);
                    writer.Write("handle"); writer.Write(rt.Handle.Value);
                    writer.Write("label"); writer.Write(rt.Label);
                    writer.Write("from"); options.Resolver.GetFormatterWithVerify<Ref<EntityId>>().Serialize(ref writer, rt.From, options);
                    writer.Write("to"); options.Resolver.GetFormatterWithVerify<Ref<EntityId>>().Serialize(ref writer, rt.To, options);
                    writer.Write("access"); options.Resolver.GetFormatterWithVerify<AccessKind>().Serialize(ref writer, rt.Access, options);
                    writer.Write("cost"); writer.Write(rt.Cost);
                    break;
                case GenesisDeclaration.ChannelDeclaration ch:
                    MsgPackTagged.WriteHeader(ref writer, "channel");
                    writer.WriteMapHeader(4);
                    writer.Write("handle"); writer.Write(ch.Handle.Value);
                    writer.Write("label"); writer.Write(ch.Label);
                    writer.Write("reach"); options.Resolver.GetFormatterWithVerify<GenesisReach>().Serialize(ref writer, ch.Reach, options);
                    writer.Write("controller");
                    MsgPackMap.WriteNullableClass(ref writer, ch.Controller, options.Resolver.GetFormatterWithVerify<Ref<SubjectId>>(), options);
                    break;
                case GenesisDeclaration.AffordanceDeclaration af:
                    MsgPackTagged.WriteHeader(ref writer, "affordance");
                    writer.WriteMapHeader(8);
                    writer.Write("handle"); writer.Write(af.Handle.Value);
                    writer.Write("kind"); writer.Write(af.Kind.Value);
                    writer.Write("roles"); MsgPackMap.WriteArray(ref writer, af.Roles, options.Resolver.GetFormatterWithVerify<RoleSpec>(), options);
                    writer.Write("preconditions"); MsgPackMap.WriteArray(ref writer, af.Preconditions, options.Resolver.GetFormatterWithVerify<Precondition>(), options);
                    writer.Write("effect_slots"); MsgPackMap.WriteArray(ref writer, af.EffectSlots, options.Resolver.GetFormatterWithVerify<EffectSlot>(), options);
                    writer.Write("outcome_bands"); MsgPackMap.WriteArray(ref writer, af.OutcomeBands, options.Resolver.GetFormatterWithVerify<OutcomeBand>(), options);
                    writer.Write("carries_speech"); writer.Write(af.CarriesSpeech);
                    writer.Write("carries_order"); writer.Write(af.CarriesOrder);
                    break;
                case GenesisDeclaration.SubjectDeclaration sb:
                    MsgPackTagged.WriteHeader(ref writer, "subject");
                    writer.WriteMapHeader(6);
                    writer.Write("handle"); writer.Write(sb.Handle.Value);
                    writer.Write("label"); writer.Write(sb.Label);
                    writer.Write("kind"); options.Resolver.GetFormatterWithVerify<SubjectKind>().Serialize(ref writer, sb.Kind, options);
                    writer.Write("affordances"); MsgPackMap.WriteArray(ref writer, sb.Affordances, options.Resolver.GetFormatterWithVerify<Ref<AffordanceId>>(), options);
                    writer.Write("position");
                    MsgPackMap.WriteNullableClass(ref writer, sb.Position, options.Resolver.GetFormatterWithVerify<Ref<EntityId>>(), options);
                    writer.Write("import_key");
                    MsgPackMap.WriteNullableStruct(ref writer, sb.ImportKey, options.Resolver.GetFormatterWithVerify<ImportKey>(), options);
                    break;
                case GenesisDeclaration.FactDeclaration f:
                    MsgPackTagged.WriteHeader(ref writer, "fact");
                    writer.WriteMapHeader(5);
                    writer.Write("handle"); writer.Write(f.Handle.Value);
                    writer.Write("label"); writer.Write(f.Label);
                    writer.Write("statement"); writer.Write(f.Statement.Value);
                    writer.Write("standing"); options.Resolver.GetFormatterWithVerify<GenesisFactStanding>().Serialize(ref writer, f.Standing, options);
                    writer.Write("key"); options.Resolver.GetFormatterWithVerify<FactKey>().Serialize(ref writer, f.Key, options);
                    break;
                default:
                    throw new MessagePackSerializationException($"Unsupported GenesisDeclaration '{value?.GetType().Name}'.");
            }
        }

        public GenesisDeclaration Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            MsgPackTagged.ReadEnvelope(ref reader, out string tag, out var dataBytes, out bool hasData);
            MessagePackReader data = MsgPackTagged.EnsureData(tag, hasData, dataBytes);
            var map = new MsgPackMapReader(ref data);

            switch (tag)
            {
                case "place":
                {
                    string handle = null; string label = null; Ref<EntityId> container = null; PlaceKey keyObj = PlaceKey.None;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "handle": handle = MsgPackMap.ReadStringRequired(ref data, "handle"); break;
                            case "label": label = MsgPackMap.ReadStringRequired(ref data, "label"); break;
                            case "container": container = MsgPackMap.ReadNullableClass(ref data, options.Resolver.GetFormatterWithVerify<Ref<EntityId>>(), options); break;
                            case "key": keyObj = options.Resolver.GetFormatterWithVerify<PlaceKey>().Deserialize(ref data, options); break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(handle != null, "handle");
                    MsgPackMap.Require(label != null, "label");
                    return GenesisDeclaration.Place(new DraftHandle(handle), label, container, keyObj);
                }
                case "resource":
                {
                    string handle = null; string label = null;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "handle": handle = MsgPackMap.ReadStringRequired(ref data, "handle"); break;
                            case "label": label = MsgPackMap.ReadStringRequired(ref data, "label"); break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(handle != null, "handle");
                    MsgPackMap.Require(label != null, "label");
                    return GenesisDeclaration.Resource(new DraftHandle(handle), label);
                }
                case "route":
                {
                    string handle = null; string label = null; Ref<EntityId> from = null; Ref<EntityId> to = null; AccessKind access = null; uint cost = 0; bool hasCost = false;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "handle": handle = MsgPackMap.ReadStringRequired(ref data, "handle"); break;
                            case "label": label = MsgPackMap.ReadStringRequired(ref data, "label"); break;
                            case "from": from = options.Resolver.GetFormatterWithVerify<Ref<EntityId>>().Deserialize(ref data, options); break;
                            case "to": to = options.Resolver.GetFormatterWithVerify<Ref<EntityId>>().Deserialize(ref data, options); break;
                            case "access": access = options.Resolver.GetFormatterWithVerify<AccessKind>().Deserialize(ref data, options); break;
                            case "cost": cost = data.ReadUInt32(); hasCost = true; break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(handle != null, "handle");
                    MsgPackMap.Require(label != null, "label");
                    MsgPackMap.Require(from != null, "from");
                    MsgPackMap.Require(to != null, "to");
                    MsgPackMap.Require(access != null, "access");
                    MsgPackMap.Require(hasCost, "cost");
                    return GenesisDeclaration.Route(new DraftHandle(handle), label, from, to, access, cost);
                }
                case "channel":
                {
                    string handle = null; string label = null; GenesisReach reach = null; Ref<SubjectId> controller = null;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "handle": handle = MsgPackMap.ReadStringRequired(ref data, "handle"); break;
                            case "label": label = MsgPackMap.ReadStringRequired(ref data, "label"); break;
                            case "reach": reach = options.Resolver.GetFormatterWithVerify<GenesisReach>().Deserialize(ref data, options); break;
                            case "controller": controller = MsgPackMap.ReadNullableClass(ref data, options.Resolver.GetFormatterWithVerify<Ref<SubjectId>>(), options); break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(handle != null, "handle");
                    MsgPackMap.Require(label != null, "label");
                    MsgPackMap.Require(reach != null, "reach");
                    return GenesisDeclaration.Channel(new DraftHandle(handle), label, reach, controller);
                }
                case "affordance":
                {
                    string handle = null; string kind = null;
                    RoleSpec[] roles = Array.Empty<RoleSpec>();
                    Precondition[] preconditions = Array.Empty<Precondition>();
                    EffectSlot[] slots = Array.Empty<EffectSlot>();
                    OutcomeBand[] bands = null;
                    bool carriesSpeech = false; bool carriesOrder = false;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "handle": handle = MsgPackMap.ReadStringRequired(ref data, "handle"); break;
                            case "kind": kind = MsgPackMap.ReadStringRequired(ref data, "kind"); break;
                            case "roles": roles = MsgPackMap.ReadArray(ref data, options.Resolver.GetFormatterWithVerify<RoleSpec>(), options); break;
                            case "preconditions": preconditions = MsgPackMap.ReadArray(ref data, options.Resolver.GetFormatterWithVerify<Precondition>(), options); break;
                            case "effect_slots": slots = MsgPackMap.ReadArray(ref data, options.Resolver.GetFormatterWithVerify<EffectSlot>(), options); break;
                            case "outcome_bands": bands = MsgPackMap.ReadArray(ref data, options.Resolver.GetFormatterWithVerify<OutcomeBand>(), options); break;
                            case "carries_speech": carriesSpeech = data.ReadBoolean(); break;
                            case "carries_order": carriesOrder = data.ReadBoolean(); break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(handle != null, "handle");
                    MsgPackMap.Require(kind != null, "kind");
                    MsgPackMap.Require(bands != null, "outcome_bands");
                    return GenesisDeclaration.Affordance(new DraftHandle(handle), new AffordanceKindName(kind), roles, preconditions, slots, bands, carriesSpeech, carriesOrder);
                }
                case "subject":
                {
                    string handle = null; string label = null; SubjectKind kind = default; bool hasKind = false;
                    Ref<AffordanceId>[] affordances = Array.Empty<Ref<AffordanceId>>();
                    Ref<EntityId> position = null; ImportKey? importKey = null;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "handle": handle = MsgPackMap.ReadStringRequired(ref data, "handle"); break;
                            case "label": label = MsgPackMap.ReadStringRequired(ref data, "label"); break;
                            case "kind": kind = options.Resolver.GetFormatterWithVerify<SubjectKind>().Deserialize(ref data, options); hasKind = true; break;
                            case "affordances": affordances = MsgPackMap.ReadArray(ref data, options.Resolver.GetFormatterWithVerify<Ref<AffordanceId>>(), options); break;
                            case "position": position = MsgPackMap.ReadNullableClass(ref data, options.Resolver.GetFormatterWithVerify<Ref<EntityId>>(), options); break;
                            case "import_key": importKey = MsgPackMap.ReadNullableStruct(ref data, options.Resolver.GetFormatterWithVerify<ImportKey>(), options); break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(handle != null, "handle");
                    MsgPackMap.Require(label != null, "label");
                    MsgPackMap.Require(hasKind, "kind");
                    return GenesisDeclaration.Subject(new DraftHandle(handle), label, kind, affordances, position, importKey);
                }
                case "fact":
                {
                    string handle = null; string label = null; string statement = null; GenesisFactStanding standing = null; FactKey keyObj = FactKey.None;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "handle": handle = MsgPackMap.ReadStringRequired(ref data, "handle"); break;
                            case "label": label = MsgPackMap.ReadStringRequired(ref data, "label"); break;
                            case "statement": statement = MsgPackMap.ReadStringRequired(ref data, "statement"); break;
                            case "standing": standing = options.Resolver.GetFormatterWithVerify<GenesisFactStanding>().Deserialize(ref data, options); break;
                            case "key": keyObj = options.Resolver.GetFormatterWithVerify<FactKey>().Deserialize(ref data, options); break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(handle != null, "handle");
                    MsgPackMap.Require(label != null, "label");
                    MsgPackMap.Require(statement != null, "statement");
                    MsgPackMap.Require(standing != null, "standing");
                    return GenesisDeclaration.Fact(new DraftHandle(handle), label, new Statement(statement), standing, keyObj);
                }
                default:
                    throw MsgPackTagged.UnknownVariant("GenesisDeclaration", tag);
            }
        }
    }

    internal sealed class GenesisOpFormatter : IMessagePackFormatter<GenesisOp>
    {
        public void Serialize(ref MessagePackWriter writer, GenesisOp value, MessagePackSerializerOptions options)
        {
            switch (value)
            {
                case GenesisOp.AdmitOp a:
                    MsgPackTagged.WriteHeader(ref writer, "admit");
                    writer.WriteMapHeader(4);
                    writer.Write("holder"); options.Resolver.GetFormatterWithVerify<Ref<SubjectId>>().Serialize(ref writer, a.Holder, options);
                    writer.Write("resource"); options.Resolver.GetFormatterWithVerify<Ref<EntityId>>().Serialize(ref writer, a.Resource, options);
                    writer.Write("qty"); writer.Write(a.Qty);
                    writer.Write("evidence"); writer.Write(a.Evidence);
                    break;
                case GenesisOp.MintOp m:
                    MsgPackTagged.WriteHeader(ref writer, "mint");
                    writer.WriteMapHeader(3);
                    writer.Write("holder"); options.Resolver.GetFormatterWithVerify<Ref<SubjectId>>().Serialize(ref writer, m.Holder, options);
                    writer.Write("resource"); options.Resolver.GetFormatterWithVerify<Ref<EntityId>>().Serialize(ref writer, m.Resource, options);
                    writer.Write("qty"); writer.Write(m.Qty);
                    break;
                case GenesisOp.CloseRouteOp cr:
                    MsgPackTagged.WriteHeader(ref writer, "close_route");
                    writer.WriteMapHeader(1);
                    writer.Write("route"); options.Resolver.GetFormatterWithVerify<Ref<EdgeId>>().Serialize(ref writer, cr.Route, options);
                    break;
                case GenesisOp.BindOp b:
                    MsgPackTagged.WriteHeader(ref writer, "bind");
                    writer.WriteMapHeader(2);
                    writer.Write("subject"); options.Resolver.GetFormatterWithVerify<Ref<SubjectId>>().Serialize(ref writer, b.Subject, options);
                    writer.Write("target"); options.Resolver.GetFormatterWithVerify<GenesisDependencyTarget>().Serialize(ref writer, b.Target, options);
                    break;
                case GenesisOp.GrantAuthorityOp ga:
                    MsgPackTagged.WriteHeader(ref writer, "grant_authority");
                    writer.WriteMapHeader(3);
                    writer.Write("holder"); options.Resolver.GetFormatterWithVerify<Ref<SubjectId>>().Serialize(ref writer, ga.Holder, options);
                    writer.Write("kind"); writer.Write(ga.Kind.Value);
                    writer.Write("over"); options.Resolver.GetFormatterWithVerify<GenesisAuthorityTarget>().Serialize(ref writer, ga.Over, options);
                    break;
                case GenesisOp.OpenOfficeOp oo:
                    MsgPackTagged.WriteHeader(ref writer, "open_office");
                    writer.WriteMapHeader(3);
                    writer.Write("institution"); options.Resolver.GetFormatterWithVerify<Ref<SubjectId>>().Serialize(ref writer, oo.Institution, options);
                    writer.Write("office"); writer.Write(oo.Office.Value);
                    writer.Write("delegated"); MsgPackMap.WriteArray(ref writer, oo.Delegated, options.Resolver.GetFormatterWithVerify<AuthorityKindName>(), options);
                    break;
                case GenesisOp.InstallIncumbentOp ii:
                    MsgPackTagged.WriteHeader(ref writer, "install_incumbent");
                    writer.WriteMapHeader(3);
                    writer.Write("institution"); options.Resolver.GetFormatterWithVerify<Ref<SubjectId>>().Serialize(ref writer, ii.Institution, options);
                    writer.Write("office"); writer.Write(ii.Office.Value);
                    writer.Write("incumbent"); options.Resolver.GetFormatterWithVerify<Ref<SubjectId>>().Serialize(ref writer, ii.Incumbent, options);
                    break;
                case GenesisOp.OpenForumOp of:
                    MsgPackTagged.WriteHeader(ref writer, "open_forum");
                    writer.WriteMapHeader(3);
                    writer.Write("grievance"); writer.Write(of.Grievance.Value);
                    writer.Write("forum"); options.Resolver.GetFormatterWithVerify<Ref<SubjectId>>().Serialize(ref writer, of.Forum, options);
                    writer.Write("standing"); options.Resolver.GetFormatterWithVerify<GenesisAuthorityTarget>().Serialize(ref writer, of.Standing, options);
                    break;
                case GenesisOp.AcquireKnowledgeOp ak:
                    MsgPackTagged.WriteHeader(ref writer, "acquire_knowledge");
                    writer.WriteMapHeader(4);
                    writer.Write("subject"); options.Resolver.GetFormatterWithVerify<Ref<SubjectId>>().Serialize(ref writer, ak.Subject, options);
                    writer.Write("fact"); options.Resolver.GetFormatterWithVerify<Ref<EntityId>>().Serialize(ref writer, ak.Fact, options);
                    writer.Write("source"); options.Resolver.GetFormatterWithVerify<AuthoredSource>().Serialize(ref writer, ak.Source, options);
                    writer.Write("confidence"); options.Resolver.GetFormatterWithVerify<Confidence>().Serialize(ref writer, ak.Confidence, options);
                    break;
                case GenesisOp.WitnessOp w:
                    MsgPackTagged.WriteHeader(ref writer, "witness");
                    writer.WriteMapHeader(3);
                    writer.Write("fact"); options.Resolver.GetFormatterWithVerify<Ref<EntityId>>().Serialize(ref writer, w.Fact, options);
                    writer.Write("place"); options.Resolver.GetFormatterWithVerify<Ref<EntityId>>().Serialize(ref writer, w.Place, options);
                    writer.Write("confidence"); options.Resolver.GetFormatterWithVerify<Confidence>().Serialize(ref writer, w.Confidence, options);
                    break;
                case GenesisOp.CreateCommitmentOp cc:
                    MsgPackTagged.WriteHeader(ref writer, "create_commitment");
                    writer.WriteMapHeader(7);
                    writer.Write("subject"); options.Resolver.GetFormatterWithVerify<Ref<SubjectId>>().Serialize(ref writer, cc.Subject, options);
                    writer.Write("counterparty"); MsgPackMap.WriteNullableClass(ref writer, cc.Counterparty, options.Resolver.GetFormatterWithVerify<Ref<SubjectId>>(), options);
                    writer.Write("kind"); options.Resolver.GetFormatterWithVerify<CommitmentKind>().Serialize(ref writer, cc.Kind, options);
                    writer.Write("due"); writer.Write(cc.Due.Value);
                    writer.Write("period"); MsgPackMap.WriteNullableStruct(ref writer, cc.Period, options.Resolver.GetFormatterWithVerify<TickMinutes>(), options);
                    writer.Write("checks"); MsgPackMap.WriteArray(ref writer, cc.Checks, options.Resolver.GetFormatterWithVerify<GenesisPreconditionRef>(), options);
                    writer.Write("statement"); writer.Write(cc.Statement.Value);
                    break;
                default:
                    throw new MessagePackSerializationException($"Unsupported GenesisOp '{value?.GetType().Name}'.");
            }
        }

        public GenesisOp Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            MsgPackTagged.ReadEnvelope(ref reader, out string tag, out var dataBytes, out bool hasData);
            MessagePackReader data = MsgPackTagged.EnsureData(tag, hasData, dataBytes);
            var map = new MsgPackMapReader(ref data);

            switch (tag)
            {
                case "admit":
                {
                    Ref<SubjectId> holder = null; Ref<EntityId> resource = null; ulong qty = 0; bool hasQty = false; string evidence = null;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "holder": holder = options.Resolver.GetFormatterWithVerify<Ref<SubjectId>>().Deserialize(ref data, options); break;
                            case "resource": resource = options.Resolver.GetFormatterWithVerify<Ref<EntityId>>().Deserialize(ref data, options); break;
                            case "qty": qty = data.ReadUInt64(); hasQty = true; break;
                            case "evidence": evidence = MsgPackMap.ReadStringRequired(ref data, "evidence"); break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(holder != null, "holder"); MsgPackMap.Require(resource != null, "resource");
                    MsgPackMap.Require(hasQty, "qty"); MsgPackMap.Require(evidence != null, "evidence");
                    return GenesisOp.Admit(holder, resource, qty, evidence);
                }
                case "mint":
                {
                    Ref<SubjectId> holder = null; Ref<EntityId> resource = null; ulong qty = 0; bool hasQty = false;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "holder": holder = options.Resolver.GetFormatterWithVerify<Ref<SubjectId>>().Deserialize(ref data, options); break;
                            case "resource": resource = options.Resolver.GetFormatterWithVerify<Ref<EntityId>>().Deserialize(ref data, options); break;
                            case "qty": qty = data.ReadUInt64(); hasQty = true; break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(holder != null, "holder"); MsgPackMap.Require(resource != null, "resource"); MsgPackMap.Require(hasQty, "qty");
                    return GenesisOp.Mint(holder, resource, qty);
                }
                case "close_route":
                {
                    Ref<EdgeId> route = null;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        if (key == "route") route = options.Resolver.GetFormatterWithVerify<Ref<EdgeId>>().Deserialize(ref data, options);
                        else data.Skip();
                    }
                    MsgPackMap.Require(route != null, "route");
                    return GenesisOp.CloseRoute(route);
                }
                case "bind":
                {
                    Ref<SubjectId> subject = null; GenesisDependencyTarget target = null;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "subject": subject = options.Resolver.GetFormatterWithVerify<Ref<SubjectId>>().Deserialize(ref data, options); break;
                            case "target": target = options.Resolver.GetFormatterWithVerify<GenesisDependencyTarget>().Deserialize(ref data, options); break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(subject != null, "subject"); MsgPackMap.Require(target != null, "target");
                    return GenesisOp.Bind(subject, target);
                }
                case "grant_authority":
                {
                    Ref<SubjectId> holder = null; string kind = null; GenesisAuthorityTarget over = null;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "holder": holder = options.Resolver.GetFormatterWithVerify<Ref<SubjectId>>().Deserialize(ref data, options); break;
                            case "kind": kind = MsgPackMap.ReadStringRequired(ref data, "kind"); break;
                            case "over": over = options.Resolver.GetFormatterWithVerify<GenesisAuthorityTarget>().Deserialize(ref data, options); break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(holder != null, "holder"); MsgPackMap.Require(kind != null, "kind"); MsgPackMap.Require(over != null, "over");
                    return GenesisOp.GrantAuthority(holder, new AuthorityKindName(kind), over);
                }
                case "open_office":
                {
                    Ref<SubjectId> inst = null; string office = null; AuthorityKindName[] delegated = Array.Empty<AuthorityKindName>();
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "institution": inst = options.Resolver.GetFormatterWithVerify<Ref<SubjectId>>().Deserialize(ref data, options); break;
                            case "office": office = MsgPackMap.ReadStringRequired(ref data, "office"); break;
                            case "delegated": delegated = MsgPackMap.ReadArray(ref data, options.Resolver.GetFormatterWithVerify<AuthorityKindName>(), options); break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(inst != null, "institution"); MsgPackMap.Require(office != null, "office");
                    return GenesisOp.OpenOffice(inst, new OfficeName(office), delegated);
                }
                case "install_incumbent":
                {
                    Ref<SubjectId> inst = null; string office = null; Ref<SubjectId> inc = null;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "institution": inst = options.Resolver.GetFormatterWithVerify<Ref<SubjectId>>().Deserialize(ref data, options); break;
                            case "office": office = MsgPackMap.ReadStringRequired(ref data, "office"); break;
                            case "incumbent": inc = options.Resolver.GetFormatterWithVerify<Ref<SubjectId>>().Deserialize(ref data, options); break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(inst != null, "institution"); MsgPackMap.Require(office != null, "office"); MsgPackMap.Require(inc != null, "incumbent");
                    return GenesisOp.InstallIncumbent(inst, new OfficeName(office), inc);
                }
                case "open_forum":
                {
                    string grievance = null; Ref<SubjectId> forum = null; GenesisAuthorityTarget standing = null;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "grievance": grievance = MsgPackMap.ReadStringRequired(ref data, "grievance"); break;
                            case "forum": forum = options.Resolver.GetFormatterWithVerify<Ref<SubjectId>>().Deserialize(ref data, options); break;
                            case "standing": standing = options.Resolver.GetFormatterWithVerify<GenesisAuthorityTarget>().Deserialize(ref data, options); break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(grievance != null, "grievance"); MsgPackMap.Require(forum != null, "forum"); MsgPackMap.Require(standing != null, "standing");
                    return GenesisOp.OpenForum(new GrievanceKindName(grievance), forum, standing);
                }
                case "acquire_knowledge":
                {
                    Ref<SubjectId> subject = null; Ref<EntityId> fact = null; AuthoredSource source = null; Confidence conf = default; bool hasConf = false;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "subject": subject = options.Resolver.GetFormatterWithVerify<Ref<SubjectId>>().Deserialize(ref data, options); break;
                            case "fact": fact = options.Resolver.GetFormatterWithVerify<Ref<EntityId>>().Deserialize(ref data, options); break;
                            case "source": source = options.Resolver.GetFormatterWithVerify<AuthoredSource>().Deserialize(ref data, options); break;
                            case "confidence": conf = options.Resolver.GetFormatterWithVerify<Confidence>().Deserialize(ref data, options); hasConf = true; break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(subject != null, "subject"); MsgPackMap.Require(fact != null, "fact");
                    MsgPackMap.Require(source != null, "source"); MsgPackMap.Require(hasConf, "confidence");
                    return GenesisOp.AcquireKnowledge(subject, fact, source, conf);
                }
                case "witness":
                {
                    Ref<EntityId> fact = null; Ref<EntityId> place = null; Confidence conf = default; bool hasConf = false;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "fact": fact = options.Resolver.GetFormatterWithVerify<Ref<EntityId>>().Deserialize(ref data, options); break;
                            case "place": place = options.Resolver.GetFormatterWithVerify<Ref<EntityId>>().Deserialize(ref data, options); break;
                            case "confidence": conf = options.Resolver.GetFormatterWithVerify<Confidence>().Deserialize(ref data, options); hasConf = true; break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(fact != null, "fact"); MsgPackMap.Require(place != null, "place"); MsgPackMap.Require(hasConf, "confidence");
                    return GenesisOp.Witness(fact, place, conf);
                }
                case "create_commitment":
                {
                    Ref<SubjectId> subject = null; Ref<SubjectId> counterparty = null; CommitmentKind kind = default; bool hasKind = false;
                    ulong due = 0; bool hasDue = false; TickMinutes? period = null;
                    GenesisPreconditionRef[] checks = Array.Empty<GenesisPreconditionRef>(); string statement = null;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "subject": subject = options.Resolver.GetFormatterWithVerify<Ref<SubjectId>>().Deserialize(ref data, options); break;
                            case "counterparty": counterparty = MsgPackMap.ReadNullableClass(ref data, options.Resolver.GetFormatterWithVerify<Ref<SubjectId>>(), options); break;
                            case "kind": kind = options.Resolver.GetFormatterWithVerify<CommitmentKind>().Deserialize(ref data, options); hasKind = true; break;
                            case "due": due = data.ReadUInt64(); hasDue = true; break;
                            case "period": period = MsgPackMap.ReadNullableStruct(ref data, options.Resolver.GetFormatterWithVerify<TickMinutes>(), options); break;
                            case "checks": checks = MsgPackMap.ReadArray(ref data, options.Resolver.GetFormatterWithVerify<GenesisPreconditionRef>(), options); break;
                            case "statement": statement = MsgPackMap.ReadStringRequired(ref data, "statement"); break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(subject != null, "subject"); MsgPackMap.Require(hasKind, "kind");
                    MsgPackMap.Require(hasDue, "due"); MsgPackMap.Require(statement != null, "statement");
                    return GenesisOp.CreateCommitment(subject, counterparty, kind, new FictionalMinutes(due), period, checks, new Statement(statement));
                }
                default:
                    throw MsgPackTagged.UnknownVariant("GenesisOp", tag);
            }
        }
    }

    internal sealed class GenesisRequestFormatter : IMessagePackFormatter<GenesisRequest>
    {
        public void Serialize(ref MessagePackWriter writer, GenesisRequest value, MessagePackSerializerOptions options)
        {
            if (value == null) { writer.WriteNil(); return; }
            writer.WriteMapHeader(6);
            writer.Write("owner"); writer.Write(value.Owner.Value);
            writer.Write("title"); writer.Write(value.Title);
            writer.Write("grammar"); MsgPackMap.WriteNullableClass(ref writer, value.Grammar, options.Resolver.GetFormatterWithVerify<GrammarBinding>(), options);
            writer.Write("declarations"); MsgPackMap.WriteArray(ref writer, value.Declarations, options.Resolver.GetFormatterWithVerify<GenesisDeclaration>(), options);
            writer.Write("operations"); MsgPackMap.WriteArray(ref writer, value.Operations, options.Resolver.GetFormatterWithVerify<GenesisOp>(), options);
            writer.Write("evidence"); MsgPackMap.WriteStringArray(ref writer, value.Evidence);
        }

        public GenesisRequest Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            string owner = null; string title = null; GrammarBinding grammar = null;
            GenesisDeclaration[] declarations = Array.Empty<GenesisDeclaration>();
            GenesisOp[] operations = Array.Empty<GenesisOp>();
            string[] evidence = Array.Empty<string>();

            var map = new MsgPackMapReader(ref reader);
            while (map.TryReadKey(ref reader, out string key))
            {
                switch (key)
                {
                    case "owner": owner = MsgPackMap.ReadStringRequired(ref reader, "owner"); break;
                    case "title": title = MsgPackMap.ReadStringRequired(ref reader, "title"); break;
                    case "grammar": grammar = MsgPackMap.ReadNullableClass(ref reader, options.Resolver.GetFormatterWithVerify<GrammarBinding>(), options); break;
                    case "declarations": declarations = MsgPackMap.ReadArray(ref reader, options.Resolver.GetFormatterWithVerify<GenesisDeclaration>(), options); break;
                    case "operations": operations = MsgPackMap.ReadArray(ref reader, options.Resolver.GetFormatterWithVerify<GenesisOp>(), options); break;
                    case "evidence": evidence = MsgPackMap.ReadStringArray(ref reader); break;
                    default: reader.Skip(); break;
                }
            }

            MsgPackMap.Require(owner != null, "owner");
            MsgPackMap.Require(title != null, "title");
            return new GenesisRequest(new PrincipalId(owner), title, grammar, declarations, operations, evidence);
        }
    }

    internal sealed class FactBatchStandingFormatter : IMessagePackFormatter<FactBatchStanding>
    {
        public void Serialize(ref MessagePackWriter writer, FactBatchStanding value, MessagePackSerializerOptions options)
        {
            switch (value)
            {
                case FactBatchStanding.CanonicalStanding canonical:
                    MsgPackTagged.WriteHeader(ref writer, "canonical");
                    writer.WriteMapHeader(1);
                    writer.Write("evidence");
                    writer.Write(canonical.Evidence);
                    break;
                case FactBatchStanding.ClaimedStanding claimed:
                    MsgPackTagged.WriteHeader(ref writer, "claimed");
                    writer.WriteMapHeader(1);
                    writer.Write("by");
                    Rfc4122Guid.Write(ref writer, claimed.By.Value);
                    break;
                case FactBatchStanding.RuledStanding _:
                    MsgPackTagged.WriteUnit(ref writer, "ruled");
                    break;
                default:
                    throw new MessagePackSerializationException($"Unsupported FactBatchStanding '{value?.GetType().Name}'.");
            }
        }

        public FactBatchStanding Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            MsgPackTagged.ReadEnvelope(ref reader, out string tag, out var dataBytes, out bool hasData);
            switch (tag)
            {
                case "ruled":
                    MsgPackTagged.EnsureUnit(tag, hasData, dataBytes);
                    return FactBatchStanding.Ruled;
                case "canonical":
                {
                    MessagePackReader data = MsgPackTagged.EnsureData(tag, hasData, dataBytes);
                    string evidence = null;
                    var map = new MsgPackMapReader(ref data);
                    while (map.TryReadKey(ref data, out string key))
                    {
                        if (key == "evidence") evidence = MsgPackMap.ReadStringRequired(ref data, "evidence");
                        else data.Skip();
                    }
                    MsgPackMap.Require(evidence != null, "evidence");
                    return FactBatchStanding.Canonical(evidence);
                }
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
                    return FactBatchStanding.Claimed(by);
                }
                default:
                    throw MsgPackTagged.UnknownVariant("FactBatchStanding", tag);
            }
        }
    }

    internal sealed class FactBatchItemFormatter : IMessagePackFormatter<FactBatchItem>
    {
        public void Serialize(ref MessagePackWriter writer, FactBatchItem value, MessagePackSerializerOptions options)
        {
            if (value == null) { writer.WriteNil(); return; }
            writer.WriteMapHeader(9);
            writer.Write("handle"); MsgPackMap.WriteNullableStruct(ref writer, value.Handle, options.Resolver.GetFormatterWithVerify<DraftHandle>(), options);
            writer.Write("label"); writer.Write(value.Label);
            writer.Write("key"); options.Resolver.GetFormatterWithVerify<FactKey>().Serialize(ref writer, value.Key, options);
            writer.Write("statement"); writer.Write(value.Statement.Value);
            writer.Write("standing"); options.Resolver.GetFormatterWithVerify<FactBatchStanding>().Serialize(ref writer, value.Standing, options);
            writer.Write("evidence"); MsgPackMap.WriteStringArray(ref writer, value.Evidence);
            writer.Write("witness_at"); MsgPackMap.WriteNullableStruct(ref writer, value.WitnessAt, options.Resolver.GetFormatterWithVerify<EntityId>(), options);
            writer.Write("deliver_to"); MsgPackMap.WriteArray(ref writer, value.DeliverTo, options.Resolver.GetFormatterWithVerify<SubjectId>(), options);
            writer.Write("confidence"); options.Resolver.GetFormatterWithVerify<Confidence>().Serialize(ref writer, value.Confidence, options);
        }

        public FactBatchItem Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            DraftHandle? handle = null; string label = null; FactKey keyObj = FactKey.None;
            string statement = null; FactBatchStanding standing = null;
            string[] evidence = Array.Empty<string>(); EntityId? witnessAt = null;
            SubjectId[] deliverTo = Array.Empty<SubjectId>(); Confidence conf = default; bool hasConf = false;

            var map = new MsgPackMapReader(ref reader);
            while (map.TryReadKey(ref reader, out string key))
            {
                switch (key)
                {
                    case "handle": handle = MsgPackMap.ReadNullableStruct(ref reader, options.Resolver.GetFormatterWithVerify<DraftHandle>(), options); break;
                    case "label": label = MsgPackMap.ReadStringRequired(ref reader, "label"); break;
                    case "key": keyObj = options.Resolver.GetFormatterWithVerify<FactKey>().Deserialize(ref reader, options); break;
                    case "statement": statement = MsgPackMap.ReadStringRequired(ref reader, "statement"); break;
                    case "standing": standing = options.Resolver.GetFormatterWithVerify<FactBatchStanding>().Deserialize(ref reader, options); break;
                    case "evidence": evidence = MsgPackMap.ReadStringArray(ref reader); break;
                    case "witness_at": witnessAt = MsgPackMap.ReadNullableStruct(ref reader, options.Resolver.GetFormatterWithVerify<EntityId>(), options); break;
                    case "deliver_to": deliverTo = MsgPackMap.ReadArray(ref reader, options.Resolver.GetFormatterWithVerify<SubjectId>(), options); break;
                    case "confidence": conf = options.Resolver.GetFormatterWithVerify<Confidence>().Deserialize(ref reader, options); hasConf = true; break;
                    default: reader.Skip(); break;
                }
            }

            MsgPackMap.Require(label != null, "label");
            MsgPackMap.Require(statement != null, "statement");
            MsgPackMap.Require(standing != null, "standing");
            MsgPackMap.Require(hasConf, "confidence");
            return new FactBatchItem(label, new Statement(statement), standing, conf, handle, keyObj, evidence, witnessAt, deliverTo);
        }
    }

    internal sealed class NarrativeCommandFormatter : IMessagePackFormatter<NarrativeCommand>
    {
        public void Serialize(ref MessagePackWriter writer, NarrativeCommand value, MessagePackSerializerOptions options)
        {
            switch (value)
            {
                case NarrativeCommand.AdvanceTimeCommand at:
                    MsgPackTagged.WriteHeader(ref writer, "advance_time");
                    writer.WriteMapHeader(1);
                    writer.Write("minutes"); writer.Write(at.Minutes);
                    break;
                case NarrativeCommand.RegisterSubjectCommand rs:
                    MsgPackTagged.WriteHeader(ref writer, "register_subject");
                    writer.WriteMapHeader(6);
                    writer.Write("handle"); writer.Write(rs.Handle.Value);
                    writer.Write("label"); writer.Write(rs.Label);
                    writer.Write("kind"); options.Resolver.GetFormatterWithVerify<SubjectKind>().Serialize(ref writer, rs.Kind, options);
                    writer.Write("affordances"); MsgPackMap.WriteArray(ref writer, rs.Affordances, options.Resolver.GetFormatterWithVerify<AffordanceId>(), options);
                    writer.Write("position"); MsgPackMap.WriteNullableStruct(ref writer, rs.Position, options.Resolver.GetFormatterWithVerify<EntityId>(), options);
                    writer.Write("import_key"); MsgPackMap.WriteNullableStruct(ref writer, rs.ImportKey, options.Resolver.GetFormatterWithVerify<ImportKey>(), options);
                    break;
                case NarrativeCommand.RegisterPlaceCommand rp:
                    MsgPackTagged.WriteHeader(ref writer, "register_place");
                    writer.WriteMapHeader(4);
                    writer.Write("handle"); writer.Write(rp.Handle.Value);
                    writer.Write("label"); writer.Write(rp.Label);
                    writer.Write("container"); MsgPackMap.WriteNullableStruct(ref writer, rp.Container, options.Resolver.GetFormatterWithVerify<EntityId>(), options);
                    writer.Write("key"); options.Resolver.GetFormatterWithVerify<PlaceKey>().Serialize(ref writer, rp.Key, options);
                    break;
                case NarrativeCommand.DeclareRouteCommand dr:
                    MsgPackTagged.WriteHeader(ref writer, "declare_route");
                    writer.WriteMapHeader(6);
                    writer.Write("handle"); writer.Write(dr.Handle.Value);
                    writer.Write("label"); writer.Write(dr.Label);
                    writer.Write("from"); Rfc4122Guid.Write(ref writer, dr.From.Value);
                    writer.Write("to"); Rfc4122Guid.Write(ref writer, dr.To.Value);
                    writer.Write("access"); options.Resolver.GetFormatterWithVerify<AccessKind>().Serialize(ref writer, dr.Access, options);
                    writer.Write("cost"); writer.Write(dr.Cost);
                    break;
                case NarrativeCommand.SetRouteOpenCommand sro:
                    MsgPackTagged.WriteHeader(ref writer, "set_route_open");
                    writer.WriteMapHeader(2);
                    writer.Write("route"); Rfc4122Guid.Write(ref writer, sro.Route.Value);
                    writer.Write("open"); writer.Write(sro.Open);
                    break;
                case NarrativeCommand.RelocateSubjectCommand rel:
                    MsgPackTagged.WriteHeader(ref writer, "relocate_subject");
                    writer.WriteMapHeader(2);
                    writer.Write("subject"); Rfc4122Guid.Write(ref writer, rel.Subject.Value);
                    writer.Write("route"); Rfc4122Guid.Write(ref writer, rel.Route.Value);
                    break;
                case NarrativeCommand.OpenRouteAndRelocateCommand orr:
                    MsgPackTagged.WriteHeader(ref writer, "open_route_and_relocate");
                    writer.WriteMapHeader(2);
                    writer.Write("subject"); Rfc4122Guid.Write(ref writer, orr.Subject.Value);
                    writer.Write("route"); Rfc4122Guid.Write(ref writer, orr.Route.Value);
                    break;
                case NarrativeCommand.DeclareChannelCommand dc:
                    MsgPackTagged.WriteHeader(ref writer, "declare_channel");
                    writer.WriteMapHeader(4);
                    writer.Write("handle"); writer.Write(dc.Handle.Value);
                    writer.Write("label"); writer.Write(dc.Label);
                    writer.Write("reach"); options.Resolver.GetFormatterWithVerify<ChannelReach>().Serialize(ref writer, dc.Reach, options);
                    writer.Write("controller"); MsgPackMap.WriteNullableStruct(ref writer, dc.Controller, options.Resolver.GetFormatterWithVerify<SubjectId>(), options);
                    break;
                case NarrativeCommand.SetChannelReachCommand scr:
                    MsgPackTagged.WriteHeader(ref writer, "set_channel_reach");
                    writer.WriteMapHeader(2);
                    writer.Write("channel"); Rfc4122Guid.Write(ref writer, scr.Channel.Value);
                    writer.Write("reach"); options.Resolver.GetFormatterWithVerify<ChannelReach>().Serialize(ref writer, scr.Reach, options);
                    break;
                case NarrativeCommand.GrantAffordanceCommand ga:
                    MsgPackTagged.WriteHeader(ref writer, "grant_affordance");
                    writer.WriteMapHeader(2);
                    writer.Write("subject"); Rfc4122Guid.Write(ref writer, ga.Subject.Value);
                    writer.Write("affordance"); Rfc4122Guid.Write(ref writer, ga.Affordance.Value);
                    break;
                case NarrativeCommand.RevokeAffordanceCommand ra:
                    MsgPackTagged.WriteHeader(ref writer, "revoke_affordance");
                    writer.WriteMapHeader(2);
                    writer.Write("subject"); Rfc4122Guid.Write(ref writer, ra.Subject.Value);
                    writer.Write("affordance"); Rfc4122Guid.Write(ref writer, ra.Affordance.Value);
                    break;
                case NarrativeCommand.RetireSubjectCommand ret:
                    MsgPackTagged.WriteHeader(ref writer, "retire_subject");
                    writer.WriteMapHeader(1);
                    writer.Write("subject"); Rfc4122Guid.Write(ref writer, ret.Subject.Value);
                    break;
                case NarrativeCommand.DeclareFactsBatchCommand dfb:
                    MsgPackTagged.WriteHeader(ref writer, "declare_facts_batch");
                    writer.WriteMapHeader(1);
                    writer.Write("records");
                    MsgPackMap.WriteArray(ref writer, dfb.Items, options.Resolver.GetFormatterWithVerify<FactBatchItem>(), options);
                    break;
                case NarrativeCommand.AcquireKnowledgeCommand ak:
                    MsgPackTagged.WriteHeader(ref writer, "acquire_knowledge");
                    writer.WriteMapHeader(4);
                    writer.Write("subject"); Rfc4122Guid.Write(ref writer, ak.Subject.Value);
                    writer.Write("fact"); Rfc4122Guid.Write(ref writer, ak.Fact.Value);
                    writer.Write("source"); options.Resolver.GetFormatterWithVerify<AuthoredSource>().Serialize(ref writer, ak.Source, options);
                    writer.Write("confidence"); options.Resolver.GetFormatterWithVerify<Confidence>().Serialize(ref writer, ak.Confidence, options);
                    break;
                case NarrativeCommand.CommunicateFactCommand cf:
                    MsgPackTagged.WriteHeader(ref writer, "communicate_fact");
                    writer.WriteMapHeader(3);
                    writer.Write("speaker"); Rfc4122Guid.Write(ref writer, cf.Speaker.Value);
                    writer.Write("fact"); Rfc4122Guid.Write(ref writer, cf.Fact.Value);
                    writer.Write("to"); options.Resolver.GetFormatterWithVerify<Audience>().Serialize(ref writer, cf.To, options);
                    break;
                case NarrativeCommand.WitnessFactAtPlaceCommand wf:
                    MsgPackTagged.WriteHeader(ref writer, "witness_fact_at_place");
                    writer.WriteMapHeader(3);
                    writer.Write("fact"); Rfc4122Guid.Write(ref writer, wf.Fact.Value);
                    writer.Write("place"); Rfc4122Guid.Write(ref writer, wf.Place.Value);
                    writer.Write("confidence"); options.Resolver.GetFormatterWithVerify<Confidence>().Serialize(ref writer, wf.Confidence, options);
                    break;
                case NarrativeCommand.ForgetKnowledgeCommand fk:
                    MsgPackTagged.WriteHeader(ref writer, "forget_knowledge");
                    writer.WriteMapHeader(2);
                    writer.Write("subject"); Rfc4122Guid.Write(ref writer, fk.Subject.Value);
                    writer.Write("fact"); Rfc4122Guid.Write(ref writer, fk.Fact.Value);
                    break;
                case NarrativeCommand.ForgetKnowledgeBatchCommand fkb:
                    MsgPackTagged.WriteHeader(ref writer, "forget_knowledge_batch");
                    writer.WriteMapHeader(2);
                    writer.Write("subject"); Rfc4122Guid.Write(ref writer, fkb.Subject.Value);
                    writer.Write("facts"); MsgPackMap.WriteArray(ref writer, fkb.Facts, options.Resolver.GetFormatterWithVerify<EntityId>(), options);
                    break;
                case NarrativeCommand.GrantAuthorityCommand gau:
                    MsgPackTagged.WriteHeader(ref writer, "grant_authority");
                    writer.WriteMapHeader(3);
                    writer.Write("holder"); Rfc4122Guid.Write(ref writer, gau.Holder.Value);
                    writer.Write("kind"); writer.Write(gau.Kind.Value);
                    writer.Write("over"); options.Resolver.GetFormatterWithVerify<AuthorityTarget>().Serialize(ref writer, gau.Over, options);
                    break;
                case NarrativeCommand.RevokeAuthorityCommand rau:
                    MsgPackTagged.WriteHeader(ref writer, "revoke_authority");
                    writer.WriteMapHeader(3);
                    writer.Write("holder"); Rfc4122Guid.Write(ref writer, rau.Holder.Value);
                    writer.Write("kind"); writer.Write(rau.Kind.Value);
                    writer.Write("over"); options.Resolver.GetFormatterWithVerify<AuthorityTarget>().Serialize(ref writer, rau.Over, options);
                    break;
                case NarrativeCommand.OpenOfficeCommand oo:
                    MsgPackTagged.WriteHeader(ref writer, "open_office");
                    writer.WriteMapHeader(3);
                    writer.Write("institution"); Rfc4122Guid.Write(ref writer, oo.Institution.Value);
                    writer.Write("office"); writer.Write(oo.Office.Value);
                    writer.Write("delegated"); MsgPackMap.WriteArray(ref writer, oo.Delegated, options.Resolver.GetFormatterWithVerify<AuthorityKindName>(), options);
                    break;
                case NarrativeCommand.CloseOfficeCommand co:
                    MsgPackTagged.WriteHeader(ref writer, "close_office");
                    writer.WriteMapHeader(2);
                    writer.Write("institution"); Rfc4122Guid.Write(ref writer, co.Institution.Value);
                    writer.Write("office"); writer.Write(co.Office.Value);
                    break;
                case NarrativeCommand.InstallIncumbentCommand ii:
                    MsgPackTagged.WriteHeader(ref writer, "install_incumbent");
                    writer.WriteMapHeader(3);
                    writer.Write("institution"); Rfc4122Guid.Write(ref writer, ii.Institution.Value);
                    writer.Write("office"); writer.Write(ii.Office.Value);
                    writer.Write("incumbent"); Rfc4122Guid.Write(ref writer, ii.Incumbent.Value);
                    break;
                case NarrativeCommand.VacateOfficeCommand vo:
                    MsgPackTagged.WriteHeader(ref writer, "vacate_office");
                    writer.WriteMapHeader(2);
                    writer.Write("institution"); Rfc4122Guid.Write(ref writer, vo.Institution.Value);
                    writer.Write("office"); writer.Write(vo.Office.Value);
                    break;
                case NarrativeCommand.OpenForumCommand of:
                    MsgPackTagged.WriteHeader(ref writer, "open_forum");
                    writer.WriteMapHeader(3);
                    writer.Write("grievance"); writer.Write(of.Grievance.Value);
                    writer.Write("forum"); Rfc4122Guid.Write(ref writer, of.Forum.Value);
                    writer.Write("standing"); options.Resolver.GetFormatterWithVerify<AuthorityTarget>().Serialize(ref writer, of.Standing, options);
                    break;
                case NarrativeCommand.CloseForumCommand cf2:
                    MsgPackTagged.WriteHeader(ref writer, "close_forum");
                    writer.WriteMapHeader(1);
                    writer.Write("grievance"); writer.Write(cf2.Grievance.Value);
                    break;
                case NarrativeCommand.CreateCommitmentCommand cc:
                    MsgPackTagged.WriteHeader(ref writer, "create_commitment");
                    writer.WriteMapHeader(7);
                    writer.Write("subject"); Rfc4122Guid.Write(ref writer, cc.Subject.Value);
                    writer.Write("counterparty"); MsgPackMap.WriteNullableStruct(ref writer, cc.Counterparty, options.Resolver.GetFormatterWithVerify<SubjectId>(), options);
                    writer.Write("kind"); options.Resolver.GetFormatterWithVerify<CommitmentKind>().Serialize(ref writer, cc.Kind, options);
                    writer.Write("due"); writer.Write(cc.Due.Value);
                    writer.Write("period"); MsgPackMap.WriteNullableStruct(ref writer, cc.Period, options.Resolver.GetFormatterWithVerify<TickMinutes>(), options);
                    writer.Write("checks"); MsgPackMap.WriteArray(ref writer, cc.Checks, options.Resolver.GetFormatterWithVerify<BoundPrecondition>(), options);
                    writer.Write("statement"); writer.Write(cc.Statement.Value);
                    break;
                case NarrativeCommand.DischargeCommitmentCommand dc2:
                    MsgPackTagged.WriteHeader(ref writer, "discharge_commitment");
                    writer.WriteMapHeader(2);
                    writer.Write("subject"); Rfc4122Guid.Write(ref writer, dc2.Subject.Value);
                    writer.Write("key"); options.Resolver.GetFormatterWithVerify<CommitmentKey>().Serialize(ref writer, dc2.Key, options);
                    break;
                case NarrativeCommand.BindDependencyCommand bd:
                    MsgPackTagged.WriteHeader(ref writer, "bind_dependency");
                    writer.WriteMapHeader(2);
                    writer.Write("subject"); Rfc4122Guid.Write(ref writer, bd.Subject.Value);
                    writer.Write("target"); options.Resolver.GetFormatterWithVerify<DependencyTarget>().Serialize(ref writer, bd.Target, options);
                    break;
                case NarrativeCommand.ReleaseDependencyCommand rd:
                    MsgPackTagged.WriteHeader(ref writer, "release_dependency");
                    writer.WriteMapHeader(2);
                    writer.Write("subject"); Rfc4122Guid.Write(ref writer, rd.Subject.Value);
                    writer.Write("target"); options.Resolver.GetFormatterWithVerify<DependencyTarget>().Serialize(ref writer, rd.Target, options);
                    break;
                case NarrativeCommand.AdvancePressureCommand ap:
                    MsgPackTagged.WriteHeader(ref writer, "advance_pressure");
                    writer.WriteMapHeader(3);
                    writer.Write("source"); options.Resolver.GetFormatterWithVerify<PressureSource>().Serialize(ref writer, ap.Source, options);
                    writer.Write("target"); Rfc4122Guid.Write(ref writer, ap.Target.Value);
                    writer.Write("by"); writer.Write(ap.By);
                    break;
                case NarrativeCommand.ReducePressureCommand rpr:
                    MsgPackTagged.WriteHeader(ref writer, "reduce_pressure");
                    writer.WriteMapHeader(3);
                    writer.Write("source"); options.Resolver.GetFormatterWithVerify<PressureSource>().Serialize(ref writer, rpr.Source, options);
                    writer.Write("target"); Rfc4122Guid.Write(ref writer, rpr.Target.Value);
                    writer.Write("by"); writer.Write(rpr.By);
                    break;
                case NarrativeCommand.ResolvePressureCommand rsp:
                    MsgPackTagged.WriteHeader(ref writer, "resolve_pressure");
                    writer.WriteMapHeader(2);
                    writer.Write("source"); options.Resolver.GetFormatterWithVerify<PressureSource>().Serialize(ref writer, rsp.Source, options);
                    writer.Write("target"); Rfc4122Guid.Write(ref writer, rsp.Target.Value);
                    break;
                case NarrativeCommand.ActCommand act:
                    MsgPackTagged.WriteHeader(ref writer, "act");
                    writer.WriteMapHeader(7);
                    writer.Write("actor"); Rfc4122Guid.Write(ref writer, act.Actor.Value);
                    writer.Write("affordance"); Rfc4122Guid.Write(ref writer, act.Affordance.Value);
                    writer.Write("bindings"); MsgPackMap.WriteArray(ref writer, act.Bindings, options.Resolver.GetFormatterWithVerify<RoleBinding>(), options);
                    writer.Write("proposed"); MsgPackMap.WriteArray(ref writer, act.Proposed, options.Resolver.GetFormatterWithVerify<ProposedEffect>(), options);
                    writer.Write("speech"); MsgPackMap.WriteNullableStruct(ref writer, act.Speech, options.Resolver.GetFormatterWithVerify<Statement>(), options);
                    writer.Write("display"); MsgPackMap.WriteNullableStruct(ref writer, act.Display, options.Resolver.GetFormatterWithVerify<Statement>(), options);
                    writer.Write("order_payload");
                    if (act.OrderPayload == null) writer.WriteNil(); else writer.Write(act.OrderPayload);
                    break;
                default:
                    throw new MessagePackSerializationException($"Unsupported NarrativeCommand '{value?.GetType().Name}'.");
            }
        }

        public NarrativeCommand Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            MsgPackTagged.ReadEnvelope(ref reader, out string tag, out var dataBytes, out bool hasData);
            MessagePackReader data = MsgPackTagged.EnsureData(tag, hasData, dataBytes);
            var map = new MsgPackMapReader(ref data);

            switch (tag)
            {
                case "advance_time":
                {
                    uint minutes = 0; bool hasMinutes = false;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        if (key == "minutes") { minutes = data.ReadUInt32(); hasMinutes = true; }
                        else data.Skip();
                    }
                    MsgPackMap.Require(hasMinutes, "minutes");
                    return NarrativeCommand.AdvanceTime(minutes);
                }
                case "register_subject":
                {
                    string handle = null; string label = null; SubjectKind kind = default; bool hasKind = false;
                    AffordanceId[] affordances = Array.Empty<AffordanceId>();
                    EntityId? position = null; ImportKey? importKey = null;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "handle": handle = MsgPackMap.ReadStringRequired(ref data, "handle"); break;
                            case "label": label = MsgPackMap.ReadStringRequired(ref data, "label"); break;
                            case "kind": kind = options.Resolver.GetFormatterWithVerify<SubjectKind>().Deserialize(ref data, options); hasKind = true; break;
                            case "affordances": affordances = MsgPackMap.ReadArray(ref data, options.Resolver.GetFormatterWithVerify<AffordanceId>(), options); break;
                            case "position": position = MsgPackMap.ReadNullableStruct(ref data, options.Resolver.GetFormatterWithVerify<EntityId>(), options); break;
                            case "import_key": importKey = MsgPackMap.ReadNullableStruct(ref data, options.Resolver.GetFormatterWithVerify<ImportKey>(), options); break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(handle != null, "handle"); MsgPackMap.Require(label != null, "label"); MsgPackMap.Require(hasKind, "kind");
                    return NarrativeCommand.RegisterSubject(new DraftHandle(handle), label, kind, affordances, position, importKey);
                }
                case "register_place":
                {
                    string handle = null; string label = null; EntityId? container = null; PlaceKey keyObj = null;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "handle": handle = MsgPackMap.ReadStringRequired(ref data, "handle"); break;
                            case "label": label = MsgPackMap.ReadStringRequired(ref data, "label"); break;
                            case "container": container = MsgPackMap.ReadNullableStruct(ref data, options.Resolver.GetFormatterWithVerify<EntityId>(), options); break;
                            case "key": keyObj = options.Resolver.GetFormatterWithVerify<PlaceKey>().Deserialize(ref data, options); break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(handle != null, "handle"); MsgPackMap.Require(label != null, "label"); MsgPackMap.Require(keyObj != null, "key");
                    return NarrativeCommand.RegisterPlace(new DraftHandle(handle), label, container, keyObj);
                }
                case "declare_route":
                {
                    string handle = null; string label = null; EntityId from = default; bool hasFrom = false;
                    EntityId to = default; bool hasTo = false; AccessKind access = null; uint cost = 0; bool hasCost = false;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "handle": handle = MsgPackMap.ReadStringRequired(ref data, "handle"); break;
                            case "label": label = MsgPackMap.ReadStringRequired(ref data, "label"); break;
                            case "from": from = new EntityId(Rfc4122Guid.Read(ref data)); hasFrom = true; break;
                            case "to": to = new EntityId(Rfc4122Guid.Read(ref data)); hasTo = true; break;
                            case "access": access = options.Resolver.GetFormatterWithVerify<AccessKind>().Deserialize(ref data, options); break;
                            case "cost": cost = data.ReadUInt32(); hasCost = true; break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(handle != null, "handle"); MsgPackMap.Require(label != null, "label");
                    MsgPackMap.Require(hasFrom, "from"); MsgPackMap.Require(hasTo, "to");
                    MsgPackMap.Require(access != null, "access"); MsgPackMap.Require(hasCost, "cost");
                    return NarrativeCommand.DeclareRoute(new DraftHandle(handle), label, from, to, access, cost);
                }
                case "set_route_open":
                {
                    EdgeId route = default; bool hasRoute = false; bool open = false; bool hasOpen = false;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "route": route = new EdgeId(Rfc4122Guid.Read(ref data)); hasRoute = true; break;
                            case "open": open = data.ReadBoolean(); hasOpen = true; break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(hasRoute, "route"); MsgPackMap.Require(hasOpen, "open");
                    return NarrativeCommand.SetRouteOpen(route, open);
                }
                case "relocate_subject":
                case "open_route_and_relocate":
                {
                    SubjectId subject = default; bool hasSubject = false; EdgeId route = default; bool hasRoute = false;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "subject": subject = new SubjectId(Rfc4122Guid.Read(ref data)); hasSubject = true; break;
                            case "route": route = new EdgeId(Rfc4122Guid.Read(ref data)); hasRoute = true; break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(hasSubject, "subject"); MsgPackMap.Require(hasRoute, "route");
                    return tag == "relocate_subject"
                        ? NarrativeCommand.RelocateSubject(subject, route)
                        : NarrativeCommand.OpenRouteAndRelocate(subject, route);
                }
                case "declare_channel":
                {
                    string handle = null; string label = null; ChannelReach reach = null; SubjectId? controller = null;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "handle": handle = MsgPackMap.ReadStringRequired(ref data, "handle"); break;
                            case "label": label = MsgPackMap.ReadStringRequired(ref data, "label"); break;
                            case "reach": reach = options.Resolver.GetFormatterWithVerify<ChannelReach>().Deserialize(ref data, options); break;
                            case "controller": controller = MsgPackMap.ReadNullableStruct(ref data, options.Resolver.GetFormatterWithVerify<SubjectId>(), options); break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(handle != null, "handle"); MsgPackMap.Require(label != null, "label"); MsgPackMap.Require(reach != null, "reach");
                    return NarrativeCommand.DeclareChannel(new DraftHandle(handle), label, reach, controller);
                }
                case "set_channel_reach":
                {
                    EntityId channel = default; bool hasChannel = false; ChannelReach reach = null;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "channel": channel = new EntityId(Rfc4122Guid.Read(ref data)); hasChannel = true; break;
                            case "reach": reach = options.Resolver.GetFormatterWithVerify<ChannelReach>().Deserialize(ref data, options); break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(hasChannel, "channel"); MsgPackMap.Require(reach != null, "reach");
                    return NarrativeCommand.SetChannelReach(channel, reach);
                }
                case "grant_affordance":
                case "revoke_affordance":
                {
                    SubjectId subject = default; bool hasSubject = false; AffordanceId aff = default; bool hasAff = false;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "subject": subject = new SubjectId(Rfc4122Guid.Read(ref data)); hasSubject = true; break;
                            case "affordance": aff = new AffordanceId(Rfc4122Guid.Read(ref data)); hasAff = true; break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(hasSubject, "subject"); MsgPackMap.Require(hasAff, "affordance");
                    return tag == "grant_affordance"
                        ? NarrativeCommand.GrantAffordance(subject, aff)
                        : NarrativeCommand.RevokeAffordance(subject, aff);
                }
                case "retire_subject":
                {
                    SubjectId subject = default; bool hasSubject = false;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        if (key == "subject") { subject = new SubjectId(Rfc4122Guid.Read(ref data)); hasSubject = true; }
                        else data.Skip();
                    }
                    MsgPackMap.Require(hasSubject, "subject");
                    return NarrativeCommand.RetireSubject(subject);
                }
                case "declare_facts_batch":
                {
                    FactBatchItem[] items = null;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        if (key == "records") items = MsgPackMap.ReadArray(ref data, options.Resolver.GetFormatterWithVerify<FactBatchItem>(), options);
                        else data.Skip();
                    }
                    MsgPackMap.Require(items != null, "records");
                    return NarrativeCommand.DeclareFactsBatch(items);
                }
                case "acquire_knowledge":
                {
                    SubjectId subject = default; bool hasSubject = false; EntityId fact = default; bool hasFact = false;
                    AuthoredSource source = null; Confidence conf = default; bool hasConf = false;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "subject": subject = new SubjectId(Rfc4122Guid.Read(ref data)); hasSubject = true; break;
                            case "fact": fact = new EntityId(Rfc4122Guid.Read(ref data)); hasFact = true; break;
                            case "source": source = options.Resolver.GetFormatterWithVerify<AuthoredSource>().Deserialize(ref data, options); break;
                            case "confidence": conf = options.Resolver.GetFormatterWithVerify<Confidence>().Deserialize(ref data, options); hasConf = true; break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(hasSubject, "subject"); MsgPackMap.Require(hasFact, "fact");
                    MsgPackMap.Require(source != null, "source"); MsgPackMap.Require(hasConf, "confidence");
                    return NarrativeCommand.AcquireKnowledge(subject, fact, source, conf);
                }
                case "communicate_fact":
                {
                    SubjectId speaker = default; bool hasSpeaker = false; EntityId fact = default; bool hasFact = false; Audience to = null;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "speaker": speaker = new SubjectId(Rfc4122Guid.Read(ref data)); hasSpeaker = true; break;
                            case "fact": fact = new EntityId(Rfc4122Guid.Read(ref data)); hasFact = true; break;
                            case "to": to = options.Resolver.GetFormatterWithVerify<Audience>().Deserialize(ref data, options); break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(hasSpeaker, "speaker"); MsgPackMap.Require(hasFact, "fact"); MsgPackMap.Require(to != null, "to");
                    return NarrativeCommand.CommunicateFact(speaker, fact, to);
                }
                case "witness_fact_at_place":
                {
                    EntityId fact = default; bool hasFact = false; EntityId place = default; bool hasPlace = false; Confidence conf = default; bool hasConf = false;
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
                    return NarrativeCommand.WitnessFactAtPlace(fact, place, conf);
                }
                case "forget_knowledge":
                {
                    SubjectId subject = default; bool hasSubject = false; EntityId fact = default; bool hasFact = false;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "subject": subject = new SubjectId(Rfc4122Guid.Read(ref data)); hasSubject = true; break;
                            case "fact": fact = new EntityId(Rfc4122Guid.Read(ref data)); hasFact = true; break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(hasSubject, "subject"); MsgPackMap.Require(hasFact, "fact");
                    return NarrativeCommand.ForgetKnowledge(subject, fact);
                }
                case "forget_knowledge_batch":
                {
                    SubjectId subject = default; bool hasSubject = false; EntityId[] facts = null;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "subject": subject = new SubjectId(Rfc4122Guid.Read(ref data)); hasSubject = true; break;
                            case "facts": facts = MsgPackMap.ReadArray(ref data, options.Resolver.GetFormatterWithVerify<EntityId>(), options); break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(hasSubject, "subject"); MsgPackMap.Require(facts != null, "facts");
                    return NarrativeCommand.ForgetKnowledgeBatch(subject, facts);
                }
                case "grant_authority":
                case "revoke_authority":
                {
                    SubjectId holder = default; bool hasHolder = false; string kind = null; AuthorityTarget over = null;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "holder": holder = new SubjectId(Rfc4122Guid.Read(ref data)); hasHolder = true; break;
                            case "kind": kind = MsgPackMap.ReadStringRequired(ref data, "kind"); break;
                            case "over": over = options.Resolver.GetFormatterWithVerify<AuthorityTarget>().Deserialize(ref data, options); break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(hasHolder, "holder"); MsgPackMap.Require(kind != null, "kind"); MsgPackMap.Require(over != null, "over");
                    return tag == "grant_authority"
                        ? NarrativeCommand.GrantAuthority(holder, new AuthorityKindName(kind), over)
                        : NarrativeCommand.RevokeAuthority(holder, new AuthorityKindName(kind), over);
                }
                case "open_office":
                {
                    SubjectId inst = default; bool hasInst = false; string office = null;
                    AuthorityKindName[] delegated = Array.Empty<AuthorityKindName>();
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
                    MsgPackMap.Require(hasInst, "institution"); MsgPackMap.Require(office != null, "office");
                    return NarrativeCommand.OpenOffice(inst, new OfficeName(office), delegated);
                }
                case "close_office":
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
                    return tag == "close_office"
                        ? NarrativeCommand.CloseOffice(inst, new OfficeName(office))
                        : NarrativeCommand.VacateOffice(inst, new OfficeName(office));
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
                    return NarrativeCommand.InstallIncumbent(inst, new OfficeName(office), inc);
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
                    return NarrativeCommand.OpenForum(new GrievanceKindName(grievance), forum, standing);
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
                    return NarrativeCommand.CloseForum(new GrievanceKindName(grievance));
                }
                case "create_commitment":
                {
                    SubjectId subject = default; bool hasSubject = false; SubjectId? counterparty = null;
                    CommitmentKind kind = default; bool hasKind = false; ulong due = 0; bool hasDue = false;
                    TickMinutes? period = null; BoundPrecondition[] checks = Array.Empty<BoundPrecondition>(); string statement = null;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "subject": subject = new SubjectId(Rfc4122Guid.Read(ref data)); hasSubject = true; break;
                            case "counterparty": counterparty = MsgPackMap.ReadNullableStruct(ref data, options.Resolver.GetFormatterWithVerify<SubjectId>(), options); break;
                            case "kind": kind = options.Resolver.GetFormatterWithVerify<CommitmentKind>().Deserialize(ref data, options); hasKind = true; break;
                            case "due": due = data.ReadUInt64(); hasDue = true; break;
                            case "period": period = MsgPackMap.ReadNullableStruct(ref data, options.Resolver.GetFormatterWithVerify<TickMinutes>(), options); break;
                            case "checks": checks = MsgPackMap.ReadArray(ref data, options.Resolver.GetFormatterWithVerify<BoundPrecondition>(), options); break;
                            case "statement": statement = MsgPackMap.ReadStringRequired(ref data, "statement"); break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(hasSubject, "subject"); MsgPackMap.Require(hasKind, "kind");
                    MsgPackMap.Require(hasDue, "due"); MsgPackMap.Require(statement != null, "statement");
                    return NarrativeCommand.CreateCommitment(subject, counterparty, kind, new FictionalMinutes(due), period, checks, new Statement(statement));
                }
                case "discharge_commitment":
                {
                    SubjectId subject = default; bool hasSubject = false; CommitmentKey commKey = default; bool hasKey = false;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "subject": subject = new SubjectId(Rfc4122Guid.Read(ref data)); hasSubject = true; break;
                            case "key": commKey = options.Resolver.GetFormatterWithVerify<CommitmentKey>().Deserialize(ref data, options); hasKey = true; break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(hasSubject, "subject"); MsgPackMap.Require(hasKey, "key");
                    return NarrativeCommand.DischargeCommitment(subject, commKey);
                }
                case "bind_dependency":
                case "release_dependency":
                {
                    SubjectId subject = default; bool hasSubject = false; DependencyTarget target = null;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "subject": subject = new SubjectId(Rfc4122Guid.Read(ref data)); hasSubject = true; break;
                            case "target": target = options.Resolver.GetFormatterWithVerify<DependencyTarget>().Deserialize(ref data, options); break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(hasSubject, "subject"); MsgPackMap.Require(target != null, "target");
                    return tag == "bind_dependency"
                        ? NarrativeCommand.BindDependency(subject, target)
                        : NarrativeCommand.ReleaseDependency(subject, target);
                }
                case "advance_pressure":
                case "reduce_pressure":
                {
                    PressureSource source = null; SubjectId target = default; bool hasTarget = false; uint by = 0; bool hasBy = false;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "source": source = options.Resolver.GetFormatterWithVerify<PressureSource>().Deserialize(ref data, options); break;
                            case "target": target = new SubjectId(Rfc4122Guid.Read(ref data)); hasTarget = true; break;
                            case "by": by = data.ReadUInt32(); hasBy = true; break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(source != null, "source"); MsgPackMap.Require(hasTarget, "target"); MsgPackMap.Require(hasBy, "by");
                    return tag == "advance_pressure"
                        ? NarrativeCommand.AdvancePressure(source, target, by)
                        : NarrativeCommand.ReducePressure(source, target, by);
                }
                case "resolve_pressure":
                {
                    PressureSource source = null; SubjectId target = default; bool hasTarget = false;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "source": source = options.Resolver.GetFormatterWithVerify<PressureSource>().Deserialize(ref data, options); break;
                            case "target": target = new SubjectId(Rfc4122Guid.Read(ref data)); hasTarget = true; break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(source != null, "source"); MsgPackMap.Require(hasTarget, "target");
                    return NarrativeCommand.ResolvePressure(source, target);
                }
                case "act":
                {
                    SubjectId actor = default; bool hasActor = false;
                    AffordanceId affordance = default; bool hasAff = false;
                    RoleBinding[] bindings = Array.Empty<RoleBinding>();
                    ProposedEffect[] proposed = Array.Empty<ProposedEffect>();
                    Statement? speech = null; Statement? display = null; byte[] orderPayload = null;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "actor": actor = new SubjectId(Rfc4122Guid.Read(ref data)); hasActor = true; break;
                            case "affordance": affordance = new AffordanceId(Rfc4122Guid.Read(ref data)); hasAff = true; break;
                            case "bindings": bindings = MsgPackMap.ReadArray(ref data, options.Resolver.GetFormatterWithVerify<RoleBinding>(), options); break;
                            case "proposed": proposed = MsgPackMap.ReadArray(ref data, options.Resolver.GetFormatterWithVerify<ProposedEffect>(), options); break;
                            case "speech": speech = MsgPackMap.ReadNullableStruct(ref data, options.Resolver.GetFormatterWithVerify<Statement>(), options); break;
                            case "display": display = MsgPackMap.ReadNullableStruct(ref data, options.Resolver.GetFormatterWithVerify<Statement>(), options); break;
                            case "order_payload":
                                if (data.TryReadNil())
                                {
                                    orderPayload = null;
                                }
                                else if (data.NextMessagePackType == MessagePackType.Binary)
                                {
                                    orderPayload = ByteArrayFormatter.Instance.Deserialize(ref data, options);
                                }
                                else
                                {
                                    throw new MessagePackSerializationException(
                                        $"order_payload must be MessagePack bin or nil, got {data.NextMessagePackType}.");
                                }
                                break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(hasActor, "actor"); MsgPackMap.Require(hasAff, "affordance");
                    return NarrativeCommand.Act(actor, affordance, bindings, proposed, speech, display, orderPayload);
                }
                default:
                    throw MsgPackTagged.UnknownVariant("NarrativeCommand", tag);
            }
        }
    }

    internal sealed class SubmitRequestFormatter : IMessagePackFormatter<SubmitRequest>
    {
        public void Serialize(ref MessagePackWriter writer, SubmitRequest value, MessagePackSerializerOptions options)
        {
            if (value == null) { writer.WriteNil(); return; }
            writer.WriteMapHeader(2);
            writer.Write("expected_revision"); writer.Write(value.ExpectedRevision);
            writer.Write("command"); options.Resolver.GetFormatterWithVerify<NarrativeCommand>().Serialize(ref writer, value.Command, options);
        }

        public SubmitRequest Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            ulong expectedRevision = 0; bool hasRev = false; NarrativeCommand command = null;
            var map = new MsgPackMapReader(ref reader);
            while (map.TryReadKey(ref reader, out string key))
            {
                switch (key)
                {
                    case "expected_revision": expectedRevision = reader.ReadUInt64(); hasRev = true; break;
                    case "command": command = options.Resolver.GetFormatterWithVerify<NarrativeCommand>().Deserialize(ref reader, options); break;
                    default: reader.Skip(); break;
                }
            }
            MsgPackMap.Require(hasRev, "expected_revision");
            MsgPackMap.Require(command != null, "command");
            return new SubmitRequest(expectedRevision, command);
        }
    }

    internal sealed class ObserverQueryFormatter : IMessagePackFormatter<ObserverQuery>
    {
        public void Serialize(ref MessagePackWriter writer, ObserverQuery value, MessagePackSerializerOptions options)
        {
            switch (value)
            {
                case ObserverQuery.HeadQuery _:
                    MsgPackTagged.WriteUnit(ref writer, "head");
                    break;
                case ObserverQuery.KnowledgeQuery k:
                    MsgPackTagged.WriteHeader(ref writer, "knowledge");
                    writer.WriteMapHeader(1);
                    writer.Write("actor"); Rfc4122Guid.Write(ref writer, k.Actor.Value);
                    break;
                default:
                    throw new MessagePackSerializationException($"Unsupported ObserverQuery '{value?.GetType().Name}'.");
            }
        }

        public ObserverQuery Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            MsgPackTagged.ReadEnvelope(ref reader, out string tag, out var dataBytes, out bool hasData);
            switch (tag)
            {
                case "head":
                    MsgPackTagged.EnsureUnit(tag, hasData, dataBytes);
                    return ObserverQuery.Head;
                case "knowledge":
                {
                    MessagePackReader data = MsgPackTagged.EnsureData(tag, hasData, dataBytes);
                    SubjectId actor = default; bool hasActor = false;
                    var map = new MsgPackMapReader(ref data);
                    while (map.TryReadKey(ref data, out string key))
                    {
                        if (key == "actor") { actor = new SubjectId(Rfc4122Guid.Read(ref data)); hasActor = true; }
                        else data.Skip();
                    }
                    MsgPackMap.Require(hasActor, "actor");
                    return ObserverQuery.Knowledge(actor);
                }
                default:
                    throw MsgPackTagged.UnknownVariant("ObserverQuery", tag);
            }
        }
    }

    internal sealed class SystemQueryFormatter : IMessagePackFormatter<SystemQuery>
    {
        public void Serialize(ref MessagePackWriter writer, SystemQuery value, MessagePackSerializerOptions options)
        {
            switch (value)
            {
                case SystemQuery.PullDeltasQuery pd:
                    MsgPackTagged.WriteHeader(ref writer, "pull_deltas");
                    writer.WriteMapHeader(2);
                    writer.Write("from_revision"); writer.Write(pd.FromRevision);
                    writer.Write("max_commits"); writer.Write(pd.MaxCommits);
                    break;
                case SystemQuery.PullArchivedOrdersQuery pao:
                    MsgPackTagged.WriteHeader(ref writer, "pull_archived_orders");
                    writer.WriteMapHeader(2);
                    writer.Write("from_index"); writer.Write(pao.FromIndex);
                    writer.Write("max_items"); writer.Write(pao.MaxItems);
                    break;
                case SystemQuery.SubjectsAtPlaceQuery sap:
                    MsgPackTagged.WriteHeader(ref writer, "subjects_at_place");
                    writer.WriteMapHeader(1);
                    writer.Write("place"); Rfc4122Guid.Write(ref writer, sap.Place.Value);
                    break;
                case SystemQuery.LookupImportKeyQuery lik:
                    MsgPackTagged.WriteHeader(ref writer, "lookup_import_key");
                    writer.WriteMapHeader(1);
                    writer.Write("key"); options.Resolver.GetFormatterWithVerify<ImportKey>().Serialize(ref writer, lik.Key, options);
                    break;
                case SystemQuery.CheckGateQuery cg:
                    MsgPackTagged.WriteHeader(ref writer, "check_gate");
                    writer.WriteMapHeader(2);
                    writer.Write("actor"); Rfc4122Guid.Write(ref writer, cg.Actor.Value);
                    writer.Write("checks"); MsgPackMap.WriteArray(ref writer, cg.Checks, options.Resolver.GetFormatterWithVerify<BoundPrecondition>(), options);
                    break;
                case SystemQuery.CheckAffordanceQuery ca:
                    MsgPackTagged.WriteHeader(ref writer, "check_affordance");
                    writer.WriteMapHeader(3);
                    writer.Write("actor"); Rfc4122Guid.Write(ref writer, ca.Actor.Value);
                    writer.Write("affordance"); Rfc4122Guid.Write(ref writer, ca.Affordance.Value);
                    writer.Write("bindings"); MsgPackMap.WriteArray(ref writer, ca.Bindings, options.Resolver.GetFormatterWithVerify<RoleBinding>(), options);
                    break;
                default:
                    throw new MessagePackSerializationException($"Unsupported SystemQuery '{value?.GetType().Name}'.");
            }
        }

        public SystemQuery Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            MsgPackTagged.ReadEnvelope(ref reader, out string tag, out var dataBytes, out bool hasData);
            MessagePackReader data = MsgPackTagged.EnsureData(tag, hasData, dataBytes);
            var map = new MsgPackMapReader(ref data);

            switch (tag)
            {
                case "pull_deltas":
                {
                    ulong fromRev = 0; bool hasFrom = false; uint maxCommits = 0; bool hasMax = false;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "from_revision": fromRev = data.ReadUInt64(); hasFrom = true; break;
                            case "max_commits": maxCommits = data.ReadUInt32(); hasMax = true; break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(hasFrom, "from_revision"); MsgPackMap.Require(hasMax, "max_commits");
                    return SystemQuery.PullDeltas(fromRev, maxCommits);
                }
                case "pull_archived_orders":
                {
                    ulong fromIndex = 0; bool hasFrom = false; uint maxItems = 0; bool hasMax = false;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "from_index": fromIndex = data.ReadUInt64(); hasFrom = true; break;
                            case "max_items": maxItems = data.ReadUInt32(); hasMax = true; break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(hasFrom, "from_index"); MsgPackMap.Require(hasMax, "max_items");
                    return SystemQuery.PullArchivedOrders(fromIndex, maxItems);
                }
                case "subjects_at_place":
                {
                    EntityId place = default; bool hasPlace = false;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        if (key == "place") { place = new EntityId(Rfc4122Guid.Read(ref data)); hasPlace = true; }
                        else data.Skip();
                    }
                    MsgPackMap.Require(hasPlace, "place");
                    return SystemQuery.SubjectsAtPlace(place);
                }
                case "lookup_import_key":
                {
                    ImportKey ik = default; bool hasKey = false;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        if (key == "key") { ik = options.Resolver.GetFormatterWithVerify<ImportKey>().Deserialize(ref data, options); hasKey = true; }
                        else data.Skip();
                    }
                    MsgPackMap.Require(hasKey, "key");
                    return SystemQuery.LookupImportKey(ik);
                }
                case "check_gate":
                {
                    SubjectId actor = default; bool hasActor = false; BoundPrecondition[] checks = null;
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "actor": actor = new SubjectId(Rfc4122Guid.Read(ref data)); hasActor = true; break;
                            case "checks": checks = MsgPackMap.ReadArray(ref data, options.Resolver.GetFormatterWithVerify<BoundPrecondition>(), options); break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(hasActor, "actor"); MsgPackMap.Require(checks != null, "checks");
                    return SystemQuery.CheckGate(actor, checks);
                }
                case "check_affordance":
                {
                    SubjectId actor = default; bool hasActor = false;
                    AffordanceId aff = default; bool hasAff = false;
                    RoleBinding[] bindings = Array.Empty<RoleBinding>();
                    while (map.TryReadKey(ref data, out string key))
                    {
                        switch (key)
                        {
                            case "actor": actor = new SubjectId(Rfc4122Guid.Read(ref data)); hasActor = true; break;
                            case "affordance": aff = new AffordanceId(Rfc4122Guid.Read(ref data)); hasAff = true; break;
                            case "bindings": bindings = MsgPackMap.ReadArray(ref data, options.Resolver.GetFormatterWithVerify<RoleBinding>(), options); break;
                            default: data.Skip(); break;
                        }
                    }
                    MsgPackMap.Require(hasActor, "actor"); MsgPackMap.Require(hasAff, "affordance");
                    return SystemQuery.CheckAffordance(actor, aff, bindings);
                }
                default:
                    throw MsgPackTagged.UnknownVariant("SystemQuery", tag);
            }
        }
    }

    internal sealed class QueryRequestFormatter : IMessagePackFormatter<QueryRequest>
    {
        public void Serialize(ref MessagePackWriter writer, QueryRequest value, MessagePackSerializerOptions options)
        {
            switch (value)
            {
                case QueryRequest.ObserverRequest obs:
                    MsgPackTagged.WriteHeader(ref writer, "observer");
                    options.Resolver.GetFormatterWithVerify<ObserverQuery>().Serialize(ref writer, obs.Query, options);
                    break;
                case QueryRequest.SystemRequest sys:
                    MsgPackTagged.WriteHeader(ref writer, "system");
                    options.Resolver.GetFormatterWithVerify<SystemQuery>().Serialize(ref writer, sys.Query, options);
                    break;
                default:
                    throw new MessagePackSerializationException($"Unsupported QueryRequest '{value?.GetType().Name}'.");
            }
        }

        public QueryRequest Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            MsgPackTagged.ReadEnvelope(ref reader, out string tag, out var dataBytes, out bool hasData);
            MessagePackReader data = MsgPackTagged.EnsureData(tag, hasData, dataBytes);

            switch (tag)
            {
                case "observer":
                    return QueryRequest.Observer(options.Resolver.GetFormatterWithVerify<ObserverQuery>().Deserialize(ref data, options));
                case "system":
                    return QueryRequest.System(options.Resolver.GetFormatterWithVerify<SystemQuery>().Deserialize(ref data, options));
                default:
                    throw MsgPackTagged.UnknownVariant("QueryRequest", tag);
            }
        }
    }
}
