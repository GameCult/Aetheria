using System;
using System.Collections.Generic;
using System.Text;
using Aetheria.Aetherlight.Sifter;
using Aetheria.Aetherlight.Weaver;
using GameCult.Caching;
using UniRx;

namespace Aetheria.Aetherlight
{
    public sealed class RunPilotSeed
    {
        public string PilotKey { get; }
        public string Label { get; }
        public Faction Faction { get; }
        public int ZoneIndex { get; }
        public OfficeName? Office { get; }
        public IReadOnlyList<AuthorityKindName> DelegatedAuthority { get; }

        public RunPilotSeed(
            string pilotKey,
            string label,
            Faction faction,
            int zoneIndex = 0,
            OfficeName? office = null,
            IReadOnlyList<AuthorityKindName> delegatedAuthority = null)
        {
            if (string.IsNullOrWhiteSpace(pilotKey))
            {
                throw new ArgumentException("PilotKey cannot be empty or whitespace.", nameof(pilotKey));
            }

            if (string.IsNullOrWhiteSpace(label))
            {
                throw new ArgumentException("Label cannot be empty or whitespace.", nameof(label));
            }

            if (office.HasValue && faction == null)
            {
                throw new ArgumentException("Faction is required when Office is specified.", nameof(faction));
            }

            PilotKey = pilotKey.Trim();
            Label = label.Trim();
            Faction = faction;
            ZoneIndex = zoneIndex;
            Office = office;
            DelegatedAuthority = delegatedAuthority ?? Array.Empty<AuthorityKindName>();
        }
    }

    public sealed class AetherlightRunHost : IDisposable
    {
        private const string KernelSpeakHandle = "ghostlight.affordance.speak";
        private const string AffordanceSpeakKind = "speak";
        private const string AffordanceRespondToFavorKind = "respond_to_favor";
        private const string AffordanceDialogueActKind = "dialogue_act";
        private const string AffordanceAcceptContractKind = "accept_contract";
        private const string OfficeInstitutionSchema = "aetheria.office_institution";
        private const int MaxPatchDeclarations = 64;
        private const int MaxCustodyPilotKeyBytes = 192;
        private const int MaxReputationEventRefBytes = 159;
        private const int MaxScandalShortRefBytes = 149;

        private static readonly string[] TacticalEconomyRecordPrefixes =
        {
            "scan:",
            "cargo:",
            "death:",
            "dock:",
            "undock:",
            "scandal:",
            "bounty:",
        };

        private readonly struct PendingContractCapOutcome
        {
            public SubjectId Actor { get; }
            public ulong ActionRevision { get; }
            public string AffordanceKind { get; }

            public PendingContractCapOutcome(SubjectId actor, ulong actionRevision, string affordanceKind)
            {
                Actor = actor;
                ActionRevision = actionRevision;
                AffordanceKind = affordanceKind;
            }
        }

        private readonly struct PendingExposedIntel
        {
            public SubjectId Reporter { get; }
            public EntityId FactId { get; }
            public SubjectId Employer { get; }
            public Confidence ReportedConfidence { get; }
            public bool DependencyReleased { get; }

            public PendingExposedIntel(
                SubjectId reporter,
                EntityId factId,
                SubjectId employer,
                Confidence reportedConfidence,
                bool dependencyReleased = false)
            {
                Reporter = reporter;
                FactId = factId;
                Employer = employer;
                ReportedConfidence = reportedConfidence;
                DependencyReleased = dependencyReleased;
            }

            public PendingExposedIntel WithDependencyReleased() =>
                new PendingExposedIntel(Reporter, FactId, Employer, ReportedConfidence, dependencyReleased: true);
        }

        private readonly CultCache _cache;
        private readonly AetherlightSystemBridge _bridge;
        private readonly AetherlightDeltaSifter _sifter;
        private readonly StoryletCatalog _storylets;
        private readonly SeenBeatLedger _seenLedger;
        private readonly StoryletWeaver _weaver;
        private readonly Dictionary<ImportKey, FactionVoiceTag> _defaultImportKeyVoices;

        private readonly Dictionary<SubjectId, string> _subjectDisplayNames = new Dictionary<SubjectId, string>();
        private readonly Dictionary<EntityId, string> _entityDisplayNames = new Dictionary<EntityId, string>();
        private readonly Dictionary<string, EntityId> _resourceIdsByLabel = new Dictionary<string, EntityId>(StringComparer.Ordinal);
        private readonly Dictionary<(EntityId From, EntityId To), EdgeId> _routesByEndpoints = new Dictionary<(EntityId, EntityId), EdgeId>();
        private readonly Dictionary<EdgeId, bool> _routeOpenById = new Dictionary<EdgeId, bool>();
        private readonly Dictionary<EntityId, EntityId> _channelsByPlace = new Dictionary<EntityId, EntityId>();
        private readonly Dictionary<EntityId, string> _channelLabels = new Dictionary<EntityId, string>();
        private readonly Dictionary<EntityId, ulong> _channelPlaceRecency = new Dictionary<EntityId, ulong>();
        private ulong _channelPlaceSeq;
        private readonly Dictionary<(SubjectId A, SubjectId B), EntityId> _diplomaticChannels = new Dictionary<(SubjectId, SubjectId), EntityId>();
        private EntityId? _broadcastDiplomaticChannel;
        private readonly Dictionary<string, AffordanceId> _affordancesByKind = new Dictionary<string, AffordanceId>(StringComparer.Ordinal);

        private readonly Dictionary<Entity, SubjectId> _entityToSubject = new Dictionary<Entity, SubjectId>();
        private readonly Dictionary<Zone, ZoneAttachment> _attachedZones = new Dictionary<Zone, ZoneAttachment>();
        private readonly List<PendingContractCapOutcome> _pendingContractCapOutcomes = new List<PendingContractCapOutcome>();
        private readonly List<PendingExposedIntel> _pendingExposedIntel = new List<PendingExposedIntel>();
        private readonly WeaverContext _defaultEffectiveContext;

        private ulong _indexedRevision;
        private CommitDelta _lastIndexedCommit;
        private bool _externalClockOwned;
        private bool _disposed;

        private sealed class EntityWatchState
        {
            public IDisposable DeathSub;
            public IDisposable DockedSub;
            public IDisposable UndockedSub;
            public IDisposable IncomingHitSub;
            public Entity LastAttacker;
            public bool Dying;

            public void DisposeDockWatches()
            {
                DockedSub?.Dispose();
                DockedSub = null;
                UndockedSub?.Dispose();
                UndockedSub = null;
                LastAttacker = null;
            }

            public void DisposeAll()
            {
                DeathSub?.Dispose();
                DeathSub = null;
                IncomingHitSub?.Dispose();
                IncomingHitSub = null;
                Dying = false;
                DisposeDockWatches();
            }
        }

        private sealed class ZoneAttachment
        {
            public readonly List<IDisposable> ZoneSubscriptions = new List<IDisposable>();
            public readonly Dictionary<Entity, EntityWatchState> EntityWatches = new Dictionary<Entity, EntityWatchState>();
            public readonly HashSet<Entity> WatchedEntities = new HashSet<Entity>();
        }

        private AetherlightRunHost(
            CultCache cache,
            AetherlightSystemBridge bridge,
            AetherlightDeltaSifter sifter,
            StoryletCatalog storylets,
            SeenBeatLedger seenLedger,
            IReadOnlyDictionary<ImportKey, FactionVoiceTag> defaultImportKeyVoices)
        {
            _cache = cache ?? throw new ArgumentNullException(nameof(cache));
            _bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));
            _sifter = sifter ?? throw new ArgumentNullException(nameof(sifter));
            _storylets = storylets ?? throw new ArgumentNullException(nameof(storylets));
            _seenLedger = seenLedger ?? throw new ArgumentNullException(nameof(seenLedger));
            _weaver = new StoryletWeaver(_sifter, _storylets, _seenLedger);
            _defaultImportKeyVoices = defaultImportKeyVoices != null
                ? new Dictionary<ImportKey, FactionVoiceTag>(defaultImportKeyVoices)
                : new Dictionary<ImportKey, FactionVoiceTag>();
            _defaultEffectiveContext = WeaverContext.CreateOwned(
                voiceOverride: null,
                importKeyVoices: _defaultImportKeyVoices,
                subjectDisplayNames: _subjectDisplayNames,
                entityDisplayNames: _entityDisplayNames,
                minConfidence: Confidence.Believed,
                maxBeats: 8);
            _sifter.Projection.SetFactEvictedCallback(factId => _entityDisplayNames.Remove(factId));

            ReindexAllFromZero();
        }

        public static bool IsTacticalEconomyRecordKey(string key)
        {
            if (string.IsNullOrEmpty(key))
            {
                return false;
            }

            for (int i = 0; i < TacticalEconomyRecordPrefixes.Length; i++)
            {
                if (key.StartsWith(TacticalEconomyRecordPrefixes[i], StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        public bool HasExternalClock
        {
            get
            {
                ThrowIfDisposed();
                return _externalClockOwned;
            }
        }

        internal bool IsClockExternallyOwned
        {
            get
            {
                ThrowIfDisposed();
                return _externalClockOwned;
            }
        }

        public IReadOnlyDictionary<PatternId, uint> PatternCounts
        {
            get
            {
                ThrowIfDisposed();
                return _sifter.PatternCounts;
            }
        }

        public SifterDiagnostics SifterDiagnostics
        {
            get
            {
                ThrowIfDisposed();
                return _sifter.Diagnostics;
            }
        }

        public AetherlightObserverView Observer
        {
            get
            {
                ThrowIfDisposed();
                return _bridge.Observer;
            }
        }

        public ulong HeadRevision
        {
            get
            {
                ThrowIfDisposed();
                return _indexedRevision > 0UL ? _indexedRevision - 1UL : _bridge.Observer.GetHead().Revision;
            }
        }

        public static AetherlightRunHost CreateForRun(
            CultCache cache,
            Galaxy galaxy,
            IReadOnlyList<RunPilotSeed> pilots = null,
            IReadOnlyList<string> resources = null,
            PrincipalId? owner = null,
            string title = null,
            IReadOnlyDictionary<ImportKey, FactionVoiceTag> defaultImportKeyVoices = null,
            IReadOnlyList<ISiftPattern> patterns = null,
            StoryletCatalog storylets = null,
            IReadOnlyList<GenesisDeclaration> extraAffordances = null)
        {
            if (cache == null) throw new ArgumentNullException(nameof(cache));
            if (galaxy == null) throw new ArgumentNullException(nameof(galaxy));
            if (galaxy.Zones == null || galaxy.Zones.Length == 0)
            {
                throw new ArgumentException("Galaxy must contain at least one zone.", nameof(galaxy));
            }

            PrincipalId effectiveOwner = owner ?? new PrincipalId("run@aetheria.local");
            string effectiveTitle = string.IsNullOrWhiteSpace(title) ? "Aetheria Run" : title.Trim();

            var declarations = new List<GenesisDeclaration>();
            var operations = new List<GenesisOp>();

            var respondFavorDraft = new DraftHandle("aff:respond_to_favor");
            var dialogueActDraft = new DraftHandle("aff:dialogue_act");
            var acceptContractDraft = new DraftHandle("aff:accept_contract");
            var speakRef = Ref<AffordanceId>.Draft(new DraftHandle(KernelSpeakHandle));
            var respondFavorRef = Ref<AffordanceId>.Draft(respondFavorDraft);
            var dialogueActRef = Ref<AffordanceId>.Draft(dialogueActDraft);
            var acceptContractRef = Ref<AffordanceId>.Draft(acceptContractDraft);

            var singleBand = new[] { new OutcomeBand(1u) };
            var colocatedBroadcast = new[] { Precondition.CanBroadcast(AudienceSpec.Colocated) };

            var reservedAffordanceKinds = new HashSet<string>(StringComparer.Ordinal)
            {
                AffordanceSpeakKind,
                AffordanceRespondToFavorKind,
                AffordanceDialogueActKind,
                AffordanceAcceptContractKind,
            };

            declarations.Add(GenesisDeclaration.Affordance(
                respondFavorDraft,
                new AffordanceKindName(AffordanceRespondToFavorKind),
                roles: Array.Empty<RoleSpec>(),
                preconditions: colocatedBroadcast,
                effectSlots: Array.Empty<EffectSlot>(),
                outcomeBands: singleBand,
                carriesSpeech: true,
                carriesOrder: false));

            declarations.Add(GenesisDeclaration.Affordance(
                dialogueActDraft,
                new AffordanceKindName(AffordanceDialogueActKind),
                roles: Array.Empty<RoleSpec>(),
                preconditions: colocatedBroadcast,
                effectSlots: Array.Empty<EffectSlot>(),
                outcomeBands: singleBand,
                carriesSpeech: true,
                carriesOrder: false));

            declarations.Add(GenesisDeclaration.Affordance(
                acceptContractDraft,
                new AffordanceKindName(AffordanceAcceptContractKind),
                roles: Array.Empty<RoleSpec>(),
                preconditions: Array.Empty<Precondition>(),
                effectSlots: Array.Empty<EffectSlot>(),
                outcomeBands: singleBand,
                carriesSpeech: false,
                carriesOrder: true));

            if (extraAffordances != null)
            {
                for (int i = 0; i < extraAffordances.Count; i++)
                {
                    if (!(extraAffordances[i] is GenesisDeclaration.AffordanceDeclaration affDecl))
                    {
                        throw new ArgumentException($"extraAffordances[{i}] must be an AffordanceDeclaration.", nameof(extraAffordances));
                    }

                    if (!reservedAffordanceKinds.Add(affDecl.Kind.Value))
                    {
                        throw new ArgumentException($"Duplicate affordance kind '{affDecl.Kind.Value}' in extraAffordances.", nameof(extraAffordances));
                    }

                    declarations.Add(affDecl);
                }
            }

            if (resources != null)
            {
                var seenResources = new HashSet<string>(StringComparer.Ordinal);
                int resIndex = 0;
                for (int i = 0; i < resources.Count; i++)
                {
                    string raw = resources[i];
                    if (string.IsNullOrWhiteSpace(raw))
                    {
                        throw new ArgumentException("Resource label cannot be null or whitespace.", nameof(resources));
                    }

                    string trimmed = raw.Trim();
                    if (!seenResources.Add(trimmed))
                    {
                        continue;
                    }

                    declarations.Add(GenesisDeclaration.Resource(
                        new DraftHandle($"res:{resIndex++}"),
                        trimmed));
                }
            }

            if (declarations.Count > MaxPatchDeclarations)
            {
                throw new InvalidOperationException(
                    $"Genesis declarations ({declarations.Count}) exceed MAX_PATCH_DECLARATIONS={MaxPatchDeclarations} for affordances plus unique resources.");
            }

            int remainingBudget = MaxPatchDeclarations - declarations.Count;

            var pilotAffordances = new[] { speakRef, respondFavorRef, dialogueActRef, acceptContractRef };
            var institutionAffordances = new[] { speakRef, dialogueActRef };

            var zoneHandles = new DraftHandle[galaxy.Zones.Length];
            var zoneInGenesis = new bool[galaxy.Zones.Length];
            var zoneLabels = new string[galaxy.Zones.Length];
            for (int i = 0; i < galaxy.Zones.Length; i++)
            {
                GalaxyZone gz = galaxy.Zones[i];
                zoneHandles[i] = new DraftHandle($"zone:{i}");
                zoneLabels[i] = !string.IsNullOrWhiteSpace(gz?.Name) ? gz.Name.Trim() : $"Zone {i}";
            }

            // Prepare factions sorted deterministically by key so at least one Subject + its home zone
            // always enter genesis before remaining zones/channels/stations consume MAX_PATCH_DECLARATIONS.
            var factionEntries = new List<(Faction Faction, string Key, DraftHandle Handle, int HomeIndex)>();
            var factionHandles = new Dictionary<Faction, DraftHandle>();
            var factionInGenesis = new HashSet<Faction>();
            var overflowFactions = new List<(Faction Faction, string Key, string Label, int HomeIndex)>();

            if (galaxy.Factions != null)
            {
                for (int i = 0; i < galaxy.Factions.Length; i++)
                {
                    Faction faction = galaxy.Factions[i];
                    if (faction == null || factionHandles.ContainsKey(faction))
                    {
                        continue;
                    }

                    string factionKey = ResolveFactionKey(cache, faction);
                    var handle = new DraftHandle($"faction:{factionKey}");
                    factionHandles.Add(faction, handle);
                    int homeIndex = 0;
                    if (galaxy.HomeZones != null && galaxy.HomeZones.TryGetValue(faction, out GalaxyZone homeZone))
                    {
                        int idx = Array.IndexOf(galaxy.Zones, homeZone);
                        if (idx >= 0)
                        {
                            homeIndex = idx;
                        }
                    }

                    factionEntries.Add((faction, factionKey, handle, homeIndex));
                }

                factionEntries.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.Key, b.Key));
            }

            for (int i = 0; i < factionEntries.Count; i++)
            {
                (Faction faction, string factionKey, DraftHandle handle, int homeIndex) = factionEntries[i];
                string factionLabel = !string.IsNullOrWhiteSpace(faction.Name) ? faction.Name.Trim() : factionKey;
                int needed = (zoneInGenesis[homeIndex] ? 0 : 1) + 1;
                if (remainingBudget >= needed)
                {
                    if (!zoneInGenesis[homeIndex])
                    {
                        remainingBudget--;
                        zoneInGenesis[homeIndex] = true;
                        declarations.Add(GenesisDeclaration.Place(
                            zoneHandles[homeIndex],
                            zoneLabels[homeIndex],
                            container: null,
                            key: PlaceKey.Installation($"zone:{homeIndex}")));
                    }

                    remainingBudget--;
                    factionInGenesis.Add(faction);
                    declarations.Add(GenesisDeclaration.Subject(
                        handle,
                        factionLabel,
                        SubjectKind.Institution,
                        affordances: institutionAffordances,
                        position: Ref<EntityId>.Draft(zoneHandles[homeIndex]),
                        importKey: new ImportKey("aetheria.faction", factionKey)));
                }
                else
                {
                    overflowFactions.Add((faction, factionKey, factionLabel, homeIndex));
                }
            }

            var overflowZones = new List<(int ZoneIndex, string Label)>();
            var overflowChannels = new List<(int ZoneIndex, string Label)>();
            var overflowStations = new List<(int ZoneIndex, string OrbitKey, string Label)>();
            var seenStations = new HashSet<string>(StringComparer.Ordinal);

            for (int i = 0; i < galaxy.Zones.Length; i++)
            {
                GalaxyZone gz = galaxy.Zones[i];
                DraftHandle zoneHandle = zoneHandles[i];
                string zoneLabel = zoneLabels[i];

                if (!zoneInGenesis[i])
                {
                    if (remainingBudget >= 1)
                    {
                        remainingBudget--;
                        zoneInGenesis[i] = true;
                        declarations.Add(GenesisDeclaration.Place(
                            zoneHandle,
                            zoneLabel,
                            container: null,
                            key: PlaceKey.Installation($"zone:{i}")));
                    }
                    else
                    {
                        overflowZones.Add((i, zoneLabel));
                    }
                }

                if (zoneInGenesis[i] && remainingBudget >= 1)
                {
                    remainingBudget--;
                    declarations.Add(GenesisDeclaration.Channel(
                        new DraftHandle($"chan:zone:{i}"),
                        $"{zoneLabel} Radio",
                        GenesisReach.Place(Ref<EntityId>.Draft(zoneHandle))));
                }
                else
                {
                    overflowChannels.Add((i, zoneLabel));
                }

                List<(string OrbitKey, string Label)> stations = CollectZoneStations(gz);
                for (int s = 0; s < stations.Count; s++)
                {
                    (string orbitKey, string stationLabel) = stations[s];
                    if (!seenStations.Add(orbitKey))
                    {
                        continue;
                    }

                    if (zoneInGenesis[i] && remainingBudget >= 1)
                    {
                        remainingBudget--;
                        declarations.Add(GenesisDeclaration.Place(
                            new DraftHandle($"station:{orbitKey}"),
                            stationLabel,
                            container: Ref<EntityId>.Draft(zoneHandle),
                            key: PlaceKey.Installation($"station:{orbitKey}")));
                    }
                    else
                    {
                        overflowStations.Add((i, orbitKey, stationLabel));
                    }
                }
            }

            var overflowPilots = new List<RunPilotSeed>();
            if (pilots != null)
            {
                var seenPilots = new HashSet<string>(StringComparer.Ordinal);
                var openedOffices = new HashSet<(Faction Faction, OfficeName Office)>();

                for (int i = 0; i < pilots.Count; i++)
                {
                    RunPilotSeed seed = pilots[i] ?? throw new ArgumentException("Pilot seed cannot be null.", nameof(pilots));
                    ValidatePilotKey(seed.PilotKey);

                    if (!seenPilots.Add(seed.PilotKey))
                    {
                        throw new ArgumentException($"Duplicate PilotKey '{seed.PilotKey}' in genesis roster.", nameof(pilots));
                    }

                    if (seed.ZoneIndex < 0 || seed.ZoneIndex >= galaxy.Zones.Length)
                    {
                        throw new ArgumentOutOfRangeException(
                            nameof(pilots),
                            $"Pilot '{seed.PilotKey}' ZoneIndex {seed.ZoneIndex} is outside 0..{galaxy.Zones.Length - 1}.");
                    }

                    if (seed.Office.HasValue)
                    {
                        if (!factionHandles.TryGetValue(seed.Faction, out _))
                        {
                            throw new ArgumentException(
                                $"Pilot '{seed.PilotKey}' references faction '{seed.Faction.Name}' which is not present in galaxy.Factions.",
                                nameof(pilots));
                        }

                        var officeKey = (seed.Faction, seed.Office.Value);
                        if (!openedOffices.Add(officeKey))
                        {
                            throw new ArgumentException(
                                $"Multiple genesis pilots claim office '{seed.Office.Value}' at faction '{seed.Faction.Name}'.",
                                nameof(pilots));
                        }
                    }

                    bool canPlaceInGenesis = remainingBudget >= 1
                        && zoneInGenesis[seed.ZoneIndex]
                        && (!seed.Office.HasValue || factionInGenesis.Contains(seed.Faction));

                    if (canPlaceInGenesis)
                    {
                        remainingBudget--;
                        var pilotHandle = new DraftHandle($"pilot:{seed.PilotKey}");
                        declarations.Add(GenesisDeclaration.Subject(
                            pilotHandle,
                            seed.Label,
                            SubjectKind.Person,
                            affordances: pilotAffordances,
                            position: Ref<EntityId>.Draft(zoneHandles[seed.ZoneIndex]),
                            importKey: new ImportKey("aetheria.pilot", seed.PilotKey)));

                        if (seed.Office.HasValue)
                        {
                            DraftHandle factionHandle = factionHandles[seed.Faction];
                            var factionRef = Ref<SubjectId>.Draft(factionHandle);
                            IReadOnlyList<AuthorityKindName> delegated = seed.DelegatedAuthority.Count > 0
                                ? seed.DelegatedAuthority
                                : new[] { new AuthorityKindName(seed.Office.Value.Value) };
                            operations.Add(GenesisOp.OpenOffice(factionRef, seed.Office.Value, delegated));
                            operations.Add(GenesisOp.InstallIncumbent(factionRef, seed.Office.Value, Ref<SubjectId>.Draft(pilotHandle)));
                        }
                    }
                    else
                    {
                        overflowPilots.Add(seed);
                    }
                }
            }

            var genesis = new GenesisRequest(
                effectiveOwner,
                effectiveTitle,
                grammar: null,
                declarations: declarations,
                operations: operations);

            var sifter = new AetherlightDeltaSifter(patterns ?? StarterPatterns.CreateAll());
            StoryletCatalog effectiveStorylets = storylets ?? StarterStorylets.CreateDefault();
            var seenLedger = new SeenBeatLedger();

            AetherlightSystemBridge bridge = AetherlightSystemBridge.Create(genesis, out _);
            AetherlightRunHost host = null;
            try
            {
                host = new AetherlightRunHost(
                    cache,
                    bridge,
                    sifter,
                    effectiveStorylets,
                    seenLedger,
                    defaultImportKeyVoices);

                for (int i = 0; i < overflowZones.Count; i++)
                {
                    (int zIdx, string zoneLabel) = overflowZones[i];
                    host.SubmitPlay(NarrativeCommand.RegisterPlace(
                        new DraftHandle($"zone:{zIdx}"),
                        zoneLabel,
                        container: null,
                        key: PlaceKey.Installation($"zone:{zIdx}")));
                }

                for (int i = 0; i < overflowChannels.Count; i++)
                {
                    (int zIdx, string zoneLabel) = overflowChannels[i];
                    EntityId zonePlace = host.LookupZonePlace(zIdx);
                    host.SubmitPlay(NarrativeCommand.DeclareChannel(
                        new DraftHandle($"chan:zone:{zIdx}"),
                        $"{zoneLabel} Radio",
                        ChannelReach.Place(zonePlace)));
                }

                for (int i = 0; i < overflowStations.Count; i++)
                {
                    (int zIdx, string orbitKey, string stationLabel) = overflowStations[i];
                    EntityId zonePlace = host.LookupZonePlace(zIdx);
                    host.SubmitPlay(NarrativeCommand.RegisterPlace(
                        new DraftHandle($"station:{orbitKey}"),
                        stationLabel,
                        container: zonePlace,
                        key: PlaceKey.Installation($"station:{orbitKey}")));
                }

                if (overflowFactions.Count > 0)
                {
                    var instAffs = new[]
                    {
                        host.RequireAffordance(AffordanceSpeakKind),
                        host.RequireAffordance(AffordanceDialogueActKind),
                    };

                    for (int i = 0; i < overflowFactions.Count; i++)
                    {
                        (_, string factionKey, string factionLabel, int homeIndex) = overflowFactions[i];
                        EntityId homePlace = host.LookupZonePlace(homeIndex);
                        host.SubmitPlay(NarrativeCommand.RegisterSubject(
                            new DraftHandle($"faction:{factionKey}"),
                            factionLabel,
                            SubjectKind.Institution,
                            affordances: instAffs,
                            position: homePlace,
                            importKey: new ImportKey("aetheria.faction", factionKey)));
                    }
                }

                for (int i = 0; i < overflowPilots.Count; i++)
                {
                    host.RegisterPilot(overflowPilots[i]);
                }

                return host;
            }
            catch
            {
                if (host != null)
                {
                    host.Dispose();
                }
                else
                {
                    bridge.Dispose();
                }
                throw;
            }
        }

        public static AetherlightRunHost Load(
            CultCache cache,
            Galaxy galaxy = null,
            IReadOnlyDictionary<ImportKey, FactionVoiceTag> defaultImportKeyVoices = null,
            IReadOnlyList<ISiftPattern> patterns = null,
            StoryletCatalog storylets = null)
        {
            if (cache == null) throw new ArgumentNullException(nameof(cache));

            AetherlightRunState state = RunSave.Narrative(cache);
            if (state == null)
            {
                throw new InvalidOperationException("No AetherlightRunState exists in the run store.");
            }

            if (state.JournalBytes == null || state.JournalBytes.Length == 0)
            {
                throw new InvalidOperationException("Stored AetherlightRunState has empty JournalBytes.");
            }

            if (string.IsNullOrWhiteSpace(state.ExpectedStateDigest))
            {
                throw new InvalidOperationException("Stored AetherlightRunState has empty ExpectedStateDigest.");
            }

            IReadOnlyList<SeenBeatRecord> seenBeatEntries = state.ToSeenBeatRecords();
            SeenBeatLedger seenLedger = SeenBeatLedger.FromRecords(seenBeatEntries);

            var openMeta = new OpenMeta(new ExpectedHead(state.ExpectedRevision, state.ExpectedStateDigest));
            AetherlightSystemBridge bridge = AetherlightSystemBridge.Open(state.JournalBytes, openMeta, out _);
            try
            {
                var sifter = new AetherlightDeltaSifter(patterns ?? StarterPatterns.CreateAll());
                StoryletCatalog effectiveStorylets = storylets ?? StarterStorylets.CreateDefault();

                return new AetherlightRunHost(
                    cache,
                    bridge,
                    sifter,
                    effectiveStorylets,
                    seenLedger,
                    defaultImportKeyVoices);
            }
            catch
            {
                bridge.Dispose();
                throw;
            }
        }

        public AetherlightRunState CaptureRunState()
        {
            ThrowIfDisposed();
            if (_pendingContractCapOutcomes.Count > 0 || _pendingExposedIntel.Count > 0)
            {
                throw new InvalidOperationException(
                    "Cannot capture run state while pending narrative outcomes remain; call FlushPendingNarrativeOutcomes() first.");
            }

            HeadSnapshot head = _bridge.Observer.GetHead();
            byte[] journalBytes = _bridge.Export();
            IReadOnlyList<SeenBeatRecord> seen = _seenLedger.CaptureRecords();
            return AetherlightRunState.FromSeenBeatRecords(journalBytes, head.Revision, head.StateDigest, seen);
        }

        public SubjectId LookupPilot(string pilotKey)
        {
            ThrowIfDisposed();
            ValidatePilotKey(pilotKey);
            return LookupSubjectByImportKey(new ImportKey("aetheria.pilot", pilotKey.Trim()));
        }

        public SubjectId LookupFaction(CultCache cache, Faction faction)
        {
            ThrowIfDisposed();
            if (cache == null) throw new ArgumentNullException(nameof(cache));
            if (faction == null) throw new ArgumentNullException(nameof(faction));

            string factionKey = ResolveFactionKey(cache, faction);
            return LookupSubjectByImportKey(new ImportKey("aetheria.faction", factionKey));
        }

        public EntityId LookupZonePlace(int zoneIndex)
        {
            ThrowIfDisposed();
            if (zoneIndex < 0) throw new ArgumentOutOfRangeException(nameof(zoneIndex));
            return LookupPlaceByImportKey(new ImportKey("aetheria.installation", $"zone:{zoneIndex}"));
        }

        public EntityId LookupStationPlace(string orbitKey)
        {
            ThrowIfDisposed();
            if (string.IsNullOrWhiteSpace(orbitKey))
            {
                throw new ArgumentException("OrbitKey cannot be empty or whitespace.", nameof(orbitKey));
            }

            return LookupPlaceByImportKey(new ImportKey("aetheria.installation", $"station:{orbitKey.Trim()}"));
        }

        public EntityId LookupResource(string label)
        {
            ThrowIfDisposed();
            if (string.IsNullOrWhiteSpace(label))
            {
                throw new ArgumentException("Resource label cannot be empty or whitespace.", nameof(label));
            }

            string trimmed = label.Trim();
            if (_resourceIdsByLabel.TryGetValue(trimmed, out EntityId id))
            {
                return id;
            }

            throw new KeyNotFoundException($"No narrative resource registered with label '{trimmed}'.");
        }

        public EntityId LookupZoneChannel(int zoneIndex)
        {
            ThrowIfDisposed();
            EntityId zonePlace = LookupZonePlace(zoneIndex);
            if (_channelsByPlace.TryGetValue(zonePlace, out EntityId channelId))
            {
                return channelId;
            }

            throw new KeyNotFoundException($"No radio channel registered for zone index {zoneIndex}.");
        }

        public bool TryGetBoundSubject(Entity entity, out SubjectId subject)
        {
            ThrowIfDisposed();
            if (entity == null)
            {
                subject = default;
                return false;
            }

            return _entityToSubject.TryGetValue(entity, out subject);
        }

        public void BindEntity(Entity entity, SubjectId subject)
        {
            ThrowIfDisposed();
            if (entity == null) throw new ArgumentNullException(nameof(entity));
            if (subject.IsEmpty) throw new ArgumentException("SubjectId cannot be empty.", nameof(subject));

            _entityToSubject[entity] = subject;
            if (entity.Zone != null
                && _attachedZones.TryGetValue(entity.Zone, out ZoneAttachment attachment)
                && entity.Zone.Entities.Contains(entity)
                && !(entity is Ship dockedShip && dockedShip.Parent != null))
            {
                EnsureEntityWatched(entity.Zone, attachment, entity);
            }
        }

        internal int EntityDisplayNameCount
        {
            get
            {
                ThrowIfDisposed();
                return _entityDisplayNames.Count;
            }
        }

        internal int GetWatchedEntityCount(Zone zone)
        {
            ThrowIfDisposed();
            if (zone == null || !_attachedZones.TryGetValue(zone, out ZoneAttachment attachment))
            {
                return 0;
            }

            return attachment.EntityWatches.Count;
        }

        public void Attach(Zone zone)
        {
            ThrowIfDisposed();
            if (zone == null) throw new ArgumentNullException(nameof(zone));
            if (_attachedZones.ContainsKey(zone))
            {
                return;
            }

            var attachment = new ZoneAttachment();
            _attachedZones.Add(zone, attachment);

            attachment.ZoneSubscriptions.Add(zone.InspectionCompleted.Subscribe(ev =>
                OnInspectionCompleted(ev.Observer, ev.Target)));

            attachment.ZoneSubscriptions.Add(zone.PilotHailed.Subscribe(ev =>
                OnPilotHailed(ev.Speaker, ev.Message)));

            attachment.ZoneSubscriptions.Add(zone.CargoGained.Subscribe(gain =>
                OnCargoGained(gain)));

            attachment.ZoneSubscriptions.Add(zone.CargoTransferred.Subscribe(tx =>
                OnCargoTransferred(tx.giver, tx.receiver, tx.design, tx.moved, tx.endReason)));

            attachment.ZoneSubscriptions.Add(zone.EntityDying.Subscribe(entity =>
            {
                if (entity != null && attachment.EntityWatches.TryGetValue(entity, out EntityWatchState watch))
                {
                    watch.Dying = true;
                }
            }));

            attachment.ZoneSubscriptions.Add(zone.Entities.ObserveAdd().Subscribe(ev =>
                EnsureEntityWatched(zone, attachment, ev.Value)));

            attachment.ZoneSubscriptions.Add(zone.Entities.ObserveRemove().Subscribe(ev =>
                OnEntityRemovedFromZone(attachment, ev.Value)));

            foreach (Entity existing in zone.Entities)
            {
                EnsureEntityWatched(zone, attachment, existing);
            }

            foreach (Entity boundEntity in _entityToSubject.Keys)
            {
                if (ReferenceEquals(boundEntity.Zone, zone)
                    && zone.Entities.Contains(boundEntity)
                    && !(boundEntity is Ship dockedShip && dockedShip.Parent != null))
                {
                    EnsureEntityWatched(zone, attachment, boundEntity);
                }
            }
        }

        public void Detach(Zone zone)
        {
            if (zone == null) throw new ArgumentNullException(nameof(zone));
            if (!_attachedZones.TryGetValue(zone, out ZoneAttachment attachment))
            {
                return;
            }

            _attachedZones.Remove(zone);

            for (int i = 0; i < attachment.ZoneSubscriptions.Count; i++)
            {
                attachment.ZoneSubscriptions[i].Dispose();
            }
            attachment.ZoneSubscriptions.Clear();

            foreach (EntityWatchState watch in attachment.EntityWatches.Values)
            {
                watch.DisposeAll();
            }
            attachment.EntityWatches.Clear();

            var toEvict = new List<Entity>();
            foreach (Entity entity in _entityToSubject.Keys)
            {
                if (ReferenceEquals(entity.Zone, zone))
                {
                    toEvict.Add(entity);
                }
            }

            for (int i = 0; i < toEvict.Count; i++)
            {
                _entityToSubject.Remove(toEvict[i]);
            }

            attachment.WatchedEntities.Clear();
        }

        public SubmitReceipt SubmitPlay(NarrativeCommand command, ulong? expectedRevision = null)
        {
            ThrowIfDisposed();
            if (command == null) throw new ArgumentNullException(nameof(command));
            if (_externalClockOwned && command is NarrativeCommand.AdvanceTimeCommand)
            {
                throw new InvalidOperationException(
                    "Cannot advance time directly while an external strategic clock owns the run clock.");
            }

            ulong rev = expectedRevision ?? HeadRevision;
            SubmitReceipt receipt = _bridge.Submit(rev, command);
            DrainAndIndexDeltas();
            return receipt;
        }

        public SubmitReceipt AdvanceTime(uint minutes, ulong? expectedRevision = null)
        {
            return SubmitPlay(NarrativeCommand.AdvanceTime(minutes), expectedRevision);
        }

        internal SubmitReceipt AdvanceExternalClock(uint minutes, ulong? expectedRevision = null)
        {
            ThrowIfDisposed();
            if (!_externalClockOwned)
            {
                throw new InvalidOperationException("AdvanceExternalClock requires an attached external strategic clock.");
            }

            ulong rev = expectedRevision ?? HeadRevision;
            SubmitReceipt receipt = _bridge.Submit(rev, NarrativeCommand.AdvanceTime(minutes));
            DrainAndIndexDeltas();
            return receipt;
        }

        internal void BindExternalClock()
        {
            ThrowIfDisposed();
            if (_externalClockOwned)
            {
                throw new InvalidOperationException("External strategic clock is already bound.");
            }

            _externalClockOwned = true;
        }

        internal void ReleaseExternalClock()
        {
            if (_disposed)
            {
                return;
            }

            _externalClockOwned = false;
        }

        internal DeltaBatch PullDeltas(ulong fromRevision, uint maxCommits)
        {
            ThrowIfDisposed();
            return _bridge.PullDeltas(fromRevision, maxCommits);
        }

        internal ArchivedOrderBatch PullArchivedOrders(ulong fromIndex, uint maxItems)
        {
            ThrowIfDisposed();
            return _bridge.PullArchivedOrders(fromIndex, maxItems);
        }

        internal LookupImportKeyResult LookupImportKey(ImportKey key)
        {
            ThrowIfDisposed();
            return _bridge.LookupImportKey(key);
        }

        internal byte[] ExportJournal()
        {
            ThrowIfDisposed();
            return _bridge.Export();
        }

        internal void SetDefaultVoice(ImportKey key, FactionVoiceTag voice)
        {
            ThrowIfDisposed();
            _defaultImportKeyVoices[key] = voice;
        }

        internal SifterSnapshot CaptureSifterSnapshot()
        {
            ThrowIfDisposed();
            return _sifter.CaptureSnapshot();
        }

        internal uint GetPressure(SubjectId target, PressureSourceKey source)
        {
            ThrowIfDisposed();
            return _sifter.Projection.GetPressure(target, source);
        }

        internal bool HasDependency(SubjectId subject, DependencyTargetKey target)
        {
            ThrowIfDisposed();
            return _sifter.Projection.HasDependency(subject, target);
        }

        public void MarkBeatDelivered(WovenBeat beat)
        {
            ThrowIfDisposed();
            if (beat == null) throw new ArgumentNullException(nameof(beat));
            HeadSnapshot head = _bridge.Observer.GetHead();
            _seenLedger.MarkDelivered(beat, head.Now, head.Revision);
        }

        public SubjectId RegisterPilot(RunPilotSeed seed)
        {
            ThrowIfDisposed();
            if (seed == null) throw new ArgumentNullException(nameof(seed));
            ValidatePilotKey(seed.PilotKey);

            EntityId zonePlace = LookupZonePlace(seed.ZoneIndex);
            SubjectId? institutionId = seed.Office.HasValue
                ? LookupFaction(_cache, seed.Faction)
                : (SubjectId?)null;

            var pilotAffordances = new[]
            {
                RequireAffordance(AffordanceSpeakKind),
                RequireAffordance(AffordanceRespondToFavorKind),
                RequireAffordance(AffordanceDialogueActKind),
                RequireAffordance(AffordanceAcceptContractKind),
            };

            var importKey = new ImportKey("aetheria.pilot", seed.PilotKey);
            SubmitPlay(NarrativeCommand.RegisterSubject(
                new DraftHandle($"reg_pilot:{seed.PilotKey}"),
                seed.Label,
                SubjectKind.Person,
                affordances: pilotAffordances,
                position: zonePlace,
                importKey: importKey));

            SubjectId pilotId = LookupPilot(seed.PilotKey);

            if (seed.Office.HasValue)
            {
                SubjectId officeInstitutionId = institutionId.Value;
                ObserverSnapshot instSnap = _bridge.Observer.GetKnowledge(officeInstitutionId);
                bool alreadyOpen = false;
                for (int i = 0; i < instSnap.OfficesGranted.Count; i++)
                {
                    if (instSnap.OfficesGranted[i].Office == seed.Office.Value)
                    {
                        alreadyOpen = true;
                        break;
                    }
                }

                if (!alreadyOpen)
                {
                    IReadOnlyList<AuthorityKindName> delegated = seed.DelegatedAuthority.Count > 0
                        ? seed.DelegatedAuthority
                        : new[] { new AuthorityKindName(seed.Office.Value.Value) };
                    SubmitPlay(NarrativeCommand.OpenOffice(officeInstitutionId, seed.Office.Value, delegated));
                }

                SubmitPlay(NarrativeCommand.InstallIncumbent(officeInstitutionId, seed.Office.Value, pilotId));
            }

            return pilotId;
        }

        public void EjectToPod(SubjectId pilot)
        {
            ThrowIfDisposed();
            string pilotKey = ResolvePilotKeyForCustody(pilot);
            EntityId podPlace = EnsureCustodyPlace(pilotKey, CustodySlot.Pod);
            EnsureRouteAndRelocate(pilot, podPlace, $"Eject to Pod ({pilotKey})");
        }

        public void RecoverPod(SubjectId pilot, int returnZoneIndex)
        {
            ThrowIfDisposed();
            string pilotKey = ResolvePilotKeyForCustody(pilot);
            EntityId podPlace = EnsureCustodyPlace(pilotKey, CustodySlot.Pod);
            ObserverSnapshot snap = _bridge.Observer.GetKnowledge(pilot);
            if (!snap.Position.HasValue || snap.Position.Value != podPlace)
            {
                throw new InvalidOperationException($"Pilot {pilot} is not currently in CustodySlot.Pod.");
            }

            EntityId returnZone = LookupZonePlace(returnZoneIndex);
            EnsureRouteAndRelocate(pilot, returnZone, $"Recover Pod to Zone {returnZoneIndex} ({pilotKey})");
        }

        public void MoveToAirlock(SubjectId pilot)
        {
            ThrowIfDisposed();
            string pilotKey = ResolvePilotKeyForCustody(pilot);
            EntityId airlockPlace = EnsureCustodyPlace(pilotKey, CustodySlot.Airlock);
            EnsureRouteAndRelocate(pilot, airlockPlace, $"Move to Airlock ({pilotKey})");
        }

        public void BringAboard(SubjectId pilot)
        {
            ThrowIfDisposed();
            string pilotKey = ResolvePilotKeyForCustody(pilot);
            EntityId aboardPlace = EnsureCustodyPlace(pilotKey, CustodySlot.Aboard);
            EnsureRouteAndRelocate(pilot, aboardPlace, $"Bring Aboard ({pilotKey})");
        }

        public void RetirePilot(SubjectId pilot)
        {
            ThrowIfDisposed();
            if (pilot.IsEmpty) throw new ArgumentException("Pilot SubjectId cannot be empty.", nameof(pilot));
            SubmitPlay(NarrativeCommand.RetireSubject(pilot));

            if (_broadcastDiplomaticChannel.HasValue
                && _sifter.Projection.Channels.TryGetValue(_broadcastDiplomaticChannel.Value, out ChannelEntry broadcast)
                && broadcast.Controller == null
                && broadcast.Reach is ChannelReach.SubjectsReach sr)
            {
                bool containedRetired = false;
                var remaining = new SortedSet<SubjectId>();
                for (int i = 0; i < sr.Members.Count; i++)
                {
                    SubjectId member = sr.Members[i];
                    if (member == pilot || _sifter.Projection.IsRetired(member))
                    {
                        containedRetired = true;
                        continue;
                    }

                    remaining.Add(member);
                }

                if (containedRetired)
                {
                    if (remaining.Count > 0)
                    {
                        var liveList = new SubjectId[remaining.Count];
                        remaining.CopyTo(liveList, 0);
                        SubmitPlay(NarrativeCommand.SetChannelReach(
                            _broadcastDiplomaticChannel.Value,
                            ChannelReach.Subjects(liveList)));
                    }
                    else
                    {
                        _broadcastDiplomaticChannel = null;
                    }
                }
            }
        }

        public EntityId DeclareClaimedReputation(
            SubjectId subject,
            ReputationAspect aspect,
            string eventRef,
            string label,
            Statement statement,
            IReadOnlyList<SubjectId> deliverTo = null,
            Confidence confidence = Confidence.Believed)
        {
            ThrowIfDisposed();
            if (subject.IsEmpty) throw new ArgumentException("SubjectId cannot be empty.", nameof(subject));
            if (string.IsNullOrWhiteSpace(eventRef))
            {
                throw new ArgumentException("EventRef cannot be empty or whitespace.", nameof(eventRef));
            }

            int eventRefBytes = Encoding.UTF8.GetByteCount(eventRef);
            if (eventRefBytes < 1 || eventRefBytes > MaxReputationEventRefBytes)
            {
                throw new ArgumentException(
                    $"Reputation eventRef UTF-8 byte length must be 1..{MaxReputationEventRefBytes}, got {eventRefBytes}.",
                    nameof(eventRef));
            }

            if (string.IsNullOrWhiteSpace(label))
            {
                throw new ArgumentException("Label cannot be empty or whitespace.", nameof(label));
            }

            FactKey key = FactKey.Reputation(subject, aspect, eventRef);
            SubmitPlay(NarrativeCommand.DeclareFactsBatch(new[]
            {
                new FactBatchItem(
                    label.Trim(),
                    statement,
                    FactBatchStanding.Claimed(subject),
                    confidence,
                    key: key,
                    deliverTo: deliverTo),
            }));

            string aspectTag = aspect == ReputationAspect.Capability ? "cap" : "dis";
            var importKey = new ImportKey("aetheria.reputation", $"{subject.Value:D}/{aspectTag}/{eventRef}");
            return LookupFactByImportKey(importKey);
        }

        public EntityId DeclareScandalFact(
            SubjectId author,
            SubjectId implicated,
            string eventRef,
            string label,
            Statement statement,
            IReadOnlyList<SubjectId> deliverTo = null,
            Confidence confidence = Confidence.Believed)
        {
            ThrowIfDisposed();
            if (author.IsEmpty) throw new ArgumentException("Author SubjectId cannot be empty.", nameof(author));
            if (implicated.IsEmpty) throw new ArgumentException("Implicated SubjectId cannot be empty.", nameof(implicated));
            if (author == implicated)
            {
                throw new ArgumentException("Author cannot equal implicated subject on a scandal fact.", nameof(implicated));
            }

            if (string.IsNullOrWhiteSpace(eventRef))
            {
                throw new ArgumentException("EventRef cannot be empty or whitespace.", nameof(eventRef));
            }

            string trimmedRef = eventRef.Trim();
            int refBytes = Encoding.UTF8.GetByteCount(trimmedRef);
            if (refBytes < 1 || refBytes > MaxScandalShortRefBytes)
            {
                throw new ArgumentException(
                    $"Scandal eventRef UTF-8 byte length must be 1..{MaxScandalShortRefBytes}, got {refBytes}.",
                    nameof(eventRef));
            }

            if (string.IsNullOrWhiteSpace(label))
            {
                throw new ArgumentException("Label cannot be empty or whitespace.", nameof(label));
            }

            IReadOnlyList<SubjectId> effectiveDeliverTo = deliverTo ?? new[] { author };
            string scandalKey = $"scandal:{trimmedRef}:about:{implicated.Value:D}";

            SubmitReceipt receipt = SubmitPlay(NarrativeCommand.DeclareFactsBatch(new[]
            {
                new FactBatchItem(
                    label.Trim(),
                    statement,
                    FactBatchStanding.Claimed(author),
                    confidence,
                    key: FactKey.EconomyRecord(scandalKey),
                    deliverTo: effectiveDeliverTo),
            }));

            return ResolveSingleDeclaredFactId(receipt.ResultingRevision);
        }

        public EntityId LowerScanObservation(SubjectId observer, in ObservedShipIntel intel)
        {
            ThrowIfDisposed();
            if (observer.IsEmpty) throw new ArgumentException("Observer SubjectId cannot be empty.", nameof(observer));

            string entryKey = $"scan:ship:{observer.Value:N}:{HeadRevision}";
            string zoneLabel = string.IsNullOrWhiteSpace(intel.Zone) ? "unknown" : intel.Zone.Trim();
            string hullKey = intel.Hull.IsSet() ? intel.Hull.Key.Value : "unknown";
            string factionKey = intel.Faction.IsSet() ? intel.Faction.Key.Value : "unaffiliated";
            string cargoSummary = FormatObservedItems(intel.Cargo);
            string haulText = intel.Haul.HasValue
                ? $" haul={intel.Haul.Value.From.Key.Value}->{intel.Haul.Value.To.Key.Value}"
                : string.Empty;

            var statement = new Statement(
                $"Scanned ship at {zoneLabel}: hull={hullKey}, faction={factionKey}, gear={intel.Gear.Count}, cargo=[{cargoSummary}]{haulText}");

            SubmitReceipt receipt = SubmitPlay(NarrativeCommand.DeclareFactsBatch(new[]
            {
                new FactBatchItem(
                    $"Ship Scan ({zoneLabel})",
                    statement,
                    FactBatchStanding.Claimed(observer),
                    Confidence.Believed,
                    key: FactKey.EconomyRecord(entryKey),
                    deliverTo: new[] { observer }),
            }));

            return ResolveSingleDeclaredFactId(receipt.ResultingRevision);
        }

        public EntityId LowerScanObservation(SubjectId observer, in ObservedStationIntel intel)
        {
            ThrowIfDisposed();
            if (observer.IsEmpty) throw new ArgumentException("Observer SubjectId cannot be empty.", nameof(observer));

            string entryKey = $"scan:station:{observer.Value:N}:{HeadRevision}";
            string zoneLabel = string.IsNullOrWhiteSpace(intel.Zone) ? "unknown" : intel.Zone.Trim();
            string orbitKey = intel.Orbit.IsSet() ? intel.Orbit.Key.Value : "unknown";
            string factionKey = intel.Faction.IsSet() ? intel.Faction.Key.Value : "unaffiliated";
            string offeredSummary = FormatObservedItems(intel.Offered);

            var statement = new Statement(
                $"Scanned station at {zoneLabel}: orbit={orbitKey}, faction={factionKey}, offered=[{offeredSummary}], shipments={intel.Shipments.Count}");

            SubmitReceipt receipt = SubmitPlay(NarrativeCommand.DeclareFactsBatch(new[]
            {
                new FactBatchItem(
                    $"Station Scan ({zoneLabel})",
                    statement,
                    FactBatchStanding.Claimed(observer),
                    Confidence.Believed,
                    key: FactKey.EconomyRecord(entryKey),
                    deliverTo: new[] { observer }),
            }));

            return ResolveSingleDeclaredFactId(receipt.ResultingRevision);
        }

        public EntityId? LowerPilotHail(SubjectId speaker, string message)
        {
            ThrowIfDisposed();
            if (speaker.IsEmpty) throw new ArgumentException("Speaker SubjectId cannot be empty.", nameof(speaker));

            if (string.IsNullOrWhiteSpace(message))
            {
                return null;
            }

            string trimmed = message.Trim();
            ObserverSnapshot snap = _bridge.Observer.GetKnowledge(speaker);
            if (snap.Retired)
            {
                return null;
            }

            AffordanceId speakAffordance = RequireAffordance(AffordanceSpeakKind);
            SubmitReceipt receipt = SubmitPlay(NarrativeCommand.Act(
                actor: speaker,
                affordance: speakAffordance,
                speech: new Statement(trimmed)));

            if (_lastIndexedCommit != null
                && _lastIndexedCommit.Revision == receipt.ResultingRevision
                && _lastIndexedCommit.Effect is CommitEffect.ActedEffect cachedActed)
            {
                return cachedActed.Speech;
            }

            DeltaBatch batch = _bridge.PullDeltas(receipt.ResultingRevision, 1u);
            if (batch.Commits.Count == 1 && batch.Commits[0].Effect is CommitEffect.ActedEffect acted)
            {
                return acted.Speech;
            }

            return null;
        }

        public bool IsActionCurrentlyOffered(
            SubjectId actor,
            ProposedWeaverAction action,
            WeaverContext context = null)
        {
            ThrowIfDisposed();
            return _weaver.IsActionOffered(_bridge.Observer, actor, action, BuildEffectiveContext(context));
        }

        public IReadOnlyList<WovenBeat> WeaveFor(
            SubjectId actor,
            DeliverySurface surface,
            WeaverContext context = null)
        {
            ThrowIfDisposed();
            return _weaver.WeaveFor(_bridge.Observer, actor, surface, BuildEffectiveContext(context));
        }

        public IReadOnlyList<WovenContractOffer> QueryContracts(
            SubjectId actor,
            WeaverContext context = null)
        {
            ThrowIfDisposed();
            IReadOnlyList<WovenBeat> beats = WeaveFor(actor, DeliverySurface.ContractBoard, context);
            if (beats.Count == 0)
            {
                return Array.Empty<WovenContractOffer>();
            }

            var offers = new List<WovenContractOffer>(beats.Count);
            for (int i = 0; i < beats.Count; i++)
            {
                if (beats[i].ContractOffer != null)
                {
                    offers.Add(beats[i].ContractOffer);
                }
            }

            return offers;
        }

        public SubmitReceipt ExecuteAction(
            SubjectId actor,
            ProposedWeaverAction action,
            ulong expectedRevision,
            byte[] orderPayload = null)
        {
            ThrowIfDisposed();
            if (action == null) throw new ArgumentNullException(nameof(action));

            NarrativeCommand cmd = action.ToCommand(actor, orderPayload);
            SubmitReceipt receipt = SubmitPlay(cmd, expectedRevision);

            if (string.Equals(action.AffordanceKind.Value, AffordanceAcceptContractKind, StringComparison.Ordinal)
                || string.Equals(action.AffordanceKind.Value, AffordanceRespondToFavorKind, StringComparison.Ordinal))
            {
                _pendingContractCapOutcomes.Add(new PendingContractCapOutcome(
                    actor,
                    receipt.ResultingRevision,
                    action.AffordanceKind.Value));
            }

            return receipt;
        }

        public EntityId EnsureDiplomaticPairChannel(SubjectId a, SubjectId b)
        {
            ThrowIfDisposed();
            if (a.IsEmpty) throw new ArgumentException("SubjectId A cannot be empty.", nameof(a));
            if (b.IsEmpty) throw new ArgumentException("SubjectId B cannot be empty.", nameof(b));
            if (a == b) throw new ArgumentException("Diplomatic pair channel requires two distinct subjects.", nameof(b));

            if (_sifter.Projection.IsRetired(a))
            {
                throw new InvalidOperationException($"Cannot ensure diplomatic pair channel for retired subject {a}.");
            }

            if (_sifter.Projection.IsRetired(b))
            {
                throw new InvalidOperationException($"Cannot ensure diplomatic pair channel for retired subject {b}.");
            }

            (SubjectId first, SubjectId second) = a.Value.CompareTo(b.Value) <= 0 ? (a, b) : (b, a);
            if (_diplomaticChannels.TryGetValue((first, second), out EntityId existing))
            {
                if (IsValidDiplomaticPairChannel(existing, first, second))
                {
                    return existing;
                }

                _diplomaticChannels.Remove((first, second));
            }

            string label = $"dip:{first.Value:N}:{second.Value:N}";
            SubmitReceipt receipt = SubmitPlay(NarrativeCommand.DeclareChannel(
                new DraftHandle(label),
                label,
                ChannelReach.Subjects(new[] { first, second }),
                controller: null));

            EntityId channelId = ResolveSingleDeclaredChannelId(receipt.ResultingRevision);
            _diplomaticChannels[(first, second)] = channelId;
            return channelId;
        }

        public EntityId EnsureDiplomaticBroadcastChannel(IReadOnlyList<SubjectId> allFactions)
        {
            ThrowIfDisposed();
            if (allFactions == null || allFactions.Count == 0)
            {
                throw new ArgumentException("At least one faction SubjectId is required.", nameof(allFactions));
            }

            var liveSet = new SortedSet<SubjectId>();
            for (int i = 0; i < allFactions.Count; i++)
            {
                SubjectId member = allFactions[i];
                if (member.IsEmpty)
                {
                    throw new ArgumentException("Faction SubjectId cannot be empty.", nameof(allFactions));
                }

                if (!_sifter.Projection.IsRetired(member))
                {
                    liveSet.Add(member);
                }
            }

            if (liveSet.Count == 0)
            {
                throw new InvalidOperationException("At least one live (non-retired) faction SubjectId is required.");
            }

            var liveMembers = new SubjectId[liveSet.Count];
            liveSet.CopyTo(liveMembers, 0);

            if (_broadcastDiplomaticChannel.HasValue)
            {
                EntityId existingId = _broadcastDiplomaticChannel.Value;
                if (_sifter.Projection.Channels.TryGetValue(existingId, out ChannelEntry existingEntry)
                    && existingEntry.Controller == null
                    && existingEntry.Reach is ChannelReach.SubjectsReach currentReach)
                {
                    if (!ReachMembersExactlyEqual(currentReach.Members, liveSet))
                    {
                        SubmitPlay(NarrativeCommand.SetChannelReach(
                            existingId,
                            ChannelReach.Subjects(liveMembers)));
                    }

                    return existingId;
                }

                _broadcastDiplomaticChannel = null;
            }

            const string label = "dip:broadcast";
            SubmitReceipt receipt = SubmitPlay(NarrativeCommand.DeclareChannel(
                new DraftHandle(label),
                label,
                ChannelReach.Subjects(liveMembers),
                controller: null));

            EntityId channelId = ResolveSingleDeclaredChannelId(receipt.ResultingRevision);
            _broadcastDiplomaticChannel = channelId;
            return channelId;
        }

        public bool ShareDiplomaticFact(SubjectId sender, EntityId factId, SubjectId recipient)
        {
            ThrowIfDisposed();
            if (sender.IsEmpty || recipient.IsEmpty || factId.IsEmpty || sender == recipient)
            {
                return false;
            }

            if (!_sifter.Projection.Subjects.TryGetValue(sender, out SubjectEntry senderEntry) || senderEntry.Retired)
            {
                return false;
            }

            if (!_sifter.Projection.Subjects.TryGetValue(recipient, out SubjectEntry recipientEntry) || recipientEntry.Retired)
            {
                return false;
            }

            if (!_sifter.Projection.HasKnowledge(sender, factId))
            {
                return false;
            }

            SubjectId? implicated = ResolveImplicatedSubjectForExposedIntel(factId);
            bool shouldEscalate = implicated.HasValue
                && implicated.Value != sender
                && implicated.Value != recipient
                && _sifter.Projection.Subjects.TryGetValue(implicated.Value, out SubjectEntry victimEntry)
                && !victimEntry.Retired
                && recipientEntry.Kind == SubjectKind.Institution
                && IsVerifiedOrRuledStanding(factId);

            EntityId channel = EnsureDiplomaticPairChannel(sender, recipient);
            if (shouldEscalate)
            {
                ReportExposedIntel(sender, factId, recipient, channel);
                return true;
            }

            SubmitPlay(NarrativeCommand.CommunicateFact(sender, factId, Audience.Channel(channel)));
            return true;
        }

        public EntityId DeclareBountyAnnouncement(
            SubjectId issuer,
            SubjectId target,
            string commitmentTag,
            long escrowReward,
            string note,
            IReadOnlyList<SubjectId> deliverTo)
        {
            ThrowIfDisposed();
            if (issuer.IsEmpty) throw new ArgumentException("Issuer SubjectId cannot be empty.", nameof(issuer));
            if (target.IsEmpty) throw new ArgumentException("Target SubjectId cannot be empty.", nameof(target));
            if (string.IsNullOrWhiteSpace(commitmentTag))
            {
                throw new ArgumentException("CommitmentTag cannot be empty.", nameof(commitmentTag));
            }

            string trimmedTag = commitmentTag.Trim();
            int tagBytes = Encoding.UTF8.GetByteCount(trimmedTag);
            if (tagBytes < 1 || tagBytes > ParsedFactKey.MaxBountyShortRefBytes)
            {
                throw new ArgumentException(
                    $"Bounty commitmentTag UTF-8 byte length must be 1..{ParsedFactKey.MaxBountyShortRefBytes}, got {tagBytes}.",
                    nameof(commitmentTag));
            }

            string safeNote = string.IsNullOrWhiteSpace(note) ? "bounty" : note.Trim();
            string recordKey = $"bounty:{trimmedTag}:about:{target.Value:D}";
            IReadOnlyList<SubjectId> effectiveDeliverTo = (deliverTo != null && deliverTo.Count > 0)
                ? deliverTo
                : new[] { issuer };

            SubmitReceipt receipt = SubmitPlay(NarrativeCommand.DeclareFactsBatch(new[]
            {
                new FactBatchItem(
                    "Bounty Announcement",
                    new Statement($"Bounty ({escrowReward} Sol): {safeNote}"),
                    FactBatchStanding.Claimed(issuer),
                    Confidence.Certain,
                    key: FactKey.EconomyRecord(recordKey),
                    deliverTo: effectiveDeliverTo),
            }));

            return ResolveSingleDeclaredFactId(receipt.ResultingRevision);
        }

        public bool TryGetFactStanding(
            EntityId factId,
            out SubjectId? author,
            out Confidence? confidence,
            out string recordKey,
            SubjectId? observer = null)
        {
            return TryGetFactStanding(factId, observer, out _, out author, out confidence, out recordKey);
        }

        public bool TryGetFactStanding(
            EntityId factId,
            SubjectId? observer,
            out FactStandingView standing,
            out SubjectId? author,
            out Confidence? confidence,
            out string recordKey)
        {
            ThrowIfDisposed();
            standing = null;
            author = null;
            confidence = null;
            recordKey = null;

            if (!_sifter.Projection.Facts.TryGetValue(factId, out FactEntry entry))
            {
                return false;
            }

            standing = entry.Standing;
            if (entry.Standing is FactStandingView.ClaimedStanding claimed)
            {
                author = claimed.By;
            }

            if (entry.Key is ParsedFactKey.EconomyRecordKey econ)
            {
                recordKey = econ.RecordId;
            }

            if (observer.HasValue)
            {
                if (_sifter.Projection.TryGetKnowledge(observer.Value, factId, out KnowledgeEntry obsKnowledge))
                {
                    confidence = obsKnowledge.Confidence;
                }
            }
            else if (entry.Standing is FactStandingView.CanonicalStanding
                || entry.Standing is FactStandingView.RuledStanding)
            {
                confidence = Confidence.Certain;
            }
            else if (author.HasValue
                && _sifter.Projection.TryGetKnowledge(author.Value, factId, out KnowledgeEntry authorKnowledge))
            {
                confidence = authorKnowledge.Confidence;
            }

            return true;
        }

        public void ReportExposedIntel(
            SubjectId reporter,
            EntityId factId,
            SubjectId employer,
            EntityId? channelId = null)
        {
            ThrowIfDisposed();
            if (reporter.IsEmpty) throw new ArgumentException("Reporter SubjectId cannot be empty.", nameof(reporter));
            if (factId.IsEmpty) throw new ArgumentException("FactId cannot be empty.", nameof(factId));
            if (employer.IsEmpty) throw new ArgumentException("Employer SubjectId cannot be empty.", nameof(employer));
            if (reporter == employer)
            {
                throw new ArgumentException("Reporter cannot equal employer.", nameof(employer));
            }

            ObserverSnapshot reporterSnap = _bridge.Observer.GetKnowledge(reporter);
            if (reporterSnap.Retired)
            {
                throw new InvalidOperationException($"Reporter {reporter} is retired.");
            }

            if (!_sifter.Projection.TryGetKnowledge(reporter, factId, out KnowledgeEntry reporterKnowledge))
            {
                throw new InvalidOperationException($"Reporter {reporter} does not hold fact {factId}.");
            }

            ObserverSnapshot employerSnap = _bridge.Observer.GetKnowledge(employer);
            if (employerSnap.Retired || employerSnap.Kind != SubjectKind.Institution)
            {
                throw new InvalidOperationException($"Employer {employer} must be a live Institution.");
            }

            Audience audience;
            if (!channelId.HasValue)
            {
                if (!reporterSnap.Position.HasValue
                    || !employerSnap.Position.HasValue
                    || reporterSnap.Position.Value != employerSnap.Position.Value)
                {
                    throw new InvalidOperationException(
                        $"Cannot expose intel colocated: reporter {reporter} and employer {employer} are not in the same place.");
                }

                audience = Audience.Colocated;
            }
            else
            {
                if (!_sifter.Projection.Channels.TryGetValue(channelId.Value, out ChannelEntry channel))
                {
                    throw new InvalidOperationException($"Channel {channelId.Value} is not registered.");
                }

                audience = Audience.Channel(channelId.Value);
                List<SubjectId> reachable = _sifter.Projection.ResolveAudience(reporter, audience);
                bool reporterCanSpeak = reachable.Contains(reporter) || channel.Controller == reporter;
                if (!reporterCanSpeak || !reachable.Contains(employer))
                {
                    throw new InvalidOperationException(
                        $"Channel {channelId.Value} cannot carry exposed intel from {reporter} to {employer}.");
                }
            }

            SubjectId? implicated = ResolveImplicatedSubjectForExposedIntel(factId);
            if (!implicated.HasValue)
            {
                throw new InvalidOperationException(
                    $"Fact {factId} does not implicate a subject via an explicit :about: key and cannot be exposed as intel.");
            }

            if (implicated.Value == reporter)
            {
                throw new ArgumentException("Reporter cannot expose intel implicating themselves.", nameof(factId));
            }

            if (implicated.Value == employer)
            {
                throw new ArgumentException("Employer cannot equal the implicated subject.", nameof(employer));
            }

            bool employerAlreadyHeld = _sifter.Projection.HasKnowledge(employer, factId);
            SubmitPlay(NarrativeCommand.CommunicateFact(reporter, factId, audience));

            if (!employerAlreadyHeld
                && _sifter.Projection.Subjects.TryGetValue(implicated.Value, out SubjectEntry victimEntry)
                && !victimEntry.Retired
                && CanExecuteExposedIntelPunishment(factId, reporterKnowledge.Confidence))
            {
                _pendingExposedIntel.Add(new PendingExposedIntel(
                    reporter,
                    factId,
                    employer,
                    reporterKnowledge.Confidence));
            }
        }

        public void FlushPendingNarrativeOutcomes()
        {
            ThrowIfDisposed();

            while (_pendingContractCapOutcomes.Count > 0)
            {
                PendingContractCapOutcome outcome = _pendingContractCapOutcomes[0];
                if (_sifter.Projection.Subjects.TryGetValue(outcome.Actor, out SubjectEntry actorEntry)
                    && !actorEntry.Retired)
                {
                    DeclareClaimedReputation(
                        outcome.Actor,
                        ReputationAspect.Capability,
                        $"act-{outcome.AffordanceKind}-{outcome.ActionRevision}",
                        "Action Capability",
                        new Statement($"Completed {outcome.AffordanceKind}."),
                        deliverTo: new[] { outcome.Actor });
                }

                _pendingContractCapOutcomes.RemoveAt(0);
            }

            while (_pendingExposedIntel.Count > 0)
            {
                PendingExposedIntel item = _pendingExposedIntel[0];
                SubjectId? implicated = ResolveImplicatedSubjectForExposedIntel(item.FactId);
                if (!implicated.HasValue
                    || implicated.Value == item.Reporter
                    || implicated.Value == item.Employer
                    || !_sifter.Projection.Subjects.TryGetValue(implicated.Value, out SubjectEntry victimEntry)
                    || victimEntry.Retired
                    || !_sifter.Projection.Subjects.TryGetValue(item.Employer, out SubjectEntry employerEntry)
                    || employerEntry.Retired
                    || !CanExecuteExposedIntelPunishment(item.FactId, item.ReportedConfidence))
                {
                    _pendingExposedIntel.RemoveAt(0);
                    continue;
                }

                SubjectId victim = implicated.Value;
                ObserverSnapshot victimSnap = _bridge.Observer.GetKnowledge(victim);
                if (victimSnap.Retired)
                {
                    _pendingExposedIntel.RemoveAt(0);
                    continue;
                }

                if (!item.DependencyReleased)
                {
                    for (int d = 0; d < victimSnap.Dependencies.Count; d++)
                    {
                        if (victimSnap.Dependencies[d] is DependencyTarget.ResourceTarget resTarget)
                        {
                            SubmitPlay(NarrativeCommand.ReleaseDependency(victim, resTarget));
                            break;
                        }
                    }

                    item = item.WithDependencyReleased();
                    _pendingExposedIntel[0] = item;
                }

                for (int o = 0; o < victimSnap.OfficesHeld.Count; o++)
                {
                    OfficeView ov = victimSnap.OfficesHeld[o];
                    if (ov.Institution != item.Employer)
                    {
                        continue;
                    }

                    if (_sifter.Projection.Subjects.TryGetValue(ov.Institution, out SubjectEntry instEntry)
                        && instEntry.ImportKey.HasValue
                        && string.Equals(instEntry.ImportKey.Value.Schema, OfficeInstitutionSchema, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    SubmitPlay(NarrativeCommand.VacateOffice(ov.Institution, ov.Office));
                }

                if (_sifter.Projection.Subjects.TryGetValue(item.Reporter, out SubjectEntry reporterEntry)
                    && !reporterEntry.Retired)
                {
                    uint curPressure = _sifter.Projection.GetPressure(victim, PressureSourceKey.FromWire(PressureSource.Subject(item.Reporter)));
                    if (curPressure < uint.MaxValue)
                    {
                        uint delta = curPressure > uint.MaxValue - 2u ? uint.MaxValue - curPressure : 2u;
                        SubmitPlay(NarrativeCommand.AdvancePressure(
                            PressureSource.Subject(item.Reporter),
                            victim,
                            delta));
                    }
                }

                _pendingExposedIntel.RemoveAt(0);
            }
        }

        private bool IsVerifiedOrRuledStanding(EntityId factId)
        {
            return _sifter.Projection.Facts.TryGetValue(factId, out FactEntry entry)
                && (entry.Standing is FactStandingView.CanonicalStanding
                    || entry.Standing is FactStandingView.RuledStanding);
        }

        private bool CanExecuteExposedIntelPunishment(EntityId factId, Confidence reporterConfidence)
        {
            if (!_sifter.Projection.Facts.TryGetValue(factId, out FactEntry entry))
            {
                return false;
            }

            if (entry.Standing is FactStandingView.CanonicalStanding
                || entry.Standing is FactStandingView.RuledStanding)
            {
                return true;
            }

            return entry.Standing is FactStandingView.ClaimedStanding
                && reporterConfidence >= Confidence.Believed;
        }

        private SubjectId? ResolveImplicatedSubjectForExposedIntel(EntityId factId)
        {
            if (_sifter.Projection.Facts.TryGetValue(factId, out FactEntry entry)
                && entry.Key is ParsedFactKey.EconomyRecordKey econ
                && econ.RecordId != null
                && ParsedFactKey.TryParseAboutSubject(econ.RecordId, out SubjectId aboutSubject))
            {
                return aboutSubject;
            }

            return null;
        }

        public IReadOnlyList<WovenBeat> DeliverInterceptHails(
            Entity ship,
            SubjectId actor,
            SubjectId? targetHint = null,
            WeaverContext context = null)
        {
            ThrowIfDisposed();
            if (ship == null) throw new ArgumentNullException(nameof(ship));
            if (actor.IsEmpty) throw new ArgumentException("Actor SubjectId cannot be empty.", nameof(actor));

            IReadOnlyList<WovenBeat> candidates = WeaveFor(actor, DeliverySurface.InterceptHail, context);
            if (candidates.Count == 0)
            {
                return Array.Empty<WovenBeat>();
            }

            HeadSnapshot head = _bridge.Observer.GetHead();
            var delivered = new List<WovenBeat>(candidates.Count);

            for (int i = 0; i < candidates.Count; i++)
            {
                WovenBeat beat = candidates[i];
                if (targetHint.HasValue && !BindingsContainSubject(beat.CausalReceipt.Bindings, targetHint.Value))
                {
                    continue;
                }

                if (string.IsNullOrWhiteSpace(beat.FormattedText))
                {
                    continue;
                }

                ship.SetMessage(beat.FormattedText);
                _seenLedger.MarkDelivered(beat, head.Now, head.Revision);
                delivered.Add(beat);
            }

            return delivered;
        }

        public IReadOnlyList<WovenBeat> DeliverZoneRadio(
            Entity receiver,
            SubjectId actor,
            WeaverContext context = null)
        {
            ThrowIfDisposed();
            if (receiver == null) throw new ArgumentNullException(nameof(receiver));
            if (actor.IsEmpty) throw new ArgumentException("Actor SubjectId cannot be empty.", nameof(actor));

            IReadOnlyList<WovenBeat> candidates = WeaveFor(actor, DeliverySurface.ZoneRadio, context);
            if (candidates.Count == 0)
            {
                return Array.Empty<WovenBeat>();
            }

            HeadSnapshot head = _bridge.Observer.GetHead();
            var delivered = new List<WovenBeat>(candidates.Count);

            for (int i = 0; i < candidates.Count; i++)
            {
                WovenBeat beat = candidates[i];
                if (string.IsNullOrWhiteSpace(beat.FormattedText))
                {
                    continue;
                }

                receiver.SetMessage(beat.FormattedText);
                _seenLedger.MarkDelivered(beat, head.Now, head.Revision);
                delivered.Add(beat);
            }

            return delivered;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            var zones = new List<Zone>(_attachedZones.Keys);
            for (int i = 0; i < zones.Count; i++)
            {
                Detach(zones[i]);
            }

            _bridge.Dispose();
        }

        private void ThrowIfDisposed()
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(AetherlightRunHost));
            }
        }

        private void ReindexAllFromZero()
        {
            _subjectDisplayNames.Clear();
            _entityDisplayNames.Clear();
            _resourceIdsByLabel.Clear();
            _routesByEndpoints.Clear();
            _routeOpenById.Clear();
            _channelsByPlace.Clear();
            _channelLabels.Clear();
            _channelPlaceRecency.Clear();
            _channelPlaceSeq = 0UL;
            _diplomaticChannels.Clear();
            _broadcastDiplomaticChannel = null;
            _affordancesByKind.Clear();
            _indexedRevision = 0UL;
            _lastIndexedCommit = null;
            DrainAndIndexDeltas();
        }

        private void DrainAndIndexDeltas(uint maxCommits = 256u)
        {
            while (true)
            {
                DeltaBatch batch = _bridge.PullDeltas(_indexedRevision, maxCommits);
                if (batch.Commits.Count == 0)
                {
                    break;
                }

                for (int i = 0; i < batch.Commits.Count; i++)
                {
                    CommitDelta commit = batch.Commits[i];
                    if (commit.Revision >= _sifter.NextRevision)
                    {
                        _sifter.Fold(commit);
                    }

                    IndexCommit(commit);
                    _lastIndexedCommit = commit;
                }

                _indexedRevision = batch.NextRevision;
                if (!batch.HasMore)
                {
                    break;
                }
            }
        }

        private void IndexCommit(CommitDelta commit)
        {
            if (commit.Effect is CommitEffect.WorldCreatedEffect created)
            {
                IndexPatch(created.Resolved);
            }
            else if (commit.Effect is CommitEffect.PatchAdmittedEffect admitted)
            {
                IndexPatch(admitted.Resolved);
            }
            else if (commit.Effect is CommitEffect.ActedEffect acted)
            {
                IndexOps(acted.Effects);
            }
        }

        private void IndexPatch(ResolvedPatch resolved)
        {
            if (resolved == null)
            {
                return;
            }

            for (int i = 0; i < resolved.Affordances.Count; i++)
            {
                ResolvedAffordance aff = resolved.Affordances[i];
                _affordancesByKind[aff.Kind.Value] = aff.AffordanceId;
            }

            for (int i = 0; i < resolved.Subjects.Count; i++)
            {
                ResolvedSubject sub = resolved.Subjects[i];
                _subjectDisplayNames[sub.SubjectId] = sub.Label;
            }

            for (int i = 0; i < resolved.Entities.Count; i++)
            {
                ResolvedEntity ent = resolved.Entities[i];
                _entityDisplayNames[ent.EntityId] = ent.Label;
                if (ent.Kind == EntityKind.Resource)
                {
                    _resourceIdsByLabel[ent.Label] = ent.EntityId;
                }
            }

            for (int i = 0; i < resolved.Facts.Count; i++)
            {
                ResolvedFact fact = resolved.Facts[i];
                if (_sifter.Projection.Facts.ContainsKey(fact.EntityId))
                {
                    _entityDisplayNames[fact.EntityId] = fact.Label;
                }
            }

            for (int i = 0; i < resolved.Channels.Count; i++)
            {
                ResolvedChannel chan = resolved.Channels[i];
                _entityDisplayNames[chan.EntityId] = chan.Label;
                _channelLabels[chan.EntityId] = chan.Label;
                IndexChannelFromDeclaration(chan);
            }

            for (int i = 0; i < resolved.Routes.Count; i++)
            {
                ResolvedRoute route = resolved.Routes[i];
                _routesByEndpoints[(route.From, route.To)] = route.EdgeId;
                _routeOpenById[route.EdgeId] = route.Open;
            }

            IndexOps(resolved.Operations);
        }

        private void IndexChannelFromDeclaration(ResolvedChannel chan)
        {
            if (chan.Reach is ChannelReach.PlaceReach placeReach)
            {
                _channelPlaceRecency[chan.EntityId] = ++_channelPlaceSeq;
                _channelsByPlace[placeReach.PlaceId] = chan.EntityId;
                return;
            }

            if (chan.Controller.HasValue || !(chan.Reach is ChannelReach.SubjectsReach sr))
            {
                return;
            }

            if (string.Equals(chan.Label, "dip:broadcast", StringComparison.Ordinal))
            {
                if (!_broadcastDiplomaticChannel.HasValue && HasAnyLiveMember(sr.Members))
                {
                    _broadcastDiplomaticChannel = chan.EntityId;
                }
            }
            else if (TryParseDiplomaticPairLabel(chan.Label, out SubjectId first, out SubjectId second)
                && !_sifter.Projection.IsRetired(first)
                && !_sifter.Projection.IsRetired(second)
                && IsExactPairMembers(sr.Members, first, second)
                && !_diplomaticChannels.ContainsKey((first, second)))
            {
                _diplomaticChannels[(first, second)] = chan.EntityId;
            }
        }

        private void ReindexChannelAfterMutation(EntityId channelId, bool reachChanged)
        {
            EntityId? vacatedPlace = null;
            if (reachChanged)
            {
                foreach (KeyValuePair<EntityId, EntityId> kv in _channelsByPlace)
                {
                    if (kv.Value == channelId)
                    {
                        vacatedPlace = kv.Key;
                        break;
                    }
                }

                if (vacatedPlace.HasValue)
                {
                    _channelsByPlace.Remove(vacatedPlace.Value);
                }

                _channelPlaceRecency.Remove(channelId);
            }

            (SubjectId A, SubjectId B)? vacatedPair = null;
            foreach (KeyValuePair<(SubjectId A, SubjectId B), EntityId> kv in _diplomaticChannels)
            {
                if (kv.Value == channelId)
                {
                    vacatedPair = kv.Key;
                    break;
                }
            }

            if (vacatedPair.HasValue)
            {
                _diplomaticChannels.Remove(vacatedPair.Value);
            }

            if (_broadcastDiplomaticChannel.HasValue && _broadcastDiplomaticChannel.Value == channelId)
            {
                _broadcastDiplomaticChannel = null;
            }

            if (_sifter.Projection.Channels.TryGetValue(channelId, out ChannelEntry entry))
            {
                if (entry.Reach is ChannelReach.PlaceReach pr)
                {
                    if (reachChanged)
                    {
                        _channelPlaceRecency[channelId] = ++_channelPlaceSeq;
                        _channelsByPlace[pr.PlaceId] = channelId;
                    }
                }
                else if (!entry.Controller.HasValue
                    && entry.Reach is ChannelReach.SubjectsReach sr
                    && _channelLabels.TryGetValue(channelId, out string label))
                {
                    if (string.Equals(label, "dip:broadcast", StringComparison.Ordinal))
                    {
                        if (!_broadcastDiplomaticChannel.HasValue && HasAnyLiveMember(sr.Members))
                        {
                            _broadcastDiplomaticChannel = channelId;
                        }
                    }
                    else if (TryParseDiplomaticPairLabel(label, out SubjectId first, out SubjectId second)
                        && !_sifter.Projection.IsRetired(first)
                        && !_sifter.Projection.IsRetired(second)
                        && IsExactPairMembers(sr.Members, first, second)
                        && !_diplomaticChannels.ContainsKey((first, second)))
                    {
                        _diplomaticChannels[(first, second)] = channelId;
                    }
                }
            }

            if (reachChanged && vacatedPlace.HasValue && !_channelsByPlace.ContainsKey(vacatedPlace.Value))
            {
                EntityId? bestFallback = null;
                ulong bestRecency = 0UL;
                foreach (KeyValuePair<EntityId, ChannelEntry> kv in _sifter.Projection.Channels)
                {
                    if (kv.Value.Reach is ChannelReach.PlaceReach pr && pr.PlaceId == vacatedPlace.Value)
                    {
                        ulong recency = _channelPlaceRecency.TryGetValue(kv.Key, out ulong r) ? r : 0UL;
                        if (!bestFallback.HasValue
                            || recency > bestRecency
                            || (recency == bestRecency && kv.Key.CompareTo(bestFallback.Value) > 0))
                        {
                            bestFallback = kv.Key;
                            bestRecency = recency;
                        }
                    }
                }

                if (bestFallback.HasValue)
                {
                    _channelsByPlace[vacatedPlace.Value] = bestFallback.Value;
                }
            }
        }

        private bool IsValidDiplomaticPairChannel(EntityId channelId, SubjectId first, SubjectId second)
        {
            return _sifter.Projection.Channels.TryGetValue(channelId, out ChannelEntry entry)
                && !entry.Controller.HasValue
                && entry.Reach is ChannelReach.SubjectsReach sr
                && IsExactPairMembers(sr.Members, first, second);
        }

        private bool HasAnyLiveMember(IReadOnlyList<SubjectId> members)
        {
            for (int i = 0; i < members.Count; i++)
            {
                if (!_sifter.Projection.IsRetired(members[i]))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool IsExactPairMembers(IReadOnlyList<SubjectId> members, SubjectId first, SubjectId second)
        {
            if (members == null || members.Count < 2 || first == second)
            {
                return false;
            }

            bool sawFirst = false;
            bool sawSecond = false;
            for (int i = 0; i < members.Count; i++)
            {
                SubjectId m = members[i];
                if (m == first)
                {
                    sawFirst = true;
                }
                else if (m == second)
                {
                    sawSecond = true;
                }
                else
                {
                    return false;
                }
            }

            return sawFirst && sawSecond;
        }

        private static bool ReachMembersExactlyEqual(IReadOnlyList<SubjectId> currentMembers, SortedSet<SubjectId> expected)
        {
            if (currentMembers == null)
            {
                return false;
            }

            var actual = new HashSet<SubjectId>();
            for (int i = 0; i < currentMembers.Count; i++)
            {
                if (!expected.Contains(currentMembers[i]))
                {
                    return false;
                }

                actual.Add(currentMembers[i]);
            }

            return actual.Count == expected.Count;
        }

        private static bool TryParseDiplomaticPairLabel(string label, out SubjectId first, out SubjectId second)
        {
            first = default;
            second = default;
            // Format from EnsureDiplomaticPairChannel: "dip:{first:N}:{second:N}" (4 + 32 + 1 + 32 = 69 chars).
            if (string.IsNullOrEmpty(label) ||
                label.Length != 69 ||
                label[36] != ':' ||
                !label.StartsWith("dip:", StringComparison.Ordinal))
            {
                return false;
            }

            if (!Guid.TryParseExact(label.Substring(4, 32), "N", out Guid a) ||
                !Guid.TryParseExact(label.Substring(37, 32), "N", out Guid b) ||
                a == b)
            {
                return false;
            }

            if (a.CompareTo(b) <= 0)
            {
                first = new SubjectId(a);
                second = new SubjectId(b);
            }
            else
            {
                first = new SubjectId(b);
                second = new SubjectId(a);
            }

            return true;
        }

        private void IndexOps(IReadOnlyList<ResolvedOp> ops)
        {
            if (ops == null)
            {
                return;
            }

            for (int i = 0; i < ops.Count; i++)
            {
                ResolvedOp op = ops[i];
                if (op is ResolvedOp.OpenRouteOp opened)
                {
                    _routeOpenById[opened.EdgeId] = true;
                }
                else if (op is ResolvedOp.CloseRouteOp closed)
                {
                    _routeOpenById[closed.EdgeId] = false;
                }
                else if (op is ResolvedOp.SetReachOp setReach)
                {
                    ReindexChannelAfterMutation(setReach.Channel, reachChanged: true);
                }
                else if (op is ResolvedOp.SetControllerOp setController)
                {
                    ReindexChannelAfterMutation(setController.Channel, reachChanged: false);
                }
                else if (op is ResolvedOp.RetireOp retired)
                {
                    List<(SubjectId A, SubjectId B)> stalePairs = null;
                    foreach ((SubjectId A, SubjectId B) pair in _diplomaticChannels.Keys)
                    {
                        if (pair.A == retired.Subject || pair.B == retired.Subject)
                        {
                            stalePairs ??= new List<(SubjectId, SubjectId)>();
                            stalePairs.Add(pair);
                        }
                    }

                    if (stalePairs != null)
                    {
                        for (int s = 0; s < stalePairs.Count; s++)
                        {
                            _diplomaticChannels.Remove(stalePairs[s]);
                        }
                    }

                    if (_broadcastDiplomaticChannel.HasValue
                        && _sifter.Projection.Channels.TryGetValue(_broadcastDiplomaticChannel.Value, out ChannelEntry bc)
                        && bc.Reach is ChannelReach.SubjectsReach sr
                        && !HasAnyLiveMember(sr.Members))
                    {
                        _broadcastDiplomaticChannel = null;
                    }
                }
            }
        }

        private WeaverContext BuildEffectiveContext(WeaverContext callerContext)
        {
            if (callerContext == null)
            {
                return _defaultEffectiveContext;
            }

            IReadOnlyDictionary<ImportKey, FactionVoiceTag> effectiveVoices =
                callerContext.ImportKeyVoices != null && callerContext.ImportKeyVoices.Count > 0
                    ? (IReadOnlyDictionary<ImportKey, FactionVoiceTag>)new LayeredReadOnlyDictionary<ImportKey, FactionVoiceTag>(
                        _defaultImportKeyVoices,
                        callerContext.ImportKeyVoices)
                    : _defaultImportKeyVoices;

            IReadOnlyDictionary<SubjectId, string> effectiveSubjectNames =
                callerContext.SubjectDisplayNames != null && callerContext.SubjectDisplayNames.Count > 0
                    ? (IReadOnlyDictionary<SubjectId, string>)new LayeredReadOnlyDictionary<SubjectId, string>(
                        _subjectDisplayNames,
                        callerContext.SubjectDisplayNames)
                    : _subjectDisplayNames;

            IReadOnlyDictionary<EntityId, string> effectiveEntityNames =
                callerContext.EntityDisplayNames != null && callerContext.EntityDisplayNames.Count > 0
                    ? (IReadOnlyDictionary<EntityId, string>)new LayeredReadOnlyDictionary<EntityId, string>(
                        _entityDisplayNames,
                        callerContext.EntityDisplayNames)
                    : _entityDisplayNames;

            return WeaverContext.CreateOwned(
                voiceOverride: callerContext.VoiceOverride,
                importKeyVoices: effectiveVoices,
                subjectDisplayNames: effectiveSubjectNames,
                entityDisplayNames: effectiveEntityNames,
                minConfidence: callerContext.MinConfidence,
                maxBeats: callerContext.MaxBeats);
        }

        private void EnsureEntityWatched(Zone zone, ZoneAttachment attachment, Entity entity)
        {
            if (entity == null || _disposed)
            {
                return;
            }

            attachment.WatchedEntities.Add(entity);
            if (!attachment.EntityWatches.TryGetValue(entity, out EntityWatchState watch))
            {
                watch = new EntityWatchState();
                attachment.EntityWatches[entity] = watch;
            }

            watch.Dying = false;

            if (watch.IncomingHitSub == null)
            {
                watch.IncomingHitSub = entity.IncomingHit.Subscribe(src =>
                {
                    if (src != null && !ReferenceEquals(src, entity))
                    {
                        watch.LastAttacker = src;
                    }
                });
            }

            if (watch.DeathSub == null)
            {
                watch.DeathSub = entity.Death.Subscribe(cause =>
                {
                    try
                    {
                        OnEntityDeath(entity, cause);
                    }
                    finally
                    {
                        attachment.WatchedEntities.Remove(entity);
                        if (attachment.EntityWatches.Remove(entity, out EntityWatchState completedWatch))
                        {
                            completedWatch.DisposeAll();
                        }
                        else
                        {
                            watch.DisposeAll();
                        }
                        _entityToSubject.Remove(entity);
                    }
                });
            }

            if (entity is Ship ship)
            {
                if (watch.DockedSub == null)
                {
                    watch.DockedSub = ship.Docked.Subscribe(station =>
                    {
                        try
                        {
                            OnShipDocked(ship, station);
                        }
                        finally
                        {
                            if (!zone.Entities.Contains(ship))
                            {
                                attachment.WatchedEntities.Remove(ship);
                                if (attachment.EntityWatches.Remove(ship, out EntityWatchState dockedWatch))
                                {
                                    dockedWatch.DisposeAll();
                                }
                                else
                                {
                                    watch.DisposeAll();
                                }
                            }
                        }
                    });
                }

                if (watch.UndockedSub == null)
                {
                    watch.UndockedSub = ship.Undocked.Subscribe(station =>
                    {
                        OnShipUndocked(ship, station);
                    });
                }
            }
        }

        private static void OnEntityRemovedFromZone(ZoneAttachment attachment, Entity entity)
        {
            if (entity == null)
            {
                return;
            }

            if (entity is Ship ship && ship.Parent != null)
            {
                // TryDock calls SetParent then Zone.Remove before Ship.Docked fires.
                return;
            }

            if (attachment.EntityWatches.TryGetValue(entity, out EntityWatchState existingWatch)
                && existingWatch.Dying
                && existingWatch.DeathSub != null)
            {
                // Zone._deathWatches fired Remove(entity) before our DeathSub (pre-existing/reloaded ship).
                // Preserve watch + LastAttacker until DeathSub immediately runs OnEntityDeath and disposes it.
                attachment.WatchedEntities.Remove(entity);
                return;
            }

            attachment.WatchedEntities.Remove(entity);
            if (attachment.EntityWatches.Remove(entity, out EntityWatchState watch))
            {
                watch.DisposeAll();
            }
        }

        private void OnInspectionCompleted(Entity observer, Entity target)
        {
            if (_disposed || observer == null || target == null)
            {
                return;
            }

            if (!_entityToSubject.TryGetValue(observer, out SubjectId observerSubject))
            {
                return;
            }

            SupplyChainIntel intel = observer.SupplyChainIntel;
            if (intel == null)
            {
                return;
            }

            bool lowered = false;
            if (target is OrbitalEntity station)
            {
                ObservedStationIntel? stationIntel = intel.GetStationIntel(station);
                if (stationIntel.HasValue)
                {
                    LowerScanObservation(observerSubject, stationIntel.Value);
                    lowered = true;
                }
            }
            else
            {
                ObservedShipIntel? shipIntel = intel.GetShipIntel(target);
                if (shipIntel.HasValue)
                {
                    LowerScanObservation(observerSubject, shipIntel.Value);
                    lowered = true;
                }
            }

            if (lowered
                && _entityToSubject.TryGetValue(target, out SubjectId targetSubject)
                && targetSubject != observerSubject
                && !TryGetLastAttacker(observer, out _))
            {
                ObserverSnapshot obsSnap = _bridge.Observer.GetKnowledge(observerSubject);
                if (!obsSnap.Retired)
                {
                    DeclareClaimedReputation(
                        observerSubject,
                        ReputationAspect.Discretion,
                        $"recon-{HeadRevision}",
                        "Clean Recon",
                        new Statement("Completed clean reconnaissance."),
                        deliverTo: new[] { observerSubject });
                }
            }
        }

        private void OnPilotHailed(Entity speaker, string message)
        {
            if (_disposed || speaker == null)
            {
                return;
            }

            if (!_entityToSubject.TryGetValue(speaker, out SubjectId speakerSubject))
            {
                return;
            }

            LowerPilotHail(speakerSubject, message);
        }

        private void OnCargoGained(CargoGain gain)
        {
            if (_disposed || gain.Taker == null)
            {
                return;
            }

            if (!_entityToSubject.TryGetValue(gain.Taker, out SubjectId takerSubject))
            {
                return;
            }

            ObserverSnapshot snap = _bridge.Observer.GetKnowledge(takerSubject);
            if (snap.Retired)
            {
                return;
            }

            string designKey = gain.Design.IsSet() ? gain.Design.Key.Value : "cargo";
            string entryKey = $"cargo:gain:{takerSubject.Value:N}:{HeadRevision}";
            string evidenceTag = $"sim:cargo_gain:{takerSubject.Value:N}:{HeadRevision}";
            IReadOnlyList<SubjectId> deliverTo = FilterOutsideWitnessSubtree(new[] { takerSubject }, snap.Position);
            SubmitPlay(NarrativeCommand.DeclareFactsBatch(new[]
            {
                new FactBatchItem(
                    "Cargo Gained",
                    new Statement($"{gain.Kind}: {gain.Stored} {designKey} (adrift {gain.Adrift})"),
                    FactBatchStanding.Canonical(evidenceTag),
                    Confidence.Certain,
                    key: FactKey.EconomyRecord(entryKey),
                    evidence: new[] { evidenceTag },
                    witnessAt: snap.Position,
                    deliverTo: deliverTo),
            }));
        }

        private void OnCargoTransferred(Entity giver, Entity receiver, ItemData design, int moved, GiveEnd? endReason)
        {
            if (_disposed || (moved <= 0 && !endReason.HasValue))
            {
                return;
            }

            SubjectId giverSubject = default;
            SubjectId receiverSubject = default;
            bool hasGiver = giver != null && _entityToSubject.TryGetValue(giver, out giverSubject);
            bool hasReceiver = receiver != null && _entityToSubject.TryGetValue(receiver, out receiverSubject);
            if (!hasGiver && !hasReceiver)
            {
                return;
            }

            var recipients = new List<SubjectId>(2);
            EntityId? witnessAt = null;
            bool giverActive = false;
            if (hasGiver)
            {
                ObserverSnapshot giverSnap = _bridge.Observer.GetKnowledge(giverSubject);
                if (!giverSnap.Retired)
                {
                    giverActive = true;
                    recipients.Add(giverSubject);
                    witnessAt ??= giverSnap.Position;
                }
            }

            if (hasReceiver && (!hasGiver || receiverSubject != giverSubject))
            {
                ObserverSnapshot receiverSnap = _bridge.Observer.GetKnowledge(receiverSubject);
                if (!receiverSnap.Retired)
                {
                    recipients.Add(receiverSubject);
                    witnessAt ??= receiverSnap.Position;
                }
            }

            if (recipients.Count == 0)
            {
                return;
            }

            string itemLabel = !string.IsNullOrWhiteSpace(design?.Name) ? design.Name.Trim() : "cargo";
            string endText = endReason.HasValue ? $" ({endReason.Value})" : string.Empty;
            string entryKey = $"cargo:tx:{HeadRevision}";
            string evidenceTag = $"sim:cargo_tx:{HeadRevision}";
            IReadOnlyList<SubjectId> deliverTo = FilterOutsideWitnessSubtree(recipients, witnessAt);

            SubmitPlay(NarrativeCommand.DeclareFactsBatch(new[]
            {
                new FactBatchItem(
                    "Cargo Transfer",
                    new Statement($"Transferred {moved} {itemLabel}{endText}"),
                    FactBatchStanding.Canonical(evidenceTag),
                    Confidence.Certain,
                    key: FactKey.EconomyRecord(entryKey),
                    evidence: new[] { evidenceTag },
                    witnessAt: witnessAt,
                    deliverTo: deliverTo),
            }));

            if (endReason == GiveEnd.Done && moved > 0 && giverActive)
            {
                DeclareClaimedReputation(
                    giverSubject,
                    ReputationAspect.Capability,
                    $"cargo-tx-{HeadRevision}",
                    "Supply Delivery",
                    new Statement($"Delivered {moved} {itemLabel}."),
                    deliverTo: new[] { giverSubject });
            }
        }

        private void OnEntityDeath(Entity entity, CauseOfDeath cause)
        {
            if (_disposed || entity == null)
            {
                return;
            }

            if (!_entityToSubject.TryGetValue(entity, out SubjectId victimSubject))
            {
                return;
            }

            ObserverSnapshot snap = _bridge.Observer.GetKnowledge(victimSubject);
            if (snap.Retired)
            {
                return;
            }

            string label = _subjectDisplayNames.TryGetValue(victimSubject, out string cachedName)
                ? cachedName
                : victimSubject.Value.ToString("N");
            string entryKey = $"death:{victimSubject.Value:N}:{HeadRevision}";
            string evidenceTag = $"sim:entity_death:{victimSubject.Value:N}:{HeadRevision}";
            IReadOnlyList<SubjectId> deliverTo = FilterOutsideWitnessSubtree(new[] { victimSubject }, snap.Position);

            SubmitPlay(NarrativeCommand.DeclareFactsBatch(new[]
            {
                new FactBatchItem(
                    "Ship Lost",
                    new Statement($"{label} lost hull ({cause})."),
                    FactBatchStanding.Canonical(evidenceTag),
                    Confidence.Certain,
                    key: FactKey.EconomyRecord(entryKey),
                    evidence: new[] { evidenceTag },
                    witnessAt: snap.Position,
                    deliverTo: deliverTo),
            }));

            if (TryGetLastAttacker(entity, out Entity attacker)
                && _entityToSubject.TryGetValue(attacker, out SubjectId attackerSubject)
                && attackerSubject != victimSubject)
            {
                ObserverSnapshot attackerSnap = _bridge.Observer.GetKnowledge(attackerSubject);
                if (!attackerSnap.Retired)
                {
                    DeclareClaimedReputation(
                        attackerSubject,
                        ReputationAspect.Capability,
                        $"kill-{HeadRevision}",
                        "Combat Kill",
                        new Statement($"Destroyed {label} ({cause})."),
                        deliverTo: new[] { attackerSubject });
                }
            }
        }

        private void OnShipDocked(Ship ship, Entity station)
        {
            if (_disposed || ship == null)
            {
                return;
            }

            ClearLastAttacker(ship);

            if (!_entityToSubject.TryGetValue(ship, out SubjectId pilotSubject))
            {
                return;
            }

            ObserverSnapshot snap = _bridge.Observer.GetKnowledge(pilotSubject);
            if (snap.Retired)
            {
                return;
            }

            string stationLabel = !string.IsNullOrWhiteSpace(station?.Name) ? station.Name.Trim() : "station";
            string entryKey = $"dock:{pilotSubject.Value:N}:{HeadRevision}";
            string evidenceTag = $"sim:dock:{pilotSubject.Value:N}:{HeadRevision}";
            IReadOnlyList<SubjectId> deliverTo = FilterOutsideWitnessSubtree(new[] { pilotSubject }, snap.Position);

            SubmitPlay(NarrativeCommand.DeclareFactsBatch(new[]
            {
                new FactBatchItem(
                    "Ship Docked",
                    new Statement($"Docked at {stationLabel}."),
                    FactBatchStanding.Canonical(evidenceTag),
                    Confidence.Certain,
                    key: FactKey.EconomyRecord(entryKey),
                    evidence: new[] { evidenceTag },
                    witnessAt: snap.Position,
                    deliverTo: deliverTo),
            }));
        }

        private void OnShipUndocked(Ship ship, Entity station)
        {
            if (_disposed || ship == null)
            {
                return;
            }

            if (!_entityToSubject.TryGetValue(ship, out SubjectId pilotSubject))
            {
                return;
            }

            ObserverSnapshot snap = _bridge.Observer.GetKnowledge(pilotSubject);
            if (snap.Retired)
            {
                return;
            }

            string stationLabel = !string.IsNullOrWhiteSpace(station?.Name) ? station.Name.Trim() : "station";
            string entryKey = $"undock:{pilotSubject.Value:N}:{HeadRevision}";
            string evidenceTag = $"sim:undock:{pilotSubject.Value:N}:{HeadRevision}";
            IReadOnlyList<SubjectId> deliverTo = FilterOutsideWitnessSubtree(new[] { pilotSubject }, snap.Position);

            SubmitPlay(NarrativeCommand.DeclareFactsBatch(new[]
            {
                new FactBatchItem(
                    "Ship Undocked",
                    new Statement($"Undocked from {stationLabel}."),
                    FactBatchStanding.Canonical(evidenceTag),
                    Confidence.Certain,
                    key: FactKey.EconomyRecord(entryKey),
                    evidence: new[] { evidenceTag },
                    witnessAt: snap.Position,
                    deliverTo: deliverTo),
            }));
        }

        private IReadOnlyList<SubjectId> FilterOutsideWitnessSubtree(IReadOnlyList<SubjectId> recipients, EntityId? witnessAt)
        {
            if (recipients == null || recipients.Count == 0)
            {
                return Array.Empty<SubjectId>();
            }

            var filtered = new List<SubjectId>(recipients.Count);
            var seen = new HashSet<SubjectId>();
            for (int i = 0; i < recipients.Count; i++)
            {
                SubjectId candidate = recipients[i];
                if (!seen.Add(candidate))
                {
                    continue;
                }

                if (witnessAt.HasValue
                    && _sifter.Projection.SubjectPositions.TryGetValue(candidate, out EntityId pos)
                    && _sifter.Projection.CoversPlace(witnessAt.Value, pos))
                {
                    continue;
                }

                filtered.Add(candidate);
            }

            return filtered;
        }

        private bool TryGetLastAttacker(Entity entity, out Entity attacker)
        {
            if (entity != null)
            {
                if (entity.Zone != null
                    && _attachedZones.TryGetValue(entity.Zone, out ZoneAttachment attachment)
                    && attachment.EntityWatches.TryGetValue(entity, out EntityWatchState watch)
                    && watch.LastAttacker != null)
                {
                    attacker = watch.LastAttacker;
                    return true;
                }

                foreach (ZoneAttachment attached in _attachedZones.Values)
                {
                    if (attached.EntityWatches.TryGetValue(entity, out EntityWatchState fallbackWatch)
                        && fallbackWatch.LastAttacker != null)
                    {
                        attacker = fallbackWatch.LastAttacker;
                        return true;
                    }
                }
            }

            attacker = null;
            return false;
        }

        private void ClearLastAttacker(Entity entity)
        {
            if (entity == null)
            {
                return;
            }

            if (entity.Zone != null
                && _attachedZones.TryGetValue(entity.Zone, out ZoneAttachment attachment)
                && attachment.EntityWatches.TryGetValue(entity, out EntityWatchState watch))
            {
                watch.LastAttacker = null;
                return;
            }

            foreach (ZoneAttachment attached in _attachedZones.Values)
            {
                if (attached.EntityWatches.TryGetValue(entity, out EntityWatchState fallbackWatch))
                {
                    fallbackWatch.LastAttacker = null;
                }
            }
        }

        private EntityId EnsureCustodyPlace(string pilotKey, CustodySlot slot)
        {
            string slotPrefix = CustodySlotPrefix(slot);
            var importKey = new ImportKey("aetheria.custody", $"{slotPrefix}/{pilotKey}");
            LookupImportKeyResult lookup = _bridge.LookupImportKey(importKey);
            if (lookup.Found is ImportKeyTarget.PlaceTarget existing)
            {
                return existing.Id;
            }

            SubmitPlay(NarrativeCommand.RegisterPlace(
                new DraftHandle($"custody:{slotPrefix}:{pilotKey}"),
                $"{pilotKey} ({slotPrefix})",
                container: null,
                key: PlaceKey.Custody(pilotKey, slot)));

            return LookupPlaceByImportKey(importKey);
        }

        private void EnsureRouteAndRelocate(SubjectId pilot, EntityId destination, string routeLabel)
        {
            ObserverSnapshot snap = _bridge.Observer.GetKnowledge(pilot);
            if (snap.Retired)
            {
                throw new InvalidOperationException($"Pilot {pilot} is retired.");
            }

            if (!snap.Position.HasValue)
            {
                throw new InvalidOperationException($"Pilot {pilot} has no current position.");
            }

            EntityId from = snap.Position.Value;
            if (from == destination)
            {
                return;
            }

            if (!_routesByEndpoints.TryGetValue((from, destination), out EdgeId routeId))
            {
                SubmitPlay(NarrativeCommand.DeclareRoute(
                    new DraftHandle($"route:{HeadRevision}"),
                    routeLabel,
                    from,
                    destination,
                    AccessKind.Public,
                    1u));

                if (!_routesByEndpoints.TryGetValue((from, destination), out routeId))
                {
                    throw new InvalidOperationException($"Failed to index newly declared route ({from} -> {destination}).");
                }
            }

            bool isOpen = !_routeOpenById.TryGetValue(routeId, out bool trackedOpen) || trackedOpen;
            if (isOpen)
            {
                SubmitPlay(NarrativeCommand.RelocateSubject(pilot, routeId));
            }
            else
            {
                SubmitPlay(NarrativeCommand.OpenRouteAndRelocate(pilot, routeId));
            }
        }

        private string ResolvePilotKeyForCustody(SubjectId pilot)
        {
            if (pilot.IsEmpty)
            {
                throw new ArgumentException("Pilot SubjectId cannot be empty.", nameof(pilot));
            }

            ObserverSnapshot snap = _bridge.Observer.GetKnowledge(pilot);
            string key = snap.ImportKey.HasValue && !string.IsNullOrWhiteSpace(snap.ImportKey.Value.RecordKey)
                ? snap.ImportKey.Value.RecordKey
                : pilot.Value.ToString("N");

            ValidatePilotKey(key);
            return key;
        }

        private AffordanceId RequireAffordance(string kind)
        {
            if (_affordancesByKind.TryGetValue(kind, out AffordanceId id))
            {
                return id;
            }

            throw new InvalidOperationException($"Affordance '{kind}' is not registered in this world.");
        }

        private SubjectId LookupSubjectByImportKey(ImportKey key)
        {
            LookupImportKeyResult res = _bridge.LookupImportKey(key);
            if (res.Found is ImportKeyTarget.SubjectTarget target)
            {
                return target.Id;
            }

            throw new KeyNotFoundException($"No narrative subject found for ImportKey '{key}'.");
        }

        private EntityId LookupPlaceByImportKey(ImportKey key)
        {
            LookupImportKeyResult res = _bridge.LookupImportKey(key);
            if (res.Found is ImportKeyTarget.PlaceTarget target)
            {
                return target.Id;
            }

            throw new KeyNotFoundException($"No narrative place found for ImportKey '{key}'.");
        }

        private EntityId LookupFactByImportKey(ImportKey key)
        {
            LookupImportKeyResult res = _bridge.LookupImportKey(key);
            if (res.Found is ImportKeyTarget.FactTarget target)
            {
                return target.Id;
            }

            throw new KeyNotFoundException($"No narrative fact found for ImportKey '{key}'.");
        }

        private EntityId ResolveSingleDeclaredFactId(ulong commitRevision)
        {
            if (_lastIndexedCommit != null
                && _lastIndexedCommit.Revision == commitRevision
                && _lastIndexedCommit.Effect is CommitEffect.PatchAdmittedEffect cachedAdmitted
                && cachedAdmitted.Resolved.Facts.Count > 0)
            {
                return cachedAdmitted.Resolved.Facts[0].EntityId;
            }

            DeltaBatch batch = _bridge.PullDeltas(commitRevision, 1u);
            if (batch.Commits.Count == 1
                && batch.Commits[0].Effect is CommitEffect.PatchAdmittedEffect admitted
                && admitted.Resolved.Facts.Count > 0)
            {
                return admitted.Resolved.Facts[0].EntityId;
            }

            throw new InvalidOperationException($"Expected declared fact at revision {commitRevision}.");
        }

        private EntityId ResolveSingleDeclaredChannelId(ulong commitRevision)
        {
            if (_lastIndexedCommit != null
                && _lastIndexedCommit.Revision == commitRevision
                && _lastIndexedCommit.Effect is CommitEffect.PatchAdmittedEffect cachedAdmitted
                && cachedAdmitted.Resolved.Channels.Count > 0)
            {
                return cachedAdmitted.Resolved.Channels[0].EntityId;
            }

            DeltaBatch batch = _bridge.PullDeltas(commitRevision, 1u);
            if (batch.Commits.Count == 1
                && batch.Commits[0].Effect is CommitEffect.PatchAdmittedEffect admitted
                && admitted.Resolved.Channels.Count > 0)
            {
                return admitted.Resolved.Channels[0].EntityId;
            }

            throw new InvalidOperationException($"Expected declared channel at revision {commitRevision}.");
        }

        private static bool BindingsContainSubject(ThreadBindings bindings, SubjectId subject)
        {
            IReadOnlyList<ThreadBindingEntry> entries = bindings.Entries;
            for (int i = 0; i < entries.Count; i++)
            {
                if (entries[i].Value.TryGetSubject(out SubjectId sid) && sid == subject)
                {
                    return true;
                }
            }

            return false;
        }

        private static List<(string OrbitKey, string Label)> CollectZoneStations(GalaxyZone gz)
        {
            var stations = new List<(string OrbitKey, string Label)>();
            if (gz == null)
            {
                return stations;
            }

            if (gz.Contents != null)
            {
                foreach (Entity entity in gz.Contents.Entities)
                {
                    if (entity is OrbitalEntity station && station.OrbitData.IsSet())
                    {
                        string orbitKey = station.OrbitData.Value;
                        string label = !string.IsNullOrWhiteSpace(station.Name) ? station.Name.Trim() : $"Station {orbitKey}";
                        stations.Add((orbitKey, label));
                    }
                }
            }
            else if (gz.PackedContents?.Entities != null)
            {
                for (int i = 0; i < gz.PackedContents.Entities.Count; i++)
                {
                    if (gz.PackedContents.Entities[i] is OrbitalEntityPack stationPack && stationPack.Orbit.IsSet())
                    {
                        string orbitKey = stationPack.Orbit.Key.Value;
                        string label = !string.IsNullOrWhiteSpace(stationPack.Name) ? stationPack.Name.Trim() : $"Station {orbitKey}";
                        stations.Add((orbitKey, label));
                    }
                }
            }

            stations.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.OrbitKey, b.OrbitKey));
            return stations;
        }

        private static string ResolveFactionKey(CultCache cache, Faction faction)
        {
            if (!(cache.TryGetHandle(faction) is { } handle) || !handle.Key.IsSet())
            {
                throw new InvalidOperationException($"Faction '{faction.Name}' is not registered in the provided CultCache.");
            }

            return handle.Key.Value;
        }

        private static void ValidatePilotKey(string pilotKey)
        {
            if (string.IsNullOrWhiteSpace(pilotKey))
            {
                throw new ArgumentException("PilotKey cannot be empty or whitespace.", nameof(pilotKey));
            }

            string trimmed = pilotKey.Trim();
            int byteCount = Encoding.UTF8.GetByteCount(trimmed);
            if (byteCount < 1 || byteCount > MaxCustodyPilotKeyBytes)
            {
                throw new ArgumentException(
                    $"PilotKey UTF-8 byte length must be 1..{MaxCustodyPilotKeyBytes}, got {byteCount}.",
                    nameof(pilotKey));
            }
        }

        private static string CustodySlotPrefix(CustodySlot slot)
        {
            switch (slot)
            {
                case CustodySlot.Carrier: return "carrier";
                case CustodySlot.Pod: return "pod";
                case CustodySlot.Airlock: return "airlock";
                case CustodySlot.Aboard: return "aboard";
                default: throw new ArgumentOutOfRangeException(nameof(slot), slot, "Unsupported CustodySlot.");
            }
        }

        private static string FormatObservedItems(IReadOnlyList<ObservedItemIntel> items)
        {
            if (items == null || items.Count == 0)
            {
                return "none";
            }

            var sb = new StringBuilder();
            int limit = Math.Min(items.Count, 4);
            for (int i = 0; i < limit; i++)
            {
                if (i > 0) sb.Append(", ");
                ObservedItemIntel item = items[i];
                string tag = string.IsNullOrWhiteSpace(item.LotTag) ? "untagged" : item.LotTag;
                sb.Append($"{tag}:{item.Band}x{item.Quantity}");
            }

            if (items.Count > limit)
            {
                sb.Append($", +{items.Count - limit} more");
            }

            return sb.ToString();
        }
    }
}
