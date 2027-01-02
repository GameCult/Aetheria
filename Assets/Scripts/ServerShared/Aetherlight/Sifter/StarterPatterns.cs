using System;
using System.Collections.Generic;

namespace Aetheria.Aetherlight.Sifter
{
    public static class StarterPatternIds
    {
        public static readonly PatternId BlownCoverCareerRuin = new PatternId("blown_cover_career_ruin");
        public static readonly PatternId FavorCalledOrEvaporating = new PatternId("favor_called_or_evaporating");
        public static readonly PatternId DangerousKnowledgeLeverage = new PatternId("dangerous_knowledge_leverage");
        public static readonly PatternId PredatorySqueezeEscalation = new PatternId("predatory_squeeze_escalation");
        public static readonly PatternId DiscretionOrCapabilityStreak = new PatternId("discretion_or_capability_streak");
    }

    public static class StarterPatterns
    {
        public static IReadOnlyList<ISiftPattern> CreateAll()
        {
            return new ISiftPattern[]
            {
                new BlownCoverCareerRuinPattern(),
                new FavorCalledOrEvaporatingPattern(),
                new DangerousKnowledgeLeveragePattern(),
                new PredatorySqueezeEscalationPattern(),
                new DiscretionOrCapabilityStreakPattern(),
            };
        }

        internal static IReadOnlyList<ResolvedOp> GetOperations(CommitDelta commit)
        {
            if (commit.Effect is CommitEffect.PatchAdmittedEffect admitted)
            {
                return admitted.Resolved.Operations;
            }
            if (commit.Effect is CommitEffect.WorldCreatedEffect created)
            {
                return created.Resolved.Operations;
            }
            if (commit.Effect is CommitEffect.ActedEffect acted)
            {
                return acted.Effects;
            }
            return Array.Empty<ResolvedOp>();
        }
    }

    public sealed class BlownCoverCareerRuinPattern : ISiftPattern
    {
        private const string LostTargetOptionalTag = "lost_target";

        public PatternId Id => StarterPatternIds.BlownCoverCareerRuin;
        public uint Version => 1u;
        public uint BaseWeight => 1200u;

        public void ProcessCommit(CommitDelta commit, SiftPatternContext context)
        {
            if (commit.Revision <= context.Projection.BaselineRevision)
            {
                return;
            }

            IReadOnlyList<ResolvedOp> ops = StarterPatterns.GetOperations(commit);
            if (ops.Count == 0)
            {
                return;
            }

            for (int opIndex = 0; opIndex < ops.Count; opIndex++)
            {
                ResolvedOp op = ops[opIndex];

                // Stage 2: CommunicateOp or restricted AcquireKnowledgeOp reaching employer.
                if (op is ResolvedOp.CommunicateOp comm)
                {
                    IReadOnlyList<SubjectId> recipients = context.GetKnowledgeRecipients(opIndex);
                    if (recipients.Count > 0 && context.Projection.Facts.TryGetValue(comm.Fact, out FactEntry factEntry))
                    {
                        TryStartFromStage2(commit.Revision, opIndex, ops, context, comm.Speaker, comm.Fact, factEntry, recipients, isAcquire: false);
                    }
                }
                else if (op is ResolvedOp.AcquireKnowledgeOp acq)
                {
                    if (context.Projection.Facts.TryGetValue(acq.Fact, out FactEntry factEntry)
                        && factEntry.Standing is FactStandingView.ClaimedStanding claimed)
                    {
                        TryStartFromStage2(commit.Revision, opIndex, ops, context, claimed.By, acq.Fact, factEntry, new[] { acq.Subject }, isAcquire: true);
                    }
                }

                // Optional Stages 2-4: RevokeAuthority / Transfer(From) / Release(victim).
                if (op is ResolvedOp.RevokeAuthorityOp || op is ResolvedOp.TransferOp || op is ResolvedOp.ReleaseOp)
                {
                    ApplyOptionalLostTarget(commit.Revision, op, context);
                }

                // Stage 3: VacateOfficeOp(employer, office) where previous incumbent == victim.
                if (op is ResolvedOp.VacateOfficeOp vac
                    && context.TryGetVacatedIncumbent(opIndex, out SubjectId vacated))
                {
                    IReadOnlyList<PartialEntry> partials = context.GetPartialsBySubject(Id, SiftRole.Victim, vacated);
                    for (int p = 0; p < partials.Count; p++)
                    {
                        PartialEntry partial = partials[p];
                        if (partial.MatchedStages == 2
                            && partial.Bindings.GetSubject(SiftRole.Employer) == vac.Institution
                            && partial.Bindings.GetOffice(SiftRole.Office) == vac.Office
                            && partial.Bindings.GetSubject(SiftRole.Victim) == vacated)
                        {
                            var revs = new List<ulong>(partial.SupportingRevisions) { commit.Revision };
                            context.UpsertPartial(new PartialEntry(
                                Id,
                                partial.PartialKey,
                                partial.AnchorRevision,
                                commit.Revision,
                                matchedStages: 3,
                                specificity: partial.Specificity + 1,
                                bonusScore: partial.BonusScore,
                                partial.Bindings,
                                revs,
                                partial.OptionalSeen));
                        }
                    }
                }

                // Stage 4: AdvancePressureOp(victim, SubjectSource(leaker)) ONLY.
                if (op is ResolvedOp.AdvancePressureOp adv
                    && adv.Source is PressureSource.SubjectSource advSource)
                {
                    IReadOnlyList<PartialEntry> partials = context.GetPartialsBySubject(Id, SiftRole.Victim, adv.Target);
                    for (int p = 0; p < partials.Count; p++)
                    {
                        PartialEntry partial = partials[p];
                        if (partial.MatchedStages == 3
                            && partial.Bindings.GetSubject(SiftRole.Victim) == adv.Target
                            && partial.Bindings.GetSubject(SiftRole.Leaker) == advSource.Id)
                        {
                            SubjectId employer = partial.Bindings.GetSubject(SiftRole.Employer);
                            OfficeName office = partial.Bindings.GetOffice(SiftRole.Office);
                            SubjectId victim = partial.Bindings.GetSubject(SiftRole.Victim);
                            EntityId fact = partial.Bindings.GetEntity(SiftRole.Fact);
                            SubjectId leaker = partial.Bindings.GetSubject(SiftRole.Leaker);

                            string dedupKey = $"blown_cover|{employer.Value:D}|{office.Value}|{victim.Value:D}|{fact.Value:D}|{leaker.Value:D}";
                            context.RemovePartial(Id, partial.PartialKey);
                            if (!context.HasEmitted(dedupKey))
                            {
                                var revs = new List<ulong>(partial.SupportingRevisions) { commit.Revision };
                                context.CompleteThread(
                                    Id,
                                    Version,
                                    BaseWeight,
                                    partial.AnchorRevision,
                                    commit.Revision,
                                    revs,
                                    partial.Bindings,
                                    new ObservableClause[]
                                    {
                                        ObservableClause.FactKnown(fact),
                                        ObservableClause.PressureOrProvenanceForVictimOrEmployer(victim, employer, leaker, fact),
                                    },
                                    partial.Specificity + 1,
                                    partial.BonusScore,
                                    dedupKey);
                            }
                        }
                    }
                }

                // Unless killers.
                if (op is ResolvedOp.InstallIncumbentOp inst)
                {
                    IReadOnlyList<PartialEntry> partials = context.GetPartialsBySubject(Id, SiftRole.Employer, inst.Institution);
                    for (int p = 0; p < partials.Count; p++)
                    {
                        PartialEntry partial = partials[p];
                        SubjectId employer = partial.Bindings.GetSubject(SiftRole.Employer);
                        OfficeName office = partial.Bindings.GetOffice(SiftRole.Office);
                        SubjectId victim = partial.Bindings.GetSubject(SiftRole.Victim);
                        if (employer == inst.Institution && office == inst.Office)
                        {
                            if ((partial.MatchedStages == 2 && inst.Incumbent != victim)
                                || (partial.MatchedStages == 3 && inst.Incumbent == victim))
                            {
                                context.RemovePartial(Id, partial.PartialKey);
                            }
                        }
                    }
                }
                else if (op is ResolvedOp.ResolvePressureOp res
                    && res.Source is PressureSource.SubjectSource resSource)
                {
                    IReadOnlyList<PartialEntry> partials = context.GetPartialsBySubject(Id, SiftRole.Victim, res.Target);
                    for (int p = 0; p < partials.Count; p++)
                    {
                        PartialEntry partial = partials[p];
                        if (partial.Bindings.GetSubject(SiftRole.Victim) == res.Target
                            && partial.Bindings.GetSubject(SiftRole.Leaker) == resSource.Id)
                        {
                            context.RemovePartial(Id, partial.PartialKey);
                        }
                    }
                }
                else if (op is ResolvedOp.RetireOp ret)
                {
                    IReadOnlyList<PartialEntry> partials = context.GetPartialsBySubject(Id, SiftRole.Victim, ret.Subject);
                    for (int p = 0; p < partials.Count; p++)
                    {
                        if (partials[p].Bindings.GetSubject(SiftRole.Victim) == ret.Subject)
                        {
                            context.RemovePartial(Id, partials[p].PartialKey);
                        }
                    }
                }
            }
        }

        private void TryStartFromStage2(
            ulong commitRevision,
            int stage2OpIndex,
            IReadOnlyList<ResolvedOp> ops,
            SiftPatternContext context,
            SubjectId leaker,
            EntityId fact,
            FactEntry factEntry,
            IReadOnlyList<SubjectId> recipients,
            bool isAcquire)
        {
            if (!context.Projection.TryGetLinkedSubjects(fact, out IReadOnlyCollection<SubjectId> linkedRaw))
            {
                return;
            }

            var linked = new SortedSet<SubjectId>(linkedRaw);
            var sortedRecipients = new SortedSet<SubjectId>(recipients);

            foreach (SubjectId employer in sortedRecipients)
            {
                if (!context.Projection.Subjects.TryGetValue(employer, out SubjectEntry empEntry)
                    || empEntry.Kind != SubjectKind.Institution
                    || empEntry.Retired)
                {
                    continue;
                }

                if (leaker == employer)
                {
                    continue;
                }

                foreach (SubjectId victim in linked)
                {
                    if (victim == leaker || victim == employer)
                    {
                        continue;
                    }

                    if (context.Projection.IsRetired(victim))
                    {
                        continue;
                    }

                    if (isAcquire)
                    {
                        bool isRepForVictim = factEntry.Key is ParsedFactKey.ReputationKey rep && rep.Subject == victim;
                        bool isActedForVictim = context.Projection.IsActedLinkedFact(fact, victim);
                        if (!isRepForVictim && !isActedForVictim)
                        {
                            continue;
                        }
                    }

                    OfficeName? resolvedOffice = FindVictimOfficeAtInstitution(
                        victim,
                        employer,
                        stage2OpIndex,
                        ops,
                        context);
                    if (!resolvedOffice.HasValue)
                    {
                        continue;
                    }

                    OfficeName office = resolvedOffice.Value;
                    string dedupKey = $"blown_cover|{employer.Value:D}|{office.Value}|{victim.Value:D}|{fact.Value:D}|{leaker.Value:D}";
                    if (context.HasEmitted(dedupKey))
                    {
                        continue;
                    }

                    string partialKey = $"{employer.Value:D}|{office.Value}|{victim.Value:D}|{fact.Value:D}|{leaker.Value:D}";
                    if (context.TryGetPartial(Id, partialKey, out _))
                    {
                        continue;
                    }

                    var bindings = ThreadBindings.Create(
                        new ThreadBindingEntry(SiftRole.Leaker, RoleValue.Subject(leaker)),
                        new ThreadBindingEntry(SiftRole.Victim, RoleValue.Subject(victim)),
                        new ThreadBindingEntry(SiftRole.Employer, RoleValue.Subject(employer)),
                        new ThreadBindingEntry(SiftRole.Office, RoleValue.Office(office)),
                        new ThreadBindingEntry(SiftRole.Fact, RoleValue.Entity(fact)));

                    var revs = new SortedSet<ulong> { factEntry.DeclaredAtRevision, commitRevision };
                    context.UpsertPartial(new PartialEntry(
                        Id,
                        partialKey,
                        factEntry.DeclaredAtRevision,
                        commitRevision,
                        matchedStages: 2,
                        specificity: 2,
                        bonusScore: 0u,
                        bindings,
                        revs));
                }
            }
        }

        private static OfficeName? FindVictimOfficeAtInstitution(
            SubjectId victim,
            SubjectId employer,
            int stage2OpIndex,
            IReadOnlyList<ResolvedOp> ops,
            SiftPatternContext context)
        {
            if (context.Projection.TryGetOfficesHeld(victim, out IReadOnlyCollection<OfficeSeat> seats))
            {
                foreach (OfficeSeat seat in seats)
                {
                    if (seat.Institution == employer)
                    {
                        return seat.OfficeName;
                    }
                }
            }

            // If vacated later in the same commit, resolve from pre-op transition.
            for (int j = stage2OpIndex + 1; j < ops.Count; j++)
            {
                if (ops[j] is ResolvedOp.VacateOfficeOp vac
                    && vac.Institution == employer
                    && context.TryGetVacatedIncumbent(j, out SubjectId vacInc)
                    && vacInc == victim)
                {
                    return vac.Office;
                }
            }

            return null;
        }

        private void ApplyOptionalLostTarget(ulong commitRevision, ResolvedOp op, SiftPatternContext context)
        {
            SubjectId victim;
            RoleValue? lost = null;

            if (op is ResolvedOp.RevokeAuthorityOp ra)
            {
                victim = ra.Holder;
                if (ra.Grant.Over is AuthorityTarget.SubjectTarget st)
                {
                    lost = RoleValue.Subject(st.Id);
                }
                else if (ra.Grant.Over is AuthorityTarget.PlaceSubtreeTarget pst)
                {
                    lost = RoleValue.Entity(pst.Id);
                }
            }
            else if (op is ResolvedOp.TransferOp tr)
            {
                victim = tr.From;
                lost = RoleValue.Entity(tr.Resource);
            }
            else if (op is ResolvedOp.ReleaseOp rel)
            {
                victim = rel.Subject;
                if (rel.Target is DependencyTarget.ResourceTarget rt)
                {
                    lost = RoleValue.Entity(rt.Id);
                }
                else if (rel.Target is DependencyTarget.RouteTarget rrt)
                {
                    lost = RoleValue.Edge(rrt.Id);
                }
                else if (rel.Target is DependencyTarget.SubjectTarget st)
                {
                    lost = RoleValue.Subject(st.Id);
                }
            }
            else
            {
                return;
            }

            if (!lost.HasValue)
            {
                return;
            }

            IReadOnlyList<PartialEntry> partials = context.GetPartialsBySubject(Id, SiftRole.Victim, victim);
            for (int p = 0; p < partials.Count; p++)
            {
                PartialEntry partial = partials[p];
                if (partial.MatchedStages < 2 || partial.HasOptionalSeen(LostTargetOptionalTag))
                {
                    continue;
                }

                var updatedBindings = new List<ThreadBindingEntry>(partial.Bindings.Entries)
                {
                    new ThreadBindingEntry(SiftRole.LostTarget, lost.Value),
                };
                var revs = new List<ulong>(partial.SupportingRevisions) { commitRevision };
                var opt = new HashSet<string>(partial.OptionalSeen, StringComparer.Ordinal) { LostTargetOptionalTag };

                context.UpsertPartial(new PartialEntry(
                    Id,
                    partial.PartialKey,
                    partial.AnchorRevision,
                    commitRevision,
                    partial.MatchedStages,
                    partial.Specificity + 1,
                    partial.BonusScore + 250u,
                    new ThreadBindings(updatedBindings),
                    revs,
                    opt));
            }
        }
    }

    public sealed class FavorCalledOrEvaporatingPattern : ISiftPattern
    {
        public PatternId Id => StarterPatternIds.FavorCalledOrEvaporating;
        public uint Version => 1u;
        public uint BaseWeight => 900u;

        public void ProcessCommit(CommitDelta commit, SiftPatternContext context)
        {
            ulong baselineRev = context.Projection.BaselineRevision;
            if (commit.Revision <= baselineRev)
            {
                return;
            }

            if (commit.Revision == baselineRev + 1UL)
            {
                SeedGenesisCommitments(context);
            }

            if (commit.Effect is CommitEffect.TimeAdvancedEffect timed)
            {
                HandleTimeAdvanced(commit.Revision, timed, context);
                return;
            }

            IReadOnlyList<ResolvedOp> ops = StarterPatterns.GetOperations(commit);
            for (int opIndex = 0; opIndex < ops.Count; opIndex++)
            {
                ResolvedOp op = ops[opIndex];

                if (op is ResolvedOp.CreateCommitmentOp cc
                    && cc.Kind == CommitmentKind.Obligation
                    && cc.Counterparty.HasValue
                    && cc.Counterparty.Value != cc.Subject)
                {
                    string partialKey = MakePartialKey(cc.Subject, cc.Key);
                    var bindings = ThreadBindings.Create(
                        new ThreadBindingEntry(SiftRole.Debtor, RoleValue.Subject(cc.Subject)),
                        new ThreadBindingEntry(SiftRole.Creditor, RoleValue.Subject(cc.Counterparty.Value)),
                        new ThreadBindingEntry(SiftRole.Commitment, RoleValue.Commitment(cc.Key)));

                    ulong createdRev = cc.CreatedAtRevision ?? commit.Revision;
                    context.UpsertPartial(new PartialEntry(
                        Id,
                        partialKey,
                        createdRev,
                        commit.Revision,
                        matchedStages: 1,
                        specificity: 1,
                        bonusScore: 0u,
                        bindings,
                        new[] { createdRev }));
                }
                else if (op is ResolvedOp.VacateOfficeOp
                    && context.TryGetVacatedIncumbent(opIndex, out SubjectId debtorFromVacate))
                {
                    CompleteExternalDistressForDebtor(
                        commit.Revision,
                        debtorFromVacate,
                        excludedCommitmentKey: null,
                        context);
                }
                else if (op is ResolvedOp.AdvancePressureOp adv)
                {
                    CommitmentKey? excluded = adv.Source is PressureSource.CommitmentSource cs && cs.Subject == adv.Target
                        ? cs.Key
                        : (CommitmentKey?)null;
                    CompleteExternalDistressForDebtor(
                        commit.Revision,
                        adv.Target,
                        excluded,
                        context);
                }
                else if (op is ResolvedOp.DischargeCommitmentOp dis)
                {
                    context.RemovePartial(Id, MakePartialKey(dis.Subject, dis.Key));
                }
                else if (op is ResolvedOp.RetireOp ret)
                {
                    IReadOnlyList<PartialEntry> byCreditor = context.GetPartialsBySubject(Id, SiftRole.Creditor, ret.Subject);
                    for (int p = 0; p < byCreditor.Count; p++)
                    {
                        context.RemovePartial(Id, byCreditor[p].PartialKey);
                    }

                    IReadOnlyList<PartialEntry> byDebtor = context.GetPartialsBySubject(Id, SiftRole.Debtor, ret.Subject);
                    for (int p = 0; p < byDebtor.Count; p++)
                    {
                        context.RemovePartial(Id, byDebtor[p].PartialKey);
                    }
                }
            }
        }

        private void HandleTimeAdvanced(
            ulong commitRevision,
            CommitEffect.TimeAdvancedEffect timed,
            SiftPatternContext context)
        {
            for (int i = 0; i < timed.Pressed.Count; i++)
            {
                PressureWritten pw = timed.Pressed[i];
                if (!(pw.Source is PressureSource.CommitmentSource cs))
                {
                    continue;
                }

                if (!context.Projection.Commitments.TryGetValue((cs.Subject, cs.Key), out CommitmentEntry commitment))
                {
                    continue;
                }

                if (commitment.Kind != CommitmentKind.Obligation || !commitment.Counterparty.HasValue)
                {
                    continue;
                }

                SubjectId debtor = commitment.Subject;
                SubjectId creditor = commitment.Counterparty.Value;
                if (creditor == debtor || context.Projection.IsRetired(creditor) || context.Projection.IsRetired(debtor))
                {
                    continue;
                }

                string partialKey = MakePartialKey(debtor, cs.Key);
                if (!context.TryGetPartial(Id, partialKey, out PartialEntry partial))
                {
                    continue;
                }

                string dedupKey = $"favor_past_due|{debtor.Value:D}|{creditor.Value:D}|{cs.Key.Command.Value:D}:{cs.Key.Index}";
                context.RemovePartial(Id, partialKey);
                if (context.HasEmitted(dedupKey))
                {
                    continue;
                }

                var bindings = ThreadBindings.Create(
                    new ThreadBindingEntry(SiftRole.Debtor, RoleValue.Subject(debtor)),
                    new ThreadBindingEntry(SiftRole.Creditor, RoleValue.Subject(creditor)),
                    new ThreadBindingEntry(SiftRole.Commitment, RoleValue.Commitment(cs.Key)));

                var revs = new SortedSet<ulong>(partial.SupportingRevisions) { commitment.CreatedAtRevision, commitRevision };
                context.CompleteThread(
                    Id,
                    Version,
                    BaseWeight,
                    commitment.CreatedAtRevision,
                    commitRevision,
                    revs,
                    bindings,
                    new ObservableClause[] { ObservableClause.CommitmentHeld(cs.Key, requirePastDue: true) },
                    specificity: 2,
                    bonusScore: 0u,
                    dedupKey);
            }
        }

        private void SeedGenesisCommitments(SiftPatternContext context)
        {
            ulong baselineRev = context.Projection.BaselineRevision;
            var seeded = new List<CommitmentEntry>();
            foreach (CommitmentEntry entry in context.Projection.Commitments.Values)
            {
                if (entry.CreatedAtRevision <= baselineRev
                    && entry.Kind == CommitmentKind.Obligation
                    && entry.Counterparty.HasValue
                    && entry.Counterparty.Value != entry.Subject
                    && !context.Projection.IsRetired(entry.Subject)
                    && !context.Projection.IsRetired(entry.Counterparty.Value))
                {
                    seeded.Add(entry);
                }
            }

            seeded.Sort(static (a, b) =>
            {
                int cmp = a.Subject.CompareTo(b.Subject);
                return cmp != 0 ? cmp : a.Key.CompareTo(b.Key);
            });

            for (int i = 0; i < seeded.Count; i++)
            {
                CommitmentEntry cc = seeded[i];
                string partialKey = MakePartialKey(cc.Subject, cc.Key);
                if (context.TryGetPartial(Id, partialKey, out _))
                {
                    continue;
                }

                var bindings = ThreadBindings.Create(
                    new ThreadBindingEntry(SiftRole.Debtor, RoleValue.Subject(cc.Subject)),
                    new ThreadBindingEntry(SiftRole.Creditor, RoleValue.Subject(cc.Counterparty.Value)),
                    new ThreadBindingEntry(SiftRole.Commitment, RoleValue.Commitment(cc.Key)));

                context.UpsertPartial(new PartialEntry(
                    Id,
                    partialKey,
                    anchorRevision: cc.CreatedAtRevision,
                    lastAdvancedRevision: baselineRev,
                    matchedStages: 1,
                    specificity: 1,
                    bonusScore: 0u,
                    bindings,
                    new[] { cc.CreatedAtRevision }));
            }
        }

        private void CompleteExternalDistressForDebtor(
            ulong commitRevision,
            SubjectId debtor,
            CommitmentKey? excludedCommitmentKey,
            SiftPatternContext context)
        {
            if (context.Projection.IsRetired(debtor))
            {
                return;
            }

            if (!context.Projection.TryGetCommitmentsForSubject(debtor, out IReadOnlyList<CommitmentEntry> commitments))
            {
                return;
            }

            // Copy before mutating partials.
            var candidates = new List<CommitmentEntry>(commitments.Count);
            for (int i = 0; i < commitments.Count; i++)
            {
                candidates.Add(commitments[i]);
            }

            candidates.Sort(static (a, b) => a.Key.CompareTo(b.Key));

            for (int i = 0; i < candidates.Count; i++)
            {
                CommitmentEntry commitment = candidates[i];
                if (commitment.Kind != CommitmentKind.Obligation || !commitment.Counterparty.HasValue)
                {
                    continue;
                }

                if (excludedCommitmentKey.HasValue && commitment.Key == excludedCommitmentKey.Value)
                {
                    continue;
                }

                SubjectId creditor = commitment.Counterparty.Value;
                if (creditor == debtor || context.Projection.IsRetired(creditor))
                {
                    continue;
                }

                string partialKey = MakePartialKey(debtor, commitment.Key);
                if (!context.TryGetPartial(Id, partialKey, out PartialEntry partial))
                {
                    continue;
                }

                string dedupKey = $"favor_distress|{debtor.Value:D}|{creditor.Value:D}|{commitment.Key.Command.Value:D}:{commitment.Key.Index}";
                context.RemovePartial(Id, partialKey);
                if (context.HasEmitted(dedupKey))
                {
                    continue;
                }

                FactEntry corroborating = FindBestCorroboratingFact(debtor, commitment.CreatedAtRevision, commitRevision, context);
                if (corroborating != null)
                {
                    var bindings = ThreadBindings.Create(
                        new ThreadBindingEntry(SiftRole.Debtor, RoleValue.Subject(debtor)),
                        new ThreadBindingEntry(SiftRole.Creditor, RoleValue.Subject(creditor)),
                        new ThreadBindingEntry(SiftRole.Commitment, RoleValue.Commitment(commitment.Key)),
                        new ThreadBindingEntry(SiftRole.Fact, RoleValue.Entity(corroborating.Id)));

                    var revs = new SortedSet<ulong>(partial.SupportingRevisions) { commitment.CreatedAtRevision, corroborating.DeclaredAtRevision, commitRevision };
                    context.CompleteThread(
                        Id,
                        Version,
                        BaseWeight,
                        commitment.CreatedAtRevision,
                        commitRevision,
                        revs,
                        bindings,
                        new ObservableClause[]
                        {
                            ObservableClause.CommitmentHeld(commitment.Key, requirePastDue: false),
                            ObservableClause.FactKnown(corroborating.Id),
                        },
                        specificity: 3,
                        bonusScore: 0u,
                        dedupKey);
                }
                else
                {
                    var bindings = ThreadBindings.Create(
                        new ThreadBindingEntry(SiftRole.Debtor, RoleValue.Subject(debtor)),
                        new ThreadBindingEntry(SiftRole.Creditor, RoleValue.Subject(creditor)),
                        new ThreadBindingEntry(SiftRole.Commitment, RoleValue.Commitment(commitment.Key)));

                    var revs = new SortedSet<ulong>(partial.SupportingRevisions) { commitment.CreatedAtRevision, commitRevision };
                    context.CompleteThread(
                        Id,
                        Version,
                        BaseWeight,
                        commitment.CreatedAtRevision,
                        commitRevision,
                        revs,
                        bindings,
                        new ObservableClause[]
                        {
                            ObservableClause.CommitmentHeld(commitment.Key, requirePastDue: false),
                            ObservableClause.DirectSubject(debtor),
                        },
                        specificity: 2,
                        bonusScore: 0u,
                        dedupKey);
                }
            }
        }

        private static FactEntry FindBestCorroboratingFact(
            SubjectId debtor,
            ulong stage1Rev,
            ulong stage2Rev,
            SiftPatternContext context)
        {
            if (!context.Projection.TryGetLinkedFacts(debtor, out IReadOnlyCollection<EntityId> linkedFacts))
            {
                return null;
            }

            FactEntry best = null;
            foreach (EntityId factId in linkedFacts)
            {
                if (!context.Projection.Facts.TryGetValue(factId, out FactEntry candidate))
                {
                    continue;
                }

                if (!candidate.WasDeclaredOrAcquiredInRange(stage1Rev, stage2Rev))
                {
                    continue;
                }

                if (best == null)
                {
                    best = candidate;
                    continue;
                }

                int revCmp = candidate.DeclaredAtRevision.CompareTo(best.DeclaredAtRevision);
                if (revCmp > 0 || (revCmp == 0 && candidate.Id.CompareTo(best.Id) < 0))
                {
                    best = candidate;
                }
            }

            return best;
        }

        private static string MakePartialKey(SubjectId debtor, CommitmentKey key)
        {
            return $"{debtor.Value:D}|{key.Command.Value:D}:{key.Index}";
        }
    }

    public sealed class DangerousKnowledgeLeveragePattern : ISiftPattern
    {
        public PatternId Id => StarterPatternIds.DangerousKnowledgeLeverage;
        public uint Version => 1u;
        public uint BaseWeight => 1100u;

        public void ProcessCommit(CommitDelta commit, SiftPatternContext context)
        {
            ulong baselineRev = context.Projection.BaselineRevision;
            if (commit.Revision <= baselineRev)
            {
                return;
            }

            if (commit.Revision == baselineRev + 1UL)
            {
                SeedGenesisLeverage(commit.Revision, context);
            }

            IReadOnlyList<ResolvedOp> ops = StarterPatterns.GetOperations(commit);
            for (int opIndex = 0; opIndex < ops.Count; opIndex++)
            {
                ResolvedOp op = ops[opIndex];

                EntityId? learnedFact = null;
                if (op is ResolvedOp.AcquireKnowledgeOp acq)
                {
                    learnedFact = acq.Fact;
                }
                else if (op is ResolvedOp.CommunicateOp comm)
                {
                    learnedFact = comm.Fact;
                }
                else if (op is ResolvedOp.DisplayOp disp)
                {
                    learnedFact = disp.Fact;
                }
                else if (op is ResolvedOp.WitnessOp wit)
                {
                    learnedFact = wit.Fact;
                }

                if (learnedFact.HasValue)
                {
                    EntityId fact = learnedFact.Value;
                    IReadOnlyList<SubjectId> recipients = context.GetKnowledgeRecipients(opIndex);
                    if (recipients.Count > 0
                        && context.Projection.Facts.TryGetValue(fact, out FactEntry factEntry)
                        && context.Projection.TryGetLinkedSubjects(fact, out IReadOnlyCollection<SubjectId> linkedRaw))
                    {
                        var sortedRecipients = new SortedSet<SubjectId>(recipients);
                        var sortedLinked = new SortedSet<SubjectId>(linkedRaw);

                        foreach (SubjectId holder in sortedRecipients)
                        {
                            if (context.Projection.IsRetired(holder)
                                || !context.Projection.HasKnowledge(holder, fact))
                            {
                                continue;
                            }

                            foreach (SubjectId implicated in sortedLinked)
                            {
                                if (holder == implicated || context.Projection.IsRetired(implicated))
                                {
                                    continue;
                                }

                                string dedupKey = MakeKey(holder, implicated, fact);
                                if (context.HasEmitted(dedupKey))
                                {
                                    continue;
                                }

                                if (context.Projection.HasLiveOfficeHeld(implicated))
                                {
                                    EmitLeverage(
                                        holder,
                                        implicated,
                                        factEntry,
                                        new[] { factEntry.DeclaredAtRevision, commit.Revision },
                                        commit.Revision,
                                        dedupKey,
                                        context);
                                }
                                else
                                {
                                    var bindings = ThreadBindings.Create(
                                        new ThreadBindingEntry(SiftRole.Holder, RoleValue.Subject(holder)),
                                        new ThreadBindingEntry(SiftRole.Implicated, RoleValue.Subject(implicated)),
                                        new ThreadBindingEntry(SiftRole.Fact, RoleValue.Entity(fact)));

                                    context.UpsertPartial(new PartialEntry(
                                        Id,
                                        dedupKey,
                                        factEntry.DeclaredAtRevision,
                                        commit.Revision,
                                        matchedStages: 1,
                                        specificity: 2,
                                        bonusScore: 0u,
                                        bindings,
                                        new[] { factEntry.DeclaredAtRevision, commit.Revision }));
                                }
                            }
                        }
                    }
                }
                else if (op is ResolvedOp.InstallIncumbentOp inst)
                {
                    if (context.Projection.IsRetired(inst.Institution))
                    {
                        continue;
                    }

                    IReadOnlyList<PartialEntry> partials = context.GetPartialsBySubject(Id, SiftRole.Implicated, inst.Incumbent);
                    for (int p = 0; p < partials.Count; p++)
                    {
                        PartialEntry partial = partials[p];
                        SubjectId holder = partial.Bindings.GetSubject(SiftRole.Holder);
                        SubjectId implicated = partial.Bindings.GetSubject(SiftRole.Implicated);
                        EntityId fact = partial.Bindings.GetEntity(SiftRole.Fact);

                        if (implicated == inst.Incumbent
                            && !context.Projection.IsRetired(holder)
                            && !context.Projection.IsRetired(implicated)
                            && context.Projection.HasKnowledge(holder, fact)
                            && context.Projection.HasLiveOfficeHeld(implicated)
                            && context.Projection.Facts.TryGetValue(fact, out FactEntry factEntry))
                        {
                            context.RemovePartial(Id, partial.PartialKey);
                            var revs = new List<ulong>(partial.SupportingRevisions) { commit.Revision };
                            EmitLeverage(
                                holder,
                                implicated,
                                factEntry,
                                revs,
                                commit.Revision,
                                partial.PartialKey,
                                context);
                        }
                    }
                }
                else if (op is ResolvedOp.ForgetOp forget)
                {
                    IReadOnlyList<PartialEntry> partials = context.GetPartialsBySubject(Id, SiftRole.Holder, forget.Subject);
                    for (int p = 0; p < partials.Count; p++)
                    {
                        PartialEntry partial = partials[p];
                        if (partial.Bindings.GetSubject(SiftRole.Holder) == forget.Subject
                            && partial.Bindings.GetEntity(SiftRole.Fact) == forget.Fact)
                        {
                            context.RemovePartial(Id, partial.PartialKey);
                        }
                    }
                }
                else if (op is ResolvedOp.RetireOp ret)
                {
                    IReadOnlyList<PartialEntry> byHolder = context.GetPartialsBySubject(Id, SiftRole.Holder, ret.Subject);
                    for (int p = 0; p < byHolder.Count; p++)
                    {
                        context.RemovePartial(Id, byHolder[p].PartialKey);
                    }

                    IReadOnlyList<PartialEntry> byImplicated = context.GetPartialsBySubject(Id, SiftRole.Implicated, ret.Subject);
                    for (int p = 0; p < byImplicated.Count; p++)
                    {
                        context.RemovePartial(Id, byImplicated[p].PartialKey);
                    }
                }
            }
        }

        private void SeedGenesisLeverage(ulong commitRevision, SiftPatternContext context)
        {
            ulong baselineRev = context.Projection.BaselineRevision;
            var seeds = new List<(SubjectId Holder, SubjectId Implicated, FactEntry Fact)>();
            foreach (KeyValuePair<(SubjectId Subject, EntityId Fact), KnowledgeEntry> kvp in context.Projection.Knowledge)
            {
                if (kvp.Value.AcquiredAtRevision > baselineRev)
                {
                    continue;
                }

                SubjectId holder = kvp.Key.Subject;
                EntityId factId = kvp.Key.Fact;
                if (context.Projection.IsRetired(holder))
                {
                    continue;
                }

                if (!context.Projection.Facts.TryGetValue(factId, out FactEntry factEntry)
                    || factEntry.DeclaredAtRevision > baselineRev
                    || !context.Projection.TryGetLinkedSubjects(factId, out IReadOnlyCollection<SubjectId> linked))
                {
                    continue;
                }

                foreach (SubjectId implicated in linked)
                {
                    if (holder == implicated || context.Projection.IsRetired(implicated))
                    {
                        continue;
                    }

                    seeds.Add((holder, implicated, factEntry));
                }
            }

            if (seeds.Count == 0)
            {
                return;
            }

            seeds.Sort(static (a, b) =>
            {
                int cmp = a.Holder.CompareTo(b.Holder);
                if (cmp != 0) return cmp;
                cmp = a.Implicated.CompareTo(b.Implicated);
                if (cmp != 0) return cmp;
                return a.Fact.Id.CompareTo(b.Fact.Id);
            });

            for (int i = 0; i < seeds.Count; i++)
            {
                (SubjectId holder, SubjectId implicated, FactEntry factEntry) = seeds[i];
                string dedupKey = MakeKey(holder, implicated, factEntry.Id);
                if (context.HasEmitted(dedupKey) || context.TryGetPartial(Id, dedupKey, out _))
                {
                    continue;
                }

                if (context.Projection.HasLiveOfficeHeld(implicated))
                {
                    EmitLeverage(
                        holder,
                        implicated,
                        factEntry,
                        new[] { factEntry.DeclaredAtRevision, commitRevision },
                        commitRevision,
                        dedupKey,
                        context);
                }
                else
                {
                    var bindings = ThreadBindings.Create(
                        new ThreadBindingEntry(SiftRole.Holder, RoleValue.Subject(holder)),
                        new ThreadBindingEntry(SiftRole.Implicated, RoleValue.Subject(implicated)),
                        new ThreadBindingEntry(SiftRole.Fact, RoleValue.Entity(factEntry.Id)));

                    context.UpsertPartial(new PartialEntry(
                        Id,
                        dedupKey,
                        anchorRevision: factEntry.DeclaredAtRevision,
                        lastAdvancedRevision: baselineRev,
                        matchedStages: 1,
                        specificity: 2,
                        bonusScore: 0u,
                        bindings,
                        new[] { factEntry.DeclaredAtRevision }));
                }
            }
        }

        private void EmitLeverage(
            SubjectId holder,
            SubjectId implicated,
            FactEntry factEntry,
            IEnumerable<ulong> supportingRevisions,
            ulong completedRevision,
            string dedupKey,
            SiftPatternContext context)
        {
            if (context.HasEmitted(dedupKey)
                || !context.Projection.HasKnowledge(holder, factEntry.Id))
            {
                return;
            }

            var bindings = ThreadBindings.Create(
                new ThreadBindingEntry(SiftRole.Holder, RoleValue.Subject(holder)),
                new ThreadBindingEntry(SiftRole.Implicated, RoleValue.Subject(implicated)),
                new ThreadBindingEntry(SiftRole.Fact, RoleValue.Entity(factEntry.Id)));

            context.CompleteThread(
                Id,
                Version,
                BaseWeight,
                factEntry.DeclaredAtRevision,
                completedRevision,
                supportingRevisions,
                bindings,
                new ObservableClause[]
                {
                    ObservableClause.FactKnown(factEntry.Id),
                    ObservableClause.DirectSubject(holder),
                },
                specificity: 3,
                bonusScore: 0u,
                dedupKey);
        }

        private static string MakeKey(SubjectId holder, SubjectId implicated, EntityId fact)
        {
            return $"leverage|{holder.Value:D}|{implicated.Value:D}|{fact.Value:D}";
        }
    }

    public sealed class PredatorySqueezeEscalationPattern : ISiftPattern
    {
        public PatternId Id => StarterPatternIds.PredatorySqueezeEscalation;
        public uint Version => 1u;
        public uint BaseWeight => 1000u;

        public void ProcessCommit(CommitDelta commit, SiftPatternContext context)
        {
            ulong baselineRev = context.Projection.BaselineRevision;
            if (commit.Revision <= baselineRev)
            {
                return;
            }

            if (commit.Revision == baselineRev + 1UL)
            {
                SeedGenesisArmedPartials(context);
            }

            // Track partial lifecycle when pressure crosses threshold or gets resolved.
            IReadOnlyList<ResolvedOp> ops = StarterPatterns.GetOperations(commit);

            if (commit.Effect is CommitEffect.TimeAdvancedEffect timed)
            {
                for (int i = 0; i < timed.Pressed.Count; i++)
                {
                    TryUpsertArmedPartial(commit.Revision, timed.Pressed[i].Target, context);
                }
                return;
            }

            // Order-independent squeeze arming: if economy facts arrive after pressure already crossed threshold, arm now.
            if (commit.Effect is CommitEffect.PatchAdmittedEffect admitted && admitted.Resolved.Facts.Count > 0)
            {
                SortedSet<SubjectId> factTargets = null;
                IReadOnlyList<ResolvedFact> facts = admitted.Resolved.Facts;
                for (int f = 0; f < facts.Count; f++)
                {
                    EntityId factId = facts[f].EntityId;
                    if (!context.Projection.Facts.TryGetValue(factId, out FactEntry fe)
                        || !(fe.Key is ParsedFactKey.EconomyRecordKey))
                    {
                        continue;
                    }

                    if (context.Projection.TryGetLinkedSubjects(factId, out IReadOnlyCollection<SubjectId> linked))
                    {
                        foreach (SubjectId s in linked)
                        {
                            factTargets ??= new SortedSet<SubjectId>();
                            factTargets.Add(s);
                        }
                    }

                    if ((fe.Standing is FactStandingView.CanonicalStanding || fe.Standing is FactStandingView.RuledStanding)
                        && ParsedFactKey.TryParseEconomyTargetTag(fe.Label, out SubjectId tagged))
                    {
                        factTargets ??= new SortedSet<SubjectId>();
                        factTargets.Add(tagged);
                    }
                }

                if (factTargets != null)
                {
                    foreach (SubjectId t in factTargets)
                    {
                        TryUpsertArmedPartial(commit.Revision, t, context);
                    }
                }
            }

            for (int opIndex = 0; opIndex < ops.Count; opIndex++)
            {
                ResolvedOp op = ops[opIndex];

                if (op is ResolvedOp.AdvancePressureOp adv)
                {
                    TryUpsertArmedPartial(commit.Revision, adv.Target, context);
                }
                else if (op is ResolvedOp.AcquireKnowledgeOp
                    || op is ResolvedOp.WitnessOp
                    || op is ResolvedOp.CommunicateOp
                    || op is ResolvedOp.DisplayOp)
                {
                    EntityId learnedFactId = op is ResolvedOp.AcquireKnowledgeOp acqOp ? acqOp.Fact
                        : op is ResolvedOp.WitnessOp witOp ? witOp.Fact
                        : op is ResolvedOp.CommunicateOp commOp ? commOp.Fact
                        : ((ResolvedOp.DisplayOp)op).Fact;

                    if (context.Projection.Facts.TryGetValue(learnedFactId, out FactEntry fe)
                        && fe.Key is ParsedFactKey.EconomyRecordKey)
                    {
                        IReadOnlyList<SubjectId> recipients = context.GetKnowledgeRecipients(opIndex);
                        if (recipients.Count == 1)
                        {
                            TryUpsertArmedPartial(commit.Revision, recipients[0], context);
                        }
                        else if (recipients.Count > 1)
                        {
                            var sortedRecipients = new SortedSet<SubjectId>(recipients);
                            foreach (SubjectId recipient in sortedRecipients)
                            {
                                TryUpsertArmedPartial(commit.Revision, recipient, context);
                            }
                        }
                    }
                }
                else if (op is ResolvedOp.ReducePressureOp red)
                {
                    if (context.Projection.GetTotalPressure(red.Target) < context.Options.SqueezePressureThreshold)
                    {
                        context.RemovePartial(Id, red.Target.Value.ToString("D"));
                    }
                }
                else if (op is ResolvedOp.ReleaseOp rel)
                {
                    if (context.Projection.GetTotalPressure(rel.Subject) < context.Options.SqueezePressureThreshold)
                    {
                        context.RemovePartial(Id, rel.Subject.Value.ToString("D"));
                    }
                }
                else if (op is ResolvedOp.DischargeCommitmentOp dis)
                {
                    if (context.Projection.GetTotalPressure(dis.Subject) < context.Options.SqueezePressureThreshold)
                    {
                        context.RemovePartial(Id, dis.Subject.Value.ToString("D"));
                    }
                }
                else if (op is ResolvedOp.ResolvePressureOp res)
                {
                    if (context.Projection.GetTotalPressure(res.Target) < context.Options.SqueezePressureThreshold)
                    {
                        context.RemovePartial(Id, res.Target.Value.ToString("D"));
                    }
                }
                else if (op is ResolvedOp.RetireOp ret)
                {
                    context.RemovePartial(Id, ret.Subject.Value.ToString("D"));
                }
                else if (op is ResolvedOp.CreateCommitmentOp cc && cc.Kind == CommitmentKind.Obligation)
                {
                    TryEmitShiftForTarget(commit.Revision, cc.Subject, cc.Key, null, context);
                }
                else if (op is ResolvedOp.TransferOp tr)
                {
                    SubjectId? stage3Aggressor = tr.To != tr.From ? tr.To : (SubjectId?)null;
                    TryEmitShiftForTarget(commit.Revision, tr.From, null, stage3Aggressor, context);
                }
                else if (op is ResolvedOp.GrantAuthorityOp ga
                    && ga.Grant.Over is AuthorityTarget.PlaceSubtreeTarget grantPlace)
                {
                    TryEmitShiftForInstallationPlace(
                        commit.Revision,
                        grantPlace.Id,
                        ga.Holder,
                        includeHolderAsAggressor: true,
                        context);
                }
                else if (op is ResolvedOp.RevokeAuthorityOp ra
                    && ra.Grant.Over is AuthorityTarget.PlaceSubtreeTarget revokePlace)
                {
                    TryEmitShiftForInstallationPlace(
                        commit.Revision,
                        revokePlace.Id,
                        ra.Holder,
                        includeHolderAsAggressor: false,
                        context);
                }
                else if (op is ResolvedOp.CloseRouteOp cr
                    && context.Projection.Routes.TryGetValue(cr.EdgeId, out RouteEntry route))
                {
                    TryEmitShiftForRoute(commit.Revision, route, context);
                }
            }
        }

        private void SeedGenesisArmedPartials(SiftPatternContext context)
        {
            if (context.Projection.GenesisPressureByTarget.Count == 0)
            {
                return;
            }

            ulong baselineRev = context.Projection.BaselineRevision;
            var targets = new SortedSet<SubjectId>();
            foreach (KeyValuePair<SubjectId, ulong> kvp in context.Projection.GenesisPressureByTarget)
            {
                if (kvp.Value >= context.Options.SqueezePressureThreshold)
                {
                    targets.Add(kvp.Key);
                }
            }

            foreach (SubjectId target in targets)
            {
                if (context.Projection.GetTotalPressure(target) >= context.Options.SqueezePressureThreshold)
                {
                    TryUpsertArmedPartial(baselineRev, target, context, maxDeclaredRevision: baselineRev);
                }
            }
        }

        private void TryUpsertArmedPartial(
            ulong commitRevision,
            SubjectId target,
            SiftPatternContext context,
            ulong? maxDeclaredRevision = null)
        {
            if (context.Projection.IsRetired(target))
            {
                return;
            }

            if (context.Projection.GetTotalPressure(target) < context.Options.SqueezePressureThreshold)
            {
                return;
            }

            if (!TryFindInstallation(target, context, out EntityId installation))
            {
                return;
            }

            FactEntry recordFact = FindLinkedEconomyRecordFact(target, context, maxDeclaredRevision);
            if (recordFact == null)
            {
                return;
            }

            string partialKey = target.Value.ToString("D");
            if (context.TryGetPartial(Id, partialKey, out PartialEntry existing))
            {
                if (commitRevision > existing.LastAdvancedRevision)
                {
                    var updatedRevs = new SortedSet<ulong>(existing.SupportingRevisions) { commitRevision };
                    context.UpsertPartial(new PartialEntry(
                        Id,
                        partialKey,
                        existing.AnchorRevision,
                        commitRevision,
                        existing.MatchedStages,
                        existing.Specificity,
                        existing.BonusScore,
                        existing.Bindings,
                        updatedRevs,
                        existing.OptionalSeen));
                }
                return;
            }

            var bindings = ThreadBindings.Create(
                new ThreadBindingEntry(SiftRole.Target, RoleValue.Subject(target)),
                new ThreadBindingEntry(SiftRole.Installation, RoleValue.Entity(installation)),
                new ThreadBindingEntry(SiftRole.Fact, RoleValue.Entity(recordFact.Id)));

            context.UpsertPartial(new PartialEntry(
                Id,
                partialKey,
                recordFact.DeclaredAtRevision,
                commitRevision,
                matchedStages: 2,
                specificity: 2,
                bonusScore: 0u,
                bindings,
                new[] { recordFact.DeclaredAtRevision, commitRevision }));
        }

        private void TryEmitShiftForInstallationPlace(
            ulong commitRevision,
            EntityId placeSubtreeRoot,
            SubjectId actor,
            bool includeHolderAsAggressor,
            SiftPatternContext context)
        {
            IReadOnlyList<PartialEntry> armed = context.GetPartials(Id);
            if (armed.Count == 0)
            {
                return;
            }

            bool hasSubInst = context.Projection.TryResolveInstallation(placeSubtreeRoot, out EntityId subInst);
            for (int i = 0; i < armed.Count; i++)
            {
                SubjectId target = armed[i].Bindings.GetSubject(SiftRole.Target);
                if (!TryFindInstallation(target, context, out EntityId installation))
                {
                    continue;
                }

                bool matchesInstallation = installation == placeSubtreeRoot
                    || context.Projection.CoversPlace(placeSubtreeRoot, installation)
                    || (hasSubInst && subInst == installation)
                    || (context.Projection.CoversPlace(installation, placeSubtreeRoot)
                        && !includeHolderAsAggressor
                        && TargetHoldsOfficeAt(target, actor, context));
                if (!matchesInstallation)
                {
                    continue;
                }

                SubjectId? stage3Aggressor = includeHolderAsAggressor && actor != target ? actor : (SubjectId?)null;
                TryEmitShiftForTarget(commitRevision, target, null, stage3Aggressor, context);
            }
        }

        private void TryEmitShiftForRoute(ulong commitRevision, RouteEntry route, SiftPatternContext context)
        {
            IReadOnlyList<PartialEntry> armed = context.GetPartials(Id);
            if (armed.Count == 0)
            {
                return;
            }

            bool hasFromInst = context.Projection.TryResolveInstallation(route.From, out EntityId fromInst);
            bool hasToInst = context.Projection.TryResolveInstallation(route.To, out EntityId toInst);
            if (!hasFromInst && !hasToInst)
            {
                return;
            }

            for (int i = 0; i < armed.Count; i++)
            {
                SubjectId target = armed[i].Bindings.GetSubject(SiftRole.Target);
                if (!TryFindInstallation(target, context, out EntityId installation))
                {
                    continue;
                }

                if ((hasFromInst && fromInst == installation) || (hasToInst && toInst == installation))
                {
                    TryEmitShiftForTarget(commitRevision, target, null, null, context);
                }
            }
        }

        private void TryEmitShiftForTarget(
            ulong commitRevision,
            SubjectId target,
            CommitmentKey? obligationKey,
            SubjectId? stage3Aggressor,
            SiftPatternContext context)
        {
            if (context.Projection.IsRetired(target))
            {
                return;
            }

            if (context.Projection.GetTotalPressure(target) < context.Options.SqueezePressureThreshold)
            {
                return;
            }

            if (!TryFindInstallation(target, context, out EntityId installation))
            {
                return;
            }

            FactEntry recordFact = FindLinkedEconomyRecordFact(target, context);
            if (recordFact == null)
            {
                return;
            }

            string partialKey = target.Value.ToString("D");
            if (!context.TryGetPartial(Id, partialKey, out PartialEntry partial))
            {
                return;
            }

            string dedupKey = $"squeeze|{target.Value:D}|{installation.Value:D}|{recordFact.Id.Value:D}";
            context.RemovePartial(Id, partial.PartialKey);
            if (context.HasEmitted(dedupKey))
            {
                return;
            }

            SubjectId? aggressor = FindSubjectPressureAggressor(target, context) ?? stage3Aggressor;
            var bindingEntries = new List<ThreadBindingEntry>
            {
                new ThreadBindingEntry(SiftRole.Target, RoleValue.Subject(target)),
                new ThreadBindingEntry(SiftRole.Installation, RoleValue.Entity(installation)),
                new ThreadBindingEntry(SiftRole.Fact, RoleValue.Entity(recordFact.Id)),
            };
            if (aggressor.HasValue)
            {
                bindingEntries.Add(new ThreadBindingEntry(SiftRole.Aggressor, RoleValue.Subject(aggressor.Value)));
            }
            if (obligationKey.HasValue)
            {
                bindingEntries.Add(new ThreadBindingEntry(SiftRole.Commitment, RoleValue.Commitment(obligationKey.Value)));
            }

            var observable = new List<ObservableClause>
            {
                aggressor.HasValue
                    ? ObservableClause.DirectSubjectAny(new[] { target, aggressor.Value })
                    : ObservableClause.DirectSubject(target),
                ObservableClause.FactKnown(recordFact.Id),
            };
            if (obligationKey.HasValue)
            {
                observable.Add(ObservableClause.CommitmentHeld(obligationKey.Value, requirePastDue: false));
            }

            var revs = new SortedSet<ulong>(partial.SupportingRevisions) { recordFact.DeclaredAtRevision, commitRevision };

            int specificity = 3 + (aggressor.HasValue ? 1 : 0);
            context.CompleteThread(
                Id,
                Version,
                BaseWeight,
                recordFact.DeclaredAtRevision,
                commitRevision,
                revs,
                new ThreadBindings(bindingEntries),
                observable,
                specificity,
                bonusScore: 0u,
                dedupKey);
        }

        private static bool TryFindInstallation(SubjectId target, SiftPatternContext context, out EntityId installation)
        {
            if (context.Projection.SubjectPositions.TryGetValue(target, out EntityId pos))
            {
                return context.Projection.TryResolveInstallation(pos, out installation);
            }

            installation = default;
            return false;
        }

        private static bool TargetHoldsOfficeAt(SubjectId target, SubjectId institution, SiftPatternContext context)
        {
            if (context.Projection.IsRetired(institution)
                || !context.Projection.TryGetOfficesHeld(target, out IReadOnlyCollection<OfficeSeat> seats))
            {
                return false;
            }

            foreach (OfficeSeat seat in seats)
            {
                if (seat.Institution == institution)
                {
                    return true;
                }
            }

            return false;
        }

        private static FactEntry FindLinkedEconomyRecordFact(
            SubjectId target,
            SiftPatternContext context,
            ulong? maxDeclaredRevision = null)
        {
            FactEntry best = null;
            if (context.Projection.TryGetLinkedFacts(target, out IReadOnlyCollection<EntityId> facts))
            {
                foreach (EntityId factId in facts)
                {
                    if (!context.Projection.Facts.TryGetValue(factId, out FactEntry entry)
                        || !(entry.Key is ParsedFactKey.EconomyRecordKey)
                        || (maxDeclaredRevision.HasValue && entry.DeclaredAtRevision > maxDeclaredRevision.Value))
                    {
                        continue;
                    }

                    if (best == null || IsNewerFact(entry, best))
                    {
                        best = entry;
                    }
                }
            }

            if (best != null)
            {
                return best;
            }

            if (!context.Projection.TryGetKnownFacts(target, out IReadOnlyCollection<EntityId> knownFacts))
            {
                return null;
            }

            foreach (EntityId factId in knownFacts)
            {
                if (!context.Projection.Facts.TryGetValue(factId, out FactEntry entry)
                    || !(entry.Key is ParsedFactKey.EconomyRecordKey)
                    || (maxDeclaredRevision.HasValue && entry.DeclaredAtRevision > maxDeclaredRevision.Value)
                    || !(entry.Standing is FactStandingView.CanonicalStanding || entry.Standing is FactStandingView.RuledStanding)
                    || !ParsedFactKey.TryParseEconomyTargetTag(entry.Label, out SubjectId tagged)
                    || tagged != target)
                {
                    continue;
                }

                if (best == null || IsNewerFact(entry, best))
                {
                    best = entry;
                }
            }

            return best;
        }

        private static bool IsNewerFact(FactEntry candidate, FactEntry currentBest)
        {
            int revCmp = candidate.DeclaredAtRevision.CompareTo(currentBest.DeclaredAtRevision);
            return revCmp > 0 || (revCmp == 0 && candidate.Id.CompareTo(currentBest.Id) < 0);
        }

        private static SubjectId? FindSubjectPressureAggressor(SubjectId target, SiftPatternContext context)
        {
            if (!context.Projection.TryGetSubjectPressure(target, out IReadOnlyDictionary<PressureSourceKey, uint> pressures))
            {
                return null;
            }

            SubjectId? best = null;
            uint bestMag = 0;
            foreach (KeyValuePair<PressureSourceKey, uint> kvp in pressures)
            {
                if (kvp.Key.Kind != PressureSourceKind.Subject || kvp.Value == 0)
                {
                    continue;
                }

                var candidate = new SubjectId(kvp.Key.PrimaryId);
                if (candidate == target)
                {
                    continue;
                }

                if (!best.HasValue || kvp.Value > bestMag || (kvp.Value == bestMag && candidate.CompareTo(best.Value) < 0))
                {
                    best = candidate;
                    bestMag = kvp.Value;
                }
            }

            return best;
        }
    }

    public sealed class DiscretionOrCapabilityStreakPattern : ISiftPattern
    {
        public PatternId Id => StarterPatternIds.DiscretionOrCapabilityStreak;
        public uint Version => 1u;
        public uint BaseWeight => 700u;

        public void ProcessCommit(CommitDelta commit, SiftPatternContext context)
        {
            if (commit.Revision <= context.Projection.BaselineRevision)
            {
                return;
            }

            if (!(commit.Effect is CommitEffect.PatchAdmittedEffect admitted))
            {
                return;
            }

            IReadOnlyList<ResolvedFact> facts = admitted.Resolved.Facts;
            if (facts.Count == 0)
            {
                return;
            }

            int threshold = context.Options.ReputationStreakThreshold;
            var checkedKeys = new HashSet<(SubjectId Subject, ReputationAspect Aspect)>();

            for (int i = 0; i < facts.Count; i++)
            {
                ResolvedFact f = facts[i];
                if (!f.ImportKey.HasValue)
                {
                    continue;
                }

                if (!ParsedFactKey.TryParse(f.ImportKey.Value, out ParsedFactKey parsed)
                    || !(parsed is ParsedFactKey.ReputationKey rep))
                {
                    continue;
                }

                if (!checkedKeys.Add((rep.Subject, rep.Aspect)))
                {
                    continue;
                }

                IReadOnlyList<ReputationEventEntry> events = context.Projection.GetReputationEvents(rep.Subject, rep.Aspect);
                if (events.Count < threshold)
                {
                    continue;
                }

                // Only fire on the exact commit that crosses the streak threshold so evicted
                // streak threads can never resurrect as zombies when MaxCompletedThreads < MaxEmittedKeys.
                if (events[threshold - 1].DeclaredAtRevision != commit.Revision)
                {
                    continue;
                }

                string dedupKey = $"rep_streak|{rep.Subject.Value:D}|{(int)rep.Aspect}";
                if (context.HasEmitted(dedupKey))
                {
                    continue;
                }

                int boundCount = Math.Min(threshold, 3);
                ulong anchorRevision = events[0].DeclaredAtRevision;
                var revs = new SortedSet<ulong> { commit.Revision };
                var bindingEntries = new List<ThreadBindingEntry>
                {
                    new ThreadBindingEntry(SiftRole.Subject, RoleValue.Subject(rep.Subject)),
                    new ThreadBindingEntry(SiftRole.Aspect, RoleValue.Aspect(rep.Aspect)),
                };
                var observable = new List<ObservableClause>(boundCount);

                for (int k = 0; k < boundCount; k++)
                {
                    ReputationEventEntry ev = events[k];
                    revs.Add(ev.DeclaredAtRevision);
                    observable.Add(ObservableClause.FactKnown(ev.FactId));
                    if (k == 0) bindingEntries.Add(new ThreadBindingEntry(SiftRole.EvidenceFact1, RoleValue.Entity(ev.FactId)));
                    else if (k == 1) bindingEntries.Add(new ThreadBindingEntry(SiftRole.EvidenceFact2, RoleValue.Entity(ev.FactId)));
                    else if (k == 2) bindingEntries.Add(new ThreadBindingEntry(SiftRole.EvidenceFact3, RoleValue.Entity(ev.FactId)));
                }

                context.CompleteThread(
                    Id,
                    Version,
                    BaseWeight,
                    anchorRevision,
                    commit.Revision,
                    revs,
                    new ThreadBindings(bindingEntries),
                    observable,
                    specificity: boundCount,
                    bonusScore: 0u,
                    dedupKey);
            }
        }
    }
}
