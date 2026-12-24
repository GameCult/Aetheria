using System;
using System.Collections.Generic;
using Aetheria.Aetherlight;
using Aetheria.Aetherlight.Sifter;

namespace Aetheria.Aetherlight.Weaver
{
    public sealed class StoryletWeaver
    {
        private readonly AetherlightDeltaSifter _sifter;
        private readonly StoryletCatalog _catalog;
        private readonly SeenBeatLedger _seenLedger;

        public StoryletWeaver(
            AetherlightDeltaSifter sifter,
            StoryletCatalog catalog,
            SeenBeatLedger seenLedger)
        {
            _sifter = sifter ?? throw new ArgumentNullException(nameof(sifter));
            _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
            _seenLedger = seenLedger ?? throw new ArgumentNullException(nameof(seenLedger));
        }

        public IReadOnlyList<WovenBeat> WeaveFor(
            AetherlightObserverView observerView,
            SubjectId actor,
            DeliverySurface surface,
            WeaverContext context = null)
        {
            if (observerView == null) throw new ArgumentNullException(nameof(observerView));
            if (actor.IsEmpty) throw new ArgumentException("Actor SubjectId cannot be empty.", nameof(actor));
            if (!Enum.IsDefined(typeof(DeliverySurface), surface))
            {
                throw new ArgumentOutOfRangeException(nameof(surface));
            }

            ObserverSnapshot snap = observerView.GetKnowledge(actor);
            return WeaveFor(snap, surface, context);
        }

        public IReadOnlyList<WovenBeat> WeaveFor(
            ObserverSnapshot snap,
            DeliverySurface surface,
            WeaverContext context = null)
        {
            if (snap == null) throw new ArgumentNullException(nameof(snap));
            if (!Enum.IsDefined(typeof(DeliverySurface), surface))
            {
                throw new ArgumentOutOfRangeException(nameof(surface));
            }

            if (snap.Retired)
            {
                return Array.Empty<WovenBeat>();
            }

            WeaverContext effectiveCtx = context ?? WeaverContext.Default;
            if (effectiveCtx.MaxBeats <= 0)
            {
                return Array.Empty<WovenBeat>();
            }

            IReadOnlyList<DetectedArc> arcs = _sifter.GetObservableThreads(snap, effectiveCtx.MinConfidence);
            if (arcs.Count == 0)
            {
                return Array.Empty<WovenBeat>();
            }

            FactionVoiceTag resolvedVoice = ResolveVoice(snap, effectiveCtx);
            var winners = new List<WovenBeat>(arcs.Count);

            for (int a = 0; a < arcs.Count; a++)
            {
                DetectedArc arc = arcs[a];
                CompiledStorylet[] candidates = _catalog.GetCompiledByPatternAndSurface(arc.PatternId, surface);
                if (candidates.Length == 0)
                {
                    continue;
                }

                WovenBeat bestForArc = null;
                int bestPriority = 0;
                CausalReceipt sharedReceipt = null;

                for (int c = 0; c < candidates.Length; c++)
                {
                    CompiledStorylet compiled = candidates[c];
                    StoryletDefinition def = compiled.Definition;

                    // Pre-ranking voice eligibility filter: only resolvedVoice or Default may compete.
                    if (def.Voice != resolvedVoice && def.Voice != FactionVoiceTag.Default)
                    {
                        continue;
                    }

                    if (!MatchesCriteria(def, arc.Bindings, out SubjectId anchorSubject))
                    {
                        continue;
                    }

                    if (!_seenLedger.IsEligible(
                        snap.SubjectId,
                        def.Id,
                        arc.ThreadId,
                        anchorSubject,
                        surface,
                        def.Repeatability,
                        def.CooldownMinutes,
                        snap.Now))
                    {
                        continue;
                    }

                    if (!StoryletTemplateFormatter.TryRender(
                        compiled.TitleTemplate,
                        arc.Bindings,
                        snap,
                        effectiveCtx,
                        out string title) || string.IsNullOrWhiteSpace(title))
                    {
                        continue;
                    }

                    if (!StoryletTemplateFormatter.TryRender(
                        compiled.BodyTemplate,
                        arc.Bindings,
                        snap,
                        effectiveCtx,
                        out string body) || string.IsNullOrWhiteSpace(body))
                    {
                        continue;
                    }

                    CommitmentKey? commitmentKey = arc.Bindings.TryGetCommitment(SiftRole.Commitment, out CommitmentKey ck)
                        ? ck
                        : (CommitmentKey?)null;

                    List<ProposedWeaverAction> actions = null;
                    for (int actIdx = 0; actIdx < compiled.Actions.Length; actIdx++)
                    {
                        if (TryBuildAction(
                            compiled.Actions[actIdx],
                            arc.Bindings,
                            snap,
                            effectiveCtx,
                            commitmentKey,
                            out ProposedWeaverAction builtAction))
                        {
                            actions ??= new List<ProposedWeaverAction>(compiled.Actions.Length);
                            actions.Add(builtAction);
                        }
                    }

                    if (def.RequireAvailableAction && (actions == null || actions.Count == 0))
                    {
                        continue;
                    }

                    bool exactVoiceMatch = def.Voice == resolvedVoice;
                    int criterionSpecificity = def.CriterionSpecificity;

                    if (bestForArc != null && !IsBetterForSameArc(
                        criterionSpecificity,
                        exactVoiceMatch,
                        def.Priority,
                        def.Id,
                        bestForArc.CriterionSpecificity,
                        bestForArc.ExactVoiceMatch,
                        bestPriority,
                        bestForArc.StoryletId))
                    {
                        continue;
                    }

                    sharedReceipt ??= CausalReceipt.FromArc(arc);
                    ProposedWeaverAction firstAction = actions != null && actions.Count > 0 ? actions[0] : null;
                    WovenContractOffer contractOffer = surface == DeliverySurface.ContractBoard
                        ? BuildContractOffer(snap, commitmentKey, firstAction)
                        : null;

                    bestForArc = new WovenBeat(
                        snap.SubjectId,
                        def.Id,
                        def.Version,
                        surface,
                        def.Repeatability,
                        def.Voice,
                        anchorSubject,
                        sharedReceipt,
                        title,
                        body,
                        actions,
                        contractOffer,
                        criterionSpecificity,
                        exactVoiceMatch);
                    bestPriority = def.Priority;
                }

                if (bestForArc != null)
                {
                    winners.Add(bestForArc);
                }
            }

            if (winners.Count == 0)
            {
                return Array.Empty<WovenBeat>();
            }

            winners.Sort(CompareCrossArcOrder);

            if (winners.Count > effectiveCtx.MaxBeats)
            {
                winners.RemoveRange(effectiveCtx.MaxBeats, winners.Count - effectiveCtx.MaxBeats);
            }

            return winners;
        }

        private static FactionVoiceTag ResolveVoice(ObserverSnapshot snap, WeaverContext context)
        {
            if (context.VoiceOverride.HasValue)
            {
                return context.VoiceOverride.Value;
            }

            if (snap.ImportKey.HasValue
                && context.ImportKeyVoices.TryGetValue(snap.ImportKey.Value, out FactionVoiceTag mappedVoice))
            {
                if (!Enum.IsDefined(typeof(FactionVoiceTag), mappedVoice))
                {
                    throw new ArgumentOutOfRangeException(nameof(context), $"Invalid FactionVoiceTag '{mappedVoice}' in ImportKeyVoices.");
                }

                return mappedVoice;
            }

            return FactionVoiceTag.Default;
        }

        private static bool MatchesCriteria(
            StoryletDefinition def,
            ThreadBindings bindings,
            out SubjectId anchorSubject)
        {
            IReadOnlyList<RoleRequirement> reqs = def.RequiredRoles;
            for (int i = 0; i < reqs.Count; i++)
            {
                RoleRequirement req = reqs[i];
                if (!bindings.TryGetValue(req.Role, out RoleValue rv))
                {
                    anchorSubject = default;
                    return false;
                }

                if (req.ExpectedKind.HasValue && rv.Kind != req.ExpectedKind.Value)
                {
                    anchorSubject = default;
                    return false;
                }
            }

            if (def.RequiredAspect.HasValue)
            {
                if (!bindings.TryGetAspect(SiftRole.Aspect, out ReputationAspect actualAspect)
                    || actualAspect != def.RequiredAspect.Value)
                {
                    anchorSubject = default;
                    return false;
                }
            }

            if (!bindings.TryGetSubject(def.AnchorRole, out anchorSubject) || anchorSubject.IsEmpty)
            {
                anchorSubject = default;
                return false;
            }

            return true;
        }

        private static bool TryBuildAction(
            CompiledActionSpec compiledAction,
            ThreadBindings bindings,
            ObserverSnapshot snap,
            WeaverContext context,
            CommitmentKey? commitmentKey,
            out ProposedWeaverAction action)
        {
            StoryletActionSpec spec = compiledAction.Spec;
            IReadOnlyList<ObserverAffordance> affordances = snap.Affordances;
            ObserverAffordance bestAffordance = null;
            RoleBinding[] bestRoleBindings = null;

            for (int i = 0; i < affordances.Count; i++)
            {
                ObserverAffordance aff = affordances[i];
                if (aff.Kind != spec.AffordanceKindName)
                {
                    continue;
                }

                if (aff.CarriesOrder != spec.RequiresOrderPayload)
                {
                    continue;
                }

                bool expectsSpeech = compiledAction.SpeechTemplate != null;
                if (aff.CarriesSpeech != expectsSpeech)
                {
                    continue;
                }

                if (spec.ExpectedRenderPath.HasValue && aff.RenderPath != spec.ExpectedRenderPath.Value)
                {
                    continue;
                }

                if (!TryBindAffordanceRoles(aff.Roles, spec.RoleMap, bindings, out RoleBinding[] boundRoles))
                {
                    continue;
                }

                if (bestAffordance == null || aff.Id.CompareTo(bestAffordance.Id) < 0)
                {
                    bestAffordance = aff;
                    bestRoleBindings = boundRoles;
                }
            }

            if (bestAffordance == null)
            {
                action = null;
                return false;
            }

            if (!StoryletTemplateFormatter.TryRender(
                compiledAction.LabelTemplate,
                bindings,
                snap,
                context,
                out string renderedLabel) || string.IsNullOrWhiteSpace(renderedLabel))
            {
                action = null;
                return false;
            }

            Statement? renderedSpeech = null;
            if (compiledAction.SpeechTemplate != null)
            {
                if (!StoryletTemplateFormatter.TryRender(
                    compiledAction.SpeechTemplate,
                    bindings,
                    snap,
                    context,
                    out string speechText))
                {
                    action = null;
                    return false;
                }

                speechText = speechText.Trim();
                if (speechText.Length == 0)
                {
                    action = null;
                    return false;
                }

                renderedSpeech = new Statement(speechText);
            }

            action = new ProposedWeaverAction(
                snap.SubjectId,
                spec.ActionId,
                renderedLabel,
                bestAffordance.Id,
                bestAffordance.Kind,
                bestRoleBindings,
                spec.ProposedEffects,
                spec.RequiresOrderPayload,
                commitmentKey,
                renderedSpeech,
                bestAffordance.RenderPath);
            return true;
        }

        private static bool TryBindAffordanceRoles(
            IReadOnlyList<RoleSpec> affRoles,
            IReadOnlyList<RoleMapEntry> roleMap,
            ThreadBindings bindings,
            out RoleBinding[] boundRoles)
        {
            if (affRoles.Count != roleMap.Count)
            {
                boundRoles = null;
                return false;
            }

            if (affRoles.Count == 0)
            {
                boundRoles = Array.Empty<RoleBinding>();
                return true;
            }

            var result = new RoleBinding[affRoles.Count];
            for (int i = 0; i < affRoles.Count; i++)
            {
                RoleSpec affRole = affRoles[i];
                bool foundMap = false;
                SiftRole sourceRole = default;

                for (int m = 0; m < roleMap.Count; m++)
                {
                    if (roleMap[m].AffordanceRole == affRole.Role)
                    {
                        sourceRole = roleMap[m].SourceRole;
                        foundMap = true;
                        break;
                    }
                }

                if (!foundMap || !bindings.TryGetValue(sourceRole, out RoleValue rv))
                {
                    boundRoles = null;
                    return false;
                }

                if (!TryConvertTarget(rv, affRole.Kind, out Target target))
                {
                    boundRoles = null;
                    return false;
                }

                result[i] = new RoleBinding(affRole.Role, target);
            }

            boundRoles = result;
            return true;
        }

        private static bool TryConvertTarget(RoleValue rv, RefKindSpec kind, out Target target)
        {
            if (kind is RefKindSpec.SubjectSpec && rv.TryGetSubject(out SubjectId sid))
            {
                target = Target.Subject(sid);
                return true;
            }

            if (kind is RefKindSpec.EntitySpec && rv.TryGetEntity(out EntityId eid))
            {
                target = Target.Entity(eid);
                return true;
            }

            if (kind is RefKindSpec.EdgeSpec && rv.TryGetEdge(out EdgeId edgeId))
            {
                target = Target.Edge(edgeId);
                return true;
            }

            target = null;
            return false;
        }

        private static WovenContractOffer BuildContractOffer(
            ObserverSnapshot snap,
            CommitmentKey? commitmentKey,
            ProposedWeaverAction primaryAction)
        {
            if (commitmentKey.HasValue)
            {
                CommitmentKey key = commitmentKey.Value;

                IReadOnlyList<CommitmentView> owedBySelf = snap.CommitmentsOwedBySelf;
                for (int i = 0; i < owedBySelf.Count; i++)
                {
                    CommitmentView c = owedBySelf[i];
                    if (c.Key == key)
                    {
                        return new WovenContractOffer(
                            key,
                            isOwedBySelf: true,
                            counterparty: c.Counterparty,
                            due: c.Due,
                            pastDue: c.PastDue,
                            statement: c.Statement,
                            action: primaryAction);
                    }
                }

                IReadOnlyList<FavorView> favorsOwedToSelf = snap.FavorsOwedToSelf;
                for (int i = 0; i < favorsOwedToSelf.Count; i++)
                {
                    FavorView f = favorsOwedToSelf[i];
                    if (f.Key == key)
                    {
                        return new WovenContractOffer(
                            key,
                            isOwedBySelf: false,
                            counterparty: f.Promisor,
                            due: f.Due,
                            pastDue: f.PastDue,
                            statement: f.Statement,
                            action: primaryAction);
                    }
                }

                // Fail closed: never drop a bound CommitmentKey and emit CommitmentKey=null.
                return null;
            }

            if (primaryAction != null)
            {
                return new WovenContractOffer(
                    commitmentKey: null,
                    isOwedBySelf: false,
                    counterparty: null,
                    due: null,
                    pastDue: null,
                    statement: null,
                    action: primaryAction);
            }

            return null;
        }

        private static bool IsBetterForSameArc(
            int candidateSpec,
            bool candidateExactVoice,
            int candidatePriority,
            StoryletId candidateId,
            int currentSpec,
            bool currentExactVoice,
            int currentPriority,
            StoryletId currentId)
        {
            if (candidateSpec != currentSpec) return candidateSpec > currentSpec;
            if (candidateExactVoice != currentExactVoice) return candidateExactVoice;
            if (candidatePriority != currentPriority) return candidatePriority > currentPriority;
            return candidateId.CompareTo(currentId) < 0;
        }

        private static int CompareCrossArcOrder(WovenBeat a, WovenBeat b)
        {
            int cmp = b.CausalReceipt.SalienceStu.CompareTo(a.CausalReceipt.SalienceStu);
            if (cmp != 0) return cmp;
            cmp = b.CausalReceipt.ThreadSpecificity.CompareTo(a.CausalReceipt.ThreadSpecificity);
            if (cmp != 0) return cmp;
            cmp = b.CriterionSpecificity.CompareTo(a.CriterionSpecificity);
            if (cmp != 0) return cmp;
            cmp = b.CausalReceipt.CompletedAtRevision.CompareTo(a.CausalReceipt.CompletedAtRevision);
            if (cmp != 0) return cmp;
            cmp = a.CausalReceipt.ThreadId.CompareTo(b.CausalReceipt.ThreadId);
            if (cmp != 0) return cmp;
            return a.StoryletId.CompareTo(b.StoryletId);
        }
    }
}
