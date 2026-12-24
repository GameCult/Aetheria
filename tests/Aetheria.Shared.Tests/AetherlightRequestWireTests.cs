using System;
using System.Collections.Generic;
using Aetheria.Aetherlight;
using MessagePack;
using Xunit;

public sealed class AetherlightRequestWireTests
{
    [Fact]
    public void Rfc4122Guid_BigEndianBinRoundtripsWithoutMixedEndianCorruption()
    {
        var guid = new Guid("00112233-4455-6677-8899-aabbccddeeff");
        byte[] expectedWire =
        {
            0xc4, 0x10,
            0x00, 0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77,
            0x88, 0x99, 0xaa, 0xbb, 0xcc, 0xdd, 0xee, 0xff,
        };

        byte[] encoded = AetherlightCodec.Encode(new SubjectId(guid));
        Assert.Equal(expectedWire, encoded);

        // .NET mixed-endian byte layout differs in the first 8 bytes.
        byte[] mixedEndian = guid.ToByteArray();
        Assert.NotEqual(mixedEndian[0], encoded[2]);

        SubjectId decodedFromBin = AetherlightCodec.Decode<SubjectId>(encoded);
        Assert.Equal(guid, decodedFromBin.Value);

        // Decoder also accepts hyphenated UUID strings.
        byte[] strWire = WriteBytes(static (ref MessagePackWriter w) =>
            w.Write("00112233-4455-6677-8899-aabbccddeeff"));
        SubjectId decodedFromStr = AetherlightCodec.Decode<SubjectId>(strWire);
        Assert.Equal(guid, decodedFromStr.Value);

        // All 7 opaque ID types roundtrip identically.
        Assert.Equal(guid, AetherlightCodec.Decode<WorldId>(AetherlightCodec.Encode(new WorldId(guid))).Value);
        Assert.Equal(guid, AetherlightCodec.Decode<CommandId>(AetherlightCodec.Encode(new CommandId(guid))).Value);
        Assert.Equal(guid, AetherlightCodec.Decode<EntityId>(AetherlightCodec.Encode(new EntityId(guid))).Value);
        Assert.Equal(guid, AetherlightCodec.Decode<EdgeId>(AetherlightCodec.Encode(new EdgeId(guid))).Value);
        Assert.Equal(guid, AetherlightCodec.Decode<AffordanceId>(AetherlightCodec.Encode(new AffordanceId(guid))).Value);
        Assert.Equal(guid, AetherlightCodec.Decode<EventId>(AetherlightCodec.Encode(new EventId(guid))).Value);

        // Wrong-length bin and non-hyphenated/malformed strings are rejected.
        byte[] shortBin = WriteBytes(static (ref MessagePackWriter w) => w.Write(new byte[15]));
        Assert.Throws<MessagePackSerializationException>(() => AetherlightCodec.Decode<SubjectId>(shortBin));

        byte[] badStr = WriteBytes(static (ref MessagePackWriter w) => w.Write("00112233445566778899aabbccddeeff"));
        Assert.Throws<MessagePackSerializationException>(() => AetherlightCodec.Decode<SubjectId>(badStr));
    }

    [Fact]
    public void RequestDTOs_EncodeNamedMapsBinAndRequiredFields()
    {
        var actor = new SubjectId(new Guid("10000000-0000-0000-0000-000000000001"));
        var affordance = new AffordanceId(new Guid("20000000-0000-0000-0000-000000000002"));
        var placeId = new EntityId(new Guid("30000000-0000-0000-0000-000000000003"));
        var routeId = new EdgeId(new Guid("40000000-0000-0000-0000-000000000004"));
        var orderBytes = new byte[] { 0xde, 0xad, 0xbe, 0xef };

        // 1. OrderPayload encodes as 0xc4 bin (never array) inside Act.
        var actReq = new SubmitRequest(
            3,
            NarrativeCommand.Act(
                actor: actor,
                affordance: affordance,
                bindings: new[] { new RoleBinding(new Role("target"), Target.Entity(placeId)) },
                proposed: new[] { new ProposedEffect(0, Magnitude.Quantity(5)) },
                speech: new Statement("Hold fire"),
                display: null,
                orderPayload: orderBytes));
        byte[] actWire = AetherlightCodec.Encode(actReq);
        Assert.True(ContainsSubsequence(actWire, new byte[] { 0xc4, 0x04, 0xde, 0xad, 0xbe, 0xef }));

        SubmitRequest decodedAct = AetherlightCodec.Decode<SubmitRequest>(actWire);
        var actCmd = Assert.IsType<NarrativeCommand.ActCommand>(decodedAct.Command);
        Assert.Equal(orderBytes, actCmd.OrderPayload);
        Assert.Equal("Hold fire", actCmd.Speech.Value.Value);
        Assert.Null(actCmd.Display);

        // 2. RegisterPlace.key is required and emits {"type":"none"} when unset.
        byte[] regPlaceWire = AetherlightCodec.Encode(
            NarrativeCommand.RegisterPlace(new DraftHandle("harbor"), "Harbor", null, null));
        string regPlaceJson = MessagePackSerializer.ConvertToJson(regPlaceWire);
        Assert.Contains("\"key\":{\"type\":\"none\"}", regPlaceJson);
        var regPlaceDecoded = Assert.IsType<NarrativeCommand.RegisterPlaceCommand>(
            AetherlightCodec.Decode<NarrativeCommand>(regPlaceWire));
        Assert.IsType<PlaceKey.NoneKey>(regPlaceDecoded.Key);

        // 3. Genesis vs Play field names stay distinct (subject/place/resource/route/channel vs id).
        string genAuthJson = MessagePackSerializer.ConvertToJson(
            AetherlightCodec.Encode(GenesisAuthorityTarget.Subject(Ref<SubjectId>.Draft(new DraftHandle("a")))));
        Assert.Contains("\"subject\":{\"type\":\"draft\"", genAuthJson);
        string playAuthJson = MessagePackSerializer.ConvertToJson(
            AetherlightCodec.Encode(AuthorityTarget.Subject(actor)));
        Assert.Contains("\"id\":", playAuthJson);
        Assert.DoesNotContain("\"subject\":", playAuthJson);

        string genDepJson = MessagePackSerializer.ConvertToJson(
            AetherlightCodec.Encode(GenesisDependencyTarget.Route(Ref<EdgeId>.Existing(routeId))));
        Assert.Contains("\"route\":{\"type\":\"existing\"", genDepJson);
        string playDepJson = MessagePackSerializer.ConvertToJson(
            AetherlightCodec.Encode(DependencyTarget.Route(routeId)));
        Assert.Contains("\"id\":", playDepJson);
        Assert.DoesNotContain("\"route\":", playDepJson);

        string genAudJson = MessagePackSerializer.ConvertToJson(
            AetherlightCodec.Encode(GenesisAudience.Channel(Ref<EntityId>.Existing(placeId))));
        Assert.Contains("\"channel\":{\"type\":\"existing\"", genAudJson);
        string playAudJson = MessagePackSerializer.ConvertToJson(
            AetherlightCodec.Encode(Audience.Channel(placeId)));
        Assert.Contains("\"id\":", playAudJson);
        Assert.DoesNotContain("\"channel\":", playAudJson);

        // 4. Required Genesis fields outcome_bands and reach are always emitted.
        byte[] affWire = AetherlightCodec.Encode(
            GenesisDeclaration.Affordance(new DraftHandle("speak_op"), new AffordanceKindName("speak")));
        Assert.Contains("\"outcome_bands\":[]", MessagePackSerializer.ConvertToJson(affWire));
        byte[] chanWire = AetherlightCodec.Encode(
            GenesisDeclaration.Channel(
                new DraftHandle("bell"),
                "Temple Bell",
                GenesisReach.Place(Ref<EntityId>.Draft(new DraftHandle("plaza")))));
        Assert.Contains("\"reach\":{\"type\":\"place\"", MessagePackSerializer.ConvertToJson(chanWire));

        // 5. GrammarBinding.verbs emits Ordinal-sorted keys regardless of insertion order.
        var verbsA = new Dictionary<string, GrammarVerb>
        {
            ["zeta"] = new GrammarVerb(VerseRenderPath.ShipAction),
            ["alpha"] = new GrammarVerb(VerseRenderPath.Conversation),
            ["Alpha"] = new GrammarVerb(VerseRenderPath.ShipAction, new[]
            {
                new GrammarRole(new Role("site"), VerseReferentKind.Place),
            }),
        };
        var verbsB = new Dictionary<string, GrammarVerb>
        {
            ["Alpha"] = verbsA["Alpha"],
            ["zeta"] = verbsA["zeta"],
            ["alpha"] = verbsA["alpha"],
        };
        GrammarBinding bindingA = GrammarBinding.Create("aetheria.verse_grammar", 1, verbsA);
        GrammarBinding bindingB = GrammarBinding.Create("aetheria.verse_grammar", 1, verbsB);
        Assert.Equal(bindingA.Digest, bindingB.Digest);
        string grammarJson = MessagePackSerializer.ConvertToJson(AetherlightCodec.Encode(bindingA));
        int idxUpper = grammarJson.IndexOf("\"Alpha\":", StringComparison.Ordinal);
        int idxLower = grammarJson.IndexOf("\"alpha\":", StringComparison.Ordinal);
        int idxZeta = grammarJson.IndexOf("\"zeta\":", StringComparison.Ordinal);
        Assert.True(idxUpper > 0 && idxUpper < idxLower && idxLower < idxZeta);

        // 6. QueryRequest double-nests observer and system variants.
        string obsHeadJson = MessagePackSerializer.ConvertToJson(
            AetherlightCodec.Encode(QueryRequest.Observer(ObserverQuery.Head)));
        Assert.Equal("{\"type\":\"observer\",\"data\":{\"type\":\"head\"}}", obsHeadJson);

        string obsKnowJson = MessagePackSerializer.ConvertToJson(
            AetherlightCodec.Encode(QueryRequest.Observer(ObserverQuery.Knowledge(actor))));
        Assert.StartsWith("{\"type\":\"observer\",\"data\":{\"type\":\"knowledge\",\"data\":{\"actor\":", obsKnowJson);

        string sysPullJson = MessagePackSerializer.ConvertToJson(
            AetherlightCodec.Encode(QueryRequest.System(SystemQuery.PullDeltas(0, 256))));
        Assert.Equal(
            "{\"type\":\"system\",\"data\":{\"type\":\"pull_deltas\",\"data\":{\"from_revision\":0,\"max_commits\":256}}}",
            sysPullJson);

        // 7. Zero fallback resolver: unregistered arbitrary CLR type fails immediately.
        var ex = Assert.Throws<MessagePackSerializationException>(() => AetherlightCodec.Encode(new UnregisteredSample()));
        Assert.IsType<FormatterNotRegisteredException>(ex.InnerException);

        // 8. GenesisRequest, OpenMeta, and DeclareFactsBatch roundtrip cleanly.
        var genReq = new GenesisRequest(
            new PrincipalId("author"),
            "Test World",
            bindingA,
            new[]
            {
                GenesisDeclaration.Place(new DraftHandle("p1"), "Station", null, PlaceKey.Installation("inst_1")),
                GenesisDeclaration.Fact(
                    new DraftHandle("f1"),
                    "F1",
                    new Statement("Dock is open."),
                    GenesisFactStanding.Ruled,
                    FactKey.Trigger("trig_1")),
            },
            new[]
            {
                GenesisOp.Witness(
                    Ref<EntityId>.Draft(new DraftHandle("f1")),
                    Ref<EntityId>.Draft(new DraftHandle("p1")),
                    Confidence.Certain),
            },
            new[] { "seed_ev" });
        GenesisRequest genDecoded = AetherlightCodec.Decode<GenesisRequest>(AetherlightCodec.Encode(genReq));
        Assert.Equal("Test World", genDecoded.Title);
        Assert.Equal(bindingA.Digest, genDecoded.Grammar.Digest);
        Assert.Equal(2, genDecoded.Declarations.Count);
        Assert.Single(genDecoded.Operations);

        OpenMeta openMeta = new OpenMeta(new ExpectedHead(4UL, "sha256:head"));
        OpenMeta openDecoded = AetherlightCodec.Decode<OpenMeta>(AetherlightCodec.Encode(openMeta));
        Assert.Equal(4UL, openDecoded.ExpectedHead.Revision);

        var batchCmd = NarrativeCommand.DeclareFactsBatch(new[]
        {
            new FactBatchItem(
                "econ",
                new Statement("Ore price rose."),
                FactBatchStanding.Canonical("ev_1"),
                Confidence.Believed,
                handle: new DraftHandle("f_econ"),
                key: FactKey.EconomyRecord("rec_1"),
                evidence: new[] { "ev_1" },
                witnessAt: placeId,
                deliverTo: new[] { actor }),
        });
        byte[] batchWire = AetherlightCodec.Encode(batchCmd);
        Assert.Contains("\"records\":[", MessagePackSerializer.ConvertToJson(batchWire));
        var batchDecoded = Assert.IsType<NarrativeCommand.DeclareFactsBatchCommand>(
            AetherlightCodec.Decode<NarrativeCommand>(batchWire));
        Assert.Single(batchDecoded.Items);
        Assert.Equal("Ore price rose.", batchDecoded.Items[0].Statement.Value);
    }

    [Fact]
    public void MsgPackMapAndTagged_RejectDuplicateKeysNonStringKeysAndArrayStructs()
    {
        // Reordered keys in struct map decode cleanly.
        byte[] reorderedHead = WriteBytes(static (ref MessagePackWriter w) =>
        {
            w.WriteMapHeader(2);
            w.Write("state_digest");
            w.Write("sha256:abc");
            w.Write("revision");
            w.Write(7UL);
        });
        ExpectedHead head = AetherlightCodec.Decode<ExpectedHead>(reorderedHead);
        Assert.Equal(7UL, head.Revision);
        Assert.Equal("sha256:abc", head.StateDigest);

        // Reordered keys ("data" before "type") in tagged union decode cleanly.
        byte[] reorderedTagged = WriteBytes(static (ref MessagePackWriter w) =>
        {
            w.WriteMapHeader(2);
            w.Write("data");
            w.WriteMapHeader(1);
            w.Write("minutes");
            w.Write(45U);
            w.Write("type");
            w.Write("advance_time");
        });
        var cmd = Assert.IsType<NarrativeCommand.AdvanceTimeCommand>(
            AetherlightCodec.Decode<NarrativeCommand>(reorderedTagged));
        Assert.Equal(45U, cmd.Minutes);

        // Unit tag omitting "data" decodes cleanly.
        byte[] unitTag = WriteBytes(static (ref MessagePackWriter w) =>
        {
            w.WriteMapHeader(1);
            w.Write("type");
            w.Write("head");
        });
        Assert.IsType<ObserverQuery.HeadQuery>(AetherlightCodec.Decode<ObserverQuery>(unitTag));

        // Unit tag carrying non-nil "data" is rejected.
        byte[] unitWithData = WriteBytes(static (ref MessagePackWriter w) =>
        {
            w.WriteMapHeader(2);
            w.Write("type");
            w.Write("head");
            w.Write("data");
            w.Write(1);
        });
        Assert.Throws<MessagePackSerializationException>(() => AetherlightCodec.Decode<ObserverQuery>(unitWithData));

        // Duplicate map key in struct is rejected.
        byte[] dupStructKey = WriteBytes(static (ref MessagePackWriter w) =>
        {
            w.WriteMapHeader(2);
            w.Write("revision");
            w.Write(1UL);
            w.Write("revision");
            w.Write(2UL);
        });
        Assert.Throws<MessagePackSerializationException>(() => AetherlightCodec.Decode<ExpectedHead>(dupStructKey));

        // Duplicate key in tagged envelope is rejected.
        byte[] dupTagKey = WriteBytes(static (ref MessagePackWriter w) =>
        {
            w.WriteMapHeader(2);
            w.Write("type");
            w.Write("head");
            w.Write("type");
            w.Write("head");
        });
        Assert.Throws<MessagePackSerializationException>(() => AetherlightCodec.Decode<ObserverQuery>(dupTagKey));

        // Non-string map key is rejected.
        byte[] intMapKey = WriteBytes(static (ref MessagePackWriter w) =>
        {
            w.WriteMapHeader(2);
            w.Write(0);
            w.Write(1UL);
            w.Write("state_digest");
            w.Write("sha256:abc");
        });
        Assert.Throws<MessagePackSerializationException>(() => AetherlightCodec.Decode<ExpectedHead>(intMapKey));

        // Array-encoded struct is rejected.
        byte[] arrayStruct = WriteBytes(static (ref MessagePackWriter w) =>
        {
            w.WriteArrayHeader(2);
            w.Write(1UL);
            w.Write("sha256:abc");
        });
        Assert.Throws<MessagePackSerializationException>(() => AetherlightCodec.Decode<ExpectedHead>(arrayStruct));
    }

    private delegate void WriterAction(ref MessagePackWriter writer);

    private static byte[] WriteBytes(WriterAction write)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        var writer = new MessagePackWriter(buffer);
        write(ref writer);
        writer.Flush();
        return buffer.WrittenSpan.ToArray();
    }

    private static bool ContainsSubsequence(byte[] haystack, byte[] needle)
    {
        for (int i = 0; i <= haystack.Length - needle.Length; i++)
        {
            bool match = true;
            for (int j = 0; j < needle.Length; j++)
            {
                if (haystack[i + j] != needle[j])
                {
                    match = false;
                    break;
                }
            }
            if (match) return true;
        }
        return false;
    }

    private sealed class UnregisteredSample
    {
        public int Value { get; set; }
    }
}
