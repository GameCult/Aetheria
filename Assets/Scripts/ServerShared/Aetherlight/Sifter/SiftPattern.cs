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

        private readonly Dictionary<PatternId, Dictionary<string, PartialEntry>> _partialsByPattern =
            new Dictionary<PatternId, Dictionary<string, PartialEntry>>();
        private readonly Dictionary<(PatternId PatternId, SiftRole Role, SubjectId Subject), List<PartialEntry>> _partialsBySubjectRole =
            new Dictionary<(PatternId, SiftRole, SubjectId), List<PartialEntry>>();
        private readonly Func<string, bool> _hasEmitted;
        private readonly Action<string> _markEmitted;
        private readonly CompleteThreadCallback _completeCallback;
        private IReadOnlyList<CommitOpTransition> _currentTransitions = Array.Empty<CommitOpTransition>();
        private int _partialCount;

        public SiftProjection Projection { get; }
        public SifterOptions Options { get; }
        public long EvictedPartials { get; private set; }
        public long ExpiredPartials { get; private set; }
        public int LivePartials => _partialCount;

        internal SiftPatternContext(
            SiftProjection projection,
            SifterOptions options,
            Func<string, bool> hasEmitted,
            Action<string> markEmitted,
            CompleteThreadCallback completeCallback)
        {
            Projection = projection ?? throw new ArgumentNullException(nameof(projection));
            Options = options ?? throw new ArgumentNullException(nameof(options));
            _hasEmitted = hasEmitted ?? throw new ArgumentNullException(nameof(hasEmitted));
            _markEmitted = markEmitted ?? throw new ArgumentNullException(nameof(markEmitted));
            _completeCallback = completeCallback ?? throw new ArgumentNullException(nameof(completeCallback));
        }

        internal void SetCommitTransitions(IReadOnlyList<CommitOpTransition> transitions)
        {
            _currentTransitions = transitions ?? Array.Empty<CommitOpTransition>();
        }

        internal void Reset()
        {
            _partialsByPattern.Clear();
            _partialsBySubjectRole.Clear();
            _partialCount = 0;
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
            return _hasEmitted(dedupKey);
        }

        public void MarkEmitted(string dedupKey)
        {
            if (string.IsNullOrEmpty(dedupKey))
            {
                throw new ArgumentException("Dedup key cannot be null or empty.", nameof(dedupKey));
            }

            _markEmitted(dedupKey);
        }

        public IReadOnlyList<PartialEntry> GetPartials(PatternId patternId)
        {
            if (!_partialsByPattern.TryGetValue(patternId, out Dictionary<string, PartialEntry> bucket)
                || bucket.Count == 0)
            {
                return Array.Empty<PartialEntry>();
            }

            var result = new PartialEntry[bucket.Count];
            int idx = 0;
            foreach (PartialEntry entry in bucket.Values)
            {
                result[idx++] = entry;
            }

            if (result.Length > 1)
            {
                Array.Sort(result, static (a, b) => StringComparer.Ordinal.Compare(a.PartialKey, b.PartialKey));
            }

            return result;
        }

        public IReadOnlyList<PartialEntry> GetPartialsBySubject(
            PatternId patternId,
            SiftRole role,
            SubjectId subject)
        {
            if (!_partialsBySubjectRole.TryGetValue((patternId, role, subject), out List<PartialEntry> bucket)
                || bucket.Count == 0)
            {
                return Array.Empty<PartialEntry>();
            }

            var snapshot = new PartialEntry[bucket.Count];
            bucket.CopyTo(snapshot, 0);
            if (snapshot.Length > 1)
            {
                Array.Sort(snapshot, static (a, b) => StringComparer.Ordinal.Compare(a.PartialKey, b.PartialKey));
            }

            return snapshot;
        }

        public bool TryGetPartial(PatternId patternId, string partialKey, out PartialEntry entry)
        {
            if (partialKey != null
                && _partialsByPattern.TryGetValue(patternId, out Dictionary<string, PartialEntry> bucket)
                && bucket.TryGetValue(partialKey, out entry))
            {
                return true;
            }

            entry = null;
            return false;
        }

        public void UpsertPartial(PartialEntry entry)
        {
            if (entry == null) throw new ArgumentNullException(nameof(entry));

            if (_partialsByPattern.TryGetValue(entry.PatternId, out Dictionary<string, PartialEntry> existingBucket)
                && existingBucket.TryGetValue(entry.PartialKey, out PartialEntry existing))
            {
                UnindexSubjectRoles(existing);
                existingBucket[entry.PartialKey] = entry;
                IndexSubjectRoles(entry);
                return;
            }

            while (_partialCount >= Options.MaxPoolSize)
            {
                PartialEntry victim = FindEvictionVictim();
                if (victim == null)
                {
                    break;
                }

                RemovePartialInternal(victim.PatternId, victim.PartialKey);
                EvictedPartials++;
            }

            if (!_partialsByPattern.TryGetValue(entry.PatternId, out Dictionary<string, PartialEntry> bucket))
            {
                bucket = new Dictionary<string, PartialEntry>(StringComparer.Ordinal);
                _partialsByPattern[entry.PatternId] = bucket;
            }

            bucket[entry.PartialKey] = entry;
            IndexSubjectRoles(entry);
            _partialCount++;
        }

        public bool RemovePartial(PatternId patternId, string partialKey)
        {
            return RemovePartialInternal(patternId, partialKey);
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
            if (_partialCount == 0)
            {
                return 0;
            }

            ulong maxIdle = (ulong)Options.MaxIdleCommits;
            List<(PatternId PatternId, string PartialKey)> toRemove = null;

            foreach (KeyValuePair<PatternId, Dictionary<string, PartialEntry>> patKvp in _partialsByPattern)
            {
                foreach (PartialEntry entry in patKvp.Value.Values)
                {
                    if (currentRevision > entry.LastAdvancedRevision
                        && (currentRevision - entry.LastAdvancedRevision) > maxIdle)
                    {
                        toRemove ??= new List<(PatternId, string)>();
                        toRemove.Add((entry.PatternId, entry.PartialKey));
                    }
                }
            }

            if (toRemove == null)
            {
                return 0;
            }

            for (int i = 0; i < toRemove.Count; i++)
            {
                RemovePartialInternal(toRemove[i].PatternId, toRemove[i].PartialKey);
            }

            ExpiredPartials += toRemove.Count;
            return toRemove.Count;
        }

        private bool RemovePartialInternal(PatternId patternId, string partialKey)
        {
            if (partialKey == null
                || !_partialsByPattern.TryGetValue(patternId, out Dictionary<string, PartialEntry> bucket)
                || !bucket.TryGetValue(partialKey, out PartialEntry existing))
            {
                return false;
            }

            bucket.Remove(partialKey);
            if (bucket.Count == 0)
            {
                _partialsByPattern.Remove(patternId);
            }

            UnindexSubjectRoles(existing);
            _partialCount--;
            return true;
        }

        private void IndexSubjectRoles(PartialEntry entry)
        {
            IReadOnlyList<ThreadBindingEntry> entries = entry.Bindings.Entries;
            for (int i = 0; i < entries.Count; i++)
            {
                if (entries[i].Value.TryGetSubject(out SubjectId subject))
                {
                    (PatternId, SiftRole, SubjectId) key = (entry.PatternId, entries[i].Role, subject);
                    if (!_partialsBySubjectRole.TryGetValue(key, out List<PartialEntry> list))
                    {
                        list = new List<PartialEntry>(2);
                        _partialsBySubjectRole[key] = list;
                    }
                    list.Add(entry);
                }
            }
        }

        private void UnindexSubjectRoles(PartialEntry entry)
        {
            IReadOnlyList<ThreadBindingEntry> entries = entry.Bindings.Entries;
            for (int i = 0; i < entries.Count; i++)
            {
                if (entries[i].Value.TryGetSubject(out SubjectId subject))
                {
                    (PatternId, SiftRole, SubjectId) key = (entry.PatternId, entries[i].Role, subject);
                    if (_partialsBySubjectRole.TryGetValue(key, out List<PartialEntry> list))
                    {
                        for (int j = list.Count - 1; j >= 0; j--)
                        {
                            if (ReferenceEquals(list[j], entry))
                            {
                                list.RemoveAt(j);
                                break;
                            }
                        }

                        if (list.Count == 0)
                        {
                            _partialsBySubjectRole.Remove(key);
                        }
                    }
                }
            }
        }

        private PartialEntry FindEvictionVictim()
        {
            PartialEntry best = null;
            foreach (Dictionary<string, PartialEntry> bucket in _partialsByPattern.Values)
            {
                foreach (PartialEntry candidate in bucket.Values)
                {
                    if (best == null || CompareEvictionOrder(candidate, best) < 0)
                    {
                        best = candidate;
                    }
                }
            }

            return best;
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
