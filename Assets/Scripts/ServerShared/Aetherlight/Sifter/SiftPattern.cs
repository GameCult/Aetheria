using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Aetheria.Aetherlight.Sifter
{
    public interface ISiftPattern
    {
        PatternId Id { get; }
        uint Version { get; }
        uint BaseWeight { get; }
        void ProcessCommit(CommitDelta commit, SiftPatternContext context);
    }

    public sealed class PartialEntry
    {
        private readonly ulong[] _supportingRevisions;
        private readonly HashSet<string> _optionalSeen;

        public PatternId PatternId { get; }
        public string PartialKey { get; }
        public ulong AnchorRevision { get; }
        public ulong LastAdvancedRevision { get; }
        public int MatchedStages { get; }
        public int Specificity { get; }
        public uint BonusScore { get; }
        public ThreadBindings Bindings { get; }
        public IReadOnlyList<ulong> SupportingRevisions => _supportingRevisions;
        public IReadOnlyCollection<string> OptionalSeen => _optionalSeen;

        public PartialEntry(
            PatternId patternId,
            string partialKey,
            ulong anchorRevision,
            ulong lastAdvancedRevision,
            int matchedStages,
            int specificity,
            uint bonusScore,
            ThreadBindings bindings,
            IEnumerable<ulong> supportingRevisions = null,
            IEnumerable<string> optionalSeen = null)
        {
            if (string.IsNullOrEmpty(partialKey))
            {
                throw new ArgumentException("PartialKey cannot be null or empty.", nameof(partialKey));
            }

            PatternId = patternId;
            PartialKey = partialKey;
            AnchorRevision = anchorRevision;
            LastAdvancedRevision = lastAdvancedRevision;
            MatchedStages = matchedStages;
            Specificity = specificity;
            BonusScore = bonusScore;
            Bindings = bindings ?? ThreadBindings.Empty;

            var revSet = new SortedSet<ulong>();
            if (supportingRevisions != null)
            {
                foreach (ulong rev in supportingRevisions)
                {
                    revSet.Add(rev);
                }
            }
            _supportingRevisions = new ulong[revSet.Count];
            revSet.CopyTo(_supportingRevisions, 0);

            _optionalSeen = new HashSet<string>(StringComparer.Ordinal);
            if (optionalSeen != null)
            {
                foreach (string tag in optionalSeen)
                {
                    if (tag != null)
                    {
                        _optionalSeen.Add(tag);
                    }
                }
            }
        }

        public bool HasOptionalSeen(string tag)
        {
            return tag != null && _optionalSeen.Contains(tag);
        }
    }

    public static class ThreadIdHasher
    {
        public static ThreadId Compute(
            PatternId patternId,
            uint patternVersion,
            ThreadBindings bindings,
            ulong anchorRevision)
        {
            if (bindings == null) throw new ArgumentNullException(nameof(bindings));

            using (var ms = new MemoryStream(256))
            {
                WriteLengthPrefixedUtf8(ms, patternId.Value);
                WriteBigEndianUInt32(ms, patternVersion);

                IReadOnlyList<ThreadBindingEntry> entries = bindings.Entries;
                WriteBigEndianUInt32(ms, (uint)entries.Count);
                for (int i = 0; i < entries.Count; i++)
                {
                    ThreadBindingEntry entry = entries[i];
                    WriteLengthPrefixedUtf8(ms, entry.Role.ToString());
                    WriteRoleValue(ms, entry.Value);
                }

                WriteBigEndianUInt64(ms, anchorRevision);

                byte[] payload = ms.ToArray();
                using (SHA256 sha = SHA256.Create())
                {
                    byte[] digest = sha.ComputeHash(payload);
                    return ThreadId.FromSha256Bytes(digest);
                }
            }
        }

        private static void WriteRoleValue(Stream stream, RoleValue value)
        {
            stream.WriteByte((byte)value.Kind);
            switch (value.Kind)
            {
                case RoleValueKind.Subject:
                {
                    value.TryGetSubject(out SubjectId id);
                    WriteRfc4122Guid(stream, id.Value);
                    break;
                }
                case RoleValueKind.Entity:
                {
                    value.TryGetEntity(out EntityId id);
                    WriteRfc4122Guid(stream, id.Value);
                    break;
                }
                case RoleValueKind.Edge:
                {
                    value.TryGetEdge(out EdgeId id);
                    WriteRfc4122Guid(stream, id.Value);
                    break;
                }
                case RoleValueKind.Office:
                {
                    value.TryGetOffice(out OfficeName office);
                    WriteLengthPrefixedUtf8(stream, office.Value);
                    break;
                }
                case RoleValueKind.Commitment:
                {
                    value.TryGetCommitment(out CommitmentKey key);
                    WriteRfc4122Guid(stream, key.Command.Value);
                    WriteBigEndianUInt32(stream, key.Index);
                    break;
                }
                case RoleValueKind.Aspect:
                {
                    value.TryGetAspect(out ReputationAspect aspect);
                    WriteBigEndianUInt32(stream, (uint)aspect);
                    break;
                }
                default:
                    throw new ArgumentOutOfRangeException(nameof(value), "Unsupported RoleValueKind.");
            }
        }

        private static void WriteRfc4122Guid(Stream stream, Guid guid)
        {
            byte[] bytes = guid.ToByteArray();
            SwapMixedEndian(bytes);
            stream.Write(bytes, 0, 16);
        }

        // Matches AetherlightWire.cs:241-257 RFC 4122 big-endian layout.
        private static void SwapMixedEndian(byte[] bytes)
        {
            byte b0 = bytes[0];
            byte b1 = bytes[1];
            bytes[0] = bytes[3];
            bytes[1] = bytes[2];
            bytes[2] = b1;
            bytes[3] = b0;

            byte b4 = bytes[4];
            bytes[4] = bytes[5];
            bytes[5] = b4;

            byte b6 = bytes[6];
            bytes[6] = bytes[7];
            bytes[7] = b6;
        }

        private static void WriteLengthPrefixedUtf8(Stream stream, string text)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(text ?? string.Empty);
            WriteBigEndianUInt32(stream, (uint)utf8.Length);
            stream.Write(utf8, 0, utf8.Length);
        }

        private static void WriteBigEndianUInt32(Stream stream, uint value)
        {
            stream.WriteByte((byte)(value >> 24));
            stream.WriteByte((byte)(value >> 16));
            stream.WriteByte((byte)(value >> 8));
            stream.WriteByte((byte)value);
        }

        private static void WriteBigEndianUInt64(Stream stream, ulong value)
        {
            stream.WriteByte((byte)(value >> 56));
            stream.WriteByte((byte)(value >> 48));
            stream.WriteByte((byte)(value >> 40));
            stream.WriteByte((byte)(value >> 32));
            stream.WriteByte((byte)(value >> 24));
            stream.WriteByte((byte)(value >> 16));
            stream.WriteByte((byte)(value >> 8));
            stream.WriteByte((byte)value);
        }
    }

    public sealed class SiftPatternContext
    {
        public delegate DetectedArc CompleteThreadCallback(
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
            string dedupKey);

        private readonly List<PartialEntry> _partials = new List<PartialEntry>();
        private readonly SortedSet<string> _emittedKeys;
        private readonly CompleteThreadCallback _completeCallback;
        private IReadOnlyList<CommitOpTransition> _currentTransitions = Array.Empty<CommitOpTransition>();

        public SiftProjection Projection { get; }
        public SifterOptions Options { get; }
        public long EvictedPartials { get; private set; }
        public long ExpiredPartials { get; private set; }
        public int LivePartials => _partials.Count;

        internal SiftPatternContext(
            SiftProjection projection,
            SifterOptions options,
            SortedSet<string> emittedKeys,
            CompleteThreadCallback completeCallback)
        {
            Projection = projection ?? throw new ArgumentNullException(nameof(projection));
            Options = options ?? throw new ArgumentNullException(nameof(options));
            _emittedKeys = emittedKeys ?? throw new ArgumentNullException(nameof(emittedKeys));
            _completeCallback = completeCallback ?? throw new ArgumentNullException(nameof(completeCallback));
        }

        internal void SetCommitTransitions(IReadOnlyList<CommitOpTransition> transitions)
        {
            _currentTransitions = transitions ?? Array.Empty<CommitOpTransition>();
        }

        internal void Reset()
        {
            _partials.Clear();
            _currentTransitions = Array.Empty<CommitOpTransition>();
            EvictedPartials = 0;
            ExpiredPartials = 0;
        }

        public bool TryGetVacatedIncumbent(int opIndex, out SubjectId incumbent)
        {
            if (opIndex >= 0 && opIndex < _currentTransitions.Count)
            {
                SubjectId? vacated = _currentTransitions[opIndex].VacatedIncumbent;
                if (vacated.HasValue)
                {
                    incumbent = vacated.Value;
                    return true;
                }
            }

            incumbent = default;
            return false;
        }

        public bool TryGetDisplacedIncumbent(int opIndex, out SubjectId incumbent)
        {
            if (opIndex >= 0 && opIndex < _currentTransitions.Count)
            {
                SubjectId? displaced = _currentTransitions[opIndex].DisplacedIncumbent;
                if (displaced.HasValue)
                {
                    incumbent = displaced.Value;
                    return true;
                }
            }

            incumbent = default;
            return false;
        }

        public IReadOnlyList<SubjectId> GetKnowledgeRecipients(int opIndex)
        {
            if (opIndex >= 0 && opIndex < _currentTransitions.Count)
            {
                return _currentTransitions[opIndex].KnowledgeRecipients;
            }

            return Array.Empty<SubjectId>();
        }

        public bool HasEmitted(string dedupKey)
        {
            if (string.IsNullOrEmpty(dedupKey)) return false;
            return _emittedKeys.Contains(dedupKey);
        }

        public void MarkEmitted(string dedupKey)
        {
            if (string.IsNullOrEmpty(dedupKey))
            {
                throw new ArgumentException("Dedup key cannot be null or empty.", nameof(dedupKey));
            }

            _emittedKeys.Add(dedupKey);
        }

        public IReadOnlyList<PartialEntry> GetPartials(PatternId patternId)
        {
            var result = new List<PartialEntry>();
            for (int i = 0; i < _partials.Count; i++)
            {
                if (_partials[i].PatternId == patternId)
                {
                    result.Add(_partials[i]);
                }
            }
            return result;
        }

        public bool TryGetPartial(PatternId patternId, string partialKey, out PartialEntry entry)
        {
            for (int i = 0; i < _partials.Count; i++)
            {
                PartialEntry current = _partials[i];
                if (current.PatternId == patternId
                    && string.Equals(current.PartialKey, partialKey, StringComparison.Ordinal))
                {
                    entry = current;
                    return true;
                }
            }

            entry = null;
            return false;
        }

        public void UpsertPartial(PartialEntry entry)
        {
            if (entry == null) throw new ArgumentNullException(nameof(entry));

            for (int i = 0; i < _partials.Count; i++)
            {
                PartialEntry current = _partials[i];
                if (current.PatternId == entry.PatternId
                    && string.Equals(current.PartialKey, entry.PartialKey, StringComparison.Ordinal))
                {
                    _partials[i] = entry;
                    return;
                }
            }

            while (_partials.Count >= Options.MaxPoolSize)
            {
                int victimIndex = FindEvictionVictimIndex();
                _partials.RemoveAt(victimIndex);
                EvictedPartials++;
            }

            _partials.Add(entry);
        }

        public bool RemovePartial(PatternId patternId, string partialKey)
        {
            for (int i = 0; i < _partials.Count; i++)
            {
                PartialEntry current = _partials[i];
                if (current.PatternId == patternId
                    && string.Equals(current.PartialKey, partialKey, StringComparison.Ordinal))
                {
                    _partials.RemoveAt(i);
                    return true;
                }
            }

            return false;
        }

        public DetectedArc CompleteThread(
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
            return _completeCallback(
                patternId,
                patternVersion,
                baseWeight,
                anchorRevision,
                completedAtRevision,
                supportingRevisions,
                bindings,
                observableRequirements,
                specificity,
                bonusScore,
                dedupKey);
        }

        public int PruneExpired(ulong currentRevision)
        {
            int removed = 0;
            ulong maxIdle = (ulong)Options.MaxIdleCommits;
            for (int i = _partials.Count - 1; i >= 0; i--)
            {
                PartialEntry entry = _partials[i];
                if (currentRevision > entry.LastAdvancedRevision
                    && (currentRevision - entry.LastAdvancedRevision) > maxIdle)
                {
                    _partials.RemoveAt(i);
                    removed++;
                }
            }

            ExpiredPartials += removed;
            return removed;
        }

        private int FindEvictionVictimIndex()
        {
            int bestIndex = 0;
            PartialEntry best = _partials[0];
            for (int i = 1; i < _partials.Count; i++)
            {
                PartialEntry candidate = _partials[i];
                if (CompareEvictionOrder(candidate, best) < 0)
                {
                    best = candidate;
                    bestIndex = i;
                }
            }

            return bestIndex;
        }

        private static int CompareEvictionOrder(PartialEntry a, PartialEntry b)
        {
            int cmp = a.LastAdvancedRevision.CompareTo(b.LastAdvancedRevision);
            if (cmp != 0) return cmp;
            cmp = a.MatchedStages.CompareTo(b.MatchedStages);
            if (cmp != 0) return cmp;
            cmp = a.PatternId.CompareTo(b.PatternId);
            if (cmp != 0) return cmp;
            return StringComparer.Ordinal.Compare(a.PartialKey, b.PartialKey);
        }
    }
}
