using System;
using System.Collections.Generic;
using MessagePack;

namespace Aetheria.Aetherlight
{
    public sealed class AetherlightException : Exception
    {
        public AlStatus Status { get; }
        public string Code { get; }
        public IReadOnlyList<PatchMismatch> PatchMismatches { get; }
        public IReadOnlyList<ActionMismatch> ActionMismatches { get; }

        public AetherlightException(
            AlStatus status,
            string code,
            string message,
            IReadOnlyList<PatchMismatch> patchMismatches = null,
            IReadOnlyList<ActionMismatch> actionMismatches = null)
            : base(message)
        {
            Status = status;
            Code = code ?? StatusToCode(status);
            PatchMismatches = patchMismatches ?? Array.Empty<PatchMismatch>();
            ActionMismatches = actionMismatches ?? Array.Empty<ActionMismatch>();
        }

        internal static AetherlightException FromCallResult(AlCallResult result)
        {
            if (result.ErrorBytes != null && result.ErrorBytes.Length > 0)
            {
                try
                {
                    ErrorDto dto = AetherlightCodec.Decode<ErrorDto>(result.ErrorBytes);
                    AlStatus parsedStatus = Enum.IsDefined(typeof(AlStatus), dto.Status)
                        ? (AlStatus)dto.Status
                        : result.Status;
                    string detailMessage = dto.Message;
                    if (dto.PatchMismatches != null && dto.PatchMismatches.Count > 0)
                    {
                        detailMessage = $"{dto.Message} [{string.Join(", ", dto.PatchMismatches)}]";
                    }
                    else if (dto.ActionMismatches != null && dto.ActionMismatches.Count > 0)
                    {
                        detailMessage = $"{dto.Message} [{string.Join(", ", dto.ActionMismatches)}]";
                    }
                    return new AetherlightException(
                        parsedStatus,
                        dto.Code,
                        detailMessage,
                        dto.PatchMismatches,
                        dto.ActionMismatches);
                }
                catch (MessagePackSerializationException ex)
                {
                    return new AetherlightException(
                        result.Status,
                        StatusToCode(result.Status),
                        $"Aetherlight native call failed with {result.Status} and malformed error payload: {ex.Message}");
                }
            }

            return new AetherlightException(
                result.Status,
                StatusToCode(result.Status),
                $"Aetherlight native call failed with status {result.Status} ({(int)result.Status}).");
        }

        private static string StatusToCode(AlStatus status)
        {
            switch (status)
            {
                case AlStatus.Ok: return "ok";
                case AlStatus.BadInput: return "bad_input";
                case AlStatus.NotCanonical: return "not_canonical";
                case AlStatus.PatchRejected: return "patch_rejected";
                case AlStatus.ActionRejected: return "action_rejected";
                case AlStatus.RevisionMismatch: return "revision_mismatch";
                case AlStatus.AffordanceDenied: return "affordance_denied";
                case AlStatus.Unauthorized: return "unauthorized";
                case AlStatus.CorruptJournal: return "corrupt_journal";
                case AlStatus.UnsupportedSchema: return "unsupported_schema";
                case AlStatus.HeadMismatch: return "head_mismatch";
                case AlStatus.UnknownEntity: return "unknown_entity";
                case AlStatus.Poisoned: return "poisoned";
                case AlStatus.Panic: return "panic";
                case AlStatus.InternalInvariant: return "internal_invariant";
                default: return "unknown";
            }
        }
    }

    /// <summary>
    /// Compile-time and public-API capability boundary exposing read-only observer queries.
    /// Intentionally holds only <see cref="AetherlightCallGate"/> with no bridge, handle, or disposal surface.
    /// </summary>
    public sealed class AetherlightObserverView
    {
        private readonly AetherlightCallGate _gate;

        internal AetherlightObserverView(AetherlightCallGate gate)
        {
            _gate = gate ?? throw new ArgumentNullException(nameof(gate));
        }

        public HeadSnapshot GetHead()
        {
            byte[] req = AetherlightCodec.Encode(QueryRequest.Observer(ObserverQuery.Head));
            AlCallResult result = _gate.Query(req);
            return DecodeOk<HeadSnapshot>(result, "al_query(observer.head)");
        }

        public ObserverSnapshot GetKnowledge(SubjectId actor)
        {
            byte[] req = AetherlightCodec.Encode(QueryRequest.Observer(ObserverQuery.Knowledge(actor)));
            AlCallResult result = _gate.Query(req);
            return DecodeOk<ObserverSnapshot>(result, "al_query(observer.knowledge)");
        }

        internal static T DecodeOk<T>(AlCallResult result, string opName)
        {
            if (result.Status != AlStatus.Ok)
            {
                throw AetherlightException.FromCallResult(result);
            }

            if (result.OutputBytes == null || result.OutputBytes.Length == 0)
            {
                throw new AetherlightException(
                    AlStatus.InternalInvariant,
                    "internal_invariant",
                    $"{opName} returned Ok with an empty output buffer.");
            }

            return AetherlightCodec.Decode<T>(result.OutputBytes);
        }
    }

    public sealed class AetherlightSystemBridge : IDisposable
    {
        private readonly AetherlightCallGate _gate;
        public AetherlightObserverView Observer { get; }

        private AetherlightSystemBridge(AetherlightCallGate gate)
        {
            _gate = gate ?? throw new ArgumentNullException(nameof(gate));
            Observer = new AetherlightObserverView(gate);
        }

        public static uint AbiVersion()
        {
            return AetherlightNative.al_abi_version();
        }

        public static AetherlightSystemBridge Create(GenesisRequest request, out CreationReceipt receipt)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            byte[] reqBytes = AetherlightCodec.Encode(request);
            AetherlightCallGate gate = AetherlightCallGate.Create(reqBytes, out AlCallResult result);
            if (result.Status != AlStatus.Ok || gate == null)
            {
                gate?.Dispose();
                throw AetherlightException.FromCallResult(result);
            }

            try
            {
                receipt = AetherlightObserverView.DecodeOk<CreationReceipt>(result, "al_create");
                return new AetherlightSystemBridge(gate);
            }
            catch
            {
                gate.Dispose();
                throw;
            }
        }

        public static AetherlightSystemBridge Open(byte[] journalBytes, OpenMeta meta, out HeadSnapshot head)
        {
            if (journalBytes == null) throw new ArgumentNullException(nameof(journalBytes));
            byte[] metaBytes = AetherlightCodec.Encode(meta ?? new OpenMeta());
            AetherlightCallGate gate = AetherlightCallGate.Open(journalBytes, metaBytes, out AlCallResult result);
            if (result.Status != AlStatus.Ok || gate == null)
            {
                gate?.Dispose();
                throw AetherlightException.FromCallResult(result);
            }

            try
            {
                head = AetherlightObserverView.DecodeOk<HeadSnapshot>(result, "al_open");
                return new AetherlightSystemBridge(gate);
            }
            catch
            {
                gate.Dispose();
                throw;
            }
        }

        public SubmitReceipt Submit(ulong expectedRevision, NarrativeCommand command)
        {
            if (command == null) throw new ArgumentNullException(nameof(command));
            byte[] reqBytes = AetherlightCodec.Encode(new SubmitRequest(expectedRevision, command));
            AlCallResult result = _gate.Submit(reqBytes);
            return AetherlightObserverView.DecodeOk<SubmitReceipt>(result, "al_submit");
        }

        public byte[] Export()
        {
            AlCallResult result = _gate.Export();
            if (result.Status != AlStatus.Ok)
            {
                throw AetherlightException.FromCallResult(result);
            }

            if (result.OutputBytes == null || result.OutputBytes.Length == 0)
            {
                throw new AetherlightException(
                    AlStatus.InternalInvariant,
                    "internal_invariant",
                    "al_export returned Ok with an empty output buffer.");
            }

            return result.OutputBytes;
        }

        public DeltaBatch PullDeltas(ulong fromRevision, uint maxCommits = 256)
        {
            byte[] reqBytes = AetherlightCodec.Encode(
                QueryRequest.System(SystemQuery.PullDeltas(fromRevision, maxCommits)));
            AlCallResult result = _gate.Query(reqBytes);
            return AetherlightObserverView.DecodeOk<DeltaBatch>(result, "al_query(system.pull_deltas)");
        }

        public ArchivedOrderBatch PullArchivedOrders(ulong fromIndex, uint maxItems = 256)
        {
            byte[] reqBytes = AetherlightCodec.Encode(
                QueryRequest.System(SystemQuery.PullArchivedOrders(fromIndex, maxItems)));
            AlCallResult result = _gate.Query(reqBytes);
            return AetherlightObserverView.DecodeOk<ArchivedOrderBatch>(result, "al_query(system.pull_archived_orders)");
        }

        public SubjectsAtPlace SubjectsAtPlace(EntityId place)
        {
            byte[] reqBytes = AetherlightCodec.Encode(
                QueryRequest.System(SystemQuery.SubjectsAtPlace(place)));
            AlCallResult result = _gate.Query(reqBytes);
            return AetherlightObserverView.DecodeOk<SubjectsAtPlace>(result, "al_query(system.subjects_at_place)");
        }

        public LookupImportKeyResult LookupImportKey(ImportKey key)
        {
            byte[] reqBytes = AetherlightCodec.Encode(
                QueryRequest.System(SystemQuery.LookupImportKey(key)));
            AlCallResult result = _gate.Query(reqBytes);
            return AetherlightObserverView.DecodeOk<LookupImportKeyResult>(result, "al_query(system.lookup_import_key)");
        }

        public GateCheckResult CheckGate(SubjectId actor, IReadOnlyList<BoundPrecondition> checks)
        {
            byte[] reqBytes = AetherlightCodec.Encode(
                QueryRequest.System(SystemQuery.CheckGate(actor, checks)));
            AlCallResult result = _gate.Query(reqBytes);
            return AetherlightObserverView.DecodeOk<GateCheckResult>(result, "al_query(system.check_gate)");
        }

        public AffordanceCheckResult CheckAffordance(
            SubjectId actor,
            AffordanceId affordance,
            IReadOnlyList<RoleBinding> bindings = null)
        {
            byte[] reqBytes = AetherlightCodec.Encode(
                QueryRequest.System(SystemQuery.CheckAffordance(actor, affordance, bindings)));
            AlCallResult result = _gate.Query(reqBytes);
            return AetherlightObserverView.DecodeOk<AffordanceCheckResult>(result, "al_query(system.check_affordance)");
        }

        internal IDisposable EnterCallForTest()
        {
            return _gate.EnterCallForTest();
        }

        public void Dispose()
        {
            _gate.Dispose();
        }
    }
}
