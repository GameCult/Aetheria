using System;
using System.Collections.Generic;
using System.Text;
using Aetheria.Aetherlight;
using Aetheria.Aetherlight.Sifter;

namespace Aetheria.Aetherlight.Weaver
{
    internal enum TemplateSegmentKind
    {
        Literal = 0,
        RoleValue = 1,
        FactStatement = 2,
        CommitmentStatement = 3,
    }

    internal readonly struct TemplateSegment
    {
        public TemplateSegmentKind Kind { get; }
        public string Literal { get; }
        public SiftRole Role { get; }

        private TemplateSegment(TemplateSegmentKind kind, string literal, SiftRole role)
        {
            Kind = kind;
            Literal = literal;
            Role = role;
        }

        public static TemplateSegment FromLiteral(string literal) =>
            new TemplateSegment(TemplateSegmentKind.Literal, literal, default);

        public static TemplateSegment FromRole(SiftRole role) =>
            new TemplateSegment(TemplateSegmentKind.RoleValue, null, role);

        public static TemplateSegment FromFactStatement() =>
            new TemplateSegment(TemplateSegmentKind.FactStatement, null, SiftRole.Fact);

        public static TemplateSegment FromCommitmentStatement() =>
            new TemplateSegment(TemplateSegmentKind.CommitmentStatement, null, SiftRole.Commitment);
    }

    internal sealed class ParsedTemplate
    {
        public TemplateSegment[] Segments { get; }

        public ParsedTemplate(TemplateSegment[] segments)
        {
            Segments = segments;
        }
    }

    internal static class StoryletTemplateFormatter
    {
        private static readonly string[] CommitmentAdjectives =
        {
            "amber", "iron", "north", "harbor", "silver", "beacon", "cobalt", "berth",
            "keel", "foundry", "copper", "transit", "anchor", "quayside", "relay", "timber",
        };

        private static readonly string[] CommitmentNouns =
        {
            "charter", "docket", "tally", "ledger", "voucher", "manifest", "covenant", "bond",
            "draft", "note", "bill", "dispatch", "warrant", "scroll", "folio", "clearance",
        };

        private static readonly IReadOnlyDictionary<string, SiftRole> TokenToRole =
            new Dictionary<string, SiftRole>(StringComparer.Ordinal)
            {
                ["leaker"] = SiftRole.Leaker,
                ["victim"] = SiftRole.Victim,
                ["employer"] = SiftRole.Employer,
                ["office"] = SiftRole.Office,
                ["fact"] = SiftRole.Fact,
                ["lost_target"] = SiftRole.LostTarget,
                ["holder"] = SiftRole.Holder,
                ["implicated"] = SiftRole.Implicated,
                ["debtor"] = SiftRole.Debtor,
                ["creditor"] = SiftRole.Creditor,
                ["commitment"] = SiftRole.Commitment,
                ["target"] = SiftRole.Target,
                ["aggressor"] = SiftRole.Aggressor,
                ["installation"] = SiftRole.Installation,
                ["subject"] = SiftRole.Subject,
                ["aspect"] = SiftRole.Aspect,
                ["evidence_fact_1"] = SiftRole.EvidenceFact1,
                ["evidence_fact_2"] = SiftRole.EvidenceFact2,
                ["evidence_fact_3"] = SiftRole.EvidenceFact3,
            };

        internal static ParsedTemplate ParseAndValidate(
            string template,
            IReadOnlyDictionary<SiftRole, RoleValueKind?> requiredRoles,
            string fieldName)
        {
            if (template == null)
            {
                throw new ArgumentException($"{fieldName} cannot be null.", fieldName);
            }

            if (string.IsNullOrWhiteSpace(template))
            {
                throw new ArgumentException($"{fieldName} cannot be empty or whitespace.", fieldName);
            }

            if (!string.Equals(template, template.Trim(), StringComparison.Ordinal))
            {
                throw new ArgumentException($"{fieldName} must be trimmed.", fieldName);
            }

            var segments = new List<TemplateSegment>();
            var literal = new StringBuilder();
            int len = template.Length;

            for (int i = 0; i < len; i++)
            {
                char c = template[i];
                if (c == '{')
                {
                    if (i + 1 < len && template[i + 1] == '{')
                    {
                        literal.Append('{');
                        i++;
                        continue;
                    }

                    int closeIndex = -1;
                    for (int j = i + 1; j < len; j++)
                    {
                        char inner = template[j];
                        if (inner == '{')
                        {
                            throw new ArgumentException(
                                $"{fieldName} contains nested '{{' inside placeholder.",
                                fieldName);
                        }

                        if (inner == '}')
                        {
                            closeIndex = j;
                            break;
                        }
                    }

                    if (closeIndex < 0)
                    {
                        throw new ArgumentException($"{fieldName} contains unclosed '{{'.", fieldName);
                    }

                    string token = template.Substring(i + 1, closeIndex - i - 1);
                    if (token.Length == 0)
                    {
                        throw new ArgumentException($"{fieldName} contains empty placeholder '{{}}'.", fieldName);
                    }

                    if (literal.Length > 0)
                    {
                        segments.Add(TemplateSegment.FromLiteral(literal.ToString()));
                        literal.Clear();
                    }

                    if (string.Equals(token, "fact_statement", StringComparison.Ordinal))
                    {
                        if (!requiredRoles.TryGetValue(SiftRole.Fact, out RoleValueKind? factKind)
                            || factKind != RoleValueKind.Entity)
                        {
                            throw new ArgumentException(
                                $"{fieldName} uses '{{fact_statement}}' without RequiredRoles containing (SiftRole.Fact, RoleValueKind.Entity).",
                                fieldName);
                        }

                        segments.Add(TemplateSegment.FromFactStatement());
                    }
                    else if (string.Equals(token, "commitment_statement", StringComparison.Ordinal))
                    {
                        if (!requiredRoles.TryGetValue(SiftRole.Commitment, out RoleValueKind? commitKind)
                            || commitKind != RoleValueKind.Commitment)
                        {
                            throw new ArgumentException(
                                $"{fieldName} uses '{{commitment_statement}}' without RequiredRoles containing (SiftRole.Commitment, RoleValueKind.Commitment).",
                                fieldName);
                        }

                        segments.Add(TemplateSegment.FromCommitmentStatement());
                    }
                    else if (TokenToRole.TryGetValue(token, out SiftRole role))
                    {
                        if (!requiredRoles.ContainsKey(role))
                        {
                            throw new ArgumentException(
                                $"{fieldName} references undeclared role token '{{{token}}}'.",
                                fieldName);
                        }

                        segments.Add(TemplateSegment.FromRole(role));
                    }
                    else
                    {
                        throw new ArgumentException(
                            $"{fieldName} references unknown or malformed placeholder token '{{{token}}}'.",
                            fieldName);
                    }

                    i = closeIndex;
                }
                else if (c == '}')
                {
                    if (i + 1 < len && template[i + 1] == '}')
                    {
                        literal.Append('}');
                        i++;
                        continue;
                    }

                    throw new ArgumentException($"{fieldName} contains lone '}}'.", fieldName);
                }
                else
                {
                    literal.Append(c);
                }
            }

            if (literal.Length > 0)
            {
                segments.Add(TemplateSegment.FromLiteral(literal.ToString()));
            }

            return new ParsedTemplate(segments.ToArray());
        }

        internal static bool TryRender(
            ParsedTemplate parsed,
            ThreadBindings bindings,
            ObserverSnapshot snap,
            WeaverContext context,
            out string rendered)
        {
            var sb = new StringBuilder();
            TemplateSegment[] segments = parsed.Segments;

            for (int i = 0; i < segments.Length; i++)
            {
                TemplateSegment seg = segments[i];
                switch (seg.Kind)
                {
                    case TemplateSegmentKind.Literal:
                        sb.Append(seg.Literal);
                        break;

                    case TemplateSegmentKind.RoleValue:
                        if (!bindings.TryGetValue(seg.Role, out RoleValue rv))
                        {
                            rendered = null;
                            return false;
                        }

                        sb.Append(FormatRoleValue(rv, snap, context));
                        break;

                    case TemplateSegmentKind.FactStatement:
                        if (!TryLookupFactStatement(bindings, snap, context.MinConfidence, out string factText))
                        {
                            rendered = null;
                            return false;
                        }

                        sb.Append(NormalizeInterpolatedSentence(factText, segments, i));
                        break;

                    case TemplateSegmentKind.CommitmentStatement:
                        if (!TryLookupCommitmentStatement(bindings, snap, out string commitText))
                        {
                            rendered = null;
                            return false;
                        }

                        sb.Append(NormalizeInterpolatedSentence(commitText, segments, i));
                        break;

                    default:
                        rendered = null;
                        return false;
                }
            }

            rendered = sb.ToString();
            return true;
        }

        private static string FormatRoleValue(
            RoleValue rv,
            ObserverSnapshot snap,
            WeaverContext context)
        {
            if (rv.TryGetSubject(out SubjectId sid))
            {
                if (context.SubjectDisplayNames.TryGetValue(sid, out string customName) && customName != null)
                {
                    return customName;
                }

                if (sid == snap.SubjectId && !string.IsNullOrWhiteSpace(snap.Label))
                {
                    return snap.Label;
                }

                return "subj:" + sid.Value.ToString("N").Substring(0, 8);
            }

            if (rv.TryGetEntity(out EntityId eid))
            {
                if (context.EntityDisplayNames.TryGetValue(eid, out string customName) && customName != null)
                {
                    return customName;
                }

                return "ent:" + eid.Value.ToString("N").Substring(0, 8);
            }

            if (rv.TryGetEdge(out EdgeId edgeId))
            {
                return "edge:" + edgeId.Value.ToString("N").Substring(0, 8);
            }

            if (rv.TryGetOffice(out OfficeName office))
            {
                return string.IsNullOrEmpty(office.Value) ? "unknown office" : office.Value.Replace('_', ' ');
            }

            if (rv.TryGetCommitment(out CommitmentKey ck))
            {
                return FormatReadableCommitment(ck);
            }

            if (rv.TryGetAspect(out ReputationAspect aspect))
            {
                return aspect == ReputationAspect.Capability ? "capability" : "discretion";
            }

            return string.Empty;
        }

        private static string FormatReadableCommitment(CommitmentKey ck)
        {
            byte[] guidBytes = ck.Command.Value.ToByteArray();
            uint adjIdx = (uint)(guidBytes[0] ^ guidBytes[2] ^ guidBytes[4] ^ guidBytes[6]) & 0x0Fu;
            uint nounIdx = (uint)(guidBytes[1] ^ guidBytes[3] ^ guidBytes[5] ^ guidBytes[7] ^ (int)ck.Index) & 0x0Fu;
            string phrase = $"{CommitmentAdjectives[adjIdx]} {CommitmentNouns[nounIdx]}";
            return ck.Index == 0u ? phrase : $"{phrase} #{ck.Index + 1}";
        }

        private static string NormalizeInterpolatedSentence(
            string text,
            IReadOnlyList<TemplateSegment> segments,
            int index)
        {
            if (index + 1 < segments.Count && segments[index + 1].Kind == TemplateSegmentKind.Literal)
            {
                string next = segments[index + 1].Literal;
                if (!string.IsNullOrEmpty(next) &&
                    (next[0] == '.' || next.StartsWith(").", StringComparison.Ordinal)))
                {
                    return text.TrimEnd('.');
                }
            }

            return text;
        }

        private static bool TryLookupFactStatement(
            ThreadBindings bindings,
            ObserverSnapshot snap,
            Confidence minConfidence,
            out string statementText)
        {
            if (!bindings.TryGetEntity(SiftRole.Fact, out EntityId factId))
            {
                statementText = null;
                return false;
            }

            IReadOnlyList<KnowledgeView> known = snap.Knowledge;
            for (int i = 0; i < known.Count; i++)
            {
                KnowledgeView k = known[i];
                if (k.Fact == factId && k.Confidence >= minConfidence)
                {
                    string text = k.Statement.Value;
                    if (string.IsNullOrWhiteSpace(text))
                    {
                        statementText = null;
                        return false;
                    }

                    statementText = text;
                    return true;
                }
            }

            statementText = null;
            return false;
        }

        private static bool TryLookupCommitmentStatement(
            ThreadBindings bindings,
            ObserverSnapshot snap,
            out string statementText)
        {
            if (!bindings.TryGetCommitment(SiftRole.Commitment, out CommitmentKey ck))
            {
                statementText = null;
                return false;
            }

            IReadOnlyList<CommitmentView> owed = snap.CommitmentsOwedBySelf;
            for (int i = 0; i < owed.Count; i++)
            {
                if (owed[i].Key == ck)
                {
                    string text = owed[i].Statement.Value;
                    if (string.IsNullOrWhiteSpace(text))
                    {
                        statementText = null;
                        return false;
                    }

                    statementText = text;
                    return true;
                }
            }

            IReadOnlyList<FavorView> favors = snap.FavorsOwedToSelf;
            for (int i = 0; i < favors.Count; i++)
            {
                if (favors[i].Key == ck)
                {
                    string text = favors[i].Statement.Value;
                    if (string.IsNullOrWhiteSpace(text))
                    {
                        statementText = null;
                        return false;
                    }

                    statementText = text;
                    return true;
                }
            }

            statementText = null;
            return false;
        }
    }

    internal sealed class CompiledActionSpec
    {
        public StoryletActionSpec Spec { get; }
        public ParsedTemplate LabelTemplate { get; }
        public ParsedTemplate SpeechTemplate { get; }

        public CompiledActionSpec(
            StoryletActionSpec spec,
            ParsedTemplate labelTemplate,
            ParsedTemplate speechTemplate)
        {
            Spec = spec;
            LabelTemplate = labelTemplate;
            SpeechTemplate = speechTemplate;
        }
    }

    internal sealed class CompiledStorylet
    {
        public StoryletDefinition Definition { get; }
        public ParsedTemplate TitleTemplate { get; }
        public ParsedTemplate BodyTemplate { get; }
        public CompiledActionSpec[] Actions { get; }

        public CompiledStorylet(
            StoryletDefinition definition,
            ParsedTemplate titleTemplate,
            ParsedTemplate bodyTemplate,
            CompiledActionSpec[] actions)
        {
            Definition = definition;
            TitleTemplate = titleTemplate;
            BodyTemplate = bodyTemplate;
            Actions = actions;
        }
    }

    public sealed class StoryletCatalog
    {
        private readonly struct PatternSurfaceKey : IEquatable<PatternSurfaceKey>
        {
            public PatternId PatternId { get; }
            public DeliverySurface Surface { get; }

            public PatternSurfaceKey(PatternId patternId, DeliverySurface surface)
            {
                PatternId = patternId;
                Surface = surface;
            }

            public bool Equals(PatternSurfaceKey other) =>
                PatternId.Equals(other.PatternId) && Surface == other.Surface;

            public override bool Equals(object obj) => obj is PatternSurfaceKey other && Equals(other);

            public override int GetHashCode()
            {
                var hc = new HashCode();
                hc.Add(PatternId.Value, StringComparer.Ordinal);
                hc.Add((int)Surface);
                return hc.ToHashCode();
            }
        }

        private readonly StoryletDefinition[] _definitions;
        private readonly Dictionary<StoryletId, StoryletDefinition> _byId;
        private readonly Dictionary<PatternSurfaceKey, StoryletDefinition[]> _byPatternSurface;
        private readonly Dictionary<PatternSurfaceKey, CompiledStorylet[]> _compiledByPatternSurface;

        public IReadOnlyList<StoryletDefinition> Definitions => _definitions;

        public StoryletCatalog(IEnumerable<StoryletDefinition> definitions)
        {
            if (definitions == null) throw new ArgumentNullException(nameof(definitions));

            var defList = new List<StoryletDefinition>();
            var byId = new Dictionary<StoryletId, StoryletDefinition>();
            var groupedDefs = new Dictionary<PatternSurfaceKey, List<StoryletDefinition>>();
            var groupedCompiled = new Dictionary<PatternSurfaceKey, List<CompiledStorylet>>();

            foreach (StoryletDefinition def in definitions)
            {
                if (def == null)
                {
                    throw new ArgumentException("StoryletDefinition element cannot be null.", nameof(definitions));
                }

                CompiledStorylet compiled = ValidateAndCompile(def);
                if (!byId.TryAdd(def.Id, def))
                {
                    throw new ArgumentException($"Duplicate StoryletId '{def.Id}'.", nameof(definitions));
                }

                defList.Add(def);

                var psKey = new PatternSurfaceKey(def.PatternId, def.Surface);
                if (!groupedDefs.TryGetValue(psKey, out List<StoryletDefinition> bucket))
                {
                    bucket = new List<StoryletDefinition>();
                    groupedDefs.Add(psKey, bucket);
                }
                bucket.Add(def);

                if (!groupedCompiled.TryGetValue(psKey, out List<CompiledStorylet> compiledBucket))
                {
                    compiledBucket = new List<CompiledStorylet>();
                    groupedCompiled.Add(psKey, compiledBucket);
                }
                compiledBucket.Add(compiled);
            }

            _definitions = defList.ToArray();
            _byId = byId;

            _byPatternSurface = new Dictionary<PatternSurfaceKey, StoryletDefinition[]>(groupedDefs.Count);
            foreach (KeyValuePair<PatternSurfaceKey, List<StoryletDefinition>> kvp in groupedDefs)
            {
                _byPatternSurface.Add(kvp.Key, kvp.Value.ToArray());
            }

            _compiledByPatternSurface = new Dictionary<PatternSurfaceKey, CompiledStorylet[]>(groupedCompiled.Count);
            foreach (KeyValuePair<PatternSurfaceKey, List<CompiledStorylet>> kvp in groupedCompiled)
            {
                _compiledByPatternSurface.Add(kvp.Key, kvp.Value.ToArray());
            }
        }

        public bool TryGetDefinition(StoryletId id, out StoryletDefinition definition) =>
            _byId.TryGetValue(id, out definition);

        public IReadOnlyList<StoryletDefinition> GetByPatternAndSurface(
            PatternId patternId,
            DeliverySurface surface)
        {
            if (!Enum.IsDefined(typeof(DeliverySurface), surface))
            {
                throw new ArgumentOutOfRangeException(nameof(surface));
            }

            return _byPatternSurface.TryGetValue(new PatternSurfaceKey(patternId, surface), out StoryletDefinition[] found)
                ? found
                : Array.Empty<StoryletDefinition>();
        }

        internal CompiledStorylet[] GetCompiledByPatternAndSurface(
            PatternId patternId,
            DeliverySurface surface)
        {
            return _compiledByPatternSurface.TryGetValue(new PatternSurfaceKey(patternId, surface), out CompiledStorylet[] found)
                ? found
                : Array.Empty<CompiledStorylet>();
        }

        private static bool IsCanonicalName(string name, int maxLength)
        {
            if (name == null || name.Length == 0 || name.Length > maxLength) return false;
            if (name[0] < 'a' || name[0] > 'z') return false;
            for (int i = 0; i < name.Length; i++)
            {
                char c = name[i];
                if (!((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_'))
                {
                    return false;
                }
            }

            return true;
        }

        private static CompiledStorylet ValidateAndCompile(StoryletDefinition def)
        {
            if (def.Id.IsEmpty || !IsCanonicalName(def.Id.Value, VerseGrammarValidation.VerbNameMaxLength))
            {
                throw new ArgumentException(
                    $"StoryletDefinition.Id must match ^[a-z][a-z0-9_]{{0,{VerseGrammarValidation.VerbNameMaxLength - 1}}}$.",
                    nameof(def));
            }

            if (string.IsNullOrWhiteSpace(def.PatternId.Value))
            {
                throw new ArgumentException("StoryletDefinition.PatternId cannot be empty.", nameof(def));
            }

            if (!Enum.IsDefined(typeof(DeliverySurface), def.Surface))
            {
                throw new ArgumentException($"Invalid DeliverySurface '{def.Surface}'.", nameof(def));
            }

            if (!Enum.IsDefined(typeof(FactionVoiceTag), def.Voice))
            {
                throw new ArgumentException($"Invalid FactionVoiceTag '{def.Voice}'.", nameof(def));
            }

            if (!Enum.IsDefined(typeof(StoryletRepeatability), def.Repeatability))
            {
                throw new ArgumentException($"Invalid StoryletRepeatability '{def.Repeatability}'.", nameof(def));
            }

            if (!Enum.IsDefined(typeof(SiftRole), def.AnchorRole))
            {
                throw new ArgumentException($"Invalid AnchorRole '{def.AnchorRole}'.", nameof(def));
            }

            var requiredRoles = new Dictionary<SiftRole, RoleValueKind?>();
            for (int i = 0; i < def.RequiredRoles.Count; i++)
            {
                RoleRequirement req = def.RequiredRoles[i];
                if (!Enum.IsDefined(typeof(SiftRole), req.Role))
                {
                    throw new ArgumentException($"Invalid SiftRole '{req.Role}' in RequiredRoles.", nameof(def));
                }

                if (req.ExpectedKind.HasValue)
                {
                    RoleValueKind kind = req.ExpectedKind.Value;
                    if (!Enum.IsDefined(typeof(RoleValueKind), kind) || kind == RoleValueKind.None)
                    {
                        throw new ArgumentException(
                            $"RoleRequirement '{req.Role}' ExpectedKind must be defined and not None.",
                            nameof(def));
                    }
                }

                if (!requiredRoles.TryAdd(req.Role, req.ExpectedKind))
                {
                    throw new ArgumentException(
                        $"Duplicate SiftRole '{req.Role}' in RequiredRoles for '{def.Id}'.",
                        nameof(def));
                }
            }

            if (!requiredRoles.TryGetValue(def.AnchorRole, out RoleValueKind? anchorKind)
                || anchorKind != RoleValueKind.Subject)
            {
                throw new ArgumentException(
                    $"AnchorRole '{def.AnchorRole}' must appear in RequiredRoles with ExpectedKind == RoleValueKind.Subject for '{def.Id}'.",
                    nameof(def));
            }

            if (def.RequiredAspect.HasValue)
            {
                if (!Enum.IsDefined(typeof(ReputationAspect), def.RequiredAspect.Value))
                {
                    throw new ArgumentException(
                        $"Invalid RequiredAspect '{def.RequiredAspect.Value}' for '{def.Id}'.",
                        nameof(def));
                }

                if (!requiredRoles.TryGetValue(SiftRole.Aspect, out RoleValueKind? aspectKind)
                    || aspectKind != RoleValueKind.Aspect)
                {
                    throw new ArgumentException(
                        $"StoryletDefinition '{def.Id}' with RequiredAspect must declare (SiftRole.Aspect, RoleValueKind.Aspect) in RequiredRoles.",
                        nameof(def));
                }
            }

            ParsedTemplate compiledTitle = StoryletTemplateFormatter.ParseAndValidate(
                def.TitleTemplate,
                requiredRoles,
                nameof(def.TitleTemplate));

            ParsedTemplate compiledBody = StoryletTemplateFormatter.ParseAndValidate(
                def.BodyTemplate,
                requiredRoles,
                nameof(def.BodyTemplate));

            var seenActionIds = new HashSet<string>(StringComparer.Ordinal);
            var compiledActions = new CompiledActionSpec[def.Actions.Count];

            for (int i = 0; i < def.Actions.Count; i++)
            {
                StoryletActionSpec action = def.Actions[i];
                if (action == null)
                {
                    throw new ArgumentException($"Action element at index {i} cannot be null for '{def.Id}'.", nameof(def));
                }

                if (!IsCanonicalName(action.ActionId, VerseGrammarValidation.VerbNameMaxLength))
                {
                    throw new ArgumentException(
                        $"ActionId must match ^[a-z][a-z0-9_]{{0,{VerseGrammarValidation.VerbNameMaxLength - 1}}}$ for '{def.Id}'.",
                        nameof(def));
                }

                if (!seenActionIds.Add(action.ActionId))
                {
                    throw new ArgumentException(
                        $"Duplicate ActionId '{action.ActionId}' in '{def.Id}'.",
                        nameof(def));
                }

                if (!IsCanonicalName(action.AffordanceKindName.Value, VerseGrammarValidation.VerbNameMaxLength))
                {
                    throw new ArgumentException(
                        $"AffordanceKindName must match ^[a-z][a-z0-9_]{{0,{VerseGrammarValidation.VerbNameMaxLength - 1}}}$ for '{def.Id}'.",
                        nameof(def));
                }

                if (action.ExpectedRenderPath.HasValue
                    && !Enum.IsDefined(typeof(VerseRenderPath), action.ExpectedRenderPath.Value))
                {
                    throw new ArgumentException(
                        $"Invalid ExpectedRenderPath '{action.ExpectedRenderPath.Value}' in action '{action.ActionId}' of '{def.Id}'.",
                        nameof(def));
                }

                ParsedTemplate compiledLabel = StoryletTemplateFormatter.ParseAndValidate(
                    action.LabelTemplate,
                    requiredRoles,
                    nameof(action.LabelTemplate));

                ParsedTemplate compiledSpeech = null;
                if (action.SpeechTemplate != null)
                {
                    compiledSpeech = StoryletTemplateFormatter.ParseAndValidate(
                        action.SpeechTemplate,
                        requiredRoles,
                        nameof(action.SpeechTemplate));
                }

                var seenTargetRoles = new HashSet<string>(StringComparer.Ordinal);
                for (int r = 0; r < action.RoleMap.Count; r++)
                {
                    RoleMapEntry map = action.RoleMap[r];
                    string roleName = map.AffordanceRole.Value;
                    if (!IsCanonicalName(roleName, VerseGrammarValidation.RoleNameMaxLength))
                    {
                        throw new ArgumentException(
                            $"AffordanceRole must match ^[a-z][a-z0-9_]{{0,{VerseGrammarValidation.RoleNameMaxLength - 1}}}$ in action '{action.ActionId}' of '{def.Id}'.",
                            nameof(def));
                    }

                    if (string.Equals(roleName, VerseGrammarValidation.ActorRole, StringComparison.Ordinal))
                    {
                        throw new ArgumentException(
                            $"AffordanceRole cannot be reserved role '{VerseGrammarValidation.ActorRole}' in action '{action.ActionId}' of '{def.Id}'.",
                            nameof(def));
                    }

                    if (!seenTargetRoles.Add(roleName))
                    {
                        throw new ArgumentException(
                            $"Duplicate AffordanceRole '{roleName}' in action '{action.ActionId}' of '{def.Id}'.",
                            nameof(def));
                    }

                    if (!Enum.IsDefined(typeof(SiftRole), map.SourceRole)
                        || !requiredRoles.TryGetValue(map.SourceRole, out RoleValueKind? sourceKind)
                        || !sourceKind.HasValue
                        || (sourceKind.Value != RoleValueKind.Subject
                            && sourceKind.Value != RoleValueKind.Entity
                            && sourceKind.Value != RoleValueKind.Edge))
                    {
                        throw new ArgumentException(
                            $"RoleMap SourceRole '{map.SourceRole}' in action '{action.ActionId}' of '{def.Id}' must be in RequiredRoles with ExpectedKind Subject, Entity, or Edge.",
                            nameof(def));
                    }
                }

                var seenSlots = new HashSet<uint>();
                for (int e = 0; e < action.ProposedEffects.Count; e++)
                {
                    ProposedEffect eff = action.ProposedEffects[e];
                    if (eff.Magnitude == null)
                    {
                        throw new ArgumentException(
                            $"ProposedEffect at index {e} has null Magnitude in action '{action.ActionId}' of '{def.Id}'.",
                            nameof(def));
                    }

                    if (!seenSlots.Add(eff.Slot))
                    {
                        throw new ArgumentException(
                            $"Duplicate ProposedEffect Slot {eff.Slot} in action '{action.ActionId}' of '{def.Id}'.",
                            nameof(def));
                    }
                }

                compiledActions[i] = new CompiledActionSpec(action, compiledLabel, compiledSpeech);
            }

            return new CompiledStorylet(def, compiledTitle, compiledBody, compiledActions);
        }
    }
}
