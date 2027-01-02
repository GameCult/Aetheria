using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;

namespace Aetheria.Aetherlight
{
    public sealed class ExpectedHead
    {
        public ulong Revision { get; }
        public string StateDigest { get; }

        public ExpectedHead(ulong revision, string stateDigest)
        {
            Revision = revision;
            StateDigest = stateDigest ?? throw new ArgumentNullException(nameof(stateDigest));
        }
    }

    public sealed class OpenMeta
    {
        public ExpectedHead ExpectedHead { get; }

        public OpenMeta(ExpectedHead expectedHead = null)
        {
            ExpectedHead = expectedHead;
        }
    }

    public readonly struct GrammarRole
    {
        public Role Role { get; }
        public VerseReferentKind Referent { get; }

        public GrammarRole(Role role, VerseReferentKind referent)
        {
            Role = role;
            Referent = referent;
        }
    }

    public sealed class GrammarVerb
    {
        public VerseRenderPath RenderPath { get; }
        public IReadOnlyList<GrammarRole> Roles { get; }

        public GrammarVerb(VerseRenderPath renderPath, IReadOnlyList<GrammarRole> roles = null)
        {
            RenderPath = renderPath;
            Roles = roles ?? Array.Empty<GrammarRole>();
        }
    }

    public sealed class GrammarBinding
    {
        public string SchemaId { get; }
        public uint Revision { get; }
        public string Digest { get; }
        public IReadOnlyDictionary<string, GrammarVerb> Verbs { get; }

        public GrammarBinding(
            string schemaId,
            uint revision,
            string digest,
            IReadOnlyDictionary<string, GrammarVerb> verbs)
        {
            SchemaId = schemaId ?? throw new ArgumentNullException(nameof(schemaId));
            Revision = revision;
            Digest = digest ?? throw new ArgumentNullException(nameof(digest));
            Verbs = verbs ?? throw new ArgumentNullException(nameof(verbs));
        }

        public static GrammarBinding Create(
            string schemaId,
            uint revision,
            IReadOnlyDictionary<string, GrammarVerb> verbs)
        {
            if (schemaId == null) throw new ArgumentNullException(nameof(schemaId));
            if (verbs == null) throw new ArgumentNullException(nameof(verbs));
            string digest = ComputeDigest(verbs);
            return new GrammarBinding(schemaId, revision, digest, verbs);
        }

        public static string ComputeDigest(IReadOnlyDictionary<string, GrammarVerb> verbs)
        {
            if (verbs == null) throw new ArgumentNullException(nameof(verbs));
            byte[] encoded = AetherlightCodec.Encode(new GrammarVerbTableBox(verbs));
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(encoded);
                var sb = new StringBuilder("sha256:", 7 + hash.Length * 2);
                for (int i = 0; i < hash.Length; i++)
                {
                    sb.Append(hash[i].ToString("x2"));
                }

                return sb.ToString();
            }
        }
    }

    internal sealed class GrammarVerbTableBox
    {
        public IReadOnlyDictionary<string, GrammarVerb> Verbs { get; }

        public GrammarVerbTableBox(IReadOnlyDictionary<string, GrammarVerb> verbs)
        {
            Verbs = verbs;
        }
    }

    public sealed class Ref<TId>
    {
        public bool IsDraft { get; }
        public DraftHandle DraftHandle { get; }
        public TId ExistingId { get; }

        private Ref(bool isDraft, DraftHandle draftHandle, TId existingId)
        {
            IsDraft = isDraft;
            DraftHandle = draftHandle;
            ExistingId = existingId;
        }

        public static Ref<TId> Draft(DraftHandle handle) => new Ref<TId>(true, handle, default);
        public static Ref<TId> Existing(TId id) => new Ref<TId>(false, default, id);
    }

    public abstract class PlaceKey
    {
        private PlaceKey() { }

        public static readonly PlaceKey None = new NoneKey();

        public static PlaceKey Installation(string installationId) => new InstallationKey(installationId);
        public static PlaceKey Custody(string subjectKey, CustodySlot slot) => new CustodyKey(subjectKey, slot);

        public sealed class NoneKey : PlaceKey { }

        public sealed class InstallationKey : PlaceKey
        {
            public string InstallationId { get; }

            public InstallationKey(string installationId)
            {
                InstallationId = installationId ?? throw new ArgumentNullException(nameof(installationId));
            }
        }

        public sealed class CustodyKey : PlaceKey
        {
            public string SubjectKey { get; }
            public CustodySlot Slot { get; }

            public CustodyKey(string subjectKey, CustodySlot slot)
            {
                SubjectKey = subjectKey ?? throw new ArgumentNullException(nameof(subjectKey));
                Slot = slot;
            }
        }
    }

    public abstract class FactKey
    {
        private FactKey() { }

        public static readonly FactKey None = new NoneKey();

        public static FactKey EconomyRecord(string recordId) => new EconomyRecordKey(recordId);
        public static FactKey Trigger(string definitionId) => new TriggerKey(definitionId);
        public static FactKey Reputation(SubjectId subject, ReputationAspect aspect, string eventRef) =>
            new ReputationKey(subject, aspect, eventRef);

        public sealed class NoneKey : FactKey { }

        public sealed class EconomyRecordKey : FactKey
        {
            public string RecordId { get; }

            public EconomyRecordKey(string recordId)
            {
                RecordId = recordId ?? throw new ArgumentNullException(nameof(recordId));
            }
        }

        public sealed class TriggerKey : FactKey
        {
            public string DefinitionId { get; }

            public TriggerKey(string definitionId)
            {
                DefinitionId = definitionId ?? throw new ArgumentNullException(nameof(definitionId));
            }
        }

        public sealed class ReputationKey : FactKey
        {
            public SubjectId Subject { get; }
            public ReputationAspect Aspect { get; }
            public string EventRef { get; }

            public ReputationKey(SubjectId subject, ReputationAspect aspect, string eventRef)
            {
                Subject = subject;
                Aspect = aspect;
                EventRef = eventRef ?? throw new ArgumentNullException(nameof(eventRef));
            }
        }
    }

    public abstract class AccessKind
    {
        private AccessKind() { }

        public static readonly AccessKind Public = new PublicAccess();
        public static AccessKind Restricted(AuthorityKindName requires) => new RestrictedAccess(requires);

        public sealed class PublicAccess : AccessKind { }

        public sealed class RestrictedAccess : AccessKind
        {
            public AuthorityKindName Requires { get; }

            public RestrictedAccess(AuthorityKindName requires)
            {
                Requires = requires;
            }
        }
    }

    public abstract class ChannelReach
    {
        private ChannelReach() { }

        public static ChannelReach Subjects(IReadOnlyList<SubjectId> members) => new SubjectsReach(members);
        public static ChannelReach Place(EntityId place) => new PlaceReach(place);

        public sealed class SubjectsReach : ChannelReach
        {
            public IReadOnlyList<SubjectId> Members { get; }

            public SubjectsReach(IReadOnlyList<SubjectId> members)
            {
                Members = members ?? Array.Empty<SubjectId>();
            }
        }

        public sealed class PlaceReach : ChannelReach
        {
            public EntityId PlaceId { get; }

            public PlaceReach(EntityId placeId)
            {
                PlaceId = placeId;
            }
        }
    }

    public abstract class AuthorityTarget
    {
        private AuthorityTarget() { }

        public static AuthorityTarget Subject(SubjectId id) => new SubjectTarget(id);
        public static AuthorityTarget PlaceSubtree(EntityId id) => new PlaceSubtreeTarget(id);

        public sealed class SubjectTarget : AuthorityTarget
        {
            public SubjectId Id { get; }
            public SubjectTarget(SubjectId id) { Id = id; }
        }

        public sealed class PlaceSubtreeTarget : AuthorityTarget
        {
            public EntityId Id { get; }
            public PlaceSubtreeTarget(EntityId id) { Id = id; }
        }
    }

    public abstract class DependencyTarget
    {
        private DependencyTarget() { }

        public static DependencyTarget Resource(EntityId id) => new ResourceTarget(id);
        public static DependencyTarget Route(EdgeId id) => new RouteTarget(id);
        public static DependencyTarget Subject(SubjectId id) => new SubjectTarget(id);

        public sealed class ResourceTarget : DependencyTarget
        {
            public EntityId Id { get; }
            public ResourceTarget(EntityId id) { Id = id; }
        }

        public sealed class RouteTarget : DependencyTarget
        {
            public EdgeId Id { get; }
            public RouteTarget(EdgeId id) { Id = id; }
        }

        public sealed class SubjectTarget : DependencyTarget
        {
            public SubjectId Id { get; }
            public SubjectTarget(SubjectId id) { Id = id; }
        }
    }

    public abstract class PressureSource
    {
        private PressureSource() { }

        public static PressureSource Commitment(SubjectId subject, CommitmentKey key) =>
            new CommitmentSource(subject, key);

        public static PressureSource Dependency(DependencyTarget target) =>
            new DependencySource(target);

        public static PressureSource Subject(SubjectId id) =>
            new SubjectSource(id);

        public sealed class CommitmentSource : PressureSource
        {
            public SubjectId Subject { get; }
            public CommitmentKey Key { get; }

            public CommitmentSource(SubjectId subject, CommitmentKey key)
            {
                Subject = subject;
                Key = key;
            }
        }

        public sealed class DependencySource : PressureSource
        {
            public DependencyTarget Target { get; }

            public DependencySource(DependencyTarget target)
            {
                Target = target ?? throw new ArgumentNullException(nameof(target));
            }
        }

        public sealed class SubjectSource : PressureSource
        {
            public SubjectId Id { get; }

            public SubjectSource(SubjectId id)
            {
                Id = id;
            }
        }
    }

    public abstract class AuthoredSource
    {
        private AuthoredSource() { }

        public static readonly AuthoredSource Witnessed = new WitnessedSource();
        public static readonly AuthoredSource Evidenced = new EvidencedSource();

        public sealed class WitnessedSource : AuthoredSource { }
        public sealed class EvidencedSource : AuthoredSource { }
    }

    public abstract class Audience
    {
        private Audience() { }

        public static readonly Audience Colocated = new ColocatedAudience();
        public static Audience Channel(EntityId id) => new ChannelAudience(id);

        public sealed class ColocatedAudience : Audience { }

        public sealed class ChannelAudience : Audience
        {
            public EntityId Id { get; }
            public ChannelAudience(EntityId id) { Id = id; }
        }
    }

    public abstract class Target
    {
        private Target() { }

        public static Target Subject(SubjectId id) => new SubjectTarget(id);
        public static Target Entity(EntityId id) => new EntityTarget(id);
        public static Target Edge(EdgeId id) => new EdgeTarget(id);

        public sealed class SubjectTarget : Target
        {
            public SubjectId Id { get; }
            public SubjectTarget(SubjectId id) { Id = id; }
        }

        public sealed class EntityTarget : Target
        {
            public EntityId Id { get; }
            public EntityTarget(EntityId id) { Id = id; }
        }

        public sealed class EdgeTarget : Target
        {
            public EdgeId Id { get; }
            public EdgeTarget(EdgeId id) { Id = id; }
        }
    }

    public readonly struct RoleBinding
    {
        public Role Role { get; }
        public Target Target { get; }

        public RoleBinding(Role role, Target target)
        {
            Role = role;
            Target = target ?? throw new ArgumentNullException(nameof(target));
        }
    }

    public abstract class Magnitude
    {
        private Magnitude() { }

        public static readonly Magnitude None = new NoneMagnitude();
        public static Magnitude Quantity(ulong value) => new QuantityMagnitude(value);
        public static Magnitude Cost(uint value) => new CostMagnitude(value);

        public sealed class NoneMagnitude : Magnitude { }

        public sealed class QuantityMagnitude : Magnitude
        {
            public ulong Value { get; }
            public QuantityMagnitude(ulong value) { Value = value; }
        }

        public sealed class CostMagnitude : Magnitude
        {
            public uint Value { get; }
            public CostMagnitude(uint value) { Value = value; }
        }
    }

    public readonly struct ProposedEffect
    {
        public uint Slot { get; }
        public Magnitude Magnitude { get; }

        public ProposedEffect(uint slot, Magnitude magnitude)
        {
            Slot = slot;
            Magnitude = magnitude ?? throw new ArgumentNullException(nameof(magnitude));
        }
    }

    public abstract class BoundPrecondition
    {
        private BoundPrecondition() { }

        public static BoundPrecondition Present(EntityId at) => new PresentPrecondition(at);
        public static BoundPrecondition Reachable(EntityId to, uint within) => new ReachablePrecondition(to, within);
        public static BoundPrecondition Holds(EntityId resource, ulong atLeast) => new HoldsPrecondition(resource, atLeast);
        public static BoundPrecondition Authorized(Target over, AuthorityKindName kind) => new AuthorizedPrecondition(over, kind);
        public static BoundPrecondition HasStanding(GrievanceKindName grievance) => new HasStandingPrecondition(grievance);
        public static BoundPrecondition Knows(EntityId fact, Confidence atLeast) => new KnowsPrecondition(fact, atLeast);
        public static BoundPrecondition CanBroadcast(Audience via) => new CanBroadcastPrecondition(via);
        public static BoundPrecondition CanReach(SubjectId subject, Audience via) => new CanReachPrecondition(subject, via);
        public static BoundPrecondition Committed(SubjectId to, CommitmentKind kind) => new CommittedPrecondition(to, kind);

        public sealed class PresentPrecondition : BoundPrecondition
        {
            public EntityId At { get; }
            public PresentPrecondition(EntityId at) { At = at; }
        }

        public sealed class ReachablePrecondition : BoundPrecondition
        {
            public EntityId To { get; }
            public uint Within { get; }
            public ReachablePrecondition(EntityId to, uint within) { To = to; Within = within; }
        }

        public sealed class HoldsPrecondition : BoundPrecondition
        {
            public EntityId Resource { get; }
            public ulong AtLeast { get; }
            public HoldsPrecondition(EntityId resource, ulong atLeast) { Resource = resource; AtLeast = atLeast; }
        }

        public sealed class AuthorizedPrecondition : BoundPrecondition
        {
            public Target Over { get; }
            public AuthorityKindName Kind { get; }
            public AuthorizedPrecondition(Target over, AuthorityKindName kind)
            {
                Over = over ?? throw new ArgumentNullException(nameof(over));
                Kind = kind;
            }
        }

        public sealed class HasStandingPrecondition : BoundPrecondition
        {
            public GrievanceKindName Grievance { get; }
            public HasStandingPrecondition(GrievanceKindName grievance) { Grievance = grievance; }
        }

        public sealed class KnowsPrecondition : BoundPrecondition
        {
            public EntityId Fact { get; }
            public Confidence AtLeast { get; }
            public KnowsPrecondition(EntityId fact, Confidence atLeast) { Fact = fact; AtLeast = atLeast; }
        }

        public sealed class CanBroadcastPrecondition : BoundPrecondition
        {
            public Audience Via { get; }
            public CanBroadcastPrecondition(Audience via) { Via = via ?? throw new ArgumentNullException(nameof(via)); }
        }

        public sealed class CanReachPrecondition : BoundPrecondition
        {
            public SubjectId Subject { get; }
            public Audience Via { get; }
            public CanReachPrecondition(SubjectId subject, Audience via)
            {
                Subject = subject;
                Via = via ?? throw new ArgumentNullException(nameof(via));
            }
        }

        public sealed class CommittedPrecondition : BoundPrecondition
        {
            public SubjectId To { get; }
            public CommitmentKind Kind { get; }
            public CommittedPrecondition(SubjectId to, CommitmentKind kind) { To = to; Kind = kind; }
        }
    }

    public abstract class RefKindSpec
    {
        private RefKindSpec() { }

        public static RefKindSpec Subject(SubjectKind? kind = null) => new SubjectSpec(kind);
        public static RefKindSpec Entity(EntityKind kind) => new EntitySpec(kind);
        public static RefKindSpec Edge(EdgeKind kind) => new EdgeSpec(kind);
        public static readonly RefKindSpec Affordance = new AffordanceSpec();

        public sealed class SubjectSpec : RefKindSpec
        {
            public SubjectKind? Kind { get; }
            public SubjectSpec(SubjectKind? kind) { Kind = kind; }
        }

        public sealed class EntitySpec : RefKindSpec
        {
            public EntityKind Kind { get; }
            public EntitySpec(EntityKind kind) { Kind = kind; }
        }

        public sealed class EdgeSpec : RefKindSpec
        {
            public EdgeKind Kind { get; }
            public EdgeSpec(EdgeKind kind) { Kind = kind; }
        }

        public sealed class AffordanceSpec : RefKindSpec { }
    }

    public sealed class RoleSpec
    {
        public Role Role { get; }
        public RefKindSpec Kind { get; }

        public RoleSpec(Role role, RefKindSpec kind)
        {
            Role = role;
            Kind = kind ?? throw new ArgumentNullException(nameof(kind));
        }
    }

    public abstract class AudienceSpec
    {
        private AudienceSpec() { }

        public static readonly AudienceSpec Colocated = new ColocatedSpec();
        public static AudienceSpec Channel(Role role) => new ChannelSpec(role);

        public sealed class ColocatedSpec : AudienceSpec { }

        public sealed class ChannelSpec : AudienceSpec
        {
            public Role Role { get; }
            public ChannelSpec(Role role) { Role = role; }
        }
    }

    public abstract class Precondition
    {
        private Precondition() { }

        public static Precondition Present(Role at) => new PresentCondition(at);
        public static Precondition Reachable(Role to, uint within) => new ReachableCondition(to, within);
        public static Precondition Holds(Role resource, ulong atLeast) => new HoldsCondition(resource, atLeast);
        public static Precondition Authorized(Role over, AuthorityKindName kind) => new AuthorizedCondition(over, kind);
        public static Precondition HasStanding(GrievanceKindName grievance) => new HasStandingCondition(grievance);
        public static Precondition Knows(Role fact, Confidence atLeast) => new KnowsCondition(fact, atLeast);
        public static Precondition CanBroadcast(AudienceSpec via) => new CanBroadcastCondition(via);
        public static Precondition CanReach(Role subject, AudienceSpec via) => new CanReachCondition(subject, via);
        public static Precondition Committed(Role to, CommitmentKind kind) => new CommittedCondition(to, kind);

        public sealed class PresentCondition : Precondition
        {
            public Role At { get; }
            public PresentCondition(Role at) { At = at; }
        }

        public sealed class ReachableCondition : Precondition
        {
            public Role To { get; }
            public uint Within { get; }
            public ReachableCondition(Role to, uint within) { To = to; Within = within; }
        }

        public sealed class HoldsCondition : Precondition
        {
            public Role Resource { get; }
            public ulong AtLeast { get; }
            public HoldsCondition(Role resource, ulong atLeast) { Resource = resource; AtLeast = atLeast; }
        }

        public sealed class AuthorizedCondition : Precondition
        {
            public Role Over { get; }
            public AuthorityKindName Kind { get; }
            public AuthorizedCondition(Role over, AuthorityKindName kind) { Over = over; Kind = kind; }
        }

        public sealed class HasStandingCondition : Precondition
        {
            public GrievanceKindName Grievance { get; }
            public HasStandingCondition(GrievanceKindName grievance) { Grievance = grievance; }
        }

        public sealed class KnowsCondition : Precondition
        {
            public Role Fact { get; }
            public Confidence AtLeast { get; }
            public KnowsCondition(Role fact, Confidence atLeast) { Fact = fact; AtLeast = atLeast; }
        }

        public sealed class CanBroadcastCondition : Precondition
        {
            public AudienceSpec Via { get; }
            public CanBroadcastCondition(AudienceSpec via) { Via = via ?? throw new ArgumentNullException(nameof(via)); }
        }

        public sealed class CanReachCondition : Precondition
        {
            public Role Subject { get; }
            public AudienceSpec Via { get; }
            public CanReachCondition(Role subject, AudienceSpec via)
            {
                Subject = subject;
                Via = via ?? throw new ArgumentNullException(nameof(via));
            }
        }

        public sealed class CommittedCondition : Precondition
        {
            public Role To { get; }
            public CommitmentKind Kind { get; }
            public CommittedCondition(Role to, CommitmentKind kind) { To = to; Kind = kind; }
        }
    }

    public abstract class ComponentOpKind
    {
        private ComponentOpKind() { }

        public static readonly ComponentOpKind Relocate = new UnitOp("relocate");
        public static readonly ComponentOpKind OpenRoute = new UnitOp("open_route");
        public static readonly ComponentOpKind CloseRoute = new UnitOp("close_route");
        public static readonly ComponentOpKind AlterCost = new UnitOp("alter_cost");
        public static readonly ComponentOpKind Transfer = new UnitOp("transfer");
        public static readonly ComponentOpKind Transform = new UnitOp("transform");
        public static readonly ComponentOpKind Consume = new UnitOp("consume");
        public static readonly ComponentOpKind Bind = new UnitOp("bind");
        public static readonly ComponentOpKind Release = new UnitOp("release");
        public static readonly ComponentOpKind Forget = new UnitOp("forget");
        public static readonly ComponentOpKind ResolvePressure = new UnitOp("resolve_pressure");

        public static ComponentOpKind GrantAuthority(AuthorityKindName kind) => new GrantAuthorityOp(kind);
        public static ComponentOpKind RevokeAuthority(AuthorityKindName kind) => new RevokeAuthorityOp(kind);
        public static ComponentOpKind InstallIncumbent(OfficeName office) => new InstallIncumbentOp(office);
        public static ComponentOpKind VacateOffice(OfficeName office) => new VacateOfficeOp(office);
        public static ComponentOpKind AcquireKnowledge(Confidence confidence) => new AcquireKnowledgeOp(confidence);
        public static ComponentOpKind Witness(Confidence confidence) => new WitnessOp(confidence);
        public static ComponentOpKind CreateCommitment(CommitmentKind kind, TickMinutes horizon, TickMinutes? period = null) =>
            new CreateCommitmentOp(kind, horizon, period);
        public static ComponentOpKind AdvancePressure(uint by) => new AdvancePressureOp(by);
        public static ComponentOpKind ReducePressure(uint by) => new ReducePressureOp(by);

        public sealed class UnitOp : ComponentOpKind
        {
            public string WireTag { get; }
            internal UnitOp(string wireTag) { WireTag = wireTag; }
        }

        public sealed class GrantAuthorityOp : ComponentOpKind
        {
            public AuthorityKindName Kind { get; }
            public GrantAuthorityOp(AuthorityKindName kind) { Kind = kind; }
        }

        public sealed class RevokeAuthorityOp : ComponentOpKind
        {
            public AuthorityKindName Kind { get; }
            public RevokeAuthorityOp(AuthorityKindName kind) { Kind = kind; }
        }

        public sealed class InstallIncumbentOp : ComponentOpKind
        {
            public OfficeName Office { get; }
            public InstallIncumbentOp(OfficeName office) { Office = office; }
        }

        public sealed class VacateOfficeOp : ComponentOpKind
        {
            public OfficeName Office { get; }
            public VacateOfficeOp(OfficeName office) { Office = office; }
        }

        public sealed class AcquireKnowledgeOp : ComponentOpKind
        {
            public Confidence Confidence { get; }
            public AcquireKnowledgeOp(Confidence confidence) { Confidence = confidence; }
        }

        public sealed class WitnessOp : ComponentOpKind
        {
            public Confidence Confidence { get; }
            public WitnessOp(Confidence confidence) { Confidence = confidence; }
        }

        public sealed class CreateCommitmentOp : ComponentOpKind
        {
            public CommitmentKind Kind { get; }
            public TickMinutes Horizon { get; }
            public TickMinutes? Period { get; }
            public CreateCommitmentOp(CommitmentKind kind, TickMinutes horizon, TickMinutes? period)
            {
                Kind = kind;
                Horizon = horizon;
                Period = period;
            }
        }

        public sealed class AdvancePressureOp : ComponentOpKind
        {
            public uint By { get; }
            public AdvancePressureOp(uint by) { By = by; }
        }

        public sealed class ReducePressureOp : ComponentOpKind
        {
            public uint By { get; }
            public ReducePressureOp(uint by) { By = by; }
        }
    }

    public abstract class Bounds
    {
        private Bounds() { }

        public static readonly Bounds None = new NoneBounds();
        public static Bounds Quantity(ulong max) => new QuantityBounds(max);
        public static Bounds Cost(uint max) => new CostBounds(max);

        public sealed class NoneBounds : Bounds { }

        public sealed class QuantityBounds : Bounds
        {
            public ulong Max { get; }
            public QuantityBounds(ulong max) { Max = max; }
        }

        public sealed class CostBounds : Bounds
        {
            public uint Max { get; }
            public CostBounds(uint max) { Max = max; }
        }
    }

    public sealed class EffectSlot
    {
        public ComponentOpKind OpKind { get; }
        public IReadOnlyList<Role> Roles { get; }
        public Bounds Bounds { get; }

        public EffectSlot(ComponentOpKind opKind, IReadOnlyList<Role> roles, Bounds bounds)
        {
            OpKind = opKind ?? throw new ArgumentNullException(nameof(opKind));
            Roles = roles ?? Array.Empty<Role>();
            Bounds = bounds ?? Bounds.None;
        }
    }

    public sealed class OutcomeBand
    {
        public uint Weight { get; }
        public IReadOnlyList<uint> Effects { get; }

        public OutcomeBand(uint weight, IReadOnlyList<uint> effects = null)
        {
            Weight = weight;
            Effects = effects ?? Array.Empty<uint>();
        }
    }

    public abstract class GenesisReach
    {
        private GenesisReach() { }

        public static GenesisReach Subjects(IReadOnlyList<Ref<SubjectId>> members) => new SubjectsReach(members);
        public static GenesisReach Place(Ref<EntityId> place) => new PlaceReach(place);

        public sealed class SubjectsReach : GenesisReach
        {
            public IReadOnlyList<Ref<SubjectId>> Members { get; }
            public SubjectsReach(IReadOnlyList<Ref<SubjectId>> members) { Members = members ?? Array.Empty<Ref<SubjectId>>(); }
        }

        public sealed class PlaceReach : GenesisReach
        {
            public Ref<EntityId> PlaceRef { get; }
            public PlaceReach(Ref<EntityId> placeRef) { PlaceRef = placeRef ?? throw new ArgumentNullException(nameof(placeRef)); }
        }
    }

    public abstract class GenesisAuthorityTarget
    {
        private GenesisAuthorityTarget() { }

        public static GenesisAuthorityTarget Subject(Ref<SubjectId> subject) => new SubjectTarget(subject);
        public static GenesisAuthorityTarget PlaceSubtree(Ref<EntityId> place) => new PlaceSubtreeTarget(place);

        public sealed class SubjectTarget : GenesisAuthorityTarget
        {
            public Ref<SubjectId> SubjectRef { get; }
            public SubjectTarget(Ref<SubjectId> subjectRef) { SubjectRef = subjectRef ?? throw new ArgumentNullException(nameof(subjectRef)); }
        }

        public sealed class PlaceSubtreeTarget : GenesisAuthorityTarget
        {
            public Ref<EntityId> PlaceRef { get; }
            public PlaceSubtreeTarget(Ref<EntityId> placeRef) { PlaceRef = placeRef ?? throw new ArgumentNullException(nameof(placeRef)); }
        }
    }

    public abstract class GenesisDependencyTarget
    {
        private GenesisDependencyTarget() { }

        public static GenesisDependencyTarget Resource(Ref<EntityId> resource) => new ResourceTarget(resource);
        public static GenesisDependencyTarget Route(Ref<EdgeId> route) => new RouteTarget(route);
        public static GenesisDependencyTarget Subject(Ref<SubjectId> subject) => new SubjectTarget(subject);

        public sealed class ResourceTarget : GenesisDependencyTarget
        {
            public Ref<EntityId> ResourceRef { get; }
            public ResourceTarget(Ref<EntityId> resourceRef) { ResourceRef = resourceRef ?? throw new ArgumentNullException(nameof(resourceRef)); }
        }

        public sealed class RouteTarget : GenesisDependencyTarget
        {
            public Ref<EdgeId> RouteRef { get; }
            public RouteTarget(Ref<EdgeId> routeRef) { RouteRef = routeRef ?? throw new ArgumentNullException(nameof(routeRef)); }
        }

        public sealed class SubjectTarget : GenesisDependencyTarget
        {
            public Ref<SubjectId> SubjectRef { get; }
            public SubjectTarget(Ref<SubjectId> subjectRef) { SubjectRef = subjectRef ?? throw new ArgumentNullException(nameof(subjectRef)); }
        }
    }

    public abstract class GenesisAudience
    {
        private GenesisAudience() { }

        public static readonly GenesisAudience Colocated = new ColocatedAudience();
        public static GenesisAudience Channel(Ref<EntityId> channel) => new ChannelAudience(channel);

        public sealed class ColocatedAudience : GenesisAudience { }

        public sealed class ChannelAudience : GenesisAudience
        {
            public Ref<EntityId> ChannelRef { get; }
            public ChannelAudience(Ref<EntityId> channelRef) { ChannelRef = channelRef ?? throw new ArgumentNullException(nameof(channelRef)); }
        }
    }

    public abstract class GenesisPreconditionRef
    {
        private GenesisPreconditionRef() { }

        public static GenesisPreconditionRef Present(Ref<EntityId> at) => new PresentRef(at);
        public static GenesisPreconditionRef Reachable(Ref<EntityId> to, uint within) => new ReachableRef(to, within);
        public static GenesisPreconditionRef Holds(Ref<EntityId> resource, ulong atLeast) => new HoldsRef(resource, atLeast);
        public static GenesisPreconditionRef Authorized(GenesisAuthorityTarget over, AuthorityKindName kind) => new AuthorizedRef(over, kind);
        public static GenesisPreconditionRef HasStanding(GrievanceKindName grievance) => new HasStandingRef(grievance);
        public static GenesisPreconditionRef Knows(Ref<EntityId> fact, Confidence atLeast) => new KnowsRef(fact, atLeast);
        public static GenesisPreconditionRef CanBroadcast(GenesisAudience via) => new CanBroadcastRef(via);
        public static GenesisPreconditionRef CanReach(Ref<SubjectId> subject, GenesisAudience via) => new CanReachRef(subject, via);
        public static GenesisPreconditionRef Committed(Ref<SubjectId> to, CommitmentKind kind) => new CommittedRef(to, kind);

        public sealed class PresentRef : GenesisPreconditionRef
        {
            public Ref<EntityId> At { get; }
            public PresentRef(Ref<EntityId> at) { At = at ?? throw new ArgumentNullException(nameof(at)); }
        }

        public sealed class ReachableRef : GenesisPreconditionRef
        {
            public Ref<EntityId> To { get; }
            public uint Within { get; }
            public ReachableRef(Ref<EntityId> to, uint within)
            {
                To = to ?? throw new ArgumentNullException(nameof(to));
                Within = within;
            }
        }

        public sealed class HoldsRef : GenesisPreconditionRef
        {
            public Ref<EntityId> Resource { get; }
            public ulong AtLeast { get; }
            public HoldsRef(Ref<EntityId> resource, ulong atLeast)
            {
                Resource = resource ?? throw new ArgumentNullException(nameof(resource));
                AtLeast = atLeast;
            }
        }

        public sealed class AuthorizedRef : GenesisPreconditionRef
        {
            public GenesisAuthorityTarget Over { get; }
            public AuthorityKindName Kind { get; }
            public AuthorizedRef(GenesisAuthorityTarget over, AuthorityKindName kind)
            {
                Over = over ?? throw new ArgumentNullException(nameof(over));
                Kind = kind;
            }
        }

        public sealed class HasStandingRef : GenesisPreconditionRef
        {
            public GrievanceKindName Grievance { get; }
            public HasStandingRef(GrievanceKindName grievance) { Grievance = grievance; }
        }

        public sealed class KnowsRef : GenesisPreconditionRef
        {
            public Ref<EntityId> Fact { get; }
            public Confidence AtLeast { get; }
            public KnowsRef(Ref<EntityId> fact, Confidence atLeast)
            {
                Fact = fact ?? throw new ArgumentNullException(nameof(fact));
                AtLeast = atLeast;
            }
        }

        public sealed class CanBroadcastRef : GenesisPreconditionRef
        {
            public GenesisAudience Via { get; }
            public CanBroadcastRef(GenesisAudience via) { Via = via ?? throw new ArgumentNullException(nameof(via)); }
        }

        public sealed class CanReachRef : GenesisPreconditionRef
        {
            public Ref<SubjectId> Subject { get; }
            public GenesisAudience Via { get; }
            public CanReachRef(Ref<SubjectId> subject, GenesisAudience via)
            {
                Subject = subject ?? throw new ArgumentNullException(nameof(subject));
                Via = via ?? throw new ArgumentNullException(nameof(via));
            }
        }

        public sealed class CommittedRef : GenesisPreconditionRef
        {
            public Ref<SubjectId> To { get; }
            public CommitmentKind Kind { get; }
            public CommittedRef(Ref<SubjectId> to, CommitmentKind kind)
            {
                To = to ?? throw new ArgumentNullException(nameof(to));
                Kind = kind;
            }
        }
    }

    public abstract class GenesisFactStanding
    {
        private GenesisFactStanding() { }

        public static GenesisFactStanding Canonical(string evidence) => new CanonicalStanding(evidence);
        public static GenesisFactStanding Claimed(Ref<SubjectId> by) => new ClaimedStanding(by);
        public static readonly GenesisFactStanding Ruled = new RuledStanding();

        public sealed class CanonicalStanding : GenesisFactStanding
        {
            public string Evidence { get; }
            public CanonicalStanding(string evidence)
            {
                Evidence = evidence ?? throw new ArgumentNullException(nameof(evidence));
            }
        }

        public sealed class ClaimedStanding : GenesisFactStanding
        {
            public Ref<SubjectId> By { get; }
            public ClaimedStanding(Ref<SubjectId> by) { By = by ?? throw new ArgumentNullException(nameof(by)); }
        }

        public sealed class RuledStanding : GenesisFactStanding { }
    }

    public abstract class GenesisDeclaration
    {
        private GenesisDeclaration() { }

        public static GenesisDeclaration Place(
            DraftHandle handle,
            string label,
            Ref<EntityId> container = null,
            PlaceKey key = null) =>
            new PlaceDeclaration(handle, label, container, key);

        public static GenesisDeclaration Resource(DraftHandle handle, string label) =>
            new ResourceDeclaration(handle, label);

        public static GenesisDeclaration Route(
            DraftHandle handle,
            string label,
            Ref<EntityId> from,
            Ref<EntityId> to,
            AccessKind access,
            uint cost) =>
            new RouteDeclaration(handle, label, from, to, access, cost);

        public static GenesisDeclaration Channel(
            DraftHandle handle,
            string label,
            GenesisReach reach,
            Ref<SubjectId> controller = null) =>
            new ChannelDeclaration(handle, label, reach, controller);

        public static GenesisDeclaration Affordance(
            DraftHandle handle,
            AffordanceKindName kind,
            IReadOnlyList<RoleSpec> roles = null,
            IReadOnlyList<Precondition> preconditions = null,
            IReadOnlyList<EffectSlot> effectSlots = null,
            IReadOnlyList<OutcomeBand> outcomeBands = null,
            bool carriesSpeech = false,
            bool carriesOrder = false) =>
            new AffordanceDeclaration(handle, kind, roles, preconditions, effectSlots, outcomeBands, carriesSpeech, carriesOrder);

        public static GenesisDeclaration Subject(
            DraftHandle handle,
            string label,
            SubjectKind kind,
            IReadOnlyList<Ref<AffordanceId>> affordances = null,
            Ref<EntityId> position = null,
            ImportKey? importKey = null) =>
            new SubjectDeclaration(handle, label, kind, affordances, position, importKey);

        public static GenesisDeclaration Fact(
            DraftHandle handle,
            string label,
            Statement statement,
            GenesisFactStanding standing,
            FactKey key = null) =>
            new FactDeclaration(handle, label, statement, standing, key);

        public sealed class PlaceDeclaration : GenesisDeclaration
        {
            public DraftHandle Handle { get; }
            public string Label { get; }
            public Ref<EntityId> Container { get; }
            public PlaceKey Key { get; }

            public PlaceDeclaration(DraftHandle handle, string label, Ref<EntityId> container, PlaceKey key)
            {
                Handle = handle;
                Label = label ?? throw new ArgumentNullException(nameof(label));
                Container = container;
                Key = key ?? PlaceKey.None;
            }
        }

        public sealed class ResourceDeclaration : GenesisDeclaration
        {
            public DraftHandle Handle { get; }
            public string Label { get; }

            public ResourceDeclaration(DraftHandle handle, string label)
            {
                Handle = handle;
                Label = label ?? throw new ArgumentNullException(nameof(label));
            }
        }

        public sealed class RouteDeclaration : GenesisDeclaration
        {
            public DraftHandle Handle { get; }
            public string Label { get; }
            public Ref<EntityId> From { get; }
            public Ref<EntityId> To { get; }
            public AccessKind Access { get; }
            public uint Cost { get; }

            public RouteDeclaration(
                DraftHandle handle,
                string label,
                Ref<EntityId> from,
                Ref<EntityId> to,
                AccessKind access,
                uint cost)
            {
                Handle = handle;
                Label = label ?? throw new ArgumentNullException(nameof(label));
                From = from ?? throw new ArgumentNullException(nameof(from));
                To = to ?? throw new ArgumentNullException(nameof(to));
                Access = access ?? throw new ArgumentNullException(nameof(access));
                Cost = cost;
            }
        }

        public sealed class ChannelDeclaration : GenesisDeclaration
        {
            public DraftHandle Handle { get; }
            public string Label { get; }
            public GenesisReach Reach { get; }
            public Ref<SubjectId> Controller { get; }

            public ChannelDeclaration(
                DraftHandle handle,
                string label,
                GenesisReach reach,
                Ref<SubjectId> controller)
            {
                Handle = handle;
                Label = label ?? throw new ArgumentNullException(nameof(label));
                Reach = reach ?? throw new ArgumentNullException(nameof(reach));
                Controller = controller;
            }
        }

        public sealed class AffordanceDeclaration : GenesisDeclaration
        {
            public DraftHandle Handle { get; }
            public AffordanceKindName Kind { get; }
            public IReadOnlyList<RoleSpec> Roles { get; }
            public IReadOnlyList<Precondition> Preconditions { get; }
            public IReadOnlyList<EffectSlot> EffectSlots { get; }
            public IReadOnlyList<OutcomeBand> OutcomeBands { get; }
            public bool CarriesSpeech { get; }
            public bool CarriesOrder { get; }

            public AffordanceDeclaration(
                DraftHandle handle,
                AffordanceKindName kind,
                IReadOnlyList<RoleSpec> roles,
                IReadOnlyList<Precondition> preconditions,
                IReadOnlyList<EffectSlot> effectSlots,
                IReadOnlyList<OutcomeBand> outcomeBands,
                bool carriesSpeech,
                bool carriesOrder)
            {
                Handle = handle;
                Kind = kind;
                Roles = roles ?? Array.Empty<RoleSpec>();
                Preconditions = preconditions ?? Array.Empty<Precondition>();
                EffectSlots = effectSlots ?? Array.Empty<EffectSlot>();
                OutcomeBands = outcomeBands ?? Array.Empty<OutcomeBand>();
                CarriesSpeech = carriesSpeech;
                CarriesOrder = carriesOrder;
            }
        }

        public sealed class SubjectDeclaration : GenesisDeclaration
        {
            public DraftHandle Handle { get; }
            public string Label { get; }
            public SubjectKind Kind { get; }
            public IReadOnlyList<Ref<AffordanceId>> Affordances { get; }
            public Ref<EntityId> Position { get; }
            public ImportKey? ImportKey { get; }

            public SubjectDeclaration(
                DraftHandle handle,
                string label,
                SubjectKind kind,
                IReadOnlyList<Ref<AffordanceId>> affordances,
                Ref<EntityId> position,
                ImportKey? importKey)
            {
                Handle = handle;
                Label = label ?? throw new ArgumentNullException(nameof(label));
                Kind = kind;
                Affordances = affordances ?? Array.Empty<Ref<AffordanceId>>();
                Position = position;
                ImportKey = importKey;
            }
        }

        public sealed class FactDeclaration : GenesisDeclaration
        {
            public DraftHandle Handle { get; }
            public string Label { get; }
            public Statement Statement { get; }
            public GenesisFactStanding Standing { get; }
            public FactKey Key { get; }

            public FactDeclaration(
                DraftHandle handle,
                string label,
                Statement statement,
                GenesisFactStanding standing,
                FactKey key)
            {
                Handle = handle;
                Label = label ?? throw new ArgumentNullException(nameof(label));
                Statement = statement;
                Standing = standing ?? throw new ArgumentNullException(nameof(standing));
                Key = key ?? FactKey.None;
            }
        }
    }

    public abstract class GenesisOp
    {
        private GenesisOp() { }

        public static GenesisOp Admit(Ref<SubjectId> holder, Ref<EntityId> resource, ulong qty, string evidence) =>
            new AdmitOp(holder, resource, qty, evidence);

        public static GenesisOp Mint(Ref<SubjectId> holder, Ref<EntityId> resource, ulong qty) =>
            new MintOp(holder, resource, qty);

        public static GenesisOp CloseRoute(Ref<EdgeId> route) =>
            new CloseRouteOp(route);

        public static GenesisOp Bind(Ref<SubjectId> subject, GenesisDependencyTarget target) =>
            new BindOp(subject, target);

        public static GenesisOp GrantAuthority(Ref<SubjectId> holder, AuthorityKindName kind, GenesisAuthorityTarget over) =>
            new GrantAuthorityOp(holder, kind, over);

        public static GenesisOp OpenOffice(Ref<SubjectId> institution, OfficeName office, IReadOnlyList<AuthorityKindName> delegated = null) =>
            new OpenOfficeOp(institution, office, delegated);

        public static GenesisOp InstallIncumbent(Ref<SubjectId> institution, OfficeName office, Ref<SubjectId> incumbent) =>
            new InstallIncumbentOp(institution, office, incumbent);

        public static GenesisOp OpenForum(GrievanceKindName grievance, Ref<SubjectId> forum, GenesisAuthorityTarget standing) =>
            new OpenForumOp(grievance, forum, standing);

        public static GenesisOp AcquireKnowledge(Ref<SubjectId> subject, Ref<EntityId> fact, AuthoredSource source, Confidence confidence) =>
            new AcquireKnowledgeOp(subject, fact, source, confidence);

        public static GenesisOp Witness(Ref<EntityId> fact, Ref<EntityId> place, Confidence confidence) =>
            new WitnessOp(fact, place, confidence);

        public static GenesisOp CreateCommitment(
            Ref<SubjectId> subject,
            Ref<SubjectId> counterparty,
            CommitmentKind kind,
            FictionalMinutes due,
            TickMinutes? period,
            IReadOnlyList<GenesisPreconditionRef> checks,
            Statement statement) =>
            new CreateCommitmentOp(subject, counterparty, kind, due, period, checks, statement);

        public sealed class AdmitOp : GenesisOp
        {
            public Ref<SubjectId> Holder { get; }
            public Ref<EntityId> Resource { get; }
            public ulong Qty { get; }
            public string Evidence { get; }

            public AdmitOp(Ref<SubjectId> holder, Ref<EntityId> resource, ulong qty, string evidence)
            {
                Holder = holder ?? throw new ArgumentNullException(nameof(holder));
                Resource = resource ?? throw new ArgumentNullException(nameof(resource));
                Qty = qty;
                Evidence = evidence ?? throw new ArgumentNullException(nameof(evidence));
            }
        }

        public sealed class MintOp : GenesisOp
        {
            public Ref<SubjectId> Holder { get; }
            public Ref<EntityId> Resource { get; }
            public ulong Qty { get; }

            public MintOp(Ref<SubjectId> holder, Ref<EntityId> resource, ulong qty)
            {
                Holder = holder ?? throw new ArgumentNullException(nameof(holder));
                Resource = resource ?? throw new ArgumentNullException(nameof(resource));
                Qty = qty;
            }
        }

        public sealed class CloseRouteOp : GenesisOp
        {
            public Ref<EdgeId> Route { get; }
            public CloseRouteOp(Ref<EdgeId> route) { Route = route ?? throw new ArgumentNullException(nameof(route)); }
        }

        public sealed class BindOp : GenesisOp
        {
            public Ref<SubjectId> Subject { get; }
            public GenesisDependencyTarget Target { get; }

            public BindOp(Ref<SubjectId> subject, GenesisDependencyTarget target)
            {
                Subject = subject ?? throw new ArgumentNullException(nameof(subject));
                Target = target ?? throw new ArgumentNullException(nameof(target));
            }
        }

        public sealed class GrantAuthorityOp : GenesisOp
        {
            public Ref<SubjectId> Holder { get; }
            public AuthorityKindName Kind { get; }
            public GenesisAuthorityTarget Over { get; }

            public GrantAuthorityOp(Ref<SubjectId> holder, AuthorityKindName kind, GenesisAuthorityTarget over)
            {
                Holder = holder ?? throw new ArgumentNullException(nameof(holder));
                Kind = kind;
                Over = over ?? throw new ArgumentNullException(nameof(over));
            }
        }

        public sealed class OpenOfficeOp : GenesisOp
        {
            public Ref<SubjectId> Institution { get; }
            public OfficeName Office { get; }
            public IReadOnlyList<AuthorityKindName> Delegated { get; }

            public OpenOfficeOp(Ref<SubjectId> institution, OfficeName office, IReadOnlyList<AuthorityKindName> delegated)
            {
                Institution = institution ?? throw new ArgumentNullException(nameof(institution));
                Office = office;
                Delegated = delegated ?? Array.Empty<AuthorityKindName>();
            }
        }

        public sealed class InstallIncumbentOp : GenesisOp
        {
            public Ref<SubjectId> Institution { get; }
            public OfficeName Office { get; }
            public Ref<SubjectId> Incumbent { get; }

            public InstallIncumbentOp(Ref<SubjectId> institution, OfficeName office, Ref<SubjectId> incumbent)
            {
                Institution = institution ?? throw new ArgumentNullException(nameof(institution));
                Office = office;
                Incumbent = incumbent ?? throw new ArgumentNullException(nameof(incumbent));
            }
        }

        public sealed class OpenForumOp : GenesisOp
        {
            public GrievanceKindName Grievance { get; }
            public Ref<SubjectId> Forum { get; }
            public GenesisAuthorityTarget Standing { get; }

            public OpenForumOp(GrievanceKindName grievance, Ref<SubjectId> forum, GenesisAuthorityTarget standing)
            {
                Grievance = grievance;
                Forum = forum ?? throw new ArgumentNullException(nameof(forum));
                Standing = standing ?? throw new ArgumentNullException(nameof(standing));
            }
        }

        public sealed class AcquireKnowledgeOp : GenesisOp
        {
            public Ref<SubjectId> Subject { get; }
            public Ref<EntityId> Fact { get; }
            public AuthoredSource Source { get; }
            public Confidence Confidence { get; }

            public AcquireKnowledgeOp(Ref<SubjectId> subject, Ref<EntityId> fact, AuthoredSource source, Confidence confidence)
            {
                Subject = subject ?? throw new ArgumentNullException(nameof(subject));
                Fact = fact ?? throw new ArgumentNullException(nameof(fact));
                Source = source ?? throw new ArgumentNullException(nameof(source));
                Confidence = confidence;
            }
        }

        public sealed class WitnessOp : GenesisOp
        {
            public Ref<EntityId> Fact { get; }
            public Ref<EntityId> Place { get; }
            public Confidence Confidence { get; }

            public WitnessOp(Ref<EntityId> fact, Ref<EntityId> place, Confidence confidence)
            {
                Fact = fact ?? throw new ArgumentNullException(nameof(fact));
                Place = place ?? throw new ArgumentNullException(nameof(place));
                Confidence = confidence;
            }
        }

        public sealed class CreateCommitmentOp : GenesisOp
        {
            public Ref<SubjectId> Subject { get; }
            public Ref<SubjectId> Counterparty { get; }
            public CommitmentKind Kind { get; }
            public FictionalMinutes Due { get; }
            public TickMinutes? Period { get; }
            public IReadOnlyList<GenesisPreconditionRef> Checks { get; }
            public Statement Statement { get; }

            public CreateCommitmentOp(
                Ref<SubjectId> subject,
                Ref<SubjectId> counterparty,
                CommitmentKind kind,
                FictionalMinutes due,
                TickMinutes? period,
                IReadOnlyList<GenesisPreconditionRef> checks,
                Statement statement)
            {
                Subject = subject ?? throw new ArgumentNullException(nameof(subject));
                Counterparty = counterparty;
                Kind = kind;
                Due = due;
                Period = period;
                Checks = checks ?? Array.Empty<GenesisPreconditionRef>();
                Statement = statement;
            }
        }
    }

    public sealed class GenesisRequest
    {
        public PrincipalId Owner { get; }
        public string Title { get; }
        public GrammarBinding Grammar { get; }
        public IReadOnlyList<GenesisDeclaration> Declarations { get; }
        public IReadOnlyList<GenesisOp> Operations { get; }
        public IReadOnlyList<string> Evidence { get; }

        public GenesisRequest(
            PrincipalId owner,
            string title,
            GrammarBinding grammar = null,
            IReadOnlyList<GenesisDeclaration> declarations = null,
            IReadOnlyList<GenesisOp> operations = null,
            IReadOnlyList<string> evidence = null)
        {
            Owner = owner;
            Title = title ?? throw new ArgumentNullException(nameof(title));
            Grammar = grammar;
            Declarations = declarations ?? Array.Empty<GenesisDeclaration>();
            Operations = operations ?? Array.Empty<GenesisOp>();
            Evidence = evidence ?? Array.Empty<string>();
        }
    }

    public abstract class FactBatchStanding
    {
        private FactBatchStanding() { }

        public static FactBatchStanding Canonical(string evidence) => new CanonicalStanding(evidence);
        public static FactBatchStanding Claimed(SubjectId by) => new ClaimedStanding(by);
        public static readonly FactBatchStanding Ruled = new RuledStanding();

        public sealed class CanonicalStanding : FactBatchStanding
        {
            public string Evidence { get; }
            public CanonicalStanding(string evidence)
            {
                Evidence = evidence ?? throw new ArgumentNullException(nameof(evidence));
            }
        }

        public sealed class ClaimedStanding : FactBatchStanding
        {
            public SubjectId By { get; }
            public ClaimedStanding(SubjectId by) { By = by; }
        }

        public sealed class RuledStanding : FactBatchStanding { }
    }

    public sealed class FactBatchItem
    {
        public DraftHandle? Handle { get; }
        public string Label { get; }
        public FactKey Key { get; }
        public Statement Statement { get; }
        public FactBatchStanding Standing { get; }
        public IReadOnlyList<string> Evidence { get; }
        public EntityId? WitnessAt { get; }
        public IReadOnlyList<SubjectId> DeliverTo { get; }
        public Confidence Confidence { get; }

        public FactBatchItem(
            string label,
            Statement statement,
            FactBatchStanding standing,
            Confidence confidence,
            DraftHandle? handle = null,
            FactKey key = null,
            IReadOnlyList<string> evidence = null,
            EntityId? witnessAt = null,
            IReadOnlyList<SubjectId> deliverTo = null)
        {
            Handle = handle;
            Label = label ?? throw new ArgumentNullException(nameof(label));
            Key = key ?? FactKey.None;
            Statement = statement;
            Standing = standing ?? throw new ArgumentNullException(nameof(standing));
            Evidence = evidence ?? Array.Empty<string>();
            WitnessAt = witnessAt;
            DeliverTo = deliverTo ?? Array.Empty<SubjectId>();
            Confidence = confidence;
        }
    }

    public sealed class SubmitRequest
    {
        public ulong ExpectedRevision { get; }
        public NarrativeCommand Command { get; }

        public SubmitRequest(ulong expectedRevision, NarrativeCommand command)
        {
            ExpectedRevision = expectedRevision;
            Command = command ?? throw new ArgumentNullException(nameof(command));
        }
    }

    public abstract class NarrativeCommand
    {
        private NarrativeCommand() { }

        public static NarrativeCommand AdvanceTime(uint minutes) => new AdvanceTimeCommand(minutes);

        public static NarrativeCommand RegisterSubject(
            DraftHandle handle,
            string label,
            SubjectKind kind,
            IReadOnlyList<AffordanceId> affordances = null,
            EntityId? position = null,
            ImportKey? importKey = null) =>
            new RegisterSubjectCommand(handle, label, kind, affordances, position, importKey);

        public static NarrativeCommand RegisterPlace(
            DraftHandle handle,
            string label,
            EntityId? container = null,
            PlaceKey key = null) =>
            new RegisterPlaceCommand(handle, label, container, key);

        public static NarrativeCommand DeclareRoute(
            DraftHandle handle,
            string label,
            EntityId from,
            EntityId to,
            AccessKind access,
            uint cost) =>
            new DeclareRouteCommand(handle, label, from, to, access, cost);

        public static NarrativeCommand SetRouteOpen(EdgeId route, bool open) =>
            new SetRouteOpenCommand(route, open);

        public static NarrativeCommand RelocateSubject(SubjectId subject, EdgeId route) =>
            new RelocateSubjectCommand(subject, route);

        public static NarrativeCommand OpenRouteAndRelocate(SubjectId subject, EdgeId route) =>
            new OpenRouteAndRelocateCommand(subject, route);

        public static NarrativeCommand DeclareChannel(
            DraftHandle handle,
            string label,
            ChannelReach reach,
            SubjectId? controller = null) =>
            new DeclareChannelCommand(handle, label, reach, controller);

        public static NarrativeCommand SetChannelReach(EntityId channel, ChannelReach reach) =>
            new SetChannelReachCommand(channel, reach);

        public static NarrativeCommand GrantAffordance(SubjectId subject, AffordanceId affordance) =>
            new GrantAffordanceCommand(subject, affordance);

        public static NarrativeCommand RevokeAffordance(SubjectId subject, AffordanceId affordance) =>
            new RevokeAffordanceCommand(subject, affordance);

        public static NarrativeCommand RetireSubject(SubjectId subject) =>
            new RetireSubjectCommand(subject);

        public static NarrativeCommand DeclareFactsBatch(IReadOnlyList<FactBatchItem> items) =>
            new DeclareFactsBatchCommand(items);

        public static NarrativeCommand AcquireKnowledge(
            SubjectId subject,
            EntityId fact,
            AuthoredSource source,
            Confidence confidence) =>
            new AcquireKnowledgeCommand(subject, fact, source, confidence);

        public static NarrativeCommand CommunicateFact(SubjectId speaker, EntityId fact, Audience to) =>
            new CommunicateFactCommand(speaker, fact, to);

        public static NarrativeCommand WitnessFactAtPlace(EntityId fact, EntityId place, Confidence confidence) =>
            new WitnessFactAtPlaceCommand(fact, place, confidence);

        public static NarrativeCommand ForgetKnowledge(SubjectId subject, EntityId fact) =>
            new ForgetKnowledgeCommand(subject, fact);

        public static NarrativeCommand ForgetKnowledgeBatch(SubjectId subject, IReadOnlyList<EntityId> facts) =>
            new ForgetKnowledgeBatchCommand(subject, facts);

        public static NarrativeCommand GrantAuthority(SubjectId holder, AuthorityKindName kind, AuthorityTarget over) =>
            new GrantAuthorityCommand(holder, kind, over);

        public static NarrativeCommand RevokeAuthority(SubjectId holder, AuthorityKindName kind, AuthorityTarget over) =>
            new RevokeAuthorityCommand(holder, kind, over);

        public static NarrativeCommand OpenOffice(
            SubjectId institution,
            OfficeName office,
            IReadOnlyList<AuthorityKindName> delegated = null) =>
            new OpenOfficeCommand(institution, office, delegated);

        public static NarrativeCommand CloseOffice(SubjectId institution, OfficeName office) =>
            new CloseOfficeCommand(institution, office);

        public static NarrativeCommand InstallIncumbent(SubjectId institution, OfficeName office, SubjectId incumbent) =>
            new InstallIncumbentCommand(institution, office, incumbent);

        public static NarrativeCommand VacateOffice(SubjectId institution, OfficeName office) =>
            new VacateOfficeCommand(institution, office);

        public static NarrativeCommand OpenForum(GrievanceKindName grievance, SubjectId forum, AuthorityTarget standing) =>
            new OpenForumCommand(grievance, forum, standing);

        public static NarrativeCommand CloseForum(GrievanceKindName grievance) =>
            new CloseForumCommand(grievance);

        public static NarrativeCommand CreateCommitment(
            SubjectId subject,
            SubjectId? counterparty,
            CommitmentKind kind,
            FictionalMinutes due,
            TickMinutes? period,
            IReadOnlyList<BoundPrecondition> checks,
            Statement statement) =>
            new CreateCommitmentCommand(subject, counterparty, kind, due, period, checks, statement);

        public static NarrativeCommand DischargeCommitment(SubjectId subject, CommitmentKey key) =>
            new DischargeCommitmentCommand(subject, key);

        public static NarrativeCommand BindDependency(SubjectId subject, DependencyTarget target) =>
            new BindDependencyCommand(subject, target);

        public static NarrativeCommand ReleaseDependency(SubjectId subject, DependencyTarget target) =>
            new ReleaseDependencyCommand(subject, target);

        public static NarrativeCommand AdvancePressure(PressureSource source, SubjectId target, uint by) =>
            new AdvancePressureCommand(source, target, by);

        public static NarrativeCommand ReducePressure(PressureSource source, SubjectId target, uint by) =>
            new ReducePressureCommand(source, target, by);

        public static NarrativeCommand ResolvePressure(PressureSource source, SubjectId target) =>
            new ResolvePressureCommand(source, target);

        public static NarrativeCommand Act(
            SubjectId actor,
            AffordanceId affordance,
            IReadOnlyList<RoleBinding> bindings = null,
            IReadOnlyList<ProposedEffect> proposed = null,
            Statement? speech = null,
            Statement? display = null,
            byte[] orderPayload = null) =>
            new ActCommand(actor, affordance, bindings, proposed, speech, display, orderPayload);

        public sealed class AdvanceTimeCommand : NarrativeCommand
        {
            public uint Minutes { get; }
            public AdvanceTimeCommand(uint minutes) { Minutes = minutes; }
        }

        public sealed class RegisterSubjectCommand : NarrativeCommand
        {
            public DraftHandle Handle { get; }
            public string Label { get; }
            public SubjectKind Kind { get; }
            public IReadOnlyList<AffordanceId> Affordances { get; }
            public EntityId? Position { get; }
            public ImportKey? ImportKey { get; }

            public RegisterSubjectCommand(
                DraftHandle handle,
                string label,
                SubjectKind kind,
                IReadOnlyList<AffordanceId> affordances,
                EntityId? position,
                ImportKey? importKey)
            {
                Handle = handle;
                Label = label ?? throw new ArgumentNullException(nameof(label));
                Kind = kind;
                Affordances = affordances ?? Array.Empty<AffordanceId>();
                Position = position;
                ImportKey = importKey;
            }
        }

        public sealed class RegisterPlaceCommand : NarrativeCommand
        {
            public DraftHandle Handle { get; }
            public string Label { get; }
            public EntityId? Container { get; }
            public PlaceKey Key { get; }

            public RegisterPlaceCommand(DraftHandle handle, string label, EntityId? container, PlaceKey key)
            {
                Handle = handle;
                Label = label ?? throw new ArgumentNullException(nameof(label));
                Container = container;
                Key = key ?? PlaceKey.None;
            }
        }

        public sealed class DeclareRouteCommand : NarrativeCommand
        {
            public DraftHandle Handle { get; }
            public string Label { get; }
            public EntityId From { get; }
            public EntityId To { get; }
            public AccessKind Access { get; }
            public uint Cost { get; }

            public DeclareRouteCommand(
                DraftHandle handle,
                string label,
                EntityId from,
                EntityId to,
                AccessKind access,
                uint cost)
            {
                Handle = handle;
                Label = label ?? throw new ArgumentNullException(nameof(label));
                From = from;
                To = to;
                Access = access ?? throw new ArgumentNullException(nameof(access));
                Cost = cost;
            }
        }

        public sealed class SetRouteOpenCommand : NarrativeCommand
        {
            public EdgeId Route { get; }
            public bool Open { get; }
            public SetRouteOpenCommand(EdgeId route, bool open) { Route = route; Open = open; }
        }

        public sealed class RelocateSubjectCommand : NarrativeCommand
        {
            public SubjectId Subject { get; }
            public EdgeId Route { get; }
            public RelocateSubjectCommand(SubjectId subject, EdgeId route) { Subject = subject; Route = route; }
        }

        public sealed class OpenRouteAndRelocateCommand : NarrativeCommand
        {
            public SubjectId Subject { get; }
            public EdgeId Route { get; }
            public OpenRouteAndRelocateCommand(SubjectId subject, EdgeId route) { Subject = subject; Route = route; }
        }

        public sealed class DeclareChannelCommand : NarrativeCommand
        {
            public DraftHandle Handle { get; }
            public string Label { get; }
            public ChannelReach Reach { get; }
            public SubjectId? Controller { get; }

            public DeclareChannelCommand(DraftHandle handle, string label, ChannelReach reach, SubjectId? controller)
            {
                Handle = handle;
                Label = label ?? throw new ArgumentNullException(nameof(label));
                Reach = reach ?? throw new ArgumentNullException(nameof(reach));
                Controller = controller;
            }
        }

        public sealed class SetChannelReachCommand : NarrativeCommand
        {
            public EntityId Channel { get; }
            public ChannelReach Reach { get; }

            public SetChannelReachCommand(EntityId channel, ChannelReach reach)
            {
                Channel = channel;
                Reach = reach ?? throw new ArgumentNullException(nameof(reach));
            }
        }

        public sealed class GrantAffordanceCommand : NarrativeCommand
        {
            public SubjectId Subject { get; }
            public AffordanceId Affordance { get; }
            public GrantAffordanceCommand(SubjectId subject, AffordanceId affordance) { Subject = subject; Affordance = affordance; }
        }

        public sealed class RevokeAffordanceCommand : NarrativeCommand
        {
            public SubjectId Subject { get; }
            public AffordanceId Affordance { get; }
            public RevokeAffordanceCommand(SubjectId subject, AffordanceId affordance) { Subject = subject; Affordance = affordance; }
        }

        public sealed class RetireSubjectCommand : NarrativeCommand
        {
            public SubjectId Subject { get; }
            public RetireSubjectCommand(SubjectId subject) { Subject = subject; }
        }

        public sealed class DeclareFactsBatchCommand : NarrativeCommand
        {
            public IReadOnlyList<FactBatchItem> Items { get; }
            public DeclareFactsBatchCommand(IReadOnlyList<FactBatchItem> items) { Items = items ?? Array.Empty<FactBatchItem>(); }
        }

        public sealed class AcquireKnowledgeCommand : NarrativeCommand
        {
            public SubjectId Subject { get; }
            public EntityId Fact { get; }
            public AuthoredSource Source { get; }
            public Confidence Confidence { get; }

            public AcquireKnowledgeCommand(SubjectId subject, EntityId fact, AuthoredSource source, Confidence confidence)
            {
                Subject = subject;
                Fact = fact;
                Source = source ?? throw new ArgumentNullException(nameof(source));
                Confidence = confidence;
            }
        }

        public sealed class CommunicateFactCommand : NarrativeCommand
        {
            public SubjectId Speaker { get; }
            public EntityId Fact { get; }
            public Audience To { get; }

            public CommunicateFactCommand(SubjectId speaker, EntityId fact, Audience to)
            {
                Speaker = speaker;
                Fact = fact;
                To = to ?? throw new ArgumentNullException(nameof(to));
            }
        }

        public sealed class WitnessFactAtPlaceCommand : NarrativeCommand
        {
            public EntityId Fact { get; }
            public EntityId Place { get; }
            public Confidence Confidence { get; }

            public WitnessFactAtPlaceCommand(EntityId fact, EntityId place, Confidence confidence)
            {
                Fact = fact;
                Place = place;
                Confidence = confidence;
            }
        }

        public sealed class ForgetKnowledgeCommand : NarrativeCommand
        {
            public SubjectId Subject { get; }
            public EntityId Fact { get; }
            public ForgetKnowledgeCommand(SubjectId subject, EntityId fact) { Subject = subject; Fact = fact; }
        }

        public sealed class ForgetKnowledgeBatchCommand : NarrativeCommand
        {
            public SubjectId Subject { get; }
            public IReadOnlyList<EntityId> Facts { get; }

            public ForgetKnowledgeBatchCommand(SubjectId subject, IReadOnlyList<EntityId> facts)
            {
                Subject = subject;
                Facts = facts ?? Array.Empty<EntityId>();
            }
        }

        public sealed class GrantAuthorityCommand : NarrativeCommand
        {
            public SubjectId Holder { get; }
            public AuthorityKindName Kind { get; }
            public AuthorityTarget Over { get; }

            public GrantAuthorityCommand(SubjectId holder, AuthorityKindName kind, AuthorityTarget over)
            {
                Holder = holder;
                Kind = kind;
                Over = over ?? throw new ArgumentNullException(nameof(over));
            }
        }

        public sealed class RevokeAuthorityCommand : NarrativeCommand
        {
            public SubjectId Holder { get; }
            public AuthorityKindName Kind { get; }
            public AuthorityTarget Over { get; }

            public RevokeAuthorityCommand(SubjectId holder, AuthorityKindName kind, AuthorityTarget over)
            {
                Holder = holder;
                Kind = kind;
                Over = over ?? throw new ArgumentNullException(nameof(over));
            }
        }

        public sealed class OpenOfficeCommand : NarrativeCommand
        {
            public SubjectId Institution { get; }
            public OfficeName Office { get; }
            public IReadOnlyList<AuthorityKindName> Delegated { get; }

            public OpenOfficeCommand(SubjectId institution, OfficeName office, IReadOnlyList<AuthorityKindName> delegated)
            {
                Institution = institution;
                Office = office;
                Delegated = delegated ?? Array.Empty<AuthorityKindName>();
            }
        }

        public sealed class CloseOfficeCommand : NarrativeCommand
        {
            public SubjectId Institution { get; }
            public OfficeName Office { get; }
            public CloseOfficeCommand(SubjectId institution, OfficeName office) { Institution = institution; Office = office; }
        }

        public sealed class InstallIncumbentCommand : NarrativeCommand
        {
            public SubjectId Institution { get; }
            public OfficeName Office { get; }
            public SubjectId Incumbent { get; }

            public InstallIncumbentCommand(SubjectId institution, OfficeName office, SubjectId incumbent)
            {
                Institution = institution;
                Office = office;
                Incumbent = incumbent;
            }
        }

        public sealed class VacateOfficeCommand : NarrativeCommand
        {
            public SubjectId Institution { get; }
            public OfficeName Office { get; }
            public VacateOfficeCommand(SubjectId institution, OfficeName office) { Institution = institution; Office = office; }
        }

        public sealed class OpenForumCommand : NarrativeCommand
        {
            public GrievanceKindName Grievance { get; }
            public SubjectId Forum { get; }
            public AuthorityTarget Standing { get; }

            public OpenForumCommand(GrievanceKindName grievance, SubjectId forum, AuthorityTarget standing)
            {
                Grievance = grievance;
                Forum = forum;
                Standing = standing ?? throw new ArgumentNullException(nameof(standing));
            }
        }

        public sealed class CloseForumCommand : NarrativeCommand
        {
            public GrievanceKindName Grievance { get; }
            public CloseForumCommand(GrievanceKindName grievance) { Grievance = grievance; }
        }

        public sealed class CreateCommitmentCommand : NarrativeCommand
        {
            public SubjectId Subject { get; }
            public SubjectId? Counterparty { get; }
            public CommitmentKind Kind { get; }
            public FictionalMinutes Due { get; }
            public TickMinutes? Period { get; }
            public IReadOnlyList<BoundPrecondition> Checks { get; }
            public Statement Statement { get; }

            public CreateCommitmentCommand(
                SubjectId subject,
                SubjectId? counterparty,
                CommitmentKind kind,
                FictionalMinutes due,
                TickMinutes? period,
                IReadOnlyList<BoundPrecondition> checks,
                Statement statement)
            {
                Subject = subject;
                Counterparty = counterparty;
                Kind = kind;
                Due = due;
                Period = period;
                Checks = checks ?? Array.Empty<BoundPrecondition>();
                Statement = statement;
            }
        }

        public sealed class DischargeCommitmentCommand : NarrativeCommand
        {
            public SubjectId Subject { get; }
            public CommitmentKey Key { get; }
            public DischargeCommitmentCommand(SubjectId subject, CommitmentKey key) { Subject = subject; Key = key; }
        }

        public sealed class BindDependencyCommand : NarrativeCommand
        {
            public SubjectId Subject { get; }
            public DependencyTarget Target { get; }
            public BindDependencyCommand(SubjectId subject, DependencyTarget target)
            {
                Subject = subject;
                Target = target ?? throw new ArgumentNullException(nameof(target));
            }
        }

        public sealed class ReleaseDependencyCommand : NarrativeCommand
        {
            public SubjectId Subject { get; }
            public DependencyTarget Target { get; }
            public ReleaseDependencyCommand(SubjectId subject, DependencyTarget target)
            {
                Subject = subject;
                Target = target ?? throw new ArgumentNullException(nameof(target));
            }
        }

        public sealed class AdvancePressureCommand : NarrativeCommand
        {
            public PressureSource Source { get; }
            public SubjectId Target { get; }
            public uint By { get; }

            public AdvancePressureCommand(PressureSource source, SubjectId target, uint by)
            {
                Source = source ?? throw new ArgumentNullException(nameof(source));
                Target = target;
                By = by;
            }
        }

        public sealed class ReducePressureCommand : NarrativeCommand
        {
            public PressureSource Source { get; }
            public SubjectId Target { get; }
            public uint By { get; }

            public ReducePressureCommand(PressureSource source, SubjectId target, uint by)
            {
                Source = source ?? throw new ArgumentNullException(nameof(source));
                Target = target;
                By = by;
            }
        }

        public sealed class ResolvePressureCommand : NarrativeCommand
        {
            public PressureSource Source { get; }
            public SubjectId Target { get; }

            public ResolvePressureCommand(PressureSource source, SubjectId target)
            {
                Source = source ?? throw new ArgumentNullException(nameof(source));
                Target = target;
            }
        }

        public sealed class ActCommand : NarrativeCommand
        {
            public SubjectId Actor { get; }
            public AffordanceId Affordance { get; }
            public IReadOnlyList<RoleBinding> Bindings { get; }
            public IReadOnlyList<ProposedEffect> Proposed { get; }
            public Statement? Speech { get; }
            public Statement? Display { get; }
            public byte[] OrderPayload { get; }

            public ActCommand(
                SubjectId actor,
                AffordanceId affordance,
                IReadOnlyList<RoleBinding> bindings,
                IReadOnlyList<ProposedEffect> proposed,
                Statement? speech,
                Statement? display,
                byte[] orderPayload)
            {
                Actor = actor;
                Affordance = affordance;
                Bindings = bindings ?? Array.Empty<RoleBinding>();
                Proposed = proposed ?? Array.Empty<ProposedEffect>();
                Speech = speech;
                Display = display;
                OrderPayload = orderPayload;
            }
        }
    }

    internal abstract class ObserverQuery
    {
        private ObserverQuery() { }

        public static readonly ObserverQuery Head = new HeadQuery();
        public static ObserverQuery Knowledge(SubjectId actor) => new KnowledgeQuery(actor);

        public sealed class HeadQuery : ObserverQuery { }

        public sealed class KnowledgeQuery : ObserverQuery
        {
            public SubjectId Actor { get; }
            public KnowledgeQuery(SubjectId actor) { Actor = actor; }
        }
    }

    internal abstract class SystemQuery
    {
        private SystemQuery() { }

        public static SystemQuery PullDeltas(ulong fromRevision, uint maxCommits) =>
            new PullDeltasQuery(fromRevision, maxCommits);

        public static SystemQuery PullArchivedOrders(ulong fromIndex, uint maxItems) =>
            new PullArchivedOrdersQuery(fromIndex, maxItems);

        public static SystemQuery SubjectsAtPlace(EntityId place) =>
            new SubjectsAtPlaceQuery(place);

        public static SystemQuery LookupImportKey(ImportKey key) =>
            new LookupImportKeyQuery(key);

        public static SystemQuery CheckGate(SubjectId actor, IReadOnlyList<BoundPrecondition> checks) =>
            new CheckGateQuery(actor, checks);

        public static SystemQuery CheckAffordance(
            SubjectId actor,
            AffordanceId affordance,
            IReadOnlyList<RoleBinding> bindings = null) =>
            new CheckAffordanceQuery(actor, affordance, bindings);

        public sealed class PullDeltasQuery : SystemQuery
        {
            public ulong FromRevision { get; }
            public uint MaxCommits { get; }

            public PullDeltasQuery(ulong fromRevision, uint maxCommits)
            {
                FromRevision = fromRevision;
                MaxCommits = maxCommits;
            }
        }

        public sealed class PullArchivedOrdersQuery : SystemQuery
        {
            public ulong FromIndex { get; }
            public uint MaxItems { get; }

            public PullArchivedOrdersQuery(ulong fromIndex, uint maxItems)
            {
                FromIndex = fromIndex;
                MaxItems = maxItems;
            }
        }

        public sealed class SubjectsAtPlaceQuery : SystemQuery
        {
            public EntityId Place { get; }
            public SubjectsAtPlaceQuery(EntityId place) { Place = place; }
        }

        public sealed class LookupImportKeyQuery : SystemQuery
        {
            public ImportKey Key { get; }
            public LookupImportKeyQuery(ImportKey key) { Key = key; }
        }

        public sealed class CheckGateQuery : SystemQuery
        {
            public SubjectId Actor { get; }
            public IReadOnlyList<BoundPrecondition> Checks { get; }

            public CheckGateQuery(SubjectId actor, IReadOnlyList<BoundPrecondition> checks)
            {
                Actor = actor;
                Checks = checks ?? Array.Empty<BoundPrecondition>();
            }
        }

        public sealed class CheckAffordanceQuery : SystemQuery
        {
            public SubjectId Actor { get; }
            public AffordanceId Affordance { get; }
            public IReadOnlyList<RoleBinding> Bindings { get; }

            public CheckAffordanceQuery(
                SubjectId actor,
                AffordanceId affordance,
                IReadOnlyList<RoleBinding> bindings)
            {
                Actor = actor;
                Affordance = affordance;
                Bindings = bindings ?? Array.Empty<RoleBinding>();
            }
        }
    }

    internal abstract class QueryRequest
    {
        private QueryRequest() { }

        public static QueryRequest Observer(ObserverQuery query) => new ObserverRequest(query);
        public static QueryRequest System(SystemQuery query) => new SystemRequest(query);

        public sealed class ObserverRequest : QueryRequest
        {
            public ObserverQuery Query { get; }
            public ObserverRequest(ObserverQuery query) { Query = query ?? throw new ArgumentNullException(nameof(query)); }
        }

        public sealed class SystemRequest : QueryRequest
        {
            public SystemQuery Query { get; }
            public SystemRequest(SystemQuery query) { Query = query ?? throw new ArgumentNullException(nameof(query)); }
        }
    }
}
