using System;
using System.Collections.Generic;
using System.Text;

namespace Aetheria.Aetherlight.Sifter
{
    public sealed class AetherlightDeltaSifter
    {
        private readonly ISiftPattern[] _patterns;
        private readonly SiftProjection _projection;
        private readonly SiftPatternContext _context;
        private readonly Dictionary<PatternId, uint> _patternCounts = new Dictionary<PatternId, uint>();
        private readonly LinkedList<PatternId> _patternCountOrder = new LinkedList<PatternId>();
        private readonly Dictionary<PatternId, LinkedListNode<PatternId>> _patternCountNodes =
            new Dictionary<PatternId, LinkedListNode<PatternId>>();
        private readonly Dictionary<string, uint> _signatureCounts = new Dictionary<string, uint>(StringComparer.Ordinal);
        private readonly LinkedList<string> _signatureCountOrder = new LinkedList<string>();
        private readonly Dictionary<string, LinkedListNode<string>> _signatureCountNodes =
            new Dictionary<string, LinkedListNode<string>>(StringComparer.Ordinal);
        private readonly HashSet<string> _emittedKeys = new HashSet<string>(StringComparer.Ordinal);
        private readonly Queue<string> _emittedKeyOrder = new Queue<string>();
        private readonly List<DetectedArc> _completedThreads = new List<DetectedArc>();
        private readonly HashSet<ThreadId> _completedThreadIds = new HashSet<ThreadId>();
        private IReadOnlyList<DetectedArc> _rankedCache = Array.Empty<DetectedArc>();
        private bool _rankedDirty;

        private WorldId? _worldId;
        private ulong _nextRevision;
        private long _completedTotal;
        private long _evictedThreads;
        private long _processedCommits;

        public SifterOptions Options { get; }
        public SiftProjection Projection => _projection;
        public WorldId WorldId => _worldId ?? WorldId.Empty;
        public bool HasWorld => _worldId.HasValue;
        public ulong NextRevision => _nextRevision;
        public IReadOnlyDictionary<PatternId, uint> PatternCounts => _patternCounts;
        public IReadOnlyDictionary<string, uint> SignatureCounts => _signatureCounts;
        internal int EmittedKeyCount => _emittedKeys.Count;

        public SifterDiagnostics Diagnostics => new SifterDiagnostics(
            _context.LivePartials,
            _context.EvictedPartials,
            _context.ExpiredPartials,
            _completedTotal,
            _evictedThreads,
            _completedThreads.Count,
            _processedCommits);

        public AetherlightDeltaSifter(IReadOnlyList<ISiftPattern> patterns, SifterOptions options = null)
        {
            if (patterns == null) throw new ArgumentNullException(nameof(patterns));

            var copy = new ISiftPattern[patterns.Count];
            var seenIds = new HashSet<PatternId>();
            for (int i = 0; i < patterns.Count; i++)
            {
                ISiftPattern p = patterns[i] ?? throw new ArgumentNullException(nameof(patterns), "Pattern element cannot be null.");
                if (!seenIds.Add(p.Id))
                {
                    throw new ArgumentException($"Duplicate PatternId '{p.Id}'.", nameof(patterns));
                }
                copy[i] = p;
            }

            _patterns = copy;
            Options = options ?? new SifterOptions();
            _projection = new SiftProjection(Options.MaxRetainedFacts);
            _context = new SiftPatternContext(
                _projection,
                Options,
                HasEmittedInternal,
                MarkEmittedInternal,
                CompleteThreadInternal);
        }

        public void Reset()
        {
            _worldId = null;
            _nextRevision = 0UL;
            _completedTotal = 0L;
            _evictedThreads = 0L;
            _processedCommits = 0L;
            _projection.Clear();
            _context.Reset();
            _patternCounts.Clear();
            _patternCountOrder.Clear();
            _patternCountNodes.Clear();
            _signatureCounts.Clear();
            _signatureCountOrder.Clear();
            _signatureCountNodes.Clear();
            _emittedKeys.Clear();
            _emittedKeyOrder.Clear();
            _completedThreads.Clear();
            _completedThreadIds.Clear();
            _rankedCache = Array.Empty<DetectedArc>();
            _rankedDirty = false;
        }

        public void Drain(AetherlightSystemBridge bridge, uint maxCommits = 256)
        {
            if (bridge == null) throw new ArgumentNullException(nameof(bridge));

            HeadSnapshot head = bridge.Observer.GetHead();
            if (_worldId.HasValue && head.WorldId != _worldId.Value)
            {
                throw new InvalidOperationException(
                    $"WorldId mismatch: sifter is pinned to '{_worldId.Value}', bridge head is '{head.WorldId}'.");
            }

            while (true)
            {
                DeltaBatch batch = bridge.PullDeltas(_nextRevision, maxCommits);
                if (batch.Commits.Count == 0)
                {
                    break;
                }

                for (int i = 0; i < batch.Commits.Count; i++)
                {
                    Fold(batch.Commits[i]);
                }

                if (!batch.HasMore)
                {
                    break;
                }
            }
        }

        public void Rebuild(AetherlightSystemBridge bridge, uint maxCommits = 256)
        {
            if (bridge == null) throw new ArgumentNullException(nameof(bridge));
            Reset();
            Drain(bridge, maxCommits);
        }

        public void Fold(CommitDelta delta)
        {
            if (delta == null) throw new ArgumentNullException(nameof(delta));

            if (!_worldId.HasValue)
            {
                _worldId = delta.WorldId;
                if (delta.Effect is CommitEffect.WorldCreatedEffect)
                {
                    _nextRevision = delta.Revision;
                }
            }
            else if (_worldId.Value != delta.WorldId)
            {
                throw new InvalidOperationException(
                    $"WorldId mismatch: sifter is pinned to '{_worldId.Value}', delta is '{delta.WorldId}'.");
            }

            if (delta.Revision != _nextRevision)
            {
                throw new InvalidOperationException(
                    $"Revision mismatch: expected {_nextRevision}, got {delta.Revision}.");
            }

            List<CommitOpTransition> transitions = _projection.ApplyCommit(delta);
            _context.SetCommitTransitions(transitions);

            try
            {
                if (delta.Revision > _projection.BaselineRevision && !(delta.Effect is CommitEffect.WorldCreatedEffect))
                {
                    for (int i = 0; i < _patterns.Length; i++)
                    {
                        _patterns[i].ProcessCommit(delta, _context);
                    }

                    _context.PruneExpired(delta.Revision);
                }
            }
            finally
            {
                _context.SetCommitTransitions(Array.Empty<CommitOpTransition>());
            }

            _nextRevision++;
            _processedCommits++;
        }

        public IReadOnlyList<DetectedArc> GetRankedThreads()
        {
            if (_completedThreads.Count == 0)
            {
                return Array.Empty<DetectedArc>();
            }

            if (_rankedDirty)
            {
                var ranked = new DetectedArc[_completedThreads.Count];
                _completedThreads.CopyTo(ranked, 0);
                Array.Sort(ranked, CompareRankedOrder);
                _rankedCache = Array.AsReadOnly(ranked);
                _rankedDirty = false;
            }

            return _rankedCache;
        }

        public IReadOnlyList<DetectedArc> GetObservableThreads(
            ObserverSnapshot snap,
            Confidence minConfidence = Confidence.Believed)
        {
            if (snap == null) throw new ArgumentNullException(nameof(snap));

            if (_worldId.HasValue && snap.WorldId != _worldId.Value)
            {
                throw new InvalidOperationException(
                    $"WorldId mismatch: sifter is pinned to '{_worldId.Value}', snapshot is '{snap.WorldId}'.");
            }

            IReadOnlyList<DetectedArc> ranked = GetRankedThreads();
            if (ranked.Count == 0 || snap.Retired)
            {
                return Array.Empty<DetectedArc>();
            }

            var index = new ObserverSnapshotIndex(snap);
            var visible = new List<DetectedArc>(ranked.Count);
            for (int i = 0; i < ranked.Count; i++)
            {
                DetectedArc arc = ranked[i];
                if (snap.Revision < arc.CompletedAtRevision)
                {
                    continue;
                }

                if (arc.IsObservableBy(snap, index, minConfidence))
                {
                    visible.Add(arc);
                }
            }

            return visible;
        }

        public IReadOnlyList<DetectedArc> GetObservableThreads(
            AetherlightObserverView observerView,
            SubjectId actor,
            Confidence minConfidence = Confidence.Believed)
        {
            if (observerView == null) throw new ArgumentNullException(nameof(observerView));
            ObserverSnapshot snap = observerView.GetKnowledge(actor);
            return GetObservableThreads(snap, minConfidence);
        }

        public SifterSnapshot CaptureSnapshot()
        {
            return new SifterSnapshot(WorldId, _nextRevision, GetRankedThreads(), Diagnostics);
        }

        public static string BuildSignatureKey(PatternId patternId, ThreadBindings bindings)
        {
            if (bindings == null) throw new ArgumentNullException(nameof(bindings));

            var sb = new StringBuilder(patternId.Value.Length + 64);
            sb.Append(patternId.Value);
            sb.Append('|');

            bool first = true;
            IReadOnlyList<ThreadBindingEntry> entries = bindings.Entries;
            for (int i = 0; i < entries.Count; i++)
            {
                if (entries[i].Value.TryGetSubject(out SubjectId subjectId))
                {
                    if (!first)
                    {
                        sb.Append(',');
                    }
                    first = false;
                    sb.Append(entries[i].Role.ToString());
                    sb.Append('=');
                    sb.Append(subjectId.Value.ToString("D"));
                }
            }

            return sb.ToString();
        }

        private bool HasEmittedInternal(string dedupKey)
        {
            return _emittedKeys.Contains(dedupKey);
        }

        private void MarkEmittedInternal(string dedupKey)
        {
            if (_emittedKeys.Add(dedupKey))
            {
                _emittedKeyOrder.Enqueue(dedupKey);
                while (_emittedKeys.Count > Options.MaxEmittedKeys && _emittedKeyOrder.Count > 0)
                {
                    string oldest = _emittedKeyOrder.Dequeue();
                    _emittedKeys.Remove(oldest);
                }
            }
        }

        private uint IncrementPatternCount(PatternId patternId)
        {
            uint next = _patternCounts.TryGetValue(patternId, out uint prev)
                ? (prev == uint.MaxValue ? uint.MaxValue : prev + 1u)
                : 1u;
            _patternCounts[patternId] = next;

            if (_patternCountNodes.TryGetValue(patternId, out LinkedListNode<PatternId> existingNode))
            {
                _patternCountOrder.Remove(existingNode);
                _patternCountOrder.AddLast(existingNode);
            }
            else
            {
                LinkedListNode<PatternId> node = _patternCountOrder.AddLast(patternId);
                _patternCountNodes[patternId] = node;
                while (_patternCounts.Count > Options.MaxPatternCounts && _patternCountOrder.First != null)
                {
                    PatternId oldest = _patternCountOrder.First.Value;
                    _patternCountOrder.RemoveFirst();
                    _patternCountNodes.Remove(oldest);
                    _patternCounts.Remove(oldest);
                }
            }

            return next;
        }

        private uint IncrementSignatureCount(string sigKey)
        {
            uint next = _signatureCounts.TryGetValue(sigKey, out uint prev)
                ? (prev == uint.MaxValue ? uint.MaxValue : prev + 1u)
                : 1u;
            _signatureCounts[sigKey] = next;

            if (_signatureCountNodes.TryGetValue(sigKey, out LinkedListNode<string> existingNode))
            {
                _signatureCountOrder.Remove(existingNode);
                _signatureCountOrder.AddLast(existingNode);
            }
            else
            {
                LinkedListNode<string> node = _signatureCountOrder.AddLast(sigKey);
                _signatureCountNodes[sigKey] = node;
                while (_signatureCounts.Count > Options.MaxSignatureCounts && _signatureCountOrder.First != null)
                {
                    string oldest = _signatureCountOrder.First.Value;
                    _signatureCountOrder.RemoveFirst();
                    _signatureCountNodes.Remove(oldest);
                    _signatureCounts.Remove(oldest);
                }
            }

            return next;
        }

        private DetectedArc CompleteThreadInternal(
            PatternId patternId,
            uint patternVersion,
            uint baseWeight,
            ulong anchorRevision,
            ulong completedAtRevision,
            IEnumerable<ulong> supportingRevisions,
            ThreadBindings bindings,
            IReadOnlyList<ObservableClause> observableRequirements,
            int specificity,
            uint bonusScore,
            string dedupKey)
        {
            if (string.IsNullOrEmpty(dedupKey))
            {
                throw new ArgumentException("Dedup key cannot be null or empty.", nameof(dedupKey));
            }

            if (_emittedKeys.Contains(dedupKey))
            {
                return null;
            }

            ThreadBindings effectiveBindings = bindings ?? ThreadBindings.Empty;
            ThreadId threadId = ThreadIdHasher.Compute(patternId, patternVersion, effectiveBindings, anchorRevision);
            if (_completedThreadIds.Contains(threadId))
            {
                MarkEmittedInternal(dedupKey);
                return null;
            }

            MarkEmittedInternal(dedupKey);

            // Increment occurrence counts BEFORE dividing so the 1st occurrence gets full weight / 1.
            uint patCount = IncrementPatternCount(patternId);

            string sigKey = BuildSignatureKey(patternId, effectiveBindings);
            uint sigCount = IncrementSignatureCount(sigKey);

            uint patternTerm = baseWeight / patCount;
            uint sigTerm = 500u / sigCount;
            ulong specScaled = specificity <= 0 ? 0UL : (ulong)specificity * 100UL;
            uint specTerm = specScaled >= uint.MaxValue ? uint.MaxValue : (uint)specScaled;
            ulong total = (ulong)patternTerm + sigTerm + specTerm + bonusScore;
            uint salienceStu = total >= uint.MaxValue ? uint.MaxValue : (uint)total;

            var revSet = new SortedSet<ulong>();
            if (supportingRevisions != null)
            {
                foreach (ulong r in supportingRevisions)
                {
                    revSet.Add(r);
                }
            }
            revSet.Add(completedAtRevision);
            var sortedRevs = new ulong[revSet.Count];
            revSet.CopyTo(sortedRevs, 0);

            var arc = new DetectedArc(
                WorldId,
                threadId,
                patternId,
                patternVersion,
                salienceStu,
                specificity,
                anchorRevision,
                completedAtRevision,
                sortedRevs,
                effectiveBindings,
                observableRequirements);

            _completedThreads.Add(arc);
            _completedThreadIds.Add(threadId);
            _completedTotal++;
            _rankedDirty = true;

            while (_completedThreads.Count > Options.MaxCompletedThreads)
            {
                int victimIndex = FindEvictionVictimIndex();
                ThreadId evictedId = _completedThreads[victimIndex].ThreadId;
                _completedThreads.RemoveAt(victimIndex);
                _completedThreadIds.Remove(evictedId);
                _evictedThreads++;
            }

            return arc;
        }

        private int FindEvictionVictimIndex()
        {
            int bestIndex = 0;
            DetectedArc best = _completedThreads[0];
            for (int i = 1; i < _completedThreads.Count; i++)
            {
                DetectedArc candidate = _completedThreads[i];
                int revCmp = candidate.CompletedAtRevision.CompareTo(best.CompletedAtRevision);
                if (revCmp < 0 || (revCmp == 0 && candidate.ThreadId.CompareTo(best.ThreadId) < 0))
                {
                    best = candidate;
                    bestIndex = i;
                }
            }

            return bestIndex;
        }

        private static int CompareRankedOrder(DetectedArc a, DetectedArc b)
        {
            int cmp = b.SalienceStu.CompareTo(a.SalienceStu);
            if (cmp != 0) return cmp;
            cmp = b.Specificity.CompareTo(a.Specificity);
            if (cmp != 0) return cmp;
            cmp = b.CompletedAtRevision.CompareTo(a.CompletedAtRevision);
            if (cmp != 0) return cmp;
            return a.ThreadId.CompareTo(b.ThreadId);
        }
    }
}
