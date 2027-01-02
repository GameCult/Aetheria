using System;
using System.Collections.Generic;

namespace Aetheria.Aetherlight.Sifter
{
    public readonly struct OfficeSeat : IEquatable<OfficeSeat>, IComparable<OfficeSeat>
    {
        public SubjectId Institution { get; }
        public OfficeName OfficeName { get; }

        public OfficeSeat(SubjectId institution, OfficeName officeName)
        {
            Institution = institution;
            OfficeName = officeName;
        }

        public bool Equals(OfficeSeat other)
        {
            return Institution.Equals(other.Institution)
                && string.Equals(OfficeName.Value, other.OfficeName.Value, StringComparison.Ordinal);
        }

        public override bool Equals(object obj) => obj is OfficeSeat other && Equals(other);

        public override int GetHashCode()
        {
            var hc = new HashCode();
            hc.Add(Institution);
            hc.Add(OfficeName.Value, StringComparer.Ordinal);
            return hc.ToHashCode();
        }

        public int CompareTo(OfficeSeat other)
        {
            int cmp = Institution.CompareTo(other.Institution);
            if (cmp != 0) return cmp;
            return StringComparer.Ordinal.Compare(OfficeName.Value, other.OfficeName.Value);
        }

        public override string ToString() => $"{Institution}:{OfficeName}";

        public static bool operator ==(OfficeSeat left, OfficeSeat right) => left.Equals(right);
        public static bool operator !=(OfficeSeat left, OfficeSeat right) => !left.Equals(right);
    }

    public enum DependencyTargetKind
    {
        Resource = 0,
        Route = 1,
        Subject = 2,
    }

    public readonly struct DependencyTargetKey : IEquatable<DependencyTargetKey>, IComparable<DependencyTargetKey>
    {
        public DependencyTargetKind Kind { get; }
        public Guid Id { get; }

        public DependencyTargetKey(DependencyTargetKind kind, Guid id)
        {
            Kind = kind;
            Id = id;
        }

        public static DependencyTargetKey FromWire(DependencyTarget target)
        {
            if (target == null) throw new ArgumentNullException(nameof(target));
            if (target is DependencyTarget.ResourceTarget res)
            {
                return new DependencyTargetKey(DependencyTargetKind.Resource, res.Id.Value);
            }
            if (target is DependencyTarget.RouteTarget route)
            {
                return new DependencyTargetKey(DependencyTargetKind.Route, route.Id.Value);
            }
            if (target is DependencyTarget.SubjectTarget subj)
            {
                return new DependencyTargetKey(DependencyTargetKind.Subject, subj.Id.Value);
            }

            throw new ArgumentException($"Unsupported DependencyTarget '{target.GetType().Name}'.", nameof(target));
        }

        public bool Equals(DependencyTargetKey other) => Kind == other.Kind && Id.Equals(other.Id);
        public override bool Equals(object obj) => obj is DependencyTargetKey other && Equals(other);
        public override int GetHashCode() => HashCode.Combine((int)Kind, Id);

        public int CompareTo(DependencyTargetKey other)
        {
            int cmp = ((int)Kind).CompareTo((int)other.Kind);
            return cmp != 0 ? cmp : Id.CompareTo(other.Id);
        }
    }

    public enum PressureSourceKind
    {
        Commitment = 0,
        Dependency = 1,
        Subject = 2,
    }

    public readonly struct PressureSourceKey : IEquatable<PressureSourceKey>, IComparable<PressureSourceKey>
    {
        public PressureSourceKind Kind { get; }
        public Guid PrimaryId { get; }
        public uint Index { get; }
        public DependencyTargetKind DependencyKind { get; }
        private readonly Guid _commitmentSubject;

        private PressureSourceKey(
            PressureSourceKind kind,
            Guid primaryId,
            uint index,
            DependencyTargetKind dependencyKind,
            Guid commitmentSubject)
        {
            Kind = kind;
            PrimaryId = primaryId;
            Index = index;
            DependencyKind = dependencyKind;
            _commitmentSubject = commitmentSubject;
        }

        public static PressureSourceKey Commitment(SubjectId subject, CommitmentKey key)
        {
            return new PressureSourceKey(
                PressureSourceKind.Commitment,
                key.Command.Value,
                key.Index,
                (DependencyTargetKind)0,
                subject.Value);
        }

        public static PressureSourceKey FromWire(PressureSource source)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            if (source is PressureSource.CommitmentSource cs)
            {
                return Commitment(cs.Subject, cs.Key);
            }
            if (source is PressureSource.DependencySource ds)
            {
                DependencyTargetKey dtk = DependencyTargetKey.FromWire(ds.Target);
                return new PressureSourceKey(PressureSourceKind.Dependency, dtk.Id, 0, dtk.Kind, Guid.Empty);
            }
            if (source is PressureSource.SubjectSource ss)
            {
                return new PressureSourceKey(PressureSourceKind.Subject, ss.Id.Value, 0, (DependencyTargetKind)0, Guid.Empty);
            }

            throw new ArgumentException($"Unsupported PressureSource '{source.GetType().Name}'.", nameof(source));
        }

        public bool Equals(PressureSourceKey other)
        {
            return Kind == other.Kind
                && PrimaryId.Equals(other.PrimaryId)
                && Index == other.Index
                && DependencyKind == other.DependencyKind
                && _commitmentSubject.Equals(other._commitmentSubject);
        }

        public override bool Equals(object obj) => obj is PressureSourceKey other && Equals(other);

        public override int GetHashCode() =>
            HashCode.Combine((int)Kind, PrimaryId, Index, (int)DependencyKind, _commitmentSubject);

        public int CompareTo(PressureSourceKey other)
        {
            int cmp = ((int)Kind).CompareTo((int)other.Kind);
            if (cmp != 0) return cmp;
            cmp = _commitmentSubject.CompareTo(other._commitmentSubject);
            if (cmp != 0) return cmp;
            cmp = ((int)DependencyKind).CompareTo((int)other.DependencyKind);
            if (cmp != 0) return cmp;
            cmp = PrimaryId.CompareTo(other.PrimaryId);
            return cmp != 0 ? cmp : Index.CompareTo(other.Index);
        }
    }

    public sealed class SubjectEntry
    {
        public SubjectId Id { get; }
        public SubjectKind Kind { get; }
        public ImportKey? ImportKey { get; }
        public bool Retired { get; internal set; }

        public SubjectEntry(SubjectId id, SubjectKind kind, ImportKey? importKey)
        {
            Id = id;
            Kind = kind;
            ImportKey = importKey;
        }
    }

    public sealed class EntityEntry
    {
        public EntityId Id { get; }
        public EntityKind Kind { get; }
        public EntityId? Container { get; }
        public ImportKey? ImportKey { get; }

        public EntityEntry(EntityId id, EntityKind kind, EntityId? container, ImportKey? importKey)
        {
            Id = id;
            Kind = kind;
            Container = container;
            ImportKey = importKey;
        }
    }

    public sealed class RouteEntry
    {
        public EdgeId Id { get; }
        public EntityId From { get; }
        public EntityId To { get; }
        public bool Open { get; internal set; }

        public RouteEntry(EdgeId id, EntityId from, EntityId to, bool open)
        {
            Id = id;
            From = from;
            To = to;
            Open = open;
        }
    }

    public sealed class ChannelEntry
    {
        public EntityId Id { get; }
        public ChannelReach Reach { get; internal set; }
        public SubjectId? Controller { get; internal set; }

        public ChannelEntry(EntityId id, ChannelReach reach, SubjectId? controller)
        {
            Id = id;
            Reach = reach ?? throw new ArgumentNullException(nameof(reach));
            Controller = controller;
        }
    }

    public sealed class FactEntry
    {
        private readonly HashSet<ulong> _acquiredRevisions = new HashSet<ulong>();

        public EntityId Id { get; }
        public ParsedFactKey Key { get; }
        public FactStandingView Standing { get; }
        public ulong DeclaredAtRevision { get; }
        public string Label { get; }
        public IReadOnlyCollection<ulong> AcquiredRevisions => _acquiredRevisions;

        public FactEntry(
            EntityId id,
            ParsedFactKey key,
            FactStandingView standing,
            ulong declaredAtRevision,
            string label = null)
        {
            Id = id;
            Key = key ?? ParsedFactKey.None;
            Standing = standing ?? throw new ArgumentNullException(nameof(standing));
            DeclaredAtRevision = declaredAtRevision;
            Label = label ?? string.Empty;
        }

        internal void RecordAcquisition(ulong revision)
        {
            _acquiredRevisions.Add(revision);
        }

        public bool WasDeclaredOrAcquiredInRange(ulong minRev, ulong maxRev)
        {
            if (DeclaredAtRevision >= minRev && DeclaredAtRevision <= maxRev)
            {
                return true;
            }

            foreach (ulong rev in _acquiredRevisions)
            {
                if (rev >= minRev && rev <= maxRev)
                {
                    return true;
                }
            }

            return false;
        }
    }

    public sealed class CommitmentEntry
    {
        public SubjectId Subject { get; }
        public CommitmentKey Key { get; }
        public CommitmentKind Kind { get; }
        public SubjectId? Counterparty { get; }
        public FictionalMinutes Due { get; }
        public TickMinutes? Period { get; }
        public ulong CreatedAtRevision { get; }

        public CommitmentEntry(
            SubjectId subject,
            CommitmentKey key,
            CommitmentKind kind,
            SubjectId? counterparty,
            FictionalMinutes due,
            TickMinutes? period,
            ulong createdAtRevision)
        {
            Subject = subject;
            Key = key;
            Kind = kind;
            Counterparty = counterparty;
            Due = due;
            Period = period;
            CreatedAtRevision = createdAtRevision;
        }
    }

    public sealed class ReputationEventEntry
    {
        public string EventRef { get; }
        public EntityId FactId { get; }
        public ulong DeclaredAtRevision { get; }

        public ReputationEventEntry(string eventRef, EntityId factId, ulong declaredAtRevision)
        {
            EventRef = eventRef ?? throw new ArgumentNullException(nameof(eventRef));
            FactId = factId;
            DeclaredAtRevision = declaredAtRevision;
        }
    }

    public readonly struct KnowledgeEntry
    {
        public Confidence Confidence { get; }
        public ulong AcquiredAtRevision { get; }

        public KnowledgeEntry(Confidence confidence, ulong acquiredAtRevision)
        {
            Confidence = confidence;
            AcquiredAtRevision = acquiredAtRevision;
        }
    }

    internal sealed class CommitOpTransition
    {
        public int OpIndex { get; }
        public SubjectId? VacatedIncumbent { get; }
        public SubjectId? DisplacedIncumbent { get; }
        public IReadOnlyList<SubjectId> KnowledgeRecipients { get; }

        public CommitOpTransition(
            int opIndex,
            SubjectId? vacatedIncumbent,
            SubjectId? displacedIncumbent,
            IReadOnlyList<SubjectId> knowledgeRecipients)
        {
            OpIndex = opIndex;
            VacatedIncumbent = vacatedIncumbent;
            DisplacedIncumbent = displacedIncumbent;
            KnowledgeRecipients = knowledgeRecipients ?? Array.Empty<SubjectId>();
        }
    }

    public sealed class SiftProjection
    {
        private readonly Dictionary<SubjectId, SubjectEntry> _subjects =
            new Dictionary<SubjectId, SubjectEntry>();
        private readonly Dictionary<SubjectId, EntityId> _subjectPositions =
            new Dictionary<SubjectId, EntityId>();
        private readonly Dictionary<EntityId, EntityEntry> _entities =
            new Dictionary<EntityId, EntityEntry>();
        private readonly Dictionary<EntityId, EntityId> _placeContainers =
            new Dictionary<EntityId, EntityId>();
        private readonly Dictionary<EntityId, List<EntityId>> _placeChildren =
            new Dictionary<EntityId, List<EntityId>>();
        private readonly Dictionary<EdgeId, RouteEntry> _routes =
            new Dictionary<EdgeId, RouteEntry>();
        private readonly Dictionary<EntityId, ChannelEntry> _channels =
            new Dictionary<EntityId, ChannelEntry>();
        private readonly Dictionary<EntityId, FactEntry> _facts =
            new Dictionary<EntityId, FactEntry>();
        private readonly Dictionary<EntityId, HashSet<SubjectId>> _linkedFactSubjects =
            new Dictionary<EntityId, HashSet<SubjectId>>();
        private readonly Dictionary<SubjectId, HashSet<EntityId>> _subjectLinkedFacts =
            new Dictionary<SubjectId, HashSet<EntityId>>();
        private readonly Dictionary<EntityId, HashSet<SubjectId>> _actedLinkedFactSubjects =
            new Dictionary<EntityId, HashSet<SubjectId>>();
        private readonly Dictionary<(SubjectId Subject, EntityId Fact), KnowledgeEntry> _knowledge =
            new Dictionary<(SubjectId, EntityId), KnowledgeEntry>();
        private readonly Dictionary<SubjectId, HashSet<EntityId>> _subjectKnownFacts =
            new Dictionary<SubjectId, HashSet<EntityId>>();
        private readonly Dictionary<OfficeSeat, SubjectId> _currentIncumbents =
            new Dictionary<OfficeSeat, SubjectId>();
        private readonly Dictionary<SubjectId, SortedSet<OfficeSeat>> _officeByIncumbent =
            new Dictionary<SubjectId, SortedSet<OfficeSeat>>();
        private readonly Dictionary<(SubjectId Subject, CommitmentKey Key), CommitmentEntry> _commitments =
            new Dictionary<(SubjectId, CommitmentKey), CommitmentEntry>();
        private readonly Dictionary<SubjectId, List<CommitmentEntry>> _commitmentsBySubject =
            new Dictionary<SubjectId, List<CommitmentEntry>>();
        private readonly Dictionary<SubjectId, HashSet<DependencyTargetKey>> _dependencies =
            new Dictionary<SubjectId, HashSet<DependencyTargetKey>>();
        private readonly Dictionary<(SubjectId Target, PressureSourceKey Source), uint> _pressureTotals =
            new Dictionary<(SubjectId, PressureSourceKey), uint>();
        private readonly Dictionary<SubjectId, Dictionary<PressureSourceKey, uint>> _pressuresByTarget =
            new Dictionary<SubjectId, Dictionary<PressureSourceKey, uint>>();
        private readonly Dictionary<SubjectId, ulong> _genesisPressureByTarget =
            new Dictionary<SubjectId, ulong>();
        private readonly Dictionary<(SubjectId Subject, ReputationAspect Aspect), List<ReputationEventEntry>> _reputationEvents =
            new Dictionary<(SubjectId, ReputationAspect), List<ReputationEventEntry>>();
        private readonly Dictionary<(SubjectId Subject, ReputationAspect Aspect), HashSet<string>> _reputationEventRefs =
            new Dictionary<(SubjectId, ReputationAspect), HashSet<string>>();
        private readonly Dictionary<EntityId, int> _factKnowledgeHolders =
            new Dictionary<EntityId, int>();
        private readonly Queue<EntityId> _forgottenFactOrder = new Queue<EntityId>();
        private readonly HashSet<EntityId> _forgottenFactQueued = new HashSet<EntityId>();
        private readonly int _maxRetainedFacts;
        private Action<EntityId> _onFactEvicted;

        public SiftProjection(int maxRetainedFacts = 8192)
        {
            if (maxRetainedFacts <= 0) throw new ArgumentOutOfRangeException(nameof(maxRetainedFacts));
            _maxRetainedFacts = maxRetainedFacts;
        }

        internal void SetFactEvictedCallback(Action<EntityId> callback)
        {
            _onFactEvicted = callback;
        }

        public ulong BaselineRevision { get; private set; }
        public IReadOnlyDictionary<SubjectId, SubjectEntry> Subjects => _subjects;
        public IReadOnlyDictionary<SubjectId, EntityId> SubjectPositions => _subjectPositions;
        public IReadOnlyDictionary<EntityId, EntityEntry> Entities => _entities;
        public IReadOnlyDictionary<EntityId, EntityId> PlaceContainers => _placeContainers;
        public IReadOnlyDictionary<EdgeId, RouteEntry> Routes => _routes;
        public IReadOnlyDictionary<EntityId, ChannelEntry> Channels => _channels;
        public IReadOnlyDictionary<EntityId, FactEntry> Facts => _facts;
        public IReadOnlyDictionary<(SubjectId Subject, EntityId Fact), KnowledgeEntry> Knowledge => _knowledge;
        public IReadOnlyDictionary<OfficeSeat, SubjectId> CurrentIncumbents => _currentIncumbents;
        public IReadOnlyDictionary<(SubjectId Subject, CommitmentKey Key), CommitmentEntry> Commitments => _commitments;
        public IReadOnlyDictionary<(SubjectId Target, PressureSourceKey Source), uint> PressureTotals => _pressureTotals;
        public IReadOnlyDictionary<SubjectId, ulong> GenesisPressureByTarget => _genesisPressureByTarget;

        internal void Clear()
        {
            _subjects.Clear();
            _subjectPositions.Clear();
            _entities.Clear();
            _placeContainers.Clear();
            _placeChildren.Clear();
            _routes.Clear();
            _channels.Clear();
            _facts.Clear();
            _linkedFactSubjects.Clear();
            _subjectLinkedFacts.Clear();
            _actedLinkedFactSubjects.Clear();
            _knowledge.Clear();
            _subjectKnownFacts.Clear();
            _currentIncumbents.Clear();
            _officeByIncumbent.Clear();
            _commitments.Clear();
            _commitmentsBySubject.Clear();
            _dependencies.Clear();
            _pressureTotals.Clear();
            _pressuresByTarget.Clear();
            _genesisPressureByTarget.Clear();
            _reputationEvents.Clear();
            _reputationEventRefs.Clear();
            _factKnowledgeHolders.Clear();
            _forgottenFactOrder.Clear();
            _forgottenFactQueued.Clear();
            BaselineRevision = 0UL;
        }

        public bool IsRetired(SubjectId subjectId)
        {
            return _subjects.TryGetValue(subjectId, out SubjectEntry entry) && entry.Retired;
        }

        public bool TryGetIncumbent(SubjectId institution, OfficeName officeName, out SubjectId incumbent)
        {
            return _currentIncumbents.TryGetValue(new OfficeSeat(institution, officeName), out incumbent);
        }

        public bool TryGetOfficesHeld(SubjectId incumbent, out IReadOnlyCollection<OfficeSeat> seats)
        {
            if (_officeByIncumbent.TryGetValue(incumbent, out SortedSet<OfficeSeat> set) && set.Count > 0)
            {
                seats = set;
                return true;
            }

            seats = Array.Empty<OfficeSeat>();
            return false;
        }

        public bool HasLiveOfficeHeld(SubjectId incumbent)
        {
            if (!_officeByIncumbent.TryGetValue(incumbent, out SortedSet<OfficeSeat> set) || set.Count == 0)
            {
                return false;
            }

            foreach (OfficeSeat seat in set)
            {
                if (!IsRetired(seat.Institution))
                {
                    return true;
                }
            }

            return false;
        }

        public bool TryGetLinkedSubjects(EntityId fact, out IReadOnlyCollection<SubjectId> subjects)
        {
            if (_linkedFactSubjects.TryGetValue(fact, out HashSet<SubjectId> set) && set.Count > 0)
            {
                subjects = set;
                return true;
            }

            subjects = Array.Empty<SubjectId>();
            return false;
        }

        public bool TryGetLinkedFacts(SubjectId subject, out IReadOnlyCollection<EntityId> facts)
        {
            if (_subjectLinkedFacts.TryGetValue(subject, out HashSet<EntityId> set) && set.Count > 0)
            {
                facts = set;
                return true;
            }

            facts = Array.Empty<EntityId>();
            return false;
        }

        public bool IsActedLinkedFact(EntityId fact, SubjectId subject)
        {
            return _actedLinkedFactSubjects.TryGetValue(fact, out HashSet<SubjectId> set) && set.Contains(subject);
        }

        public bool TryGetCommitmentsForSubject(SubjectId subject, out IReadOnlyList<CommitmentEntry> commitments)
        {
            if (_commitmentsBySubject.TryGetValue(subject, out List<CommitmentEntry> list) && list.Count > 0)
            {
                commitments = list;
                return true;
            }

            commitments = Array.Empty<CommitmentEntry>();
            return false;
        }

        public ulong GetTotalPressure(SubjectId target)
        {
            if (!_pressuresByTarget.TryGetValue(target, out Dictionary<PressureSourceKey, uint> held))
            {
                return 0UL;
            }

            ulong total = 0UL;
            foreach (KeyValuePair<PressureSourceKey, uint> kvp in held)
            {
                total += kvp.Value;
            }

            return total;
        }

        public bool TryGetSubjectPressure(SubjectId target, out IReadOnlyDictionary<PressureSourceKey, uint> pressures)
        {
            if (_pressuresByTarget.TryGetValue(target, out Dictionary<PressureSourceKey, uint> held) && held.Count > 0)
            {
                pressures = held;
                return true;
            }

            pressures = null;
            return false;
        }

        public uint GetPressure(SubjectId target, PressureSourceKey source)
        {
            return _pressureTotals.TryGetValue((target, source), out uint value) ? value : 0u;
        }

        public bool HasDependency(SubjectId subject, DependencyTargetKey target)
        {
            return _dependencies.TryGetValue(subject, out HashSet<DependencyTargetKey> targets)
                && targets.Contains(target);
        }

        public bool HasKnowledge(SubjectId subject, EntityId fact)
        {
            return _knowledge.ContainsKey((subject, fact));
        }

        public bool TryGetKnowledge(SubjectId subject, EntityId fact, out KnowledgeEntry entry)
        {
            return _knowledge.TryGetValue((subject, fact), out entry);
        }

        public bool TryGetKnownFacts(SubjectId subject, out IReadOnlyCollection<EntityId> facts)
        {
            if (_subjectKnownFacts.TryGetValue(subject, out HashSet<EntityId> set) && set.Count > 0)
            {
                facts = set;
                return true;
            }

            facts = Array.Empty<EntityId>();
            return false;
        }

        public IReadOnlyList<ReputationEventEntry> GetReputationEvents(SubjectId subject, ReputationAspect aspect)
        {
            if (_reputationEvents.TryGetValue((subject, aspect), out List<ReputationEventEntry> list))
            {
                return list;
            }

            return Array.Empty<ReputationEventEntry>();
        }

        public bool TryResolveInstallation(EntityId place, out EntityId installation)
        {
            EntityId current = place;
            HashSet<EntityId> visited = null;
            int depth = 0;

            while (true)
            {
                if (depth > 8)
                {
                    visited ??= new HashSet<EntityId>();
                    if (!visited.Add(current))
                    {
                        break;
                    }
                }

                if (_entities.TryGetValue(current, out EntityEntry entry)
                    && entry.ImportKey.HasValue
                    && string.Equals(entry.ImportKey.Value.Schema, "aetheria.installation", StringComparison.Ordinal))
                {
                    installation = current;
                    return true;
                }

                if (!_placeContainers.TryGetValue(current, out EntityId parent) || parent == current)
                {
                    break;
                }

                current = parent;
                depth++;
            }

            installation = default;
            return false;
        }

        public bool CoversPlace(EntityId root, EntityId candidate)
        {
            EntityId current = candidate;
            HashSet<EntityId> visited = null;
            int depth = 0;

            while (true)
            {
                if (current == root)
                {
                    return true;
                }

                if (depth > 8)
                {
                    visited ??= new HashSet<EntityId>();
                    if (!visited.Add(current))
                    {
                        break;
                    }
                }

                if (!_placeContainers.TryGetValue(current, out EntityId parent) || parent == current)
                {
                    break;
                }

                current = parent;
                depth++;
            }

            return false;
        }

        public List<SubjectId> UnderPlace(EntityId root)
        {
            var under = new SortedSet<SubjectId>();
            var seen = new HashSet<EntityId>();
            var frontier = new Stack<EntityId>();
            frontier.Push(root);

            var placesInSubtree = new HashSet<EntityId>();
            while (frontier.Count > 0)
            {
                EntityId place = frontier.Pop();
                if (!seen.Add(place))
                {
                    continue;
                }

                placesInSubtree.Add(place);
                if (_placeChildren.TryGetValue(place, out List<EntityId> children))
                {
                    for (int i = 0; i < children.Count; i++)
                    {
                        frontier.Push(children[i]);
                    }
                }
            }

            foreach (KeyValuePair<SubjectId, EntityId> kvp in _subjectPositions)
            {
                if (placesInSubtree.Contains(kvp.Value))
                {
                    under.Add(kvp.Key);
                }
            }

            return new List<SubjectId>(under);
        }

        public List<SubjectId> ResolveAudience(SubjectId actor, Audience to)
        {
            if (to is Audience.ColocatedAudience)
            {
                if (!_subjectPositions.TryGetValue(actor, out EntityId here))
                {
                    return new List<SubjectId>();
                }

                var result = new SortedSet<SubjectId>();
                foreach (KeyValuePair<SubjectId, EntityId> kvp in _subjectPositions)
                {
                    if (kvp.Value == here)
                    {
                        result.Add(kvp.Key);
                    }
                }
                return new List<SubjectId>(result);
            }

            if (to is Audience.ChannelAudience ca)
            {
                if (!_channels.TryGetValue(ca.Id, out ChannelEntry channel))
                {
                    return new List<SubjectId>();
                }

                if (channel.Reach is ChannelReach.SubjectsReach sr)
                {
                    var result = new SortedSet<SubjectId>();
                    for (int i = 0; i < sr.Members.Count; i++)
                    {
                        SubjectId member = sr.Members[i];
                        if (!IsRetired(member))
                        {
                            result.Add(member);
                        }
                    }
                    return new List<SubjectId>(result);
                }

                if (channel.Reach is ChannelReach.PlaceReach pr)
                {
                    return UnderPlace(pr.PlaceId);
                }
            }

            return new List<SubjectId>();
        }

        public List<SubjectId> Unheld(EntityId fact, IReadOnlyList<SubjectId> listeners)
        {
            var result = new List<SubjectId>();
            for (int i = 0; i < listeners.Count; i++)
            {
                SubjectId listener = listeners[i];
                if (!_knowledge.ContainsKey((listener, fact)))
                {
                    result.Add(listener);
                }
            }
            return result;
        }

        public List<SubjectId> FanOut(SubjectId speaker, EntityId fact, Audience to)
        {
            List<SubjectId> audience = ResolveAudience(speaker, to);
            var filtered = new List<SubjectId>(audience.Count);
            for (int i = 0; i < audience.Count; i++)
            {
                if (audience[i] != speaker)
                {
                    filtered.Add(audience[i]);
                }
            }
            return Unheld(fact, filtered);
        }

        internal List<CommitOpTransition> ApplyCommit(CommitDelta delta)
        {
            if (delta == null) throw new ArgumentNullException(nameof(delta));
            var transitions = new List<CommitOpTransition>();

            if (delta.Effect is CommitEffect.WorldCreatedEffect created)
            {
                BaselineRevision = delta.Revision;
                ApplyResolvedPatch(created.Resolved, delta.Revision, transitions);
            }
            else if (delta.Effect is CommitEffect.PatchAdmittedEffect admitted)
            {
                ApplyResolvedPatch(admitted.Resolved, delta.Revision, transitions);
            }
            else if (delta.Effect is CommitEffect.ActedEffect acted)
            {
                ApplyActedEffect(acted, delta.Revision, transitions);
            }
            else if (delta.Effect is CommitEffect.TimeAdvancedEffect timed)
            {
                ApplyTimeAdvanced(timed);
            }

            if (delta.Effect is CommitEffect.WorldCreatedEffect && _pressuresByTarget.Count > 0)
            {
                _genesisPressureByTarget.Clear();
                foreach (KeyValuePair<SubjectId, Dictionary<PressureSourceKey, uint>> kvp in _pressuresByTarget)
                {
                    ulong total = 0UL;
                    foreach (uint mag in kvp.Value.Values)
                    {
                        total += mag;
                    }

                    if (total > 0UL)
                    {
                        _genesisPressureByTarget[kvp.Key] = total;
                    }
                }
            }

            return transitions;
        }

        private void ApplyResolvedPatch(
            ResolvedPatch patch,
            ulong revision,
            List<CommitOpTransition> transitions)
        {
            // Declarations are applied strictly before Operations.
            for (int i = 0; i < patch.Subjects.Count; i++)
            {
                ResolvedSubject s = patch.Subjects[i];
                _subjects[s.SubjectId] = new SubjectEntry(s.SubjectId, s.Kind, s.ImportKey);
                if (s.Position.HasValue)
                {
                    _subjectPositions[s.SubjectId] = s.Position.Value;
                }
            }

            for (int i = 0; i < patch.Entities.Count; i++)
            {
                ResolvedEntity e = patch.Entities[i];
                _entities[e.EntityId] = new EntityEntry(e.EntityId, e.Kind, e.Container, e.ImportKey);
                if (e.Container.HasValue)
                {
                    _placeContainers[e.EntityId] = e.Container.Value;
                    if (!_placeChildren.TryGetValue(e.Container.Value, out List<EntityId> children))
                    {
                        children = new List<EntityId>();
                        _placeChildren[e.Container.Value] = children;
                    }
                    children.Add(e.EntityId);
                }
            }

            for (int i = 0; i < patch.Routes.Count; i++)
            {
                ResolvedRoute r = patch.Routes[i];
                _routes[r.EdgeId] = new RouteEntry(r.EdgeId, r.From, r.To, r.Open);
            }

            for (int i = 0; i < patch.Channels.Count; i++)
            {
                ResolvedChannel c = patch.Channels[i];
                _channels[c.EntityId] = new ChannelEntry(c.EntityId, c.Reach, c.Controller);
            }

            for (int i = 0; i < patch.Facts.Count; i++)
            {
                ResolvedFact f = patch.Facts[i];
                ParsedFactKey parsedKey = ParsedFactKey.ParseOrNone(f.ImportKey);
                var entry = new FactEntry(f.EntityId, parsedKey, f.Standing, revision, f.Label);
                _facts[f.EntityId] = entry;

                if (f.Standing is FactStandingView.ClaimedStanding claimed)
                {
                    LinkFactSubject(f.EntityId, claimed.By, fromActedEffect: false);
                }

                if (parsedKey is ParsedFactKey.ReputationKey rep)
                {
                    LinkFactSubject(f.EntityId, rep.Subject, fromActedEffect: false);
                    RecordReputationEvent(rep.Subject, rep.Aspect, rep.EventRef, f.EntityId, revision);
                }
                else if (parsedKey is ParsedFactKey.EconomyRecordKey econ
                    && ParsedFactKey.TryParseAboutSubject(econ.RecordId, out SubjectId aboutSubject))
                {
                    LinkFactSubject(f.EntityId, aboutSubject, fromActedEffect: false);
                }
            }

            for (int i = 0; i < patch.Operations.Count; i++)
            {
                transitions.Add(ApplyOperation(i, patch.Operations[i], revision));
            }

            if (patch.Facts.Count > 0)
            {
                bool enqueuedAny = false;
                for (int i = 0; i < patch.Facts.Count; i++)
                {
                    EntityId factId = patch.Facts[i].EntityId;
                    if (!_factKnowledgeHolders.TryGetValue(factId, out int holders) || holders <= 0)
                    {
                        if (EnqueueUnheldFact(factId))
                        {
                            enqueuedAny = true;
                        }
                    }
                }

                if (enqueuedAny)
                {
                    PruneForgottenFactsIfOverCap();
                }
            }
        }

        private void ApplyActedEffect(
            CommitEffect.ActedEffect acted,
            ulong revision,
            List<CommitOpTransition> transitions)
        {
            // Apply all effects in order first (AssertClaimOp registers new facts), then co-bind ActedEffect facts.
            var mintedFacts = new List<EntityId>();
            if (acted.Speech.HasValue)
            {
                mintedFacts.Add(acted.Speech.Value);
            }
            if (acted.Display.HasValue)
            {
                mintedFacts.Add(acted.Display.Value);
            }

            for (int i = 0; i < acted.Effects.Count; i++)
            {
                ResolvedOp op = acted.Effects[i];
                transitions.Add(ApplyOperation(i, op, revision));
                if (op is ResolvedOp.AssertClaimOp claim && !mintedFacts.Contains(claim.Fact))
                {
                    mintedFacts.Add(claim.Fact);
                }
            }

            // Explicit Target.EntityTarget bound facts in Invocation.Bindings also co-bind with Actor + SubjectTargets.
            IReadOnlyList<RoleBinding> roleBindings = acted.Invocation.Bindings;
            for (int i = 0; i < roleBindings.Count; i++)
            {
                if (roleBindings[i].Target is Target.EntityTarget et
                    && _facts.ContainsKey(et.Id)
                    && !mintedFacts.Contains(et.Id))
                {
                    mintedFacts.Add(et.Id);
                }
            }

            if (mintedFacts.Count > 0)
            {
                bool enqueuedAny = false;
                for (int f = 0; f < mintedFacts.Count; f++)
                {
                    EntityId factId = mintedFacts[f];
                    LinkFactSubject(factId, acted.Actor, fromActedEffect: true);
                    for (int b = 0; b < roleBindings.Count; b++)
                    {
                        if (roleBindings[b].Target is Target.SubjectTarget st)
                        {
                            LinkFactSubject(factId, st.Id, fromActedEffect: true);
                        }
                    }

                    if (!_factKnowledgeHolders.TryGetValue(factId, out int holders) || holders <= 0)
                    {
                        if (EnqueueUnheldFact(factId))
                        {
                            enqueuedAny = true;
                        }
                    }
                }

                if (enqueuedAny)
                {
                    PruneForgottenFactsIfOverCap();
                }
            }
        }

        private void ApplyTimeAdvanced(CommitEffect.TimeAdvancedEffect timed)
        {
            // clock.rs:196-207: TimeAdvancedEffect.Pressed replaces magnitude, never adds.
            for (int i = 0; i < timed.Pressed.Count; i++)
            {
                PressureWritten pw = timed.Pressed[i];
                SetPressure(pw.Target, PressureSourceKey.FromWire(pw.Source), pw.Magnitude.Value);
            }
        }

        private CommitOpTransition ApplyOperation(int opIndex, ResolvedOp op, ulong revision)
        {
            SubjectId? vacatedIncumbent = null;
            SubjectId? displacedIncumbent = null;
            IReadOnlyList<SubjectId> recipients = Array.Empty<SubjectId>();

            if (op is ResolvedOp.RelocateOp reloc)
            {
                if (_routes.TryGetValue(reloc.EdgeId, out RouteEntry route))
                {
                    _subjectPositions[reloc.SubjectId] = route.To;
                }
            }
            else if (op is ResolvedOp.OpenRouteOp openRoute)
            {
                if (_routes.TryGetValue(openRoute.EdgeId, out RouteEntry route))
                {
                    route.Open = true;
                }
            }
            else if (op is ResolvedOp.CloseRouteOp closeRoute)
            {
                if (_routes.TryGetValue(closeRoute.EdgeId, out RouteEntry route))
                {
                    route.Open = false;
                }
            }
            else if (op is ResolvedOp.BindOp bind)
            {
                if (!_dependencies.TryGetValue(bind.Subject, out HashSet<DependencyTargetKey> targets))
                {
                    targets = new HashSet<DependencyTargetKey>();
                    _dependencies[bind.Subject] = targets;
                }
                targets.Add(DependencyTargetKey.FromWire(bind.Target));
            }
            else if (op is ResolvedOp.ReleaseOp release)
            {
                DependencyTargetKey key = DependencyTargetKey.FromWire(release.Target);
                if (_dependencies.TryGetValue(release.Subject, out HashSet<DependencyTargetKey> targets))
                {
                    targets.Remove(key);
                    if (targets.Count == 0)
                    {
                        _dependencies.Remove(release.Subject);
                    }
                }
                SetPressure(release.Subject, PressureSourceKey.FromWire(PressureSource.Dependency(release.Target)), 0);
            }
            else if (op is ResolvedOp.InstallIncumbentOp install)
            {
                var seat = new OfficeSeat(install.Institution, install.Office);
                if (_currentIncumbents.TryGetValue(seat, out SubjectId previous))
                {
                    displacedIncumbent = previous;
                    RemoveOfficeFromIncumbent(previous, seat);
                }

                _currentIncumbents[seat] = install.Incumbent;
                AddOfficeToIncumbent(install.Incumbent, seat);
            }
            else if (op is ResolvedOp.VacateOfficeOp vacate)
            {
                var seat = new OfficeSeat(vacate.Institution, vacate.Office);
                if (_currentIncumbents.TryGetValue(seat, out SubjectId previous))
                {
                    vacatedIncumbent = previous;
                    _currentIncumbents.Remove(seat);
                    RemoveOfficeFromIncumbent(previous, seat);
                }
            }
            else if (op is ResolvedOp.CloseOfficeOp closeOffice)
            {
                var seat = new OfficeSeat(closeOffice.Institution, closeOffice.Office);
                if (_currentIncumbents.TryGetValue(seat, out SubjectId previous))
                {
                    vacatedIncumbent = previous;
                    _currentIncumbents.Remove(seat);
                    RemoveOfficeFromIncumbent(previous, seat);
                }
            }
            else if (op is ResolvedOp.SetReachOp setReach)
            {
                if (_channels.TryGetValue(setReach.Channel, out ChannelEntry channel))
                {
                    channel.Reach = setReach.Reach;
                }
            }
            else if (op is ResolvedOp.SetControllerOp setController)
            {
                if (_channels.TryGetValue(setController.Channel, out ChannelEntry channel))
                {
                    channel.Controller = setController.Controller;
                }
            }
            else if (op is ResolvedOp.AssertClaimOp claim)
            {
                _entities[claim.Fact] = new EntityEntry(claim.Fact, EntityKind.Fact, null, null);
                var entry = new FactEntry(
                    claim.Fact,
                    ParsedFactKey.None,
                    FactStandingView.Claimed(claim.By),
                    revision);
                _facts[claim.Fact] = entry;
                LinkFactSubject(claim.Fact, claim.By, fromActedEffect: false);
            }
            else if (op is ResolvedOp.AcquireKnowledgeOp acquire)
            {
                RecordSubjectKnowledge(acquire.Subject, acquire.Fact, acquire.Confidence, revision);
                RecordFactAcquisition(acquire.Fact, revision);
                recipients = new[] { acquire.Subject };
            }
            else if (op is ResolvedOp.CommunicateOp comm)
            {
                List<SubjectId> listeners = FanOut(comm.Speaker, comm.Fact, comm.To);
                for (int i = 0; i < listeners.Count; i++)
                {
                    RecordSubjectKnowledge(listeners[i], comm.Fact, Confidence.Believed, revision);
                }
                if (listeners.Count > 0)
                {
                    RecordFactAcquisition(comm.Fact, revision);
                }
                recipients = listeners;
            }
            else if (op is ResolvedOp.DisplayOp display)
            {
                List<SubjectId> viewers = FanOut(display.Actor, display.Fact, Audience.Colocated);
                for (int i = 0; i < viewers.Count; i++)
                {
                    RecordSubjectKnowledge(viewers[i], display.Fact, Confidence.Believed, revision);
                }
                if (viewers.Count > 0)
                {
                    RecordFactAcquisition(display.Fact, revision);
                }
                recipients = viewers;
            }
            else if (op is ResolvedOp.WitnessOp witness)
            {
                List<SubjectId> witnesses = Unheld(witness.Fact, UnderPlace(witness.Place));
                for (int i = 0; i < witnesses.Count; i++)
                {
                    RecordSubjectKnowledge(witnesses[i], witness.Fact, witness.Confidence, revision);
                }
                if (witnesses.Count > 0)
                {
                    RecordFactAcquisition(witness.Fact, revision);
                }
                recipients = witnesses;
            }
            else if (op is ResolvedOp.ForgetOp forget)
            {
                RemoveSubjectKnowledge(forget.Subject, forget.Fact);
            }
            else if (op is ResolvedOp.CreateCommitmentOp createCommitment)
            {
                ulong createdAt = createCommitment.CreatedAtRevision ?? revision;
                var entry = new CommitmentEntry(
                    createCommitment.Subject,
                    createCommitment.Key,
                    createCommitment.Kind,
                    createCommitment.Counterparty,
                    createCommitment.Due,
                    createCommitment.Period,
                    createdAt);
                _commitments[(createCommitment.Subject, createCommitment.Key)] = entry;
                if (!_commitmentsBySubject.TryGetValue(createCommitment.Subject, out List<CommitmentEntry> list))
                {
                    list = new List<CommitmentEntry>();
                    _commitmentsBySubject[createCommitment.Subject] = list;
                }
                list.Add(entry);
            }
            else if (op is ResolvedOp.DischargeCommitmentOp discharge)
            {
                _commitments.Remove((discharge.Subject, discharge.Key));
                if (_commitmentsBySubject.TryGetValue(discharge.Subject, out List<CommitmentEntry> list))
                {
                    for (int i = list.Count - 1; i >= 0; i--)
                    {
                        if (list[i].Key == discharge.Key)
                        {
                            list.RemoveAt(i);
                        }
                    }
                    if (list.Count == 0)
                    {
                        _commitmentsBySubject.Remove(discharge.Subject);
                    }
                }

                // lib.rs:2613-2636: remove all pressure rows sourced by this commitment.
                PressureSourceKey sourceKey = PressureSourceKey.Commitment(discharge.Subject, discharge.Key);
                var targetsToClear = new List<SubjectId>();
                foreach (KeyValuePair<SubjectId, Dictionary<PressureSourceKey, uint>> kvp in _pressuresByTarget)
                {
                    if (kvp.Value.ContainsKey(sourceKey))
                    {
                        targetsToClear.Add(kvp.Key);
                    }
                }
                for (int i = 0; i < targetsToClear.Count; i++)
                {
                    SetPressure(targetsToClear[i], sourceKey, 0);
                }
            }
            else if (op is ResolvedOp.AdvancePressureOp adv)
            {
                PressureSourceKey sourceKey = PressureSourceKey.FromWire(adv.Source);
                uint current = _pressureTotals.TryGetValue((adv.Target, sourceKey), out uint existing) ? existing : 0u;
                uint next = adv.By.Value > uint.MaxValue - current ? uint.MaxValue : current + adv.By.Value;
                SetPressure(adv.Target, sourceKey, next);
            }
            else if (op is ResolvedOp.ReducePressureOp red)
            {
                PressureSourceKey sourceKey = PressureSourceKey.FromWire(red.Source);
                uint current = _pressureTotals.TryGetValue((red.Target, sourceKey), out uint existing) ? existing : 0u;
                uint next = red.By.Value >= current ? 0u : current - red.By.Value;
                SetPressure(red.Target, sourceKey, next);
            }
            else if (op is ResolvedOp.ResolvePressureOp res)
            {
                PressureSourceKey sourceKey = PressureSourceKey.FromWire(res.Source);
                SetPressure(res.Target, sourceKey, 0u);
            }
            else if (op is ResolvedOp.RetireOp retire)
            {
                if (_subjects.TryGetValue(retire.Subject, out SubjectEntry subject))
                {
                    subject.Retired = true;
                }
                _subjectPositions.Remove(retire.Subject);
            }

            return new CommitOpTransition(opIndex, vacatedIncumbent, displacedIncumbent, recipients);
        }

        private void RecordFactAcquisition(EntityId fact, ulong revision)
        {
            if (_facts.TryGetValue(fact, out FactEntry entry))
            {
                entry.RecordAcquisition(revision);
            }
        }

        private void RecordSubjectKnowledge(SubjectId subject, EntityId fact, Confidence confidence, ulong revision)
        {
            var key = (subject, fact);
            bool added = !_knowledge.ContainsKey(key);
            _knowledge[key] = new KnowledgeEntry(confidence, revision);
            if (!_subjectKnownFacts.TryGetValue(subject, out HashSet<EntityId> known))
            {
                known = new HashSet<EntityId>();
                _subjectKnownFacts[subject] = known;
            }
            known.Add(fact);

            if (added)
            {
                _factKnowledgeHolders.TryGetValue(fact, out int count);
                _factKnowledgeHolders[fact] = count + 1;
            }
        }

        private void RemoveSubjectKnowledge(SubjectId subject, EntityId fact)
        {
            bool removed = _knowledge.Remove((subject, fact));
            if (_subjectKnownFacts.TryGetValue(subject, out HashSet<EntityId> known))
            {
                known.Remove(fact);
                if (known.Count == 0)
                {
                    _subjectKnownFacts.Remove(subject);
                }
            }

            if (removed && _factKnowledgeHolders.TryGetValue(fact, out int count))
            {
                int next = count - 1;
                if (next <= 0)
                {
                    _factKnowledgeHolders.Remove(fact);
                    if (EnqueueUnheldFact(fact))
                    {
                        PruneForgottenFactsIfOverCap();
                    }
                }
                else
                {
                    _factKnowledgeHolders[fact] = next;
                }
            }
        }

        private bool EnqueueUnheldFact(EntityId fact)
        {
            if (!_facts.TryGetValue(fact, out FactEntry entry) || entry.Key is ParsedFactKey.ReputationKey)
            {
                return false;
            }

            if (_forgottenFactQueued.Add(fact))
            {
                _forgottenFactOrder.Enqueue(fact);
                return true;
            }

            return false;
        }

        private void PruneForgottenFactsIfOverCap()
        {
            while (_facts.Count > _maxRetainedFacts && _forgottenFactOrder.Count > 0)
            {
                EntityId candidate = _forgottenFactOrder.Dequeue();
                _forgottenFactQueued.Remove(candidate);
                if (_factKnowledgeHolders.TryGetValue(candidate, out int holders) && holders > 0)
                {
                    continue;
                }

                if (!_facts.TryGetValue(candidate, out FactEntry entry))
                {
                    continue;
                }

                if (entry.Key is ParsedFactKey.ReputationKey)
                {
                    continue;
                }

                _facts.Remove(candidate);
                _entities.Remove(candidate);
                _actedLinkedFactSubjects.Remove(candidate);
                if (_linkedFactSubjects.Remove(candidate, out HashSet<SubjectId> linkedSubjects))
                {
                    foreach (SubjectId subj in linkedSubjects)
                    {
                        if (_subjectLinkedFacts.TryGetValue(subj, out HashSet<EntityId> subjFacts))
                        {
                            subjFacts.Remove(candidate);
                            if (subjFacts.Count == 0)
                            {
                                _subjectLinkedFacts.Remove(subj);
                            }
                        }
                    }
                }

                _onFactEvicted?.Invoke(candidate);
            }
        }

        private void LinkFactSubject(EntityId fact, SubjectId subject, bool fromActedEffect)
        {
            if (!_linkedFactSubjects.TryGetValue(fact, out HashSet<SubjectId> subjects))
            {
                subjects = new HashSet<SubjectId>();
                _linkedFactSubjects[fact] = subjects;
            }
            subjects.Add(subject);

            if (!_subjectLinkedFacts.TryGetValue(subject, out HashSet<EntityId> facts))
            {
                facts = new HashSet<EntityId>();
                _subjectLinkedFacts[subject] = facts;
            }
            facts.Add(fact);

            if (fromActedEffect)
            {
                if (!_actedLinkedFactSubjects.TryGetValue(fact, out HashSet<SubjectId> actedSubjects))
                {
                    actedSubjects = new HashSet<SubjectId>();
                    _actedLinkedFactSubjects[fact] = actedSubjects;
                }
                actedSubjects.Add(subject);
            }
        }

        private void RecordReputationEvent(
            SubjectId subject,
            ReputationAspect aspect,
            string eventRef,
            EntityId factId,
            ulong revision)
        {
            (SubjectId, ReputationAspect) key = (subject, aspect);
            if (!_reputationEventRefs.TryGetValue(key, out HashSet<string> refs))
            {
                refs = new HashSet<string>(StringComparer.Ordinal);
                _reputationEventRefs[key] = refs;
            }

            if (!refs.Add(eventRef))
            {
                return;
            }

            if (!_reputationEvents.TryGetValue(key, out List<ReputationEventEntry> list))
            {
                list = new List<ReputationEventEntry>();
                _reputationEvents[key] = list;
            }

            list.Add(new ReputationEventEntry(eventRef, factId, revision));
        }

        private void AddOfficeToIncumbent(SubjectId incumbent, OfficeSeat seat)
        {
            if (!_officeByIncumbent.TryGetValue(incumbent, out SortedSet<OfficeSeat> seats))
            {
                seats = new SortedSet<OfficeSeat>();
                _officeByIncumbent[incumbent] = seats;
            }
            seats.Add(seat);
        }

        private void RemoveOfficeFromIncumbent(SubjectId incumbent, OfficeSeat seat)
        {
            if (_officeByIncumbent.TryGetValue(incumbent, out SortedSet<OfficeSeat> seats))
            {
                seats.Remove(seat);
                if (seats.Count == 0)
                {
                    _officeByIncumbent.Remove(incumbent);
                }
            }
        }

        private void SetPressure(SubjectId target, PressureSourceKey source, uint value)
        {
            if (value == 0)
            {
                _pressureTotals.Remove((target, source));
                if (_pressuresByTarget.TryGetValue(target, out Dictionary<PressureSourceKey, uint> held))
                {
                    held.Remove(source);
                    if (held.Count == 0)
                    {
                        _pressuresByTarget.Remove(target);
                    }
                }
            }
            else
            {
                _pressureTotals[(target, source)] = value;
                if (!_pressuresByTarget.TryGetValue(target, out Dictionary<PressureSourceKey, uint> held))
                {
                    held = new Dictionary<PressureSourceKey, uint>();
                    _pressuresByTarget[target] = held;
                }
                held[source] = value;
            }
        }
    }
}
