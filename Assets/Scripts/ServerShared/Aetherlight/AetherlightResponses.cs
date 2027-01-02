using System;
using System.Collections.Generic;

namespace Aetheria.Aetherlight
{
    internal sealed class ErrorDto
    {
        public int Status { get; }
        public string Code { get; }
        public string Message { get; }
        public IReadOnlyList<PatchMismatch> PatchMismatches { get; }
        public IReadOnlyList<ActionMismatch> ActionMismatches { get; }

        public ErrorDto(
            int status,
            string code,
            string message,
            IReadOnlyList<PatchMismatch> patchMismatches = null,
            IReadOnlyList<ActionMismatch> actionMismatches = null)
        {
            Status = status;
            Code = code ?? string.Empty;
            Message = message ?? string.Empty;
            PatchMismatches = patchMismatches ?? Array.Empty<PatchMismatch>();
            ActionMismatches = actionMismatches ?? Array.Empty<ActionMismatch>();
        }
    }

    public enum ActionMismatchKind
    {
        UnboundRole = 0,
        UnknownRole = 1,
        DuplicateRoleBinding = 2,
        UnknownTarget = 3,
        TargetKindMismatch = 4,
        ActorNotPresent = 5,
        TargetUnreachable = 6,
        InsufficientHolding = 7,
        SlotNotProposed = 8,
        UnknownSlot = 9,
        DuplicateSlotProposal = 10,
        MagnitudeShapeMismatch = 11,
        MagnitudeOverCeiling = 12,
        ZeroMagnitude = 13,
        SpeechRequired = 14,
        SpeechNotCarried = 15,
        EmptySpeech = 16,
        EmptyDisplay = 17,
        OrderNotCarried = 18,
        OrderRequired = 19,
        EmptyOrderPayload = 20,
        OrderPayloadTooLarge = 21,
        NotAuthorized = 22,
        NoStanding = 23,
        ActorRoleBound = 24,
        DelegationNotMonotone = 25,
        FactUnknown = 26,
        NoAudience = 27,
        CannotReach = 28,
        NotCommitted = 29,
    }

    public sealed class ActionMismatch
    {
        public ActionMismatchKind Kind { get; }
        public Role? Role { get; }
        public RefKindSpec Expected { get; }
        public RefKindSpec Actual { get; }
        public uint? Precondition { get; }
        public uint? Slot { get; }

        private ActionMismatch(
            ActionMismatchKind kind,
            Role? role = null,
            RefKindSpec expected = null,
            RefKindSpec actual = null,
            uint? precondition = null,
            uint? slot = null)
        {
            Kind = kind;
            Role = role;
            Expected = expected;
            Actual = actual;
            Precondition = precondition;
            Slot = slot;
        }

        public static ActionMismatch UnboundRole(Role role) =>
            new ActionMismatch(ActionMismatchKind.UnboundRole, role: role);

        public static ActionMismatch UnknownRole(Role role) =>
            new ActionMismatch(ActionMismatchKind.UnknownRole, role: role);

        public static ActionMismatch DuplicateRoleBinding(Role role) =>
            new ActionMismatch(ActionMismatchKind.DuplicateRoleBinding, role: role);

        public static ActionMismatch UnknownTarget(Role role) =>
            new ActionMismatch(ActionMismatchKind.UnknownTarget, role: role);

        public static ActionMismatch TargetKindMismatch(Role role, RefKindSpec expected, RefKindSpec actual) =>
            new ActionMismatch(
                ActionMismatchKind.TargetKindMismatch,
                role: role,
                expected: expected ?? throw new ArgumentNullException(nameof(expected)),
                actual: actual ?? throw new ArgumentNullException(nameof(actual)));

        public static ActionMismatch ActorNotPresent(uint precondition) =>
            new ActionMismatch(ActionMismatchKind.ActorNotPresent, precondition: precondition);

        public static ActionMismatch TargetUnreachable(uint precondition) =>
            new ActionMismatch(ActionMismatchKind.TargetUnreachable, precondition: precondition);

        public static ActionMismatch InsufficientHolding(uint precondition) =>
            new ActionMismatch(ActionMismatchKind.InsufficientHolding, precondition: precondition);

        public static ActionMismatch SlotNotProposed(uint slot) =>
            new ActionMismatch(ActionMismatchKind.SlotNotProposed, slot: slot);

        public static ActionMismatch UnknownSlot(uint slot) =>
            new ActionMismatch(ActionMismatchKind.UnknownSlot, slot: slot);

        public static ActionMismatch DuplicateSlotProposal(uint slot) =>
            new ActionMismatch(ActionMismatchKind.DuplicateSlotProposal, slot: slot);

        public static ActionMismatch MagnitudeShapeMismatch(uint slot) =>
            new ActionMismatch(ActionMismatchKind.MagnitudeShapeMismatch, slot: slot);

        public static ActionMismatch MagnitudeOverCeiling(uint slot) =>
            new ActionMismatch(ActionMismatchKind.MagnitudeOverCeiling, slot: slot);

        public static ActionMismatch ZeroMagnitude(uint slot) =>
            new ActionMismatch(ActionMismatchKind.ZeroMagnitude, slot: slot);

        public static readonly ActionMismatch SpeechRequired =
            new ActionMismatch(ActionMismatchKind.SpeechRequired);

        public static readonly ActionMismatch SpeechNotCarried =
            new ActionMismatch(ActionMismatchKind.SpeechNotCarried);

        public static readonly ActionMismatch EmptySpeech =
            new ActionMismatch(ActionMismatchKind.EmptySpeech);

        public static readonly ActionMismatch EmptyDisplay =
            new ActionMismatch(ActionMismatchKind.EmptyDisplay);

        public static readonly ActionMismatch OrderNotCarried =
            new ActionMismatch(ActionMismatchKind.OrderNotCarried);

        public static readonly ActionMismatch OrderRequired =
            new ActionMismatch(ActionMismatchKind.OrderRequired);

        public static readonly ActionMismatch EmptyOrderPayload =
            new ActionMismatch(ActionMismatchKind.EmptyOrderPayload);

        public static readonly ActionMismatch OrderPayloadTooLarge =
            new ActionMismatch(ActionMismatchKind.OrderPayloadTooLarge);

        public static ActionMismatch NotAuthorized(uint precondition) =>
            new ActionMismatch(ActionMismatchKind.NotAuthorized, precondition: precondition);

        public static ActionMismatch NoStanding(uint precondition) =>
            new ActionMismatch(ActionMismatchKind.NoStanding, precondition: precondition);

        public static readonly ActionMismatch ActorRoleBound =
            new ActionMismatch(ActionMismatchKind.ActorRoleBound);

        public static ActionMismatch DelegationNotMonotone(uint slot) =>
            new ActionMismatch(ActionMismatchKind.DelegationNotMonotone, slot: slot);

        public static ActionMismatch FactUnknown(uint precondition) =>
            new ActionMismatch(ActionMismatchKind.FactUnknown, precondition: precondition);

        public static ActionMismatch NoAudience(uint precondition) =>
            new ActionMismatch(ActionMismatchKind.NoAudience, precondition: precondition);

        public static ActionMismatch CannotReach(uint precondition) =>
            new ActionMismatch(ActionMismatchKind.CannotReach, precondition: precondition);

        public static ActionMismatch NotCommitted(uint precondition) =>
            new ActionMismatch(ActionMismatchKind.NotCommitted, precondition: precondition);

        public override string ToString()
        {
            var parts = new List<string> { $"Kind={Kind}" };
            if (Role.HasValue) parts.Add($"Role={Role.Value}");
            if (Expected != null) parts.Add($"Expected={Expected}");
            if (Actual != null) parts.Add($"Actual={Actual}");
            if (Precondition.HasValue) parts.Add($"Precondition={Precondition.Value}");
            if (Slot.HasValue) parts.Add($"Slot={Slot.Value}");
            return $"ActionMismatch({string.Join(", ", parts)})";
        }
    }

    public abstract class PatchSite
    {
        private PatchSite() { }

        public static PatchSite Declaration(DraftHandle at) => new DeclarationSite(at);
        public static PatchSite Operation(uint at) => new OperationSite(at);

        public sealed class DeclarationSite : PatchSite
        {
            public DraftHandle At { get; }
            public DeclarationSite(DraftHandle at) { At = at; }
            public override string ToString() => $"Declaration({At})";
        }

        public sealed class OperationSite : PatchSite
        {
            public uint At { get; }
            public OperationSite(uint at) { At = at; }
            public override string ToString() => $"Operation({At})";
        }
    }

    public abstract class PatchRefKind
    {
        private PatchRefKind() { }

        public static PatchRefKind Subject(SubjectKind? kind = null) => new SubjectRefKind(kind);
        public static PatchRefKind Entity(EntityKind kind) => new EntityRefKind(kind);
        public static PatchRefKind Edge(EdgeKind kind) => new EdgeRefKind(kind);
        public static readonly PatchRefKind Affordance = new AffordanceRefKind();

        public sealed class SubjectRefKind : PatchRefKind
        {
            public SubjectKind? Kind { get; }
            public SubjectRefKind(SubjectKind? kind) { Kind = kind; }
            public override string ToString() => Kind.HasValue ? $"Subject({Kind.Value})" : "Subject";
        }

        public sealed class EntityRefKind : PatchRefKind
        {
            public EntityKind Kind { get; }
            public EntityRefKind(EntityKind kind) { Kind = kind; }
            public override string ToString() => $"Entity({Kind})";
        }

        public sealed class EdgeRefKind : PatchRefKind
        {
            public EdgeKind Kind { get; }
            public EdgeRefKind(EdgeKind kind) { Kind = kind; }
            public override string ToString() => $"Edge({Kind})";
        }

        public sealed class AffordanceRefKind : PatchRefKind
        {
            public override string ToString() => "Affordance";
        }
    }

    public abstract class PatchRefName
    {
        private PatchRefName() { }

        public static PatchRefName Subject(Ref<SubjectId> target) => new SubjectRef(target);
        public static PatchRefName Entity(Ref<EntityId> target) => new EntityRef(target);
        public static PatchRefName Edge(Ref<EdgeId> target) => new EdgeRef(target);
        public static PatchRefName Affordance(Ref<AffordanceId> target) => new AffordanceRef(target);

        public sealed class SubjectRef : PatchRefName
        {
            public Ref<SubjectId> Ref { get; }
            public SubjectRef(Ref<SubjectId> target) { Ref = target ?? throw new ArgumentNullException(nameof(target)); }
            public override string ToString() => $"Subject({Ref})";
        }

        public sealed class EntityRef : PatchRefName
        {
            public Ref<EntityId> Ref { get; }
            public EntityRef(Ref<EntityId> target) { Ref = target ?? throw new ArgumentNullException(nameof(target)); }
            public override string ToString() => $"Entity({Ref})";
        }

        public sealed class EdgeRef : PatchRefName
        {
            public Ref<EdgeId> Ref { get; }
            public EdgeRef(Ref<EdgeId> target) { Ref = target ?? throw new ArgumentNullException(nameof(target)); }
            public override string ToString() => $"Edge({Ref})";
        }

        public sealed class AffordanceRef : PatchRefName
        {
            public Ref<AffordanceId> Ref { get; }
            public AffordanceRef(Ref<AffordanceId> target) { Ref = target ?? throw new ArgumentNullException(nameof(target)); }
            public override string ToString() => $"Affordance({Ref})";
        }
    }

    public abstract class PatchReferent
    {
        private PatchReferent() { }

        public static PatchReferent Draft(DraftHandle handle) => new DraftReferent(handle);
        public static PatchReferent Canonical(PatchRefName name) => new CanonicalReferent(name);

        public sealed class DraftReferent : PatchReferent
        {
            public DraftHandle Handle { get; }
            public DraftReferent(DraftHandle handle) { Handle = handle; }
            public override string ToString() => $"Draft({Handle})";
        }

        public sealed class CanonicalReferent : PatchReferent
        {
            public PatchRefName Name { get; }
            public CanonicalReferent(PatchRefName name) { Name = name ?? throw new ArgumentNullException(nameof(name)); }
            public override string ToString() => $"Canonical({Name})";
        }
    }

    public sealed class PatchMismatch
    {
        public string Kind { get; }
        public DraftHandle? Handle { get; }
        public uint? Position { get; }
        public uint? Operation { get; }
        public PatchSite Site { get; }
        public Role? Role { get; }
        public uint? Slot { get; }
        public uint? Band { get; }
        public PatchReferent Referent { get; }
        public PatchReferent Resource { get; }
        public PatchRefKind Expected { get; }
        public PatchRefKind Actual { get; }
        public string DetailJson { get; }

        public PatchMismatch(
            string kind,
            DraftHandle? handle = null,
            uint? position = null,
            uint? operation = null,
            PatchSite site = null,
            Role? role = null,
            uint? slot = null,
            uint? band = null,
            PatchReferent referent = null,
            PatchReferent resource = null,
            PatchRefKind expected = null,
            PatchRefKind actual = null,
            string detailJson = null)
        {
            Kind = kind ?? throw new ArgumentNullException(nameof(kind));
            Handle = handle;
            Position = position;
            Operation = operation;
            Site = site;
            Role = role;
            Slot = slot;
            Band = band;
            Referent = referent;
            Resource = resource;
            Expected = expected;
            Actual = actual;
            DetailJson = detailJson ?? "{}";
        }

        public override string ToString()
        {
            var parts = new List<string> { $"Kind={Kind}" };
            if (Handle.HasValue) parts.Add($"Handle={Handle.Value}");
            if (Position.HasValue) parts.Add($"Position={Position.Value}");
            if (Operation.HasValue) parts.Add($"Operation={Operation.Value}");
            if (Site != null) parts.Add($"Site={Site}");
            if (Role.HasValue) parts.Add($"Role={Role.Value}");
            if (Slot.HasValue) parts.Add($"Slot={Slot.Value}");
            if (Band.HasValue) parts.Add($"Band={Band.Value}");
            if (Referent != null) parts.Add($"Referent={Referent}");
            if (Resource != null) parts.Add($"Resource={Resource}");
            if (Expected != null) parts.Add($"Expected={Expected}");
            if (Actual != null) parts.Add($"Actual={Actual}");
            if (!string.IsNullOrEmpty(DetailJson) && DetailJson != "{}") parts.Add($"Detail={DetailJson}");
            return $"PatchMismatch({string.Join(", ", parts)})";
        }
    }

    public sealed class CreationReceipt
    {
        public CommandId CommandId { get; }
        public WorldId WorldId { get; }
        public string ResultingStateDigest { get; }
        public string CommitDigest { get; }

        public CreationReceipt(
            CommandId commandId,
            WorldId worldId,
            string resultingStateDigest,
            string commitDigest)
        {
            CommandId = commandId;
            WorldId = worldId;
            ResultingStateDigest = resultingStateDigest ?? throw new ArgumentNullException(nameof(resultingStateDigest));
            CommitDigest = commitDigest ?? throw new ArgumentNullException(nameof(commitDigest));
        }
    }

    public sealed class SubmitReceipt
    {
        public CommandId CommandId { get; }
        public ulong ResultingRevision { get; }
        public string ResultingStateDigest { get; }
        public string CommitDigest { get; }
        public EventId? EventId { get; }
        public string OrderPayloadDigest { get; }

        public SubmitReceipt(
            CommandId commandId,
            ulong resultingRevision,
            string resultingStateDigest,
            string commitDigest,
            EventId? eventId = null,
            string orderPayloadDigest = null)
        {
            CommandId = commandId;
            ResultingRevision = resultingRevision;
            ResultingStateDigest = resultingStateDigest ?? throw new ArgumentNullException(nameof(resultingStateDigest));
            CommitDigest = commitDigest ?? throw new ArgumentNullException(nameof(commitDigest));
            EventId = eventId;
            OrderPayloadDigest = orderPayloadDigest;
        }
    }

    public sealed class HeadSnapshot
    {
        public WorldId WorldId { get; }
        public ulong Revision { get; }
        public FictionalMinutes Now { get; }
        public string StateDigest { get; }
        public string LastCommitDigest { get; }
        public ulong TimeAdvanceCount { get; }

        public HeadSnapshot(
            WorldId worldId,
            ulong revision,
            FictionalMinutes now,
            string stateDigest,
            string lastCommitDigest = null,
            ulong timeAdvanceCount = 0UL)
        {
            WorldId = worldId;
            Revision = revision;
            Now = now;
            StateDigest = stateDigest ?? throw new ArgumentNullException(nameof(stateDigest));
            LastCommitDigest = lastCommitDigest;
            TimeAdvanceCount = timeAdvanceCount;
        }
    }

    public sealed class ObserverAffordance
    {
        public AffordanceId Id { get; }
        public AffordanceKindName Kind { get; }
        public IReadOnlyList<RoleSpec> Roles { get; }
        public bool CarriesSpeech { get; }
        public bool CarriesOrder { get; }
        public VerseRenderPath? RenderPath { get; }

        public ObserverAffordance(
            AffordanceId id,
            AffordanceKindName kind,
            IReadOnlyList<RoleSpec> roles,
            bool carriesSpeech,
            bool carriesOrder,
            VerseRenderPath? renderPath = null)
        {
            Id = id;
            Kind = kind;
            Roles = roles ?? Array.Empty<RoleSpec>();
            CarriesSpeech = carriesSpeech;
            CarriesOrder = carriesOrder;
            RenderPath = renderPath;
        }
    }

    public sealed class RouteView
    {
        public EdgeId Id { get; }
        public string Label { get; }
        public EntityId From { get; }
        public EntityId To { get; }
        public AccessKind Access { get; }
        public Cost Cost { get; }
        public bool Open { get; }

        public RouteView(
            EdgeId id,
            string label,
            EntityId from,
            EntityId to,
            AccessKind access,
            Cost cost,
            bool open)
        {
            Id = id;
            Label = label ?? throw new ArgumentNullException(nameof(label));
            From = from;
            To = to;
            Access = access ?? throw new ArgumentNullException(nameof(access));
            Cost = cost;
            Open = open;
        }
    }

    public sealed class ChannelView
    {
        public EntityId Id { get; }
        public ChannelReach Reach { get; }
        public SubjectId? Controller { get; }

        public ChannelView(EntityId id, ChannelReach reach, SubjectId? controller = null)
        {
            Id = id;
            Reach = reach ?? throw new ArgumentNullException(nameof(reach));
            Controller = controller;
        }
    }

    public sealed class HoldingView
    {
        public EntityId Resource { get; }
        public Quantity Quantity { get; }

        public HoldingView(EntityId resource, Quantity quantity)
        {
            Resource = resource;
            Quantity = quantity;
        }
    }

    public sealed class AuthorityGrantView
    {
        public AuthorityKindName Kind { get; }
        public AuthorityTarget Over { get; }

        public AuthorityGrantView(AuthorityKindName kind, AuthorityTarget over)
        {
            Kind = kind;
            Over = over ?? throw new ArgumentNullException(nameof(over));
        }
    }

    public sealed class OfficeView
    {
        public SubjectId Institution { get; }
        public OfficeName Office { get; }
        public SubjectId? Incumbent { get; }
        public IReadOnlyList<AuthorityGrantView> Authority { get; }

        public OfficeView(
            SubjectId institution,
            OfficeName office,
            SubjectId? incumbent,
            IReadOnlyList<AuthorityGrantView> authority)
        {
            Institution = institution;
            Office = office;
            Incumbent = incumbent;
            Authority = authority ?? Array.Empty<AuthorityGrantView>();
        }
    }

    public sealed class ForumView
    {
        public GrievanceKindName Grievance { get; }
        public SubjectId Forum { get; }

        public ForumView(GrievanceKindName grievance, SubjectId forum)
        {
            Grievance = grievance;
            Forum = forum;
        }
    }

    public sealed class CommitmentView
    {
        public CommitmentKey Key { get; }
        public CommitmentKind Kind { get; }
        public SubjectId? Counterparty { get; }
        public FictionalMinutes Due { get; }
        public TickMinutes? Period { get; }
        public Statement Statement { get; }
        public bool PastDue { get; }

        public CommitmentView(
            CommitmentKey key,
            CommitmentKind kind,
            SubjectId? counterparty,
            FictionalMinutes due,
            TickMinutes? period,
            Statement statement,
            bool pastDue)
        {
            Key = key;
            Kind = kind;
            Counterparty = counterparty;
            Due = due;
            Period = period;
            Statement = statement;
            PastDue = pastDue;
        }
    }

    public sealed class FavorView
    {
        public SubjectId Promisor { get; }
        public CommitmentKey Key { get; }
        public CommitmentKind Kind { get; }
        public FictionalMinutes Due { get; }
        public TickMinutes? Period { get; }
        public Statement Statement { get; }
        public bool PastDue { get; }

        public FavorView(
            SubjectId promisor,
            CommitmentKey key,
            CommitmentKind kind,
            FictionalMinutes due,
            TickMinutes? period,
            Statement statement,
            bool pastDue)
        {
            Promisor = promisor;
            Key = key;
            Kind = kind;
            Due = due;
            Period = period;
            Statement = statement;
            PastDue = pastDue;
        }
    }

    public sealed class PressureView
    {
        public PressureSource Source { get; }
        public PressureMagnitude Magnitude { get; }

        public PressureView(PressureSource source, PressureMagnitude magnitude)
        {
            Source = source ?? throw new ArgumentNullException(nameof(source));
            Magnitude = magnitude;
        }
    }

    public abstract class FactStandingView
    {
        private FactStandingView() { }

        public static readonly FactStandingView Canonical = new CanonicalStanding();
        public static FactStandingView Claimed(SubjectId by) => new ClaimedStanding(by);
        public static readonly FactStandingView Ruled = new RuledStanding();

        public sealed class CanonicalStanding : FactStandingView { }

        public sealed class ClaimedStanding : FactStandingView
        {
            public SubjectId By { get; }
            public ClaimedStanding(SubjectId by) { By = by; }
        }

        public sealed class RuledStanding : FactStandingView { }
    }

    public abstract class KnowledgeSourceView
    {
        private KnowledgeSourceView() { }

        public static readonly KnowledgeSourceView Witnessed = new WitnessedSource();
        public static KnowledgeSourceView Told(SubjectId by, EntityId? via = null) => new ToldSource(by, via);
        public static KnowledgeSourceView Seen(SubjectId by) => new SeenSource(by);
        public static readonly KnowledgeSourceView Evidenced = new EvidencedSource();

        public sealed class WitnessedSource : KnowledgeSourceView { }

        public sealed class ToldSource : KnowledgeSourceView
        {
            public SubjectId By { get; }
            public EntityId? Via { get; }
            public ToldSource(SubjectId by, EntityId? via) { By = by; Via = via; }
        }

        public sealed class SeenSource : KnowledgeSourceView
        {
            public SubjectId By { get; }
            public SeenSource(SubjectId by) { By = by; }
        }

        public sealed class EvidencedSource : KnowledgeSourceView { }
    }

    public sealed class KnowledgeView
    {
        public EntityId Fact { get; }
        public ImportKey? ImportKey { get; }
        public Statement Statement { get; }
        public FactStandingView Standing { get; }
        public Confidence Confidence { get; }
        public KnowledgeSourceView Source { get; }
        public ulong? MintedAt { get; }
        public ulong AcquiredAt { get; }

        public KnowledgeView(
            EntityId fact,
            ImportKey? importKey,
            Statement statement,
            FactStandingView standing,
            Confidence confidence,
            KnowledgeSourceView source,
            ulong? mintedAt,
            ulong acquiredAt)
        {
            Fact = fact;
            ImportKey = importKey;
            Statement = statement;
            Standing = standing ?? throw new ArgumentNullException(nameof(standing));
            Confidence = confidence;
            Source = source ?? throw new ArgumentNullException(nameof(source));
            MintedAt = mintedAt;
            AcquiredAt = acquiredAt;
        }
    }

    public sealed class ObserverSnapshot
    {
        public WorldId WorldId { get; }
        public ulong Revision { get; }
        public FictionalMinutes Now { get; }
        public string StateDigest { get; }
        public SubjectId SubjectId { get; }
        public string Label { get; }
        public SubjectKind Kind { get; }
        public ImportKey? ImportKey { get; }
        public bool Retired { get; }
        public EntityId? Position { get; }
        public ulong? LastActedAt { get; }
        public IReadOnlyList<ObserverAffordance> Affordances { get; }
        public IReadOnlyList<RouteView> Routes { get; }
        public IReadOnlyList<ChannelView> Controls { get; }
        public IReadOnlyList<HoldingView> Holdings { get; }
        public IReadOnlyList<DependencyTarget> Dependencies { get; }
        public IReadOnlyList<AuthorityGrantView> Authority { get; }
        public IReadOnlyList<OfficeView> OfficesHeld { get; }
        public IReadOnlyList<OfficeView> OfficesGranted { get; }
        public IReadOnlyList<ForumView> Redress { get; }
        public IReadOnlyList<CommitmentView> CommitmentsOwedBySelf { get; }
        public IReadOnlyList<FavorView> FavorsOwedToSelf { get; }
        public IReadOnlyList<PressureView> Pressures { get; }
        public IReadOnlyList<KnowledgeView> Knowledge { get; }

        public ObserverSnapshot(
            WorldId worldId,
            ulong revision,
            FictionalMinutes now,
            string stateDigest,
            SubjectId subjectId,
            string label,
            SubjectKind kind,
            ImportKey? importKey,
            bool retired,
            EntityId? position,
            ulong? lastActedAt,
            IReadOnlyList<ObserverAffordance> affordances,
            IReadOnlyList<RouteView> routes,
            IReadOnlyList<ChannelView> controls,
            IReadOnlyList<HoldingView> holdings,
            IReadOnlyList<DependencyTarget> dependencies,
            IReadOnlyList<AuthorityGrantView> authority,
            IReadOnlyList<OfficeView> officesHeld,
            IReadOnlyList<OfficeView> officesGranted,
            IReadOnlyList<ForumView> redress,
            IReadOnlyList<CommitmentView> commitmentsOwedBySelf,
            IReadOnlyList<FavorView> favorsOwedToSelf,
            IReadOnlyList<PressureView> pressures,
            IReadOnlyList<KnowledgeView> knowledge)
        {
            WorldId = worldId;
            Revision = revision;
            Now = now;
            StateDigest = stateDigest ?? throw new ArgumentNullException(nameof(stateDigest));
            SubjectId = subjectId;
            Label = label ?? throw new ArgumentNullException(nameof(label));
            Kind = kind;
            ImportKey = importKey;
            Retired = retired;
            Position = position;
            LastActedAt = lastActedAt;
            Affordances = affordances ?? Array.Empty<ObserverAffordance>();
            Routes = routes ?? Array.Empty<RouteView>();
            Controls = controls ?? Array.Empty<ChannelView>();
            Holdings = holdings ?? Array.Empty<HoldingView>();
            Dependencies = dependencies ?? Array.Empty<DependencyTarget>();
            Authority = authority ?? Array.Empty<AuthorityGrantView>();
            OfficesHeld = officesHeld ?? Array.Empty<OfficeView>();
            OfficesGranted = officesGranted ?? Array.Empty<OfficeView>();
            Redress = redress ?? Array.Empty<ForumView>();
            CommitmentsOwedBySelf = commitmentsOwedBySelf ?? Array.Empty<CommitmentView>();
            FavorsOwedToSelf = favorsOwedToSelf ?? Array.Empty<FavorView>();
            Pressures = pressures ?? Array.Empty<PressureView>();
            Knowledge = knowledge ?? Array.Empty<KnowledgeView>();
        }
    }

    public sealed class DeltaBatch
    {
        public IReadOnlyList<CommitDelta> Commits { get; }
        public ulong NextRevision { get; }
        public bool HasMore { get; }

        public DeltaBatch(IReadOnlyList<CommitDelta> commits, ulong nextRevision, bool hasMore)
        {
            Commits = commits ?? Array.Empty<CommitDelta>();
            NextRevision = nextRevision;
            HasMore = hasMore;
        }
    }

    public sealed class CommitDelta
    {
        public ulong Revision { get; }
        public WorldId WorldId { get; }
        public string StateDigest { get; }
        public string CommitDigest { get; }
        public CommitEffect Effect { get; }

        public CommitDelta(
            ulong revision,
            WorldId worldId,
            string stateDigest,
            string commitDigest,
            CommitEffect effect)
        {
            Revision = revision;
            WorldId = worldId;
            StateDigest = stateDigest ?? throw new ArgumentNullException(nameof(stateDigest));
            CommitDigest = commitDigest ?? throw new ArgumentNullException(nameof(commitDigest));
            Effect = effect ?? throw new ArgumentNullException(nameof(effect));
        }
    }

    public abstract class CommitEffect
    {
        private CommitEffect() { }

        public sealed class WorldCreatedEffect : CommitEffect
        {
            public PrincipalId Owner { get; }
            public string Title { get; }
            public ResolvedPatch Resolved { get; }

            public WorldCreatedEffect(PrincipalId owner, string title, ResolvedPatch resolved)
            {
                Owner = owner;
                Title = title ?? throw new ArgumentNullException(nameof(title));
                Resolved = resolved ?? throw new ArgumentNullException(nameof(resolved));
            }
        }

        public sealed class PatchAdmittedEffect : CommitEffect
        {
            public ResolvedPatch Resolved { get; }

            public PatchAdmittedEffect(ResolvedPatch resolved)
            {
                Resolved = resolved ?? throw new ArgumentNullException(nameof(resolved));
            }
        }

        public sealed class ActedEffect : CommitEffect
        {
            public SubjectId Actor { get; }
            public AffordanceId Affordance { get; }
            public AffordanceKindName? AffordanceKind { get; }
            public EventId EventId { get; }
            public uint Band { get; }
            public EntityId? Speech { get; }
            public EntityId? Display { get; }
            public string OrderPayloadDigest { get; }
            public InvocationView Invocation { get; }
            public IReadOnlyList<ResolvedOp> Effects { get; }

            public ActedEffect(
                SubjectId actor,
                AffordanceId affordance,
                AffordanceKindName? affordanceKind,
                EventId eventId,
                uint band,
                EntityId? speech,
                EntityId? display,
                string orderPayloadDigest,
                InvocationView invocation,
                IReadOnlyList<ResolvedOp> effects)
            {
                Actor = actor;
                Affordance = affordance;
                AffordanceKind = affordanceKind;
                EventId = eventId;
                Band = band;
                Speech = speech;
                Display = display;
                OrderPayloadDigest = orderPayloadDigest;
                Invocation = invocation ?? throw new ArgumentNullException(nameof(invocation));
                Effects = effects ?? Array.Empty<ResolvedOp>();
            }
        }

        public sealed class TimeAdvancedEffect : CommitEffect
        {
            public uint Minutes { get; }
            public FictionalMinutes To { get; }
            public IReadOnlyList<RoutineFulfilled> Fulfilled { get; }
            public IReadOnlyList<PressureWritten> Pressed { get; }

            public TimeAdvancedEffect(
                uint minutes,
                FictionalMinutes to,
                IReadOnlyList<RoutineFulfilled> fulfilled,
                IReadOnlyList<PressureWritten> pressed)
            {
                Minutes = minutes;
                To = to;
                Fulfilled = fulfilled ?? Array.Empty<RoutineFulfilled>();
                Pressed = pressed ?? Array.Empty<PressureWritten>();
            }
        }
    }

    public sealed class InvocationView
    {
        public AffordanceId Affordance { get; }
        public IReadOnlyList<RoleBinding> Bindings { get; }
        public IReadOnlyList<ProposedEffect> Proposed { get; }
        public Statement? Speech { get; }
        public Statement? Display { get; }
        public byte[] OrderPayload { get; }

        public InvocationView(
            AffordanceId affordance,
            IReadOnlyList<RoleBinding> bindings,
            IReadOnlyList<ProposedEffect> proposed,
            Statement? speech,
            Statement? display,
            byte[] orderPayload)
        {
            Affordance = affordance;
            Bindings = bindings ?? Array.Empty<RoleBinding>();
            Proposed = proposed ?? Array.Empty<ProposedEffect>();
            Speech = speech;
            Display = display;
            OrderPayload = orderPayload;
        }
    }

    public sealed class RoutineFulfilled
    {
        public SubjectId Subject { get; }
        public CommitmentKey Key { get; }
        public FictionalMinutes NextDue { get; }

        public RoutineFulfilled(SubjectId subject, CommitmentKey key, FictionalMinutes nextDue)
        {
            Subject = subject;
            Key = key;
            NextDue = nextDue;
        }
    }

    public sealed class PressureWritten
    {
        public SubjectId Target { get; }
        public PressureSource Source { get; }
        public PressureMagnitude Magnitude { get; }

        public PressureWritten(SubjectId target, PressureSource source, PressureMagnitude magnitude)
        {
            Target = target;
            Source = source ?? throw new ArgumentNullException(nameof(source));
            Magnitude = magnitude;
        }
    }

    public sealed class ResolvedPatch
    {
        public IReadOnlyList<ResolvedSubject> Subjects { get; }
        public IReadOnlyList<ResolvedEntity> Entities { get; }
        public IReadOnlyList<ResolvedRoute> Routes { get; }
        public IReadOnlyList<ResolvedAffordance> Affordances { get; }
        public IReadOnlyList<ResolvedFact> Facts { get; }
        public IReadOnlyList<ResolvedChannel> Channels { get; }
        public IReadOnlyList<ResolvedOp> Operations { get; }

        public ResolvedPatch(
            IReadOnlyList<ResolvedSubject> subjects,
            IReadOnlyList<ResolvedEntity> entities,
            IReadOnlyList<ResolvedRoute> routes,
            IReadOnlyList<ResolvedAffordance> affordances,
            IReadOnlyList<ResolvedFact> facts,
            IReadOnlyList<ResolvedChannel> channels,
            IReadOnlyList<ResolvedOp> operations)
        {
            Subjects = subjects ?? Array.Empty<ResolvedSubject>();
            Entities = entities ?? Array.Empty<ResolvedEntity>();
            Routes = routes ?? Array.Empty<ResolvedRoute>();
            Affordances = affordances ?? Array.Empty<ResolvedAffordance>();
            Facts = facts ?? Array.Empty<ResolvedFact>();
            Channels = channels ?? Array.Empty<ResolvedChannel>();
            Operations = operations ?? Array.Empty<ResolvedOp>();
        }
    }

    public sealed class ResolvedSubject
    {
        public SubjectId SubjectId { get; }
        public string Label { get; }
        public SubjectKind Kind { get; }
        public ImportKey? ImportKey { get; }
        public IReadOnlyList<AffordanceId> Affordances { get; }
        public EntityId? Position { get; }

        public ResolvedSubject(
            SubjectId subjectId,
            string label,
            SubjectKind kind,
            ImportKey? importKey,
            IReadOnlyList<AffordanceId> affordances,
            EntityId? position)
        {
            SubjectId = subjectId;
            Label = label ?? throw new ArgumentNullException(nameof(label));
            Kind = kind;
            ImportKey = importKey;
            Affordances = affordances ?? Array.Empty<AffordanceId>();
            Position = position;
        }
    }

    public sealed class ResolvedEntity
    {
        public EntityId EntityId { get; }
        public string Label { get; }
        public EntityKind Kind { get; }
        public EntityId? Container { get; }
        public ImportKey? ImportKey { get; }

        public ResolvedEntity(
            EntityId entityId,
            string label,
            EntityKind kind,
            EntityId? container,
            ImportKey? importKey)
        {
            EntityId = entityId;
            Label = label ?? throw new ArgumentNullException(nameof(label));
            Kind = kind;
            Container = container;
            ImportKey = importKey;
        }
    }

    public sealed class ResolvedRoute
    {
        public EdgeId EdgeId { get; }
        public string Label { get; }
        public EntityId From { get; }
        public EntityId To { get; }
        public AccessKind Access { get; }
        public Cost Cost { get; }
        public bool Open { get; }

        public ResolvedRoute(
            EdgeId edgeId,
            string label,
            EntityId from,
            EntityId to,
            AccessKind access,
            Cost cost,
            bool open)
        {
            EdgeId = edgeId;
            Label = label ?? throw new ArgumentNullException(nameof(label));
            From = from;
            To = to;
            Access = access ?? throw new ArgumentNullException(nameof(access));
            Cost = cost;
            Open = open;
        }
    }

    public sealed class ResolvedAffordance
    {
        public AffordanceId AffordanceId { get; }
        public AffordanceKindName Kind { get; }
        public bool CarriesSpeech { get; }
        public bool CarriesOrder { get; }

        public ResolvedAffordance(
            AffordanceId affordanceId,
            AffordanceKindName kind,
            bool carriesSpeech,
            bool carriesOrder)
        {
            AffordanceId = affordanceId;
            Kind = kind;
            CarriesSpeech = carriesSpeech;
            CarriesOrder = carriesOrder;
        }
    }

    public sealed class ResolvedFact
    {
        public EntityId EntityId { get; }
        public string Label { get; }
        public ImportKey? ImportKey { get; }
        public Statement Statement { get; }
        public FactStandingView Standing { get; }

        public ResolvedFact(
            EntityId entityId,
            string label,
            ImportKey? importKey,
            Statement statement,
            FactStandingView standing)
        {
            EntityId = entityId;
            Label = label ?? throw new ArgumentNullException(nameof(label));
            ImportKey = importKey;
            Statement = statement;
            Standing = standing ?? throw new ArgumentNullException(nameof(standing));
        }
    }

    public sealed class ResolvedChannel
    {
        public EntityId EntityId { get; }
        public string Label { get; }
        public ChannelReach Reach { get; }
        public SubjectId? Controller { get; }

        public ResolvedChannel(
            EntityId entityId,
            string label,
            ChannelReach reach,
            SubjectId? controller)
        {
            EntityId = entityId;
            Label = label ?? throw new ArgumentNullException(nameof(label));
            Reach = reach ?? throw new ArgumentNullException(nameof(reach));
            Controller = controller;
        }
    }

    public abstract class ResolvedOp
    {
        private ResolvedOp() { }

        public sealed class RelocateOp : ResolvedOp
        {
            public SubjectId SubjectId { get; }
            public EdgeId EdgeId { get; }
            public RelocateOp(SubjectId subjectId, EdgeId edgeId) { SubjectId = subjectId; EdgeId = edgeId; }
        }

        public sealed class OpenRouteOp : ResolvedOp
        {
            public EdgeId EdgeId { get; }
            public OpenRouteOp(EdgeId edgeId) { EdgeId = edgeId; }
        }

        public sealed class CloseRouteOp : ResolvedOp
        {
            public EdgeId EdgeId { get; }
            public CloseRouteOp(EdgeId edgeId) { EdgeId = edgeId; }
        }

        public sealed class AlterCostOp : ResolvedOp
        {
            public EdgeId EdgeId { get; }
            public Cost Cost { get; }
            public AlterCostOp(EdgeId edgeId, Cost cost) { EdgeId = edgeId; Cost = cost; }
        }

        public sealed class TransferOp : ResolvedOp
        {
            public SubjectId From { get; }
            public SubjectId To { get; }
            public EntityId Resource { get; }
            public Quantity Qty { get; }

            public TransferOp(SubjectId from, SubjectId to, EntityId resource, Quantity qty)
            {
                From = from;
                To = to;
                Resource = resource;
                Qty = qty;
            }
        }

        public sealed class TransformOp : ResolvedOp
        {
            public SubjectId Holder { get; }
            public EntityId FromResource { get; }
            public EntityId IntoResource { get; }
            public Quantity Qty { get; }

            public TransformOp(SubjectId holder, EntityId fromResource, EntityId intoResource, Quantity qty)
            {
                Holder = holder;
                FromResource = fromResource;
                IntoResource = intoResource;
                Qty = qty;
            }
        }

        public sealed class ConsumeOp : ResolvedOp
        {
            public SubjectId Holder { get; }
            public EntityId Resource { get; }
            public Quantity Qty { get; }

            public ConsumeOp(SubjectId holder, EntityId resource, Quantity qty)
            {
                Holder = holder;
                Resource = resource;
                Qty = qty;
            }
        }

        public sealed class AdmitOp : ResolvedOp
        {
            public SubjectId Holder { get; }
            public EntityId Resource { get; }
            public Quantity Qty { get; }

            public AdmitOp(SubjectId holder, EntityId resource, Quantity qty)
            {
                Holder = holder;
                Resource = resource;
                Qty = qty;
            }
        }

        public sealed class MintOp : ResolvedOp
        {
            public SubjectId Holder { get; }
            public EntityId Resource { get; }
            public Quantity Qty { get; }

            public MintOp(SubjectId holder, EntityId resource, Quantity qty)
            {
                Holder = holder;
                Resource = resource;
                Qty = qty;
            }
        }

        public sealed class BindOp : ResolvedOp
        {
            public SubjectId Subject { get; }
            public DependencyTarget Target { get; }

            public BindOp(SubjectId subject, DependencyTarget target)
            {
                Subject = subject;
                Target = target ?? throw new ArgumentNullException(nameof(target));
            }
        }

        public sealed class ReleaseOp : ResolvedOp
        {
            public SubjectId Subject { get; }
            public DependencyTarget Target { get; }

            public ReleaseOp(SubjectId subject, DependencyTarget target)
            {
                Subject = subject;
                Target = target ?? throw new ArgumentNullException(nameof(target));
            }
        }

        public sealed class GrantAuthorityOp : ResolvedOp
        {
            public SubjectId Holder { get; }
            public AuthorityGrantView Grant { get; }

            public GrantAuthorityOp(SubjectId holder, AuthorityGrantView grant)
            {
                Holder = holder;
                Grant = grant ?? throw new ArgumentNullException(nameof(grant));
            }
        }

        public sealed class RevokeAuthorityOp : ResolvedOp
        {
            public SubjectId Holder { get; }
            public AuthorityGrantView Grant { get; }

            public RevokeAuthorityOp(SubjectId holder, AuthorityGrantView grant)
            {
                Holder = holder;
                Grant = grant ?? throw new ArgumentNullException(nameof(grant));
            }
        }

        public sealed class OpenOfficeOp : ResolvedOp
        {
            public SubjectId Institution { get; }
            public OfficeName Office { get; }
            public IReadOnlyList<AuthorityKindName> Delegated { get; }

            public OpenOfficeOp(SubjectId institution, OfficeName office, IReadOnlyList<AuthorityKindName> delegated)
            {
                Institution = institution;
                Office = office;
                Delegated = delegated ?? Array.Empty<AuthorityKindName>();
            }
        }

        public sealed class CloseOfficeOp : ResolvedOp
        {
            public SubjectId Institution { get; }
            public OfficeName Office { get; }

            public CloseOfficeOp(SubjectId institution, OfficeName office)
            {
                Institution = institution;
                Office = office;
            }
        }

        public sealed class InstallIncumbentOp : ResolvedOp
        {
            public SubjectId Institution { get; }
            public OfficeName Office { get; }
            public SubjectId Incumbent { get; }

            public InstallIncumbentOp(SubjectId institution, OfficeName office, SubjectId incumbent)
            {
                Institution = institution;
                Office = office;
                Incumbent = incumbent;
            }
        }

        public sealed class VacateOfficeOp : ResolvedOp
        {
            public SubjectId Institution { get; }
            public OfficeName Office { get; }

            public VacateOfficeOp(SubjectId institution, OfficeName office)
            {
                Institution = institution;
                Office = office;
            }
        }

        public sealed class OpenForumOp : ResolvedOp
        {
            public GrievanceKindName Grievance { get; }
            public SubjectId Forum { get; }
            public AuthorityTarget Standing { get; }

            public OpenForumOp(GrievanceKindName grievance, SubjectId forum, AuthorityTarget standing)
            {
                Grievance = grievance;
                Forum = forum;
                Standing = standing ?? throw new ArgumentNullException(nameof(standing));
            }
        }

        public sealed class CloseForumOp : ResolvedOp
        {
            public GrievanceKindName Grievance { get; }
            public CloseForumOp(GrievanceKindName grievance) { Grievance = grievance; }
        }

        public sealed class AcquireKnowledgeOp : ResolvedOp
        {
            public SubjectId Subject { get; }
            public EntityId Fact { get; }
            public AuthoredSource Source { get; }
            public Confidence Confidence { get; }

            public AcquireKnowledgeOp(SubjectId subject, EntityId fact, AuthoredSource source, Confidence confidence)
            {
                Subject = subject;
                Fact = fact;
                Source = source ?? throw new ArgumentNullException(nameof(source));
                Confidence = confidence;
            }
        }

        public sealed class CommunicateOp : ResolvedOp
        {
            public SubjectId Speaker { get; }
            public EntityId Fact { get; }
            public Audience To { get; }

            public CommunicateOp(SubjectId speaker, EntityId fact, Audience to)
            {
                Speaker = speaker;
                Fact = fact;
                To = to ?? throw new ArgumentNullException(nameof(to));
            }
        }

        public sealed class DisplayOp : ResolvedOp
        {
            public SubjectId Actor { get; }
            public EntityId Fact { get; }

            public DisplayOp(SubjectId actor, EntityId fact)
            {
                Actor = actor;
                Fact = fact;
            }
        }

        public sealed class WitnessOp : ResolvedOp
        {
            public EntityId Fact { get; }
            public EntityId Place { get; }
            public Confidence Confidence { get; }

            public WitnessOp(EntityId fact, EntityId place, Confidence confidence)
            {
                Fact = fact;
                Place = place;
                Confidence = confidence;
            }
        }

        public sealed class ForgetOp : ResolvedOp
        {
            public SubjectId Subject { get; }
            public EntityId Fact { get; }

            public ForgetOp(SubjectId subject, EntityId fact)
            {
                Subject = subject;
                Fact = fact;
            }
        }

        public sealed class SetReachOp : ResolvedOp
        {
            public EntityId Channel { get; }
            public ChannelReach Reach { get; }

            public SetReachOp(EntityId channel, ChannelReach reach)
            {
                Channel = channel;
                Reach = reach ?? throw new ArgumentNullException(nameof(reach));
            }
        }

        public sealed class SetControllerOp : ResolvedOp
        {
            public EntityId Channel { get; }
            public SubjectId? Controller { get; }

            public SetControllerOp(EntityId channel, SubjectId? controller)
            {
                Channel = channel;
                Controller = controller;
            }
        }

        public sealed class AssertClaimOp : ResolvedOp
        {
            public EntityId Fact { get; }
            public Statement Statement { get; }
            public SubjectId By { get; }

            public AssertClaimOp(EntityId fact, Statement statement, SubjectId by)
            {
                Fact = fact;
                Statement = statement;
                By = by;
            }
        }

        public sealed class CreateCommitmentOp : ResolvedOp
        {
            public SubjectId Subject { get; }
            public CommitmentKey Key { get; }
            public CommitmentKind Kind { get; }
            public SubjectId? Counterparty { get; }
            public FictionalMinutes Due { get; }
            public TickMinutes? Period { get; }
            public Statement Statement { get; }
            public ulong? CreatedAtRevision { get; }

            public CreateCommitmentOp(
                SubjectId subject,
                CommitmentKey key,
                CommitmentKind kind,
                SubjectId? counterparty,
                FictionalMinutes due,
                TickMinutes? period,
                Statement statement,
                ulong? createdAtRevision = null)
            {
                Subject = subject;
                Key = key;
                Kind = kind;
                Counterparty = counterparty;
                Due = due;
                Period = period;
                Statement = statement;
                CreatedAtRevision = createdAtRevision;
            }
        }

        public sealed class DischargeCommitmentOp : ResolvedOp
        {
            public SubjectId Subject { get; }
            public CommitmentKey Key { get; }

            public DischargeCommitmentOp(SubjectId subject, CommitmentKey key)
            {
                Subject = subject;
                Key = key;
            }
        }

        public sealed class AdvancePressureOp : ResolvedOp
        {
            public PressureSource Source { get; }
            public SubjectId Target { get; }
            public PressureMagnitude By { get; }

            public AdvancePressureOp(PressureSource source, SubjectId target, PressureMagnitude by)
            {
                Source = source ?? throw new ArgumentNullException(nameof(source));
                Target = target;
                By = by;
            }
        }

        public sealed class ReducePressureOp : ResolvedOp
        {
            public PressureSource Source { get; }
            public SubjectId Target { get; }
            public PressureMagnitude By { get; }

            public ReducePressureOp(PressureSource source, SubjectId target, PressureMagnitude by)
            {
                Source = source ?? throw new ArgumentNullException(nameof(source));
                Target = target;
                By = by;
            }
        }

        public sealed class ResolvePressureOp : ResolvedOp
        {
            public PressureSource Source { get; }
            public SubjectId Target { get; }

            public ResolvePressureOp(PressureSource source, SubjectId target)
            {
                Source = source ?? throw new ArgumentNullException(nameof(source));
                Target = target;
            }
        }

        public sealed class RetireOp : ResolvedOp
        {
            public SubjectId Subject { get; }
            public RetireOp(SubjectId subject) { Subject = subject; }
        }

        public sealed class GrantAffordanceOp : ResolvedOp
        {
            public SubjectId Subject { get; }
            public AffordanceId Affordance { get; }

            public GrantAffordanceOp(SubjectId subject, AffordanceId affordance)
            {
                Subject = subject;
                Affordance = affordance;
            }
        }

        public sealed class RevokeAffordanceOp : ResolvedOp
        {
            public SubjectId Subject { get; }
            public AffordanceId Affordance { get; }

            public RevokeAffordanceOp(SubjectId subject, AffordanceId affordance)
            {
                Subject = subject;
                Affordance = affordance;
            }
        }
    }

    public sealed class ArchivedDischargedCommitment
    {
        public SubjectId Subject { get; }
        public CommitmentKey Key { get; }
        public Statement Statement { get; }

        public ArchivedDischargedCommitment(SubjectId subject, CommitmentKey key, Statement statement)
        {
            Subject = subject;
            Key = key;
            Statement = statement;
        }
    }

    public sealed class ArchivedOrderAct
    {
        public ulong Revision { get; }
        public SubjectId Actor { get; }
        public AffordanceId Affordance { get; }
        public byte[] OrderPayload { get; }
        public IReadOnlyList<ArchivedDischargedCommitment> DischargedCommitments { get; }

        public ArchivedOrderAct(
            ulong revision,
            SubjectId actor,
            AffordanceId affordance,
            byte[] orderPayload,
            IReadOnlyList<ArchivedDischargedCommitment> dischargedCommitments)
        {
            Revision = revision;
            Actor = actor;
            Affordance = affordance;
            OrderPayload = orderPayload ?? Array.Empty<byte>();
            DischargedCommitments = dischargedCommitments ?? Array.Empty<ArchivedDischargedCommitment>();
        }
    }

    public sealed class ArchivedOrderBatch
    {
        public IReadOnlyList<ArchivedOrderAct> Items { get; }
        public ulong NextIndex { get; }
        public bool HasMore { get; }

        public ArchivedOrderBatch(IReadOnlyList<ArchivedOrderAct> items, ulong nextIndex, bool hasMore)
        {
            Items = items ?? Array.Empty<ArchivedOrderAct>();
            NextIndex = nextIndex;
            HasMore = hasMore;
        }
    }

    public sealed class SubjectsAtPlace
    {
        public EntityId Place { get; }
        public IReadOnlyList<SubjectId> Subjects { get; }

        public SubjectsAtPlace(EntityId place, IReadOnlyList<SubjectId> subjects)
        {
            Place = place;
            Subjects = subjects ?? Array.Empty<SubjectId>();
        }
    }

    public abstract class ImportKeyTarget
    {
        private ImportKeyTarget() { }

        public static ImportKeyTarget Subject(SubjectId id) => new SubjectTarget(id);
        public static ImportKeyTarget Place(EntityId id) => new PlaceTarget(id);
        public static ImportKeyTarget Fact(EntityId id) => new FactTarget(id);

        public sealed class SubjectTarget : ImportKeyTarget
        {
            public SubjectId Id { get; }
            public SubjectTarget(SubjectId id) { Id = id; }
        }

        public sealed class PlaceTarget : ImportKeyTarget
        {
            public EntityId Id { get; }
            public PlaceTarget(EntityId id) { Id = id; }
        }

        public sealed class FactTarget : ImportKeyTarget
        {
            public EntityId Id { get; }
            public FactTarget(EntityId id) { Id = id; }
        }
    }

    public sealed class LookupImportKeyResult
    {
        public ImportKeyTarget Found { get; }

        public LookupImportKeyResult(ImportKeyTarget found = null)
        {
            Found = found;
        }
    }

    public sealed class GateCheckResult
    {
        public bool Holds { get; }
        public IReadOnlyList<ActionMismatch> Failures { get; }

        public GateCheckResult(bool holds, IReadOnlyList<ActionMismatch> failures)
        {
            Holds = holds;
            Failures = failures ?? Array.Empty<ActionMismatch>();
        }
    }

    public sealed class AffordanceCheckResult
    {
        public bool Granted { get; }
        public bool Holds { get; }
        public IReadOnlyList<ActionMismatch> Failures { get; }

        public AffordanceCheckResult(bool granted, bool holds, IReadOnlyList<ActionMismatch> failures)
        {
            Granted = granted;
            Holds = holds;
            Failures = failures ?? Array.Empty<ActionMismatch>();
        }
    }
}
