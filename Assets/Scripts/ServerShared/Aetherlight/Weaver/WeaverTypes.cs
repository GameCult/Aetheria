using System;
using System.Collections.Generic;
using Aetheria.Aetherlight;
using Aetheria.Aetherlight.Sifter;

namespace Aetheria.Aetherlight.Weaver
{
    internal static class WeaverHashHelpers
    {
        internal static int CombineOrdinalString(string value)
        {
            var hc = new HashCode();
            hc.Add(value ?? string.Empty, StringComparer.Ordinal);
            return hc.ToHashCode();
        }
    }

    public readonly struct StoryletId : IEquatable<StoryletId>, IComparable<StoryletId>
    {
        private readonly string _value;
        public string Value => _value ?? string.Empty;
        public bool IsEmpty => string.IsNullOrEmpty(_value);

        public StoryletId(string value)
        {
            if (value == null) throw new ArgumentNullException(nameof(value));
            if (string.IsNullOrWhiteSpace(value))
            {
                throw new ArgumentException("StoryletId cannot be empty or whitespace.", nameof(value));
            }

            _value = value;
        }

        public bool Equals(StoryletId other) => string.Equals(Value, other.Value, StringComparison.Ordinal);
        public override bool Equals(object obj) => obj is StoryletId other && Equals(other);
        public override int GetHashCode() => WeaverHashHelpers.CombineOrdinalString(Value);
        public int CompareTo(StoryletId other) => StringComparer.Ordinal.Compare(Value, other.Value);
        public override string ToString() => Value;

        public static bool operator ==(StoryletId left, StoryletId right) => left.Equals(right);
        public static bool operator !=(StoryletId left, StoryletId right) => !left.Equals(right);
        public static bool operator <(StoryletId left, StoryletId right) => left.CompareTo(right) < 0;
        public static bool operator >(StoryletId left, StoryletId right) => left.CompareTo(right) > 0;
        public static bool operator <=(StoryletId left, StoryletId right) => left.CompareTo(right) <= 0;
        public static bool operator >=(StoryletId left, StoryletId right) => left.CompareTo(right) >= 0;
    }

    public enum DeliverySurface
    {
        ContractBoard = 0,
        ZoneRadio = 1,
        DockDialogue = 2,
        InterceptHail = 3,
    }

    public enum FactionVoiceTag
    {
        Default = 0,
        CommercialSyndicate = 1,
        IndustrialMilitant = 2,
        ArtisanalHouse = 3,
        FreelanceUnaffiliated = 4,
    }

    public enum StoryletRepeatability
    {
        OncePerThread = 0,
        CooldownOnly = 1,
    }

    public readonly struct RoleRequirement : IEquatable<RoleRequirement>
    {
        public SiftRole Role { get; }
        public RoleValueKind? ExpectedKind { get; }

        public RoleRequirement(SiftRole role, RoleValueKind? expectedKind = null)
        {
            Role = role;
            ExpectedKind = expectedKind;
        }

        public bool Equals(RoleRequirement other) =>
            Role == other.Role && ExpectedKind == other.ExpectedKind;

        public override bool Equals(object obj) => obj is RoleRequirement other && Equals(other);

        public override int GetHashCode() =>
            HashCode.Combine((int)Role, ExpectedKind.HasValue ? (int)ExpectedKind.Value : -1);

        public static bool operator ==(RoleRequirement left, RoleRequirement right) => left.Equals(right);
        public static bool operator !=(RoleRequirement left, RoleRequirement right) => !left.Equals(right);
    }

    public readonly struct RoleMapEntry : IEquatable<RoleMapEntry>
    {
        public Role AffordanceRole { get; }
        public SiftRole SourceRole { get; }

        public RoleMapEntry(Role affordanceRole, SiftRole sourceRole)
        {
            AffordanceRole = affordanceRole;
            SourceRole = sourceRole;
        }

        public bool Equals(RoleMapEntry other) =>
            AffordanceRole.Equals(other.AffordanceRole) && SourceRole == other.SourceRole;

        public override bool Equals(object obj) => obj is RoleMapEntry other && Equals(other);

        public override int GetHashCode()
        {
            var hc = new HashCode();
            hc.Add(AffordanceRole.Value, StringComparer.Ordinal);
            hc.Add((int)SourceRole);
            return hc.ToHashCode();
        }

        public static bool operator ==(RoleMapEntry left, RoleMapEntry right) => left.Equals(right);
        public static bool operator !=(RoleMapEntry left, RoleMapEntry right) => !left.Equals(right);
    }

    public sealed class StoryletActionSpec
    {
        private readonly RoleMapEntry[] _roleMap;
        private readonly ProposedEffect[] _proposedEffects;

        public string ActionId { get; }
        public string LabelTemplate { get; }
        public AffordanceKindName AffordanceKindName { get; }
        public IReadOnlyList<RoleMapEntry> RoleMap => _roleMap;
        public IReadOnlyList<ProposedEffect> ProposedEffects => _proposedEffects;
        public bool RequiresOrderPayload { get; }
        public string SpeechTemplate { get; }
        public VerseRenderPath? ExpectedRenderPath { get; }

        public StoryletActionSpec(
            string actionId,
            string labelTemplate,
            AffordanceKindName affordanceKindName,
            IReadOnlyList<RoleMapEntry> roleMap = null,
            IReadOnlyList<ProposedEffect> proposedEffects = null,
            bool requiresOrderPayload = false,
            string speechTemplate = null,
            VerseRenderPath? expectedRenderPath = null)
        {
            ActionId = actionId ?? throw new ArgumentNullException(nameof(actionId));
            LabelTemplate = labelTemplate ?? throw new ArgumentNullException(nameof(labelTemplate));
            AffordanceKindName = affordanceKindName;

            if (roleMap == null || roleMap.Count == 0)
            {
                _roleMap = Array.Empty<RoleMapEntry>();
            }
            else
            {
                var copy = new RoleMapEntry[roleMap.Count];
                for (int i = 0; i < roleMap.Count; i++)
                {
                    copy[i] = roleMap[i];
                }
                _roleMap = copy;
            }

            if (proposedEffects == null || proposedEffects.Count == 0)
            {
                _proposedEffects = Array.Empty<ProposedEffect>();
            }
            else
            {
                var copy = new ProposedEffect[proposedEffects.Count];
                for (int i = 0; i < proposedEffects.Count; i++)
                {
                    copy[i] = proposedEffects[i];
                }
                _proposedEffects = copy;
            }

            RequiresOrderPayload = requiresOrderPayload;
            SpeechTemplate = speechTemplate;
            ExpectedRenderPath = expectedRenderPath;
        }
    }

    public sealed class StoryletDefinition
    {
        private readonly RoleRequirement[] _requiredRoles;
        private readonly StoryletActionSpec[] _actions;

        public StoryletId Id { get; }
        public uint Version { get; }
        public PatternId PatternId { get; }
        public DeliverySurface Surface { get; }
        public FactionVoiceTag Voice { get; }
        public SiftRole AnchorRole { get; }
        public IReadOnlyList<RoleRequirement> RequiredRoles => _requiredRoles;
        public ReputationAspect? RequiredAspect { get; }
        public string TitleTemplate { get; }
        public string BodyTemplate { get; }
        public ulong CooldownMinutes { get; }
        public StoryletRepeatability Repeatability { get; }
        public int SpecificityBonus { get; }
        public int Priority { get; }
        public bool RequireAvailableAction { get; }
        public IReadOnlyList<StoryletActionSpec> Actions => _actions;

        public int CriterionSpecificity =>
            _requiredRoles.Length + (RequiredAspect.HasValue ? 1 : 0) + SpecificityBonus;

        public StoryletDefinition(
            StoryletId id,
            uint version,
            PatternId patternId,
            DeliverySurface surface,
            FactionVoiceTag voice,
            SiftRole anchorRole,
            IReadOnlyList<RoleRequirement> requiredRoles,
            string titleTemplate,
            string bodyTemplate,
            ulong cooldownMinutes = 0UL,
            StoryletRepeatability repeatability = StoryletRepeatability.OncePerThread,
            int specificityBonus = 0,
            int priority = 0,
            bool requireAvailableAction = false,
            IReadOnlyList<StoryletActionSpec> actions = null,
            ReputationAspect? requiredAspect = null)
        {
            Id = id;
            Version = version;
            PatternId = patternId;
            Surface = surface;
            Voice = voice;
            AnchorRole = anchorRole;

            if (requiredRoles == null || requiredRoles.Count == 0)
            {
                _requiredRoles = Array.Empty<RoleRequirement>();
            }
            else
            {
                var copy = new RoleRequirement[requiredRoles.Count];
                for (int i = 0; i < requiredRoles.Count; i++)
                {
                    copy[i] = requiredRoles[i];
                }
                _requiredRoles = copy;
            }

            RequiredAspect = requiredAspect;
            TitleTemplate = titleTemplate ?? throw new ArgumentNullException(nameof(titleTemplate));
            BodyTemplate = bodyTemplate ?? throw new ArgumentNullException(nameof(bodyTemplate));
            CooldownMinutes = cooldownMinutes;
            Repeatability = repeatability;
            SpecificityBonus = specificityBonus;
            Priority = priority;
            RequireAvailableAction = requireAvailableAction;

            if (actions == null || actions.Count == 0)
            {
                _actions = Array.Empty<StoryletActionSpec>();
            }
            else
            {
                var copy = new StoryletActionSpec[actions.Count];
                for (int i = 0; i < actions.Count; i++)
                {
                    copy[i] = actions[i];
                }
                _actions = copy;
            }
        }
    }

    public sealed class CausalReceipt : IEquatable<CausalReceipt>
    {
        private static readonly SiftRole[] FactRoles =
        {
            SiftRole.Fact,
            SiftRole.EvidenceFact1,
            SiftRole.EvidenceFact2,
            SiftRole.EvidenceFact3,
        };

        private readonly ulong[] _supportingRevisions;
        private readonly EntityId[] _triggeringFacts;

        public WorldId WorldId { get; }
        public ThreadId ThreadId { get; }
        public PatternId PatternId { get; }
        public uint PatternVersion { get; }
        public ulong AnchorRevision { get; }
        public ulong CompletedAtRevision { get; }
        public IReadOnlyList<ulong> SupportingRevisions => _supportingRevisions;
        public ThreadBindings Bindings { get; }
        public uint SalienceStu { get; }
        public int ThreadSpecificity { get; }
        public IReadOnlyList<EntityId> TriggeringFacts => _triggeringFacts;
        public CommitmentKey? TriggeringCommitment { get; }

        public CausalReceipt(
            WorldId worldId,
            ThreadId threadId,
            PatternId patternId,
            uint patternVersion,
            ulong anchorRevision,
            ulong completedAtRevision,
            IReadOnlyList<ulong> supportingRevisions,
            ThreadBindings bindings,
            uint salienceStu,
            int threadSpecificity,
            IReadOnlyList<EntityId> triggeringFacts,
            CommitmentKey? triggeringCommitment)
        {
            WorldId = worldId;
            ThreadId = threadId;
            PatternId = patternId;
            PatternVersion = patternVersion;
            AnchorRevision = anchorRevision;
            CompletedAtRevision = completedAtRevision;

            if (supportingRevisions == null || supportingRevisions.Count == 0)
            {
                _supportingRevisions = Array.Empty<ulong>();
            }
            else
            {
                var revCopy = new ulong[supportingRevisions.Count];
                for (int i = 0; i < supportingRevisions.Count; i++)
                {
                    revCopy[i] = supportingRevisions[i];
                }
                _supportingRevisions = revCopy;
            }

            Bindings = bindings ?? throw new ArgumentNullException(nameof(bindings));
            SalienceStu = salienceStu;
            ThreadSpecificity = threadSpecificity;

            if (triggeringFacts == null || triggeringFacts.Count == 0)
            {
                _triggeringFacts = Array.Empty<EntityId>();
            }
            else
            {
                var factCopy = new EntityId[triggeringFacts.Count];
                for (int i = 0; i < triggeringFacts.Count; i++)
                {
                    factCopy[i] = triggeringFacts[i];
                }
                _triggeringFacts = factCopy;
            }

            TriggeringCommitment = triggeringCommitment;
        }

        public static CausalReceipt FromArc(DetectedArc arc)
        {
            if (arc == null) throw new ArgumentNullException(nameof(arc));

            var facts = new SortedSet<EntityId>();
            for (int i = 0; i < FactRoles.Length; i++)
            {
                if (arc.Bindings.TryGetEntity(FactRoles[i], out EntityId factId))
                {
                    facts.Add(factId);
                }
            }

            EntityId[] factArray;
            if (facts.Count == 0)
            {
                factArray = Array.Empty<EntityId>();
            }
            else
            {
                factArray = new EntityId[facts.Count];
                facts.CopyTo(factArray, 0);
            }

            CommitmentKey? triggeringCommitment = arc.Bindings.TryGetCommitment(SiftRole.Commitment, out CommitmentKey ck)
                ? ck
                : (CommitmentKey?)null;

            return new CausalReceipt(
                arc.WorldId,
                arc.ThreadId,
                arc.PatternId,
                arc.PatternVersion,
                arc.AnchorRevision,
                arc.CompletedAtRevision,
                arc.SupportingRevisions,
                arc.Bindings,
                arc.SalienceStu,
                arc.Specificity,
                factArray,
                triggeringCommitment);
        }

        public bool Equals(CausalReceipt other)
        {
            if (ReferenceEquals(this, other)) return true;
            if (other == null) return false;

            if (WorldId != other.WorldId
                || ThreadId != other.ThreadId
                || PatternId != other.PatternId
                || PatternVersion != other.PatternVersion
                || AnchorRevision != other.AnchorRevision
                || CompletedAtRevision != other.CompletedAtRevision
                || SalienceStu != other.SalienceStu
                || ThreadSpecificity != other.ThreadSpecificity
                || !Bindings.Equals(other.Bindings)
                || !Nullable.Equals(TriggeringCommitment, other.TriggeringCommitment))
            {
                return false;
            }

            if (_supportingRevisions.Length != other._supportingRevisions.Length
                || _triggeringFacts.Length != other._triggeringFacts.Length)
            {
                return false;
            }

            for (int i = 0; i < _supportingRevisions.Length; i++)
            {
                if (_supportingRevisions[i] != other._supportingRevisions[i]) return false;
            }

            for (int i = 0; i < _triggeringFacts.Length; i++)
            {
                if (_triggeringFacts[i] != other._triggeringFacts[i]) return false;
            }

            return true;
        }

        public override bool Equals(object obj) => Equals(obj as CausalReceipt);

        public override int GetHashCode()
        {
            var hc = new HashCode();
            hc.Add(WorldId);
            hc.Add(ThreadId);
            hc.Add(PatternId.Value, StringComparer.Ordinal);
            hc.Add(PatternVersion);
            hc.Add(AnchorRevision);
            hc.Add(CompletedAtRevision);
            hc.Add(SalienceStu);
            hc.Add(ThreadSpecificity);
            hc.Add(Bindings);
            hc.Add(TriggeringCommitment.HasValue);
            if (TriggeringCommitment.HasValue)
            {
                hc.Add(TriggeringCommitment.Value);
            }

            for (int i = 0; i < _supportingRevisions.Length; i++)
            {
                hc.Add(_supportingRevisions[i]);
            }

            for (int i = 0; i < _triggeringFacts.Length; i++)
            {
                hc.Add(_triggeringFacts[i]);
            }

            return hc.ToHashCode();
        }
    }

    public sealed class ProposedWeaverAction
    {
        private readonly RoleBinding[] _bindings;
        private readonly ProposedEffect[] _proposedEffects;

        public SubjectId Observer { get; }
        public string ActionId { get; }
        public string Label { get; }
        public AffordanceId AffordanceId { get; }
        public AffordanceKindName AffordanceKind { get; }
        public IReadOnlyList<RoleBinding> Bindings => _bindings;
        public IReadOnlyList<ProposedEffect> ProposedEffects => _proposedEffects;
        public bool RequiresOrderPayload { get; }
        public CommitmentKey? Commitment { get; }
        public Statement? Speech { get; }
        public VerseRenderPath? RenderPath { get; }

        public ProposedWeaverAction(
            SubjectId observer,
            string actionId,
            string label,
            AffordanceId affordanceId,
            AffordanceKindName affordanceKind,
            IReadOnlyList<RoleBinding> bindings,
            IReadOnlyList<ProposedEffect> proposedEffects,
            bool requiresOrderPayload,
            CommitmentKey? commitment,
            Statement? speech,
            VerseRenderPath? renderPath)
        {
            if (observer.IsEmpty) throw new ArgumentException("Observer SubjectId cannot be empty.", nameof(observer));
            if (string.IsNullOrWhiteSpace(actionId)) throw new ArgumentException("ActionId cannot be empty.", nameof(actionId));
            if (string.IsNullOrWhiteSpace(label)) throw new ArgumentException("Label cannot be empty.", nameof(label));
            if (affordanceId.IsEmpty) throw new ArgumentException("AffordanceId cannot be empty.", nameof(affordanceId));
            if (speech.HasValue)
            {
                string speechValue = speech.Value.Value;
                if (string.IsNullOrWhiteSpace(speechValue)
                    || !string.Equals(speechValue, speechValue.Trim(), StringComparison.Ordinal))
                {
                    throw new ArgumentException("Speech Statement must be non-empty and trimmed.", nameof(speech));
                }
            }

            Observer = observer;
            ActionId = actionId;
            Label = label;
            AffordanceId = affordanceId;
            AffordanceKind = affordanceKind;

            if (bindings == null || bindings.Count == 0)
            {
                _bindings = Array.Empty<RoleBinding>();
            }
            else
            {
                var copy = new RoleBinding[bindings.Count];
                for (int i = 0; i < bindings.Count; i++)
                {
                    copy[i] = bindings[i];
                }
                _bindings = copy;
            }

            if (proposedEffects == null || proposedEffects.Count == 0)
            {
                _proposedEffects = Array.Empty<ProposedEffect>();
            }
            else
            {
                var copy = new ProposedEffect[proposedEffects.Count];
                for (int i = 0; i < proposedEffects.Count; i++)
                {
                    copy[i] = proposedEffects[i];
                }
                _proposedEffects = copy;
            }

            RequiresOrderPayload = requiresOrderPayload;
            Commitment = commitment;
            Speech = speech;
            RenderPath = renderPath;
        }

        public NarrativeCommand ToCommand(SubjectId actor, byte[] orderPayload = null)
        {
            if (actor.IsEmpty)
            {
                throw new ArgumentException("Actor SubjectId cannot be empty.", nameof(actor));
            }

            if (actor != Observer)
            {
                throw new ArgumentException("Actor SubjectId must match ProposedWeaverAction.Observer.", nameof(actor));
            }

            if (RequiresOrderPayload)
            {
                if (orderPayload == null || orderPayload.Length == 0)
                {
                    throw new ArgumentException("Non-empty orderPayload is required for this action.", nameof(orderPayload));
                }
            }
            else
            {
                if (orderPayload != null && orderPayload.Length > 0)
                {
                    throw new ArgumentException("OrderPayload is forbidden when RequiresOrderPayload is false.", nameof(orderPayload));
                }
            }

            if (Speech.HasValue)
            {
                string speechValue = Speech.Value.Value;
                if (string.IsNullOrWhiteSpace(speechValue)
                    || !string.Equals(speechValue, speechValue.Trim(), StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("Speech Statement must be non-empty and trimmed.");
                }
            }

            byte[] payloadCopy = null;
            if (RequiresOrderPayload)
            {
                payloadCopy = new byte[orderPayload.Length];
                Buffer.BlockCopy(orderPayload, 0, payloadCopy, 0, orderPayload.Length);
            }

            return NarrativeCommand.Act(
                actor: actor,
                affordance: AffordanceId,
                bindings: _bindings,
                proposed: _proposedEffects,
                speech: Speech,
                display: null,
                orderPayload: payloadCopy);
        }
    }

    public sealed class WovenContractOffer
    {
        public CommitmentKey? CommitmentKey { get; }
        public bool IsOwedBySelf { get; }
        public SubjectId? Counterparty { get; }
        public FictionalMinutes? Due { get; }
        public bool? PastDue { get; }
        public Statement? Statement { get; }
        public ProposedWeaverAction Action { get; }

        public WovenContractOffer(
            CommitmentKey? commitmentKey,
            bool isOwedBySelf,
            SubjectId? counterparty,
            FictionalMinutes? due,
            bool? pastDue,
            Statement? statement,
            ProposedWeaverAction action)
        {
            CommitmentKey = commitmentKey;
            IsOwedBySelf = isOwedBySelf;
            Counterparty = counterparty;
            Due = due;
            PastDue = pastDue;
            Statement = statement;
            Action = action;
        }
    }

    public sealed class WovenBeat
    {
        private readonly ProposedWeaverAction[] _proposedActions;

        public SubjectId Observer { get; }
        public StoryletId StoryletId { get; }
        public uint StoryletVersion { get; }
        public DeliverySurface Surface { get; }
        public StoryletRepeatability Repeatability { get; }
        public FactionVoiceTag VoiceUsed { get; }
        public SubjectId AnchorSubject { get; }
        public CausalReceipt CausalReceipt { get; }
        public string Title { get; }
        public string FormattedText { get; }
        public IReadOnlyList<ProposedWeaverAction> ProposedActions => _proposedActions;
        public WovenContractOffer ContractOffer { get; }
        public int CriterionSpecificity { get; }
        public bool ExactVoiceMatch { get; }

        public WovenBeat(
            SubjectId observer,
            StoryletId storyletId,
            uint storyletVersion,
            DeliverySurface surface,
            StoryletRepeatability repeatability,
            FactionVoiceTag voiceUsed,
            SubjectId anchorSubject,
            CausalReceipt causalReceipt,
            string title,
            string formattedText,
            IReadOnlyList<ProposedWeaverAction> proposedActions,
            WovenContractOffer contractOffer,
            int criterionSpecificity,
            bool exactVoiceMatch)
        {
            if (observer.IsEmpty) throw new ArgumentException("Observer SubjectId cannot be empty.", nameof(observer));
            if (storyletId.IsEmpty) throw new ArgumentException("StoryletId cannot be empty.", nameof(storyletId));
            if (anchorSubject.IsEmpty) throw new ArgumentException("AnchorSubject cannot be empty.", nameof(anchorSubject));

            Observer = observer;
            StoryletId = storyletId;
            StoryletVersion = storyletVersion;
            Surface = surface;
            Repeatability = repeatability;
            VoiceUsed = voiceUsed;
            AnchorSubject = anchorSubject;
            CausalReceipt = causalReceipt ?? throw new ArgumentNullException(nameof(causalReceipt));
            Title = title ?? throw new ArgumentNullException(nameof(title));
            FormattedText = formattedText ?? throw new ArgumentNullException(nameof(formattedText));

            if (proposedActions == null || proposedActions.Count == 0)
            {
                _proposedActions = Array.Empty<ProposedWeaverAction>();
            }
            else
            {
                var copy = new ProposedWeaverAction[proposedActions.Count];
                for (int i = 0; i < proposedActions.Count; i++)
                {
                    copy[i] = proposedActions[i] ?? throw new ArgumentNullException(nameof(proposedActions));
                }
                _proposedActions = copy;
            }

            ContractOffer = contractOffer;
            CriterionSpecificity = criterionSpecificity;
            ExactVoiceMatch = exactVoiceMatch;
        }
    }

    internal sealed class LayeredReadOnlyDictionary<TKey, TValue> : IReadOnlyDictionary<TKey, TValue>
    {
        private readonly IReadOnlyDictionary<TKey, TValue> _fallback;
        private readonly IReadOnlyDictionary<TKey, TValue> _overrides;

        public LayeredReadOnlyDictionary(
            IReadOnlyDictionary<TKey, TValue> fallback,
            IReadOnlyDictionary<TKey, TValue> overrides)
        {
            _fallback = fallback ?? throw new ArgumentNullException(nameof(fallback));
            _overrides = overrides ?? throw new ArgumentNullException(nameof(overrides));
        }

        public TValue this[TKey key]
        {
            get
            {
                if (TryGetValue(key, out TValue value))
                {
                    return value;
                }

                throw new KeyNotFoundException($"Key '{key}' was not found.");
            }
        }

        public IEnumerable<TKey> Keys
        {
            get
            {
                foreach (KeyValuePair<TKey, TValue> kv in _overrides)
                {
                    yield return kv.Key;
                }

                foreach (KeyValuePair<TKey, TValue> kv in _fallback)
                {
                    if (!_overrides.ContainsKey(kv.Key))
                    {
                        yield return kv.Key;
                    }
                }
            }
        }

        public IEnumerable<TValue> Values
        {
            get
            {
                foreach (KeyValuePair<TKey, TValue> kv in this)
                {
                    yield return kv.Value;
                }
            }
        }

        public int Count
        {
            get
            {
                int count = _fallback.Count;
                foreach (KeyValuePair<TKey, TValue> kv in _overrides)
                {
                    if (!_fallback.ContainsKey(kv.Key))
                    {
                        count++;
                    }
                }

                return count;
            }
        }

        public bool ContainsKey(TKey key) => _overrides.ContainsKey(key) || _fallback.ContainsKey(key);

        public bool TryGetValue(TKey key, out TValue value)
        {
            if (_overrides.TryGetValue(key, out value))
            {
                return true;
            }

            return _fallback.TryGetValue(key, out value);
        }

        public IEnumerator<KeyValuePair<TKey, TValue>> GetEnumerator()
        {
            foreach (KeyValuePair<TKey, TValue> kv in _overrides)
            {
                yield return kv;
            }

            foreach (KeyValuePair<TKey, TValue> kv in _fallback)
            {
                if (!_overrides.ContainsKey(kv.Key))
                {
                    yield return kv;
                }
            }
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    public sealed class WeaverContext
    {
        private static readonly IReadOnlyDictionary<ImportKey, FactionVoiceTag> EmptyImportKeyVoices =
            new Dictionary<ImportKey, FactionVoiceTag>();

        private static readonly IReadOnlyDictionary<SubjectId, string> EmptySubjectDisplayNames =
            new Dictionary<SubjectId, string>();

        private static readonly IReadOnlyDictionary<EntityId, string> EmptyEntityDisplayNames =
            new Dictionary<EntityId, string>();

        public static readonly WeaverContext Default = new WeaverContext();

        public FactionVoiceTag? VoiceOverride { get; }
        public IReadOnlyDictionary<ImportKey, FactionVoiceTag> ImportKeyVoices { get; }
        public IReadOnlyDictionary<SubjectId, string> SubjectDisplayNames { get; }
        public IReadOnlyDictionary<EntityId, string> EntityDisplayNames { get; }
        public Confidence MinConfidence { get; }
        public int MaxBeats { get; }

        public WeaverContext(
            FactionVoiceTag? voiceOverride = null,
            IReadOnlyDictionary<ImportKey, FactionVoiceTag> importKeyVoices = null,
            IReadOnlyDictionary<SubjectId, string> subjectDisplayNames = null,
            IReadOnlyDictionary<EntityId, string> entityDisplayNames = null,
            Confidence minConfidence = Confidence.Believed,
            int maxBeats = 8)
        {
            if (voiceOverride.HasValue && !Enum.IsDefined(typeof(FactionVoiceTag), voiceOverride.Value))
            {
                throw new ArgumentOutOfRangeException(nameof(voiceOverride));
            }

            if (!Enum.IsDefined(typeof(Confidence), minConfidence))
            {
                throw new ArgumentOutOfRangeException(nameof(minConfidence));
            }

            VoiceOverride = voiceOverride;
            ImportKeyVoices = importKeyVoices != null
                ? new Dictionary<ImportKey, FactionVoiceTag>(importKeyVoices)
                : EmptyImportKeyVoices;
            SubjectDisplayNames = subjectDisplayNames != null
                ? new Dictionary<SubjectId, string>(subjectDisplayNames)
                : EmptySubjectDisplayNames;
            EntityDisplayNames = entityDisplayNames != null
                ? new Dictionary<EntityId, string>(entityDisplayNames)
                : EmptyEntityDisplayNames;
            MinConfidence = minConfidence;
            MaxBeats = maxBeats;
        }

        private WeaverContext(
            FactionVoiceTag? voiceOverride,
            IReadOnlyDictionary<ImportKey, FactionVoiceTag> importKeyVoices,
            IReadOnlyDictionary<SubjectId, string> subjectDisplayNames,
            IReadOnlyDictionary<EntityId, string> entityDisplayNames,
            Confidence minConfidence,
            int maxBeats,
            bool owned)
        {
            if (voiceOverride.HasValue && !Enum.IsDefined(typeof(FactionVoiceTag), voiceOverride.Value))
            {
                throw new ArgumentOutOfRangeException(nameof(voiceOverride));
            }

            if (!Enum.IsDefined(typeof(Confidence), minConfidence))
            {
                throw new ArgumentOutOfRangeException(nameof(minConfidence));
            }

            VoiceOverride = voiceOverride;
            ImportKeyVoices = importKeyVoices ?? EmptyImportKeyVoices;
            SubjectDisplayNames = subjectDisplayNames ?? EmptySubjectDisplayNames;
            EntityDisplayNames = entityDisplayNames ?? EmptyEntityDisplayNames;
            MinConfidence = minConfidence;
            MaxBeats = maxBeats;
        }

        internal static WeaverContext CreateOwned(
            FactionVoiceTag? voiceOverride,
            IReadOnlyDictionary<ImportKey, FactionVoiceTag> importKeyVoices,
            IReadOnlyDictionary<SubjectId, string> subjectDisplayNames,
            IReadOnlyDictionary<EntityId, string> entityDisplayNames,
            Confidence minConfidence,
            int maxBeats)
        {
            return new WeaverContext(
                voiceOverride,
                importKeyVoices,
                subjectDisplayNames,
                entityDisplayNames,
                minConfidence,
                maxBeats,
                owned: true);
        }
    }
}
