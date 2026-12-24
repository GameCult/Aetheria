using System;
using System.Collections.Generic;
using Aetheria.Aetherlight;
using Aetheria.Aetherlight.Sifter;

namespace Aetheria.Aetherlight.Weaver
{
    public static class StarterStorylets
    {
        private static readonly RoleRequirement[] BlownCoverBaseRoles =
        {
            new RoleRequirement(SiftRole.Victim, RoleValueKind.Subject),
            new RoleRequirement(SiftRole.Leaker, RoleValueKind.Subject),
            new RoleRequirement(SiftRole.Employer, RoleValueKind.Subject),
            new RoleRequirement(SiftRole.Office, RoleValueKind.Office),
            new RoleRequirement(SiftRole.Fact, RoleValueKind.Entity),
        };

        private static readonly RoleRequirement[] BlownCoverDispossessionRoles =
        {
            new RoleRequirement(SiftRole.Victim, RoleValueKind.Subject),
            new RoleRequirement(SiftRole.Leaker, RoleValueKind.Subject),
            new RoleRequirement(SiftRole.Employer, RoleValueKind.Subject),
            new RoleRequirement(SiftRole.Office, RoleValueKind.Office),
            new RoleRequirement(SiftRole.Fact, RoleValueKind.Entity),
            new RoleRequirement(SiftRole.LostTarget, RoleValueKind.Entity),
        };

        private static readonly RoleRequirement[] LeverageBaseRoles =
        {
            new RoleRequirement(SiftRole.Holder, RoleValueKind.Subject),
            new RoleRequirement(SiftRole.Implicated, RoleValueKind.Subject),
            new RoleRequirement(SiftRole.Fact, RoleValueKind.Entity),
        };

        private static readonly RoleRequirement[] SqueezeBaseRoles =
        {
            new RoleRequirement(SiftRole.Target, RoleValueKind.Subject),
            new RoleRequirement(SiftRole.Installation, RoleValueKind.Entity),
            new RoleRequirement(SiftRole.Fact, RoleValueKind.Entity),
        };

        private static readonly RoleRequirement[] FavorBaseRoles =
        {
            new RoleRequirement(SiftRole.Debtor, RoleValueKind.Subject),
            new RoleRequirement(SiftRole.Creditor, RoleValueKind.Subject),
            new RoleRequirement(SiftRole.Commitment, RoleValueKind.Commitment),
        };

        private static readonly RoleRequirement[] ReputationBaseRoles =
        {
            new RoleRequirement(SiftRole.Subject, RoleValueKind.Subject),
            new RoleRequirement(SiftRole.Aspect, RoleValueKind.Aspect),
            new RoleRequirement(SiftRole.EvidenceFact1, RoleValueKind.Entity),
        };

        public static StoryletCatalog CreateDefault()
        {
            return new StoryletCatalog(CreateDefaultDefinitions());
        }

        public static IReadOnlyList<StoryletDefinition> CreateDefaultDefinitions()
        {
            var list = new List<StoryletDefinition>(48);

            AddBlownCover(list);
            AddDangerousKnowledgeLeverage(list);
            AddPredatorySqueezeEscalation(list);
            AddFavorCalledOrEvaporating(list);
            AddDiscretionOrCapabilityStreak(list);

            return list;
        }

        private static void AddBlownCover(List<StoryletDefinition> list)
        {
            PatternId pattern = StarterPatternIds.BlownCoverCareerRuin;

            list.Add(new StoryletDefinition(
                new StoryletId("bc_board_default"),
                1u,
                pattern,
                DeliverySurface.ContractBoard,
                FactionVoiceTag.Default,
                SiftRole.Victim,
                BlownCoverBaseRoles,
                "Post vacated: {victim}",
                "{leaker} burned {victim} before {employer}; {office} is open ({fact_statement}).",
                cooldownMinutes: 60UL,
                repeatability: StoryletRepeatability.OncePerThread));

            list.Add(new StoryletDefinition(
                new StoryletId("bc_radio_default"),
                1u,
                pattern,
                DeliverySurface.ZoneRadio,
                FactionVoiceTag.Default,
                SiftRole.Victim,
                BlownCoverBaseRoles,
                "Cover blown for {victim}",
                "Band chatter says {leaker} exposed {victim} to {employer}, costing {office}: {fact_statement}.",
                cooldownMinutes: 60UL,
                repeatability: StoryletRepeatability.OncePerThread));

            list.Add(new StoryletDefinition(
                new StoryletId("bc_dock_default"),
                1u,
                pattern,
                DeliverySurface.DockDialogue,
                FactionVoiceTag.Default,
                SiftRole.Victim,
                BlownCoverBaseRoles,
                "Dock whispers on {victim}",
                "{employer} stripped {victim} of {office} after {leaker} surfaced {fact_statement}.",
                cooldownMinutes: 60UL,
                repeatability: StoryletRepeatability.OncePerThread));

            // Bare InterceptHail fallback when LostTarget is absent or non-Entity (Edge/Subject).
            list.Add(new StoryletDefinition(
                new StoryletId("bc_hail_default"),
                1u,
                pattern,
                DeliverySurface.InterceptHail,
                FactionVoiceTag.Default,
                SiftRole.Victim,
                BlownCoverBaseRoles,
                "Career ruined: {victim}",
                "{leaker} ruined {victim}'s career with {employer} over {office}: {fact_statement}.",
                cooldownMinutes: 60UL,
                repeatability: StoryletRepeatability.OncePerThread));

            // Higher-specificity dispossession InterceptHail variants requiring (LostTarget, Entity).
            AddBlownCoverDispossession(
                list,
                "bc_dispossess_hail_default",
                FactionVoiceTag.Default,
                "Career ruined, asset seized: {victim}",
                "{leaker} ruined {victim}'s career at {employer} ({office}) and {victim} lost the apartment at {lost_target}: {fact_statement}.");

            AddBlownCoverDispossession(
                list,
                "bc_dispossess_hail_commercial",
                FactionVoiceTag.CommercialSyndicate,
                "Syndicate liquidation: {victim}",
                "Syndicate audit by {leaker} ruined {victim}'s career at {employer} ({office}) and foreclosed the apartment at {lost_target}: {fact_statement}.");

            AddBlownCoverDispossession(
                list,
                "bc_dispossess_hail_industrial",
                FactionVoiceTag.IndustrialMilitant,
                "Union purge: {victim}",
                "{leaker} burned {victim}'s career out of {employer} ({office}); crew locked the apartment at {lost_target}: {fact_statement}.");

            AddBlownCoverDispossession(
                list,
                "bc_dispossess_hail_artisanal",
                FactionVoiceTag.ArtisanalHouse,
                "House disgrace: {victim}",
                "{leaker} ruined {victim}'s standing with {employer} ({office}) and stripped the apartment at {lost_target}: {fact_statement}.");

            AddBlownCoverDispossession(
                list,
                "bc_dispossess_hail_freelance",
                FactionVoiceTag.FreelanceUnaffiliated,
                "Airlock eviction: {victim}",
                "Word is {leaker} ruined {victim}'s career at {employer} ({office}) and cost {victim} the apartment at {lost_target}: {fact_statement}.");
        }

        private static void AddBlownCoverDispossession(
            List<StoryletDefinition> list,
            string id,
            FactionVoiceTag voice,
            string title,
            string body)
        {
            list.Add(new StoryletDefinition(
                new StoryletId(id),
                1u,
                StarterPatternIds.BlownCoverCareerRuin,
                DeliverySurface.InterceptHail,
                voice,
                SiftRole.Victim,
                BlownCoverDispossessionRoles,
                title,
                body,
                cooldownMinutes: 60UL,
                repeatability: StoryletRepeatability.OncePerThread));
        }

        private static void AddDangerousKnowledgeLeverage(List<StoryletDefinition> list)
        {
            PatternId pattern = StarterPatternIds.DangerousKnowledgeLeverage;

            list.Add(new StoryletDefinition(
                new StoryletId("lev_board_default"),
                1u,
                pattern,
                DeliverySurface.ContractBoard,
                FactionVoiceTag.Default,
                SiftRole.Holder,
                LeverageBaseRoles,
                "Leverage over {implicated}",
                "{holder} holds leverage on {implicated}: {fact_statement}.",
                cooldownMinutes: 60UL,
                repeatability: StoryletRepeatability.OncePerThread));

            list.Add(new StoryletDefinition(
                new StoryletId("lev_radio_default"),
                1u,
                pattern,
                DeliverySurface.ZoneRadio,
                FactionVoiceTag.Default,
                SiftRole.Holder,
                LeverageBaseRoles,
                "Encrypted rumor on {implicated}",
                "Private note for {holder}: {implicated} is exposed by {fact_statement}.",
                cooldownMinutes: 60UL,
                repeatability: StoryletRepeatability.OncePerThread));

            list.Add(new StoryletDefinition(
                new StoryletId("lev_hail_default"),
                1u,
                pattern,
                DeliverySurface.InterceptHail,
                FactionVoiceTag.Default,
                SiftRole.Holder,
                LeverageBaseRoles,
                "Quiet hail: {implicated}",
                "{holder} has a quiet card on {implicated}: {fact_statement}.",
                cooldownMinutes: 60UL,
                repeatability: StoryletRepeatability.OncePerThread));

            AddLeverageDock(
                list,
                "lev_dock_default",
                FactionVoiceTag.Default,
                "Leverage in hand: {implicated}",
                "{holder} holds actionable material on {implicated}: {fact_statement}.");

            AddLeverageDock(
                list,
                "lev_dock_commercial",
                FactionVoiceTag.CommercialSyndicate,
                "Pricing risk on {implicated}",
                "Broker desk for {holder}: {implicated} carries unpriced liability ({fact_statement}).");

            AddLeverageDock(
                list,
                "lev_dock_industrial",
                FactionVoiceTag.IndustrialMilitant,
                "Pressure point on {implicated}",
                "Shop steward brief for {holder}: {implicated} answered to {fact_statement}.");

            AddLeverageDock(
                list,
                "lev_dock_artisanal",
                FactionVoiceTag.ArtisanalHouse,
                "Stain on {implicated}",
                "Archive whisper for {holder}: {implicated} bears the mark of {fact_statement}.");

            AddLeverageDock(
                list,
                "lev_dock_freelance",
                FactionVoiceTag.FreelanceUnaffiliated,
                "Dirt on {implicated}",
                "Quiet word for {holder}: {implicated} never buried {fact_statement}.");
        }

        private static void AddLeverageDock(
            List<StoryletDefinition> list,
            string id,
            FactionVoiceTag voice,
            string title,
            string body)
        {
            list.Add(new StoryletDefinition(
                new StoryletId(id),
                1u,
                StarterPatternIds.DangerousKnowledgeLeverage,
                DeliverySurface.DockDialogue,
                voice,
                SiftRole.Holder,
                LeverageBaseRoles,
                title,
                body,
                cooldownMinutes: 60UL,
                repeatability: StoryletRepeatability.OncePerThread));
        }

        private static void AddPredatorySqueezeEscalation(List<StoryletDefinition> list)
        {
            PatternId pattern = StarterPatternIds.PredatorySqueezeEscalation;

            list.Add(new StoryletDefinition(
                new StoryletId("sq_dock_default"),
                1u,
                pattern,
                DeliverySurface.DockDialogue,
                FactionVoiceTag.Default,
                SiftRole.Target,
                SqueezeBaseRoles,
                "Squeeze at {installation}",
                "Conditions tightened around {target} at {installation}: {fact_statement}.",
                cooldownMinutes: 45UL,
                repeatability: StoryletRepeatability.OncePerThread));

            list.Add(new StoryletDefinition(
                new StoryletId("sq_hail_default"),
                1u,
                pattern,
                DeliverySurface.InterceptHail,
                FactionVoiceTag.Default,
                SiftRole.Target,
                SqueezeBaseRoles,
                "Clampdown at {installation}",
                "{target} faces escalating squeeze at {installation}: {fact_statement}.",
                cooldownMinutes: 45UL,
                repeatability: StoryletRepeatability.OncePerThread));

            // ContractBoard: Default + 4 faction voices.
            AddSqueezeSurface(
                list,
                "sq_board_default",
                DeliverySurface.ContractBoard,
                FactionVoiceTag.Default,
                "Squeeze notice: {installation}",
                "Margin pressure around {target} at {installation} ({fact_statement}).");

            AddSqueezeSurface(
                list,
                "sq_board_commercial",
                DeliverySurface.ContractBoard,
                FactionVoiceTag.CommercialSyndicate,
                "Tariff squeeze at {installation}",
                "Syndicate clearing desk tightened rates on {target} at {installation}: {fact_statement}.");

            AddSqueezeSurface(
                list,
                "sq_board_industrial",
                DeliverySurface.ContractBoard,
                FactionVoiceTag.IndustrialMilitant,
                "Lockout squeeze at {installation}",
                "Dockyard pickets boxed {target} out of {installation}: {fact_statement}.");

            AddSqueezeSurface(
                list,
                "sq_board_artisanal",
                DeliverySurface.ContractBoard,
                FactionVoiceTag.ArtisanalHouse,
                "Charter squeeze at {installation}",
                "House stewards revoked {target}'s berth privilege at {installation}: {fact_statement}.");

            AddSqueezeSurface(
                list,
                "sq_board_freelance",
                DeliverySurface.ContractBoard,
                FactionVoiceTag.FreelanceUnaffiliated,
                "Cornered at {installation}",
                "Everybody at {installation} is leaning on {target} now: {fact_statement}.");

            // ZoneRadio: Default + 4 faction voices.
            AddSqueezeSurface(
                list,
                "sq_radio_default",
                DeliverySurface.ZoneRadio,
                FactionVoiceTag.Default,
                "Zone alert: {installation}",
                "Squeeze tightening on {target} around {installation}: {fact_statement}.");

            AddSqueezeSurface(
                list,
                "sq_radio_commercial",
                DeliverySurface.ZoneRadio,
                FactionVoiceTag.CommercialSyndicate,
                "Syndicate tariff bulletin",
                "Clearing house raised dock fees against {target} at {installation}: {fact_statement}.");

            AddSqueezeSurface(
                list,
                "sq_radio_industrial",
                DeliverySurface.ZoneRadio,
                FactionVoiceTag.IndustrialMilitant,
                "Union blockade dispatch",
                "Shift stewards cut berth access for {target} at {installation}: {fact_statement}.");

            AddSqueezeSurface(
                list,
                "sq_radio_artisanal",
                DeliverySurface.ZoneRadio,
                FactionVoiceTag.ArtisanalHouse,
                "House seal notice",
                "Guild seal closed {installation} privileges to {target}: {fact_statement}.");

            AddSqueezeSurface(
                list,
                "sq_radio_freelance",
                DeliverySurface.ZoneRadio,
                FactionVoiceTag.FreelanceUnaffiliated,
                "Open-band squeeze warning",
                "Rigs at {installation} are squeezing {target} hard: {fact_statement}.");
        }

        private static void AddSqueezeSurface(
            List<StoryletDefinition> list,
            string id,
            DeliverySurface surface,
            FactionVoiceTag voice,
            string title,
            string body)
        {
            list.Add(new StoryletDefinition(
                new StoryletId(id),
                1u,
                StarterPatternIds.PredatorySqueezeEscalation,
                surface,
                voice,
                SiftRole.Target,
                SqueezeBaseRoles,
                title,
                body,
                cooldownMinutes: 45UL,
                repeatability: StoryletRepeatability.OncePerThread));
        }

        private static void AddFavorCalledOrEvaporating(List<StoryletDefinition> list)
        {
            PatternId pattern = StarterPatternIds.FavorCalledOrEvaporating;

            list.Add(new StoryletDefinition(
                new StoryletId("fav_radio_default"),
                1u,
                pattern,
                DeliverySurface.ZoneRadio,
                FactionVoiceTag.Default,
                SiftRole.Debtor,
                FavorBaseRoles,
                "Marker overdue: {debtor}",
                "{debtor} owes {creditor} on {commitment}: {commitment_statement}.",
                cooldownMinutes: 30UL,
                repeatability: StoryletRepeatability.OncePerThread));

            list.Add(new StoryletDefinition(
                new StoryletId("fav_dock_default"),
                1u,
                pattern,
                DeliverySurface.DockDialogue,
                FactionVoiceTag.Default,
                SiftRole.Debtor,
                FavorBaseRoles,
                "Favor called: {debtor}",
                "{creditor} is calling in {commitment} from {debtor}: {commitment_statement}.",
                cooldownMinutes: 30UL,
                repeatability: StoryletRepeatability.OncePerThread));

            list.Add(new StoryletDefinition(
                new StoryletId("fav_hail_default"),
                1u,
                pattern,
                DeliverySurface.InterceptHail,
                FactionVoiceTag.Default,
                SiftRole.Debtor,
                FavorBaseRoles,
                "Unsettled marker: {debtor}",
                "Channel hail over {commitment} between {debtor} and {creditor}: {commitment_statement}.",
                cooldownMinutes: 30UL,
                repeatability: StoryletRepeatability.OncePerThread));

            // ContractBoard: Default + 4 faction voices, all wired to respond_to_favor (CarriesSpeech=true).
            AddFavorBoard(
                list,
                "fav_board_default",
                FactionVoiceTag.Default,
                "Obligation due: {debtor} -> {creditor}",
                "{debtor} owes {creditor} ({commitment}): {commitment_statement}.",
                "Respond on {commitment}",
                "Addressing {commitment} between {debtor} and {creditor}: {commitment_statement}.");

            AddFavorBoard(
                list,
                "fav_board_commercial",
                FactionVoiceTag.CommercialSyndicate,
                "Syndicate marker due: {debtor}",
                "Ledger calls {commitment} owed by {debtor} to {creditor}: {commitment_statement}.",
                "Settle {commitment}",
                "Clearing syndicate marker {commitment} between {debtor} and {creditor}: {commitment_statement}.");

            AddFavorBoard(
                list,
                "fav_board_industrial",
                FactionVoiceTag.IndustrialMilitant,
                "Crew debt called: {debtor}",
                "Union board marks {commitment} owed by {debtor} to {creditor}: {commitment_statement}.",
                "Answer crew debt",
                "Stepping up to {commitment} between {debtor} and {creditor}: {commitment_statement}.");

            AddFavorBoard(
                list,
                "fav_board_artisanal",
                FactionVoiceTag.ArtisanalHouse,
                "House oath due: {debtor}",
                "House ledger recalls {commitment} pledged by {debtor} to {creditor}: {commitment_statement}.",
                "Honor house oath",
                "Speaking to {commitment} between {debtor} and {creditor}: {commitment_statement}.");

            AddFavorBoard(
                list,
                "fav_board_freelance",
                FactionVoiceTag.FreelanceUnaffiliated,
                "Tab comes due: {debtor}",
                "Word on the dock is {debtor} owes {creditor} ({commitment}): {commitment_statement}.",
                "Square the tab",
                "Calling {commitment} square between {debtor} and {creditor}: {commitment_statement}.");
        }

        private static void AddFavorBoard(
            List<StoryletDefinition> list,
            string id,
            FactionVoiceTag voice,
            string title,
            string body,
            string actionLabel,
            string speechTemplate)
        {
            var respondAction = new StoryletActionSpec(
                actionId: "respond_to_favor",
                labelTemplate: actionLabel,
                affordanceKindName: new AffordanceKindName("respond_to_favor"),
                roleMap: Array.Empty<RoleMapEntry>(),
                proposedEffects: Array.Empty<ProposedEffect>(),
                requiresOrderPayload: false,
                speechTemplate: speechTemplate);

            list.Add(new StoryletDefinition(
                new StoryletId(id),
                1u,
                StarterPatternIds.FavorCalledOrEvaporating,
                DeliverySurface.ContractBoard,
                voice,
                SiftRole.Debtor,
                FavorBaseRoles,
                title,
                body,
                cooldownMinutes: 30UL,
                repeatability: StoryletRepeatability.OncePerThread,
                requireAvailableAction: false,
                actions: new[] { respondAction }));
        }

        private static void AddDiscretionOrCapabilityStreak(List<StoryletDefinition> list)
        {
            PatternId pattern = StarterPatternIds.DiscretionOrCapabilityStreak;

            // General fallback across all 4 surfaces.
            list.Add(new StoryletDefinition(
                new StoryletId("rep_board_default"),
                1u,
                pattern,
                DeliverySurface.ContractBoard,
                FactionVoiceTag.Default,
                SiftRole.Subject,
                ReputationBaseRoles,
                "Proven {aspect}: {subject}",
                "{subject} built a streak in {aspect} (anchored by {evidence_fact_1}).",
                cooldownMinutes: 120UL,
                repeatability: StoryletRepeatability.OncePerThread));

            list.Add(new StoryletDefinition(
                new StoryletId("rep_radio_default"),
                1u,
                pattern,
                DeliverySurface.ZoneRadio,
                FactionVoiceTag.Default,
                SiftRole.Subject,
                ReputationBaseRoles,
                "Reputation signal: {subject}",
                "Channel notes {subject}'s {aspect} streak ({evidence_fact_1}).",
                cooldownMinutes: 120UL,
                repeatability: StoryletRepeatability.OncePerThread));

            list.Add(new StoryletDefinition(
                new StoryletId("rep_dock_default"),
                1u,
                pattern,
                DeliverySurface.DockDialogue,
                FactionVoiceTag.Default,
                SiftRole.Subject,
                ReputationBaseRoles,
                "Dock standing: {subject}",
                "Crews talk about {subject}'s steady {aspect} ({evidence_fact_1}).",
                cooldownMinutes: 120UL,
                repeatability: StoryletRepeatability.OncePerThread));

            list.Add(new StoryletDefinition(
                new StoryletId("rep_hail_default"),
                1u,
                pattern,
                DeliverySurface.InterceptHail,
                FactionVoiceTag.Default,
                SiftRole.Subject,
                ReputationBaseRoles,
                "Recognized callsign: {subject}",
                "Hail cites {subject}'s {aspect} reputation ({evidence_fact_1}).",
                cooldownMinutes: 120UL,
                repeatability: StoryletRepeatability.OncePerThread));

            // ContractBoard split by RequiredAspect (Discretion vs Capability) + 4 faction voices each.
            AddReputationBoard(
                list,
                "rep_dis_board_default",
                FactionVoiceTag.Default,
                ReputationAspect.Discretion,
                "Quiet hands: {subject}",
                "{subject} earned a discretion streak ({evidence_fact_1}); sensitive work opens.");

            AddReputationBoard(
                list,
                "rep_dis_board_commercial",
                FactionVoiceTag.CommercialSyndicate,
                ReputationAspect.Discretion,
                "Bonded discretion: {subject}",
                "Syndicate brokers clear {subject} for sealed cargo after {evidence_fact_1}.");

            AddReputationBoard(
                list,
                "rep_dis_board_industrial",
                FactionVoiceTag.IndustrialMilitant,
                ReputationAspect.Discretion,
                "Tight-lipped crew: {subject}",
                "Union watch trusts {subject} to keep quiet ({evidence_fact_1}).");

            AddReputationBoard(
                list,
                "rep_dis_board_artisanal",
                FactionVoiceTag.ArtisanalHouse,
                ReputationAspect.Discretion,
                "House confidence: {subject}",
                "House stewards entrust {subject} with private commissions ({evidence_fact_1}).");

            AddReputationBoard(
                list,
                "rep_dis_board_freelance",
                FactionVoiceTag.FreelanceUnaffiliated,
                ReputationAspect.Discretion,
                "No loose talk: {subject}",
                "Drifters know {subject} keeps mouths shut ({evidence_fact_1}).");

            AddReputationBoard(
                list,
                "rep_cap_board_default",
                FactionVoiceTag.Default,
                ReputationAspect.Capability,
                "Proven capability: {subject}",
                "{subject} earned a capability streak ({evidence_fact_1}); high-risk runs open.");

            AddReputationBoard(
                list,
                "rep_cap_board_commercial",
                FactionVoiceTag.CommercialSyndicate,
                ReputationAspect.Capability,
                "Preferred contractor: {subject}",
                "Syndicate dispatch rates {subject} top-tier after {evidence_fact_1}.");

            AddReputationBoard(
                list,
                "rep_cap_board_industrial",
                FactionVoiceTag.IndustrialMilitant,
                ReputationAspect.Capability,
                "Heavy-rig veteran: {subject}",
                "Yard leads back {subject} for hard shifts ({evidence_fact_1}).");

            AddReputationBoard(
                list,
                "rep_cap_board_artisanal",
                FactionVoiceTag.ArtisanalHouse,
                ReputationAspect.Capability,
                "Master pilotage: {subject}",
                "House masters commend {subject}'s precision ({evidence_fact_1}).");

            AddReputationBoard(
                list,
                "rep_cap_board_freelance",
                FactionVoiceTag.FreelanceUnaffiliated,
                ReputationAspect.Capability,
                "Gets it done: {subject}",
                "Dock rumors mark {subject} reliable under fire ({evidence_fact_1}).");
        }

        private static void AddReputationBoard(
            List<StoryletDefinition> list,
            string id,
            FactionVoiceTag voice,
            ReputationAspect aspect,
            string title,
            string body)
        {
            list.Add(new StoryletDefinition(
                new StoryletId(id),
                1u,
                StarterPatternIds.DiscretionOrCapabilityStreak,
                DeliverySurface.ContractBoard,
                voice,
                SiftRole.Subject,
                ReputationBaseRoles,
                title,
                body,
                cooldownMinutes: 120UL,
                repeatability: StoryletRepeatability.OncePerThread,
                requiredAspect: aspect));
        }
    }
}
