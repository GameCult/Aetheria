using System;
using System.Collections.Generic;
using System.Text;

namespace Aetheria.Aetherlight.Sifter
{
    internal static class SifterHashHelpers
    {
        internal static int CombineOrdinalString(string value)
        {
            var hc = new HashCode();
            hc.Add(value ?? string.Empty, StringComparer.Ordinal);
            return hc.ToHashCode();
        }
    }

    public readonly struct ThreadId : IEquatable<ThreadId>, IComparable<ThreadId>
    {
        private const string Prefix = "sha256:";
        private const string HexNibbles = "0123456789abcdef";

        private readonly ulong _p0;
        private readonly ulong _p1;
        private readonly ulong _p2;
        private readonly ulong _p3;

        public static readonly ThreadId Empty = default;

        public ThreadId(ulong p0, ulong p1, ulong p2, ulong p3)
        {
            _p0 = p0;
            _p1 = p1;
            _p2 = p2;
            _p3 = p3;
        }

        public ulong P0 => _p0;
        public ulong P1 => _p1;
        public ulong P2 => _p2;
        public ulong P3 => _p3;
        public bool IsEmpty => (_p0 | _p1 | _p2 | _p3) == 0UL;

        public static ThreadId FromSha256Bytes(byte[] hash)
        {
            if (hash == null) throw new ArgumentNullException(nameof(hash));
            if (hash.Length != 32)
            {
                throw new ArgumentException("SHA-256 digest must be exactly 32 bytes.", nameof(hash));
            }

            return new ThreadId(
                ReadBigEndianUInt64(hash, 0),
                ReadBigEndianUInt64(hash, 8),
                ReadBigEndianUInt64(hash, 16),
                ReadBigEndianUInt64(hash, 24));
        }

        private static ulong ReadBigEndianUInt64(byte[] bytes, int offset)
        {
            return ((ulong)bytes[offset] << 56)
                | ((ulong)bytes[offset + 1] << 48)
                | ((ulong)bytes[offset + 2] << 40)
                | ((ulong)bytes[offset + 3] << 32)
                | ((ulong)bytes[offset + 4] << 24)
                | ((ulong)bytes[offset + 5] << 16)
                | ((ulong)bytes[offset + 6] << 8)
                | bytes[offset + 7];
        }

        private static void WriteHexUInt64(char[] chars, int offset, ulong value)
        {
            for (int i = 15; i >= 0; i--)
            {
                chars[offset + i] = HexNibbles[(int)(value & 0xFUL)];
                value >>= 4;
            }
        }

        public bool Equals(ThreadId other)
        {
            return _p0 == other._p0 && _p1 == other._p1 && _p2 == other._p2 && _p3 == other._p3;
        }

        public override bool Equals(object obj) => obj is ThreadId other && Equals(other);

        public override int GetHashCode() => HashCode.Combine(_p0, _p1, _p2, _p3);

        public int CompareTo(ThreadId other)
        {
            int cmp = _p0.CompareTo(other._p0);
            if (cmp != 0) return cmp;
            cmp = _p1.CompareTo(other._p1);
            if (cmp != 0) return cmp;
            cmp = _p2.CompareTo(other._p2);
            if (cmp != 0) return cmp;
            return _p3.CompareTo(other._p3);
        }

        public override string ToString()
        {
            char[] chars = new char[71];
            for (int i = 0; i < Prefix.Length; i++)
            {
                chars[i] = Prefix[i];
            }

            WriteHexUInt64(chars, 7, _p0);
            WriteHexUInt64(chars, 23, _p1);
            WriteHexUInt64(chars, 39, _p2);
            WriteHexUInt64(chars, 55, _p3);
            return new string(chars);
        }

        public static bool operator ==(ThreadId left, ThreadId right) => left.Equals(right);
        public static bool operator !=(ThreadId left, ThreadId right) => !left.Equals(right);
        public static bool operator <(ThreadId left, ThreadId right) => left.CompareTo(right) < 0;
        public static bool operator >(ThreadId left, ThreadId right) => left.CompareTo(right) > 0;
        public static bool operator <=(ThreadId left, ThreadId right) => left.CompareTo(right) <= 0;
        public static bool operator >=(ThreadId left, ThreadId right) => left.CompareTo(right) >= 0;
    }

    public readonly struct PatternId : IEquatable<PatternId>, IComparable<PatternId>
    {
        private readonly string _value;
        public string Value => _value ?? string.Empty;

        public PatternId(string value)
        {
            if (value == null) throw new ArgumentNullException(nameof(value));
            if (string.IsNullOrWhiteSpace(value))
            {
                throw new ArgumentException("PatternId cannot be empty or whitespace.", nameof(value));
            }

            _value = value;
        }

        public bool Equals(PatternId other) => string.Equals(Value, other.Value, StringComparison.Ordinal);
        public override bool Equals(object obj) => obj is PatternId other && Equals(other);
        public override int GetHashCode() => SifterHashHelpers.CombineOrdinalString(Value);
        public int CompareTo(PatternId other) => StringComparer.Ordinal.Compare(Value, other.Value);
        public override string ToString() => Value;

        public static bool operator ==(PatternId left, PatternId right) => left.Equals(right);
        public static bool operator !=(PatternId left, PatternId right) => !left.Equals(right);
    }

    public enum SiftRole
    {
        Leaker = 0,
        Victim = 1,
        Employer = 2,
        Office = 3,
        Fact = 4,
        LostTarget = 5,
        Holder = 6,
        Implicated = 7,
        Debtor = 8,
        Creditor = 9,
        Commitment = 10,
        Target = 11,
        Aggressor = 12,
        Installation = 13,
        Subject = 14,
        Aspect = 15,
        EvidenceFact1 = 16,
        EvidenceFact2 = 17,
        EvidenceFact3 = 18,
    }

    public enum RoleValueKind
    {
        None = 0,
        Subject = 1,
        Entity = 2,
        Edge = 3,
        Office = 4,
        Commitment = 5,
        Aspect = 6,
    }

    public readonly struct RoleValue : IEquatable<RoleValue>, IComparable<RoleValue>
    {
        private readonly Guid _guid;
        private readonly string _text;
        private readonly uint _scalar;

        public RoleValueKind Kind { get; }

        private RoleValue(RoleValueKind kind, Guid guid, string text, uint scalar)
        {
            Kind = kind;
            _guid = guid;
            _text = text;
            _scalar = scalar;
        }

        public static RoleValue Subject(SubjectId id) => new RoleValue(RoleValueKind.Subject, id.Value, null, 0);
        public static RoleValue Entity(EntityId id) => new RoleValue(RoleValueKind.Entity, id.Value, null, 0);
        public static RoleValue Edge(EdgeId id) => new RoleValue(RoleValueKind.Edge, id.Value, null, 0);
        public static RoleValue Office(OfficeName office) => new RoleValue(RoleValueKind.Office, Guid.Empty, office.Value, 0);
        public static RoleValue Commitment(CommitmentKey key) => new RoleValue(RoleValueKind.Commitment, key.Command.Value, null, key.Index);
        public static RoleValue Aspect(ReputationAspect aspect) => new RoleValue(RoleValueKind.Aspect, Guid.Empty, null, (uint)aspect);

        public bool TryGetSubject(out SubjectId value)
        {
            if (Kind == RoleValueKind.Subject)
            {
                value = new SubjectId(_guid);
                return true;
            }

            value = default;
            return false;
        }

        public bool TryGetEntity(out EntityId value)
        {
            if (Kind == RoleValueKind.Entity)
            {
                value = new EntityId(_guid);
                return true;
            }

            value = default;
            return false;
        }

        public bool TryGetEdge(out EdgeId value)
        {
            if (Kind == RoleValueKind.Edge)
            {
                value = new EdgeId(_guid);
                return true;
            }

            value = default;
            return false;
        }

        public bool TryGetOffice(out OfficeName value)
        {
            if (Kind == RoleValueKind.Office)
            {
                value = new OfficeName(_text ?? string.Empty);
                return true;
            }

            value = default;
            return false;
        }

        public bool TryGetCommitment(out CommitmentKey value)
        {
            if (Kind == RoleValueKind.Commitment)
            {
                value = new CommitmentKey(new CommandId(_guid), _scalar);
                return true;
            }

            value = default;
            return false;
        }

        public bool TryGetAspect(out ReputationAspect value)
        {
            if (Kind == RoleValueKind.Aspect)
            {
                value = (ReputationAspect)_scalar;
                return true;
            }

            value = default;
            return false;
        }

        public bool Equals(RoleValue other)
        {
            return Kind == other.Kind
                && _guid.Equals(other._guid)
                && _scalar == other._scalar
                && string.Equals(_text, other._text, StringComparison.Ordinal);
        }

        public override bool Equals(object obj) => obj is RoleValue other && Equals(other);

        public override int GetHashCode()
        {
            var hc = new HashCode();
            hc.Add((int)Kind);
            hc.Add(_guid);
            hc.Add(_scalar);
            if (_text != null)
            {
                hc.Add(_text, StringComparer.Ordinal);
            }
            return hc.ToHashCode();
        }

        public int CompareTo(RoleValue other)
        {
            int cmp = ((int)Kind).CompareTo((int)other.Kind);
            if (cmp != 0) return cmp;
            cmp = _guid.CompareTo(other._guid);
            if (cmp != 0) return cmp;
            cmp = _scalar.CompareTo(other._scalar);
            if (cmp != 0) return cmp;
            return StringComparer.Ordinal.Compare(_text ?? string.Empty, other._text ?? string.Empty);
        }

        public override string ToString()
        {
            switch (Kind)
            {
                case RoleValueKind.Subject: return $"Subject({_guid:D})";
                case RoleValueKind.Entity: return $"Entity({_guid:D})";
                case RoleValueKind.Edge: return $"Edge({_guid:D})";
                case RoleValueKind.Office: return $"Office({_text ?? string.Empty})";
                case RoleValueKind.Commitment: return $"Commitment({_guid:D}:{_scalar})";
                case RoleValueKind.Aspect: return $"Aspect({(ReputationAspect)_scalar})";
                default: return "None";
            }
        }

        public static bool operator ==(RoleValue left, RoleValue right) => left.Equals(right);
        public static bool operator !=(RoleValue left, RoleValue right) => !left.Equals(right);
    }

    public readonly struct ThreadBindingEntry : IEquatable<ThreadBindingEntry>
    {
        public SiftRole Role { get; }
        public RoleValue Value { get; }

        public ThreadBindingEntry(SiftRole role, RoleValue value)
        {
            if (value.Kind == RoleValueKind.None)
            {
                throw new ArgumentException("RoleValue cannot be None.", nameof(value));
            }

            Role = role;
            Value = value;
        }

        public bool Equals(ThreadBindingEntry other) => Role == other.Role && Value.Equals(other.Value);
        public override bool Equals(object obj) => obj is ThreadBindingEntry other && Equals(other);
        public override int GetHashCode() => HashCode.Combine((int)Role, Value);
    }

    public sealed class ThreadBindings : IEquatable<ThreadBindings>
    {
        public static readonly ThreadBindings Empty = new ThreadBindings(Array.Empty<ThreadBindingEntry>());

        private readonly ThreadBindingEntry[] _entries;

        public IReadOnlyList<ThreadBindingEntry> Entries => _entries;
        public int Count => _entries.Length;

        public ThreadBindings(IEnumerable<ThreadBindingEntry> entries)
        {
            if (entries == null) throw new ArgumentNullException(nameof(entries));

            var list = new List<ThreadBindingEntry>();
            foreach (ThreadBindingEntry entry in entries)
            {
                list.Add(entry);
            }

            list.Sort(static (a, b) =>
                StringComparer.Ordinal.Compare(a.Role.ToString(), b.Role.ToString()));

            for (int i = 1; i < list.Count; i++)
            {
                if (list[i].Role == list[i - 1].Role)
                {
                    throw new ArgumentException($"Duplicate SiftRole '{list[i].Role}' in ThreadBindings.", nameof(entries));
                }
            }

            _entries = list.ToArray();
        }

        public static ThreadBindings Create(params ThreadBindingEntry[] entries)
        {
            return new ThreadBindings(entries ?? Array.Empty<ThreadBindingEntry>());
        }

        public bool ContainsRole(SiftRole role) => TryGetValue(role, out _);

        public bool TryGetValue(SiftRole role, out RoleValue value)
        {
            for (int i = 0; i < _entries.Length; i++)
            {
                if (_entries[i].Role == role)
                {
                    value = _entries[i].Value;
                    return true;
                }
            }

            value = default;
            return false;
        }

        public bool TryGetSubject(SiftRole role, out SubjectId value)
        {
            if (TryGetValue(role, out RoleValue rv))
            {
                return rv.TryGetSubject(out value);
            }

            value = default;
            return false;
        }

        public SubjectId GetSubject(SiftRole role)
        {
            if (!TryGetSubject(role, out SubjectId value))
            {
                throw new InvalidOperationException($"Role '{role}' is missing or not a Subject binding.");
            }

            return value;
        }

        public bool TryGetEntity(SiftRole role, out EntityId value)
        {
            if (TryGetValue(role, out RoleValue rv))
            {
                return rv.TryGetEntity(out value);
            }

            value = default;
            return false;
        }

        public EntityId GetEntity(SiftRole role)
        {
            if (!TryGetEntity(role, out EntityId value))
            {
                throw new InvalidOperationException($"Role '{role}' is missing or not an Entity binding.");
            }

            return value;
        }

        public bool TryGetEdge(SiftRole role, out EdgeId value)
        {
            if (TryGetValue(role, out RoleValue rv))
            {
                return rv.TryGetEdge(out value);
            }

            value = default;
            return false;
        }

        public EdgeId GetEdge(SiftRole role)
        {
            if (!TryGetEdge(role, out EdgeId value))
            {
                throw new InvalidOperationException($"Role '{role}' is missing or not an Edge binding.");
            }

            return value;
        }

        public bool TryGetOffice(SiftRole role, out OfficeName value)
        {
            if (TryGetValue(role, out RoleValue rv))
            {
                return rv.TryGetOffice(out value);
            }

            value = default;
            return false;
        }

        public OfficeName GetOffice(SiftRole role)
        {
            if (!TryGetOffice(role, out OfficeName value))
            {
                throw new InvalidOperationException($"Role '{role}' is missing or not an Office binding.");
            }

            return value;
        }

        public bool TryGetCommitment(SiftRole role, out CommitmentKey value)
        {
            if (TryGetValue(role, out RoleValue rv))
            {
                return rv.TryGetCommitment(out value);
            }

            value = default;
            return false;
        }

        public CommitmentKey GetCommitment(SiftRole role)
        {
            if (!TryGetCommitment(role, out CommitmentKey value))
            {
                throw new InvalidOperationException($"Role '{role}' is missing or not a Commitment binding.");
            }

            return value;
        }

        public bool TryGetAspect(SiftRole role, out ReputationAspect value)
        {
            if (TryGetValue(role, out RoleValue rv))
            {
                return rv.TryGetAspect(out value);
            }

            value = default;
            return false;
        }

        public ReputationAspect GetAspect(SiftRole role)
        {
            if (!TryGetAspect(role, out ReputationAspect value))
            {
                throw new InvalidOperationException($"Role '{role}' is missing or not an Aspect binding.");
            }

            return value;
        }

        public bool Equals(ThreadBindings other)
        {
            if (ReferenceEquals(this, other)) return true;
            if (other == null || _entries.Length != other._entries.Length) return false;
            for (int i = 0; i < _entries.Length; i++)
            {
                if (!_entries[i].Equals(other._entries[i])) return false;
            }
            return true;
        }

        public override bool Equals(object obj) => obj is ThreadBindings other && Equals(other);

        public override int GetHashCode()
        {
            var hc = new HashCode();
            for (int i = 0; i < _entries.Length; i++)
            {
                hc.Add(_entries[i]);
            }
            return hc.ToHashCode();
        }
    }

    public enum ParsedFactKeyKind
    {
        None = 0,
        EconomyRecord = 1,
        Trigger = 2,
        Reputation = 3,
    }

    public abstract class ParsedFactKey
    {
        public const int MaxReputationEventRefBytes = 159;
        public const int MaxScandalShortRefBytes = 149;
        public const int MaxBountyShortRefBytes = 150;
        public const int MaxEconomyRecordKeyBytes = 200;

        private const string AboutMarker = ":about:";
        private const int CanonicalGuidLength = 36;

        private ParsedFactKey() { }

        public abstract ParsedFactKeyKind Kind { get; }

        public static readonly ParsedFactKey None = new NoneKey();

        public static ParsedFactKey ParseOrNone(ImportKey? importKey)
        {
            if (!importKey.HasValue)
            {
                return None;
            }

            return TryParse(importKey.Value, out ParsedFactKey parsed) ? parsed : None;
        }

        public static bool TryParse(ImportKey importKey, out ParsedFactKey parsed)
        {
            if (string.Equals(importKey.Schema, "aetheria.record", StringComparison.Ordinal))
            {
                if (string.IsNullOrEmpty(importKey.RecordKey))
                {
                    parsed = None;
                    return false;
                }

                parsed = new EconomyRecordKey(importKey.RecordKey);
                return true;
            }

            if (string.Equals(importKey.Schema, "aetheria.trigger", StringComparison.Ordinal))
            {
                if (string.IsNullOrEmpty(importKey.RecordKey))
                {
                    parsed = None;
                    return false;
                }

                parsed = new TriggerKey(importKey.RecordKey);
                return true;
            }

            if (string.Equals(importKey.Schema, "aetheria.reputation", StringComparison.Ordinal))
            {
                string raw = importKey.RecordKey;
                int slash1 = raw.IndexOf('/');
                if (slash1 <= 0)
                {
                    parsed = None;
                    return false;
                }

                int slash2 = raw.IndexOf('/', slash1 + 1);
                if (slash2 <= slash1 + 1 || slash2 + 1 >= raw.Length)
                {
                    parsed = None;
                    return false;
                }

                string subjectText = raw.Substring(0, slash1);
                if (!Guid.TryParseExact(subjectText, "D", out Guid subjectGuid))
                {
                    parsed = None;
                    return false;
                }

                // Kernel serializes SubjectId in canonical lowercase hyphenated form.
                if (!string.Equals(subjectText, subjectGuid.ToString("D"), StringComparison.Ordinal))
                {
                    parsed = None;
                    return false;
                }

                string aspectText = raw.Substring(slash1 + 1, slash2 - slash1 - 1);
                ReputationAspect aspect;
                if (string.Equals(aspectText, "cap", StringComparison.Ordinal))
                {
                    aspect = ReputationAspect.Capability;
                }
                else if (string.Equals(aspectText, "dis", StringComparison.Ordinal))
                {
                    aspect = ReputationAspect.Discretion;
                }
                else
                {
                    parsed = None;
                    return false;
                }

                string eventRef = raw.Substring(slash2 + 1);
                int utf8Bytes = Encoding.UTF8.GetByteCount(eventRef);
                if (utf8Bytes < 1 || utf8Bytes > MaxReputationEventRefBytes)
                {
                    parsed = None;
                    return false;
                }

                parsed = new ReputationKey(new SubjectId(subjectGuid), aspect, eventRef);
                return true;
            }

            parsed = None;
            return false;
        }

        public static bool TryParseAboutSubject(string recordId, out SubjectId subject)
        {
            return TryParseAboutSubject(recordId, out _, out subject);
        }

        public static bool TryParseAboutSubject(string recordId, out string recordKind, out SubjectId subject)
        {
            recordKind = null;
            subject = default;

            if (string.IsNullOrEmpty(recordId)
                || Encoding.UTF8.GetByteCount(recordId) > MaxEconomyRecordKeyBytes)
            {
                return false;
            }

            string prefix;
            int maxShortRefBytes;
            if (recordId.StartsWith("scandal:", StringComparison.Ordinal))
            {
                prefix = "scandal:";
                recordKind = "scandal";
                maxShortRefBytes = MaxScandalShortRefBytes;
            }
            else if (recordId.StartsWith("bounty:", StringComparison.Ordinal))
            {
                prefix = "bounty:";
                recordKind = "bounty";
                maxShortRefBytes = MaxBountyShortRefBytes;
            }
            else
            {
                return false;
            }

            int markerIndex = recordId.Length - AboutMarker.Length - CanonicalGuidLength;
            if (markerIndex <= prefix.Length
                || string.CompareOrdinal(recordId, markerIndex, AboutMarker, 0, AboutMarker.Length) != 0)
            {
                recordKind = null;
                return false;
            }

            string shortRef = recordId.Substring(prefix.Length, markerIndex - prefix.Length);
            int shortRefBytes = Encoding.UTF8.GetByteCount(shortRef);
            if (shortRefBytes < 1 || shortRefBytes > maxShortRefBytes || string.IsNullOrWhiteSpace(shortRef))
            {
                recordKind = null;
                return false;
            }

            string guidText = recordId.Substring(markerIndex + AboutMarker.Length);
            if (!Guid.TryParseExact(guidText, "D", out Guid guid)
                || guid == Guid.Empty
                || !string.Equals(guidText, guid.ToString("D"), StringComparison.Ordinal))
            {
                recordKind = null;
                return false;
            }

            subject = new SubjectId(guid);
            return true;
        }

        public static bool TryParseEconomyTargetTag(string label, out SubjectId subject)
        {
            const string Prefix = "econ-";
            subject = default;

            if (string.IsNullOrEmpty(label)
                || !label.StartsWith(Prefix, StringComparison.Ordinal)
                || label.Length <= Prefix.Length + 1 + CanonicalGuidLength)
            {
                return false;
            }

            int colonIndex = label.Length - 1 - CanonicalGuidLength;
            if (colonIndex <= Prefix.Length || label[colonIndex] != ':')
            {
                return false;
            }

            string kindTag = label.Substring(Prefix.Length, colonIndex - Prefix.Length);
            if (string.IsNullOrWhiteSpace(kindTag) || kindTag.IndexOf(':') >= 0)
            {
                return false;
            }

            string guidText = label.Substring(colonIndex + 1);
            if (!Guid.TryParseExact(guidText, "D", out Guid guid)
                || guid == Guid.Empty
                || !string.Equals(guidText, guid.ToString("D"), StringComparison.Ordinal))
            {
                return false;
            }

            subject = new SubjectId(guid);
            return true;
        }

        public sealed class NoneKey : ParsedFactKey
        {
            public override ParsedFactKeyKind Kind => ParsedFactKeyKind.None;
        }

        public sealed class EconomyRecordKey : ParsedFactKey
        {
            public override ParsedFactKeyKind Kind => ParsedFactKeyKind.EconomyRecord;
            public string RecordId { get; }

            public EconomyRecordKey(string recordId)
            {
                RecordId = recordId ?? throw new ArgumentNullException(nameof(recordId));
            }
        }

        public sealed class TriggerKey : ParsedFactKey
        {
            public override ParsedFactKeyKind Kind => ParsedFactKeyKind.Trigger;
            public string DefinitionId { get; }

            public TriggerKey(string definitionId)
            {
                DefinitionId = definitionId ?? throw new ArgumentNullException(nameof(definitionId));
            }
        }

        public sealed class ReputationKey : ParsedFactKey
        {
            public override ParsedFactKeyKind Kind => ParsedFactKeyKind.Reputation;
            public SubjectId Subject { get; }
            public ReputationAspect Aspect { get; }
            public string EventRef { get; }

            public ReputationKey(SubjectId subject, ReputationAspect aspect, string eventRef)
            {
                Subject = subject;
                Aspect = aspect;
                EventRef = eventRef ?? throw new ArgumentNullException(nameof(eventRef));
            }
        }
    }

    internal sealed class ObserverSnapshotIndex
    {
        private readonly Dictionary<EntityId, KnowledgeView> _knowledgeByFact;
        private readonly Dictionary<CommitmentKey, bool> _commitmentPastDue;
        private readonly HashSet<SubjectId> _activeSubjectPressures;

        public ObserverSnapshotIndex(ObserverSnapshot snap)
        {
            IReadOnlyList<KnowledgeView> known = snap.Knowledge;
            if (known.Count > 0)
            {
                _knowledgeByFact = new Dictionary<EntityId, KnowledgeView>(known.Count);
                for (int i = 0; i < known.Count; i++)
                {
                    _knowledgeByFact[known[i].Fact] = known[i];
                }
            }

            int totalCommitments = snap.CommitmentsOwedBySelf.Count + snap.FavorsOwedToSelf.Count;
            if (totalCommitments > 0)
            {
                _commitmentPastDue = new Dictionary<CommitmentKey, bool>(totalCommitments);
                IReadOnlyList<CommitmentView> owed = snap.CommitmentsOwedBySelf;
                for (int i = 0; i < owed.Count; i++)
                {
                    CommitmentView c = owed[i];
                    if (!_commitmentPastDue.TryGetValue(c.Key, out bool existing) || (!existing && c.PastDue))
                    {
                        _commitmentPastDue[c.Key] = c.PastDue;
                    }
                }

                IReadOnlyList<FavorView> favors = snap.FavorsOwedToSelf;
                for (int i = 0; i < favors.Count; i++)
                {
                    FavorView f = favors[i];
                    if (!_commitmentPastDue.TryGetValue(f.Key, out bool existing) || (!existing && f.PastDue))
                    {
                        _commitmentPastDue[f.Key] = f.PastDue;
                    }
                }
            }

            IReadOnlyList<PressureView> pressures = snap.Pressures;
            if (pressures.Count > 0)
            {
                for (int i = 0; i < pressures.Count; i++)
                {
                    PressureView p = pressures[i];
                    if (p.Magnitude.Value > 0u && p.Source is PressureSource.SubjectSource ss)
                    {
                        _activeSubjectPressures ??= new HashSet<SubjectId>();
                        _activeSubjectPressures.Add(ss.Id);
                    }
                }
            }
        }

        public bool TryGetKnowledge(EntityId fact, out KnowledgeView entry)
        {
            if (_knowledgeByFact != null)
            {
                return _knowledgeByFact.TryGetValue(fact, out entry);
            }

            entry = null;
            return false;
        }

        public bool HasCommitment(CommitmentKey key, bool requirePastDue)
        {
            return _commitmentPastDue != null
                && _commitmentPastDue.TryGetValue(key, out bool pastDue)
                && (!requirePastDue || pastDue);
        }

        public bool HasSubjectPressure(SubjectId source)
        {
            return _activeSubjectPressures != null && _activeSubjectPressures.Contains(source);
        }
    }

    public abstract class ObservableClause : IEquatable<ObservableClause>
    {
        private ObservableClause() { }

        public static ObservableClause FactKnown(EntityId fact) => new FactKnownClause(fact);

        public static ObservableClause CommitmentHeld(CommitmentKey key, bool requirePastDue = false) =>
            new CommitmentHeldClause(key, requirePastDue);

        public static ObservableClause DirectSubject(SubjectId subject) => new DirectSubjectClause(subject);

        public static ObservableClause DirectSubjectAny(IReadOnlyList<SubjectId> subjects) =>
            new DirectSubjectAnyClause(subjects);

        public static ObservableClause PressureOrProvenanceForVictimOrEmployer(
            SubjectId victim,
            SubjectId employer,
            SubjectId attributedActor,
            EntityId fact) =>
            new PressureOrProvenanceForVictimOrEmployerClause(victim, employer, attributedActor, fact);

        internal abstract bool IsSatisfiedBy(ObserverSnapshot snap, Confidence minConfidence);
        internal virtual bool IsSatisfiedBy(ObserverSnapshot snap, ObserverSnapshotIndex index, Confidence minConfidence) =>
            IsSatisfiedBy(snap, minConfidence);
        public abstract bool Equals(ObservableClause other);
        public override bool Equals(object obj) => Equals(obj as ObservableClause);
        public abstract override int GetHashCode();

        public sealed class FactKnownClause : ObservableClause
        {
            public EntityId Fact { get; }

            public FactKnownClause(EntityId fact)
            {
                Fact = fact;
            }

            internal override bool IsSatisfiedBy(ObserverSnapshot snap, Confidence minConfidence)
            {
                IReadOnlyList<KnowledgeView> known = snap.Knowledge;
                for (int i = 0; i < known.Count; i++)
                {
                    if (known[i].Fact == Fact && known[i].Confidence >= minConfidence)
                    {
                        return true;
                    }
                }

                return false;
            }

            internal override bool IsSatisfiedBy(ObserverSnapshot snap, ObserverSnapshotIndex index, Confidence minConfidence)
            {
                return index != null
                    ? index.TryGetKnowledge(Fact, out KnowledgeView k) && k.Confidence >= minConfidence
                    : IsSatisfiedBy(snap, minConfidence);
            }

            public override bool Equals(ObservableClause other) =>
                other is FactKnownClause c && Fact == c.Fact;

            public override int GetHashCode() => HashCode.Combine(1, Fact);
        }

        public sealed class CommitmentHeldClause : ObservableClause
        {
            public CommitmentKey Key { get; }
            public bool RequirePastDue { get; }

            public CommitmentHeldClause(CommitmentKey key, bool requirePastDue)
            {
                Key = key;
                RequirePastDue = requirePastDue;
            }

            internal override bool IsSatisfiedBy(ObserverSnapshot snap, Confidence minConfidence)
            {
                IReadOnlyList<CommitmentView> owed = snap.CommitmentsOwedBySelf;
                for (int i = 0; i < owed.Count; i++)
                {
                    if (owed[i].Key == Key && (!RequirePastDue || owed[i].PastDue))
                    {
                        return true;
                    }
                }

                IReadOnlyList<FavorView> favors = snap.FavorsOwedToSelf;
                for (int i = 0; i < favors.Count; i++)
                {
                    if (favors[i].Key == Key && (!RequirePastDue || favors[i].PastDue))
                    {
                        return true;
                    }
                }

                return false;
            }

            internal override bool IsSatisfiedBy(ObserverSnapshot snap, ObserverSnapshotIndex index, Confidence minConfidence)
            {
                return index != null
                    ? index.HasCommitment(Key, RequirePastDue)
                    : IsSatisfiedBy(snap, minConfidence);
            }

            public override bool Equals(ObservableClause other) =>
                other is CommitmentHeldClause c && Key == c.Key && RequirePastDue == c.RequirePastDue;

            public override int GetHashCode() => HashCode.Combine(2, Key, RequirePastDue);
        }

        public sealed class DirectSubjectClause : ObservableClause
        {
            public SubjectId Subject { get; }

            public DirectSubjectClause(SubjectId subject)
            {
                Subject = subject;
            }

            internal override bool IsSatisfiedBy(ObserverSnapshot snap, Confidence minConfidence)
            {
                return snap.SubjectId == Subject;
            }

            public override bool Equals(ObservableClause other) =>
                other is DirectSubjectClause c && Subject == c.Subject;

            public override int GetHashCode() => HashCode.Combine(3, Subject);
        }

        public sealed class DirectSubjectAnyClause : ObservableClause
        {
            private readonly SubjectId[] _subjects;
            public IReadOnlyList<SubjectId> Subjects => _subjects;

            public DirectSubjectAnyClause(IReadOnlyList<SubjectId> subjects)
            {
                if (subjects == null || subjects.Count == 0)
                {
                    throw new ArgumentException("DirectSubjectAny requires at least one SubjectId.", nameof(subjects));
                }

                var copy = new SubjectId[subjects.Count];
                for (int i = 0; i < subjects.Count; i++)
                {
                    copy[i] = subjects[i];
                }
                _subjects = copy;
            }

            internal override bool IsSatisfiedBy(ObserverSnapshot snap, Confidence minConfidence)
            {
                for (int i = 0; i < _subjects.Length; i++)
                {
                    if (snap.SubjectId == _subjects[i])
                    {
                        return true;
                    }
                }

                return false;
            }

            public override bool Equals(ObservableClause other)
            {
                if (!(other is DirectSubjectAnyClause c) || _subjects.Length != c._subjects.Length)
                {
                    return false;
                }

                for (int i = 0; i < _subjects.Length; i++)
                {
                    if (_subjects[i] != c._subjects[i])
                    {
                        return false;
                    }
                }

                return true;
            }

            public override int GetHashCode()
            {
                var hc = new HashCode();
                hc.Add(4);
                for (int i = 0; i < _subjects.Length; i++)
                {
                    hc.Add(_subjects[i]);
                }
                return hc.ToHashCode();
            }
        }

        public sealed class PressureOrProvenanceForVictimOrEmployerClause : ObservableClause
        {
            public SubjectId Victim { get; }
            public SubjectId Employer { get; }
            public SubjectId AttributedActor { get; }
            public EntityId Fact { get; }

            public PressureOrProvenanceForVictimOrEmployerClause(
                SubjectId victim,
                SubjectId employer,
                SubjectId attributedActor,
                EntityId fact)
            {
                Victim = victim;
                Employer = employer;
                AttributedActor = attributedActor;
                Fact = fact;
            }

            internal override bool IsSatisfiedBy(ObserverSnapshot snap, Confidence minConfidence)
            {
                if (snap.SubjectId == Employer)
                {
                    return true;
                }

                if (snap.SubjectId != Victim)
                {
                    return false;
                }

                IReadOnlyList<PressureView> pressures = snap.Pressures;
                for (int i = 0; i < pressures.Count; i++)
                {
                    PressureView p = pressures[i];
                    if (p.Magnitude.Value > 0u
                        && p.Source is PressureSource.SubjectSource ss
                        && ss.Id == AttributedActor)
                    {
                        return true;
                    }
                }

                IReadOnlyList<KnowledgeView> known = snap.Knowledge;
                for (int i = 0; i < known.Count; i++)
                {
                    KnowledgeView k = known[i];
                    if (k.Fact != Fact || k.Confidence < minConfidence)
                    {
                        continue;
                    }

                    if (k.Standing is FactStandingView.ClaimedStanding cs && cs.By == AttributedActor)
                    {
                        return true;
                    }

                    if (k.Source is KnowledgeSourceView.ToldSource ts && ts.By == AttributedActor)
                    {
                        return true;
                    }
                }

                return false;
            }

            internal override bool IsSatisfiedBy(ObserverSnapshot snap, ObserverSnapshotIndex index, Confidence minConfidence)
            {
                if (index == null)
                {
                    return IsSatisfiedBy(snap, minConfidence);
                }

                if (snap.SubjectId == Employer)
                {
                    return true;
                }

                if (snap.SubjectId != Victim)
                {
                    return false;
                }

                if (index.HasSubjectPressure(AttributedActor))
                {
                    return true;
                }

                if (index.TryGetKnowledge(Fact, out KnowledgeView k) && k.Confidence >= minConfidence)
                {
                    if (k.Standing is FactStandingView.ClaimedStanding cs && cs.By == AttributedActor)
                    {
                        return true;
                    }

                    if (k.Source is KnowledgeSourceView.ToldSource ts && ts.By == AttributedActor)
                    {
                        return true;
                    }
                }

                return false;
            }

            public override bool Equals(ObservableClause other) =>
                other is PressureOrProvenanceForVictimOrEmployerClause c
                && Victim == c.Victim
                && Employer == c.Employer
                && AttributedActor == c.AttributedActor
                && Fact == c.Fact;

            public override int GetHashCode() =>
                HashCode.Combine(5, Victim, Employer, AttributedActor, Fact);
        }
    }

    public sealed class SifterOptions
    {
        public int MaxPoolSize { get; }
        public int MaxIdleCommits { get; }
        public int MaxCompletedThreads { get; }
        public int ReputationStreakThreshold { get; }
        public uint SqueezePressureThreshold { get; }
        public int MaxEmittedKeys { get; }
        public int MaxSignatureCounts { get; }
        public int MaxPatternCounts { get; }
        public int MaxRetainedFacts { get; }

        public SifterOptions(
            int maxPoolSize = 512,
            int maxIdleCommits = 250,
            int maxCompletedThreads = 512,
            int reputationStreakThreshold = 3,
            uint squeezePressureThreshold = 2,
            int maxEmittedKeys = 4096,
            int maxSignatureCounts = 4096,
            int maxPatternCounts = 1024,
            int maxRetainedFacts = 8192)
        {
            if (maxPoolSize <= 0) throw new ArgumentOutOfRangeException(nameof(maxPoolSize));
            if (maxIdleCommits < 0) throw new ArgumentOutOfRangeException(nameof(maxIdleCommits));
            if (maxCompletedThreads <= 0) throw new ArgumentOutOfRangeException(nameof(maxCompletedThreads));
            if (reputationStreakThreshold <= 0) throw new ArgumentOutOfRangeException(nameof(reputationStreakThreshold));
            if (squeezePressureThreshold == 0) throw new ArgumentOutOfRangeException(nameof(squeezePressureThreshold));
            if (maxEmittedKeys <= 0) throw new ArgumentOutOfRangeException(nameof(maxEmittedKeys));
            if (maxSignatureCounts <= 0) throw new ArgumentOutOfRangeException(nameof(maxSignatureCounts));
            if (maxPatternCounts <= 0) throw new ArgumentOutOfRangeException(nameof(maxPatternCounts));
            if (maxRetainedFacts <= 0) throw new ArgumentOutOfRangeException(nameof(maxRetainedFacts));

            MaxPoolSize = maxPoolSize;
            MaxIdleCommits = maxIdleCommits;
            MaxCompletedThreads = maxCompletedThreads;
            ReputationStreakThreshold = reputationStreakThreshold;
            SqueezePressureThreshold = squeezePressureThreshold;
            MaxEmittedKeys = maxEmittedKeys;
            MaxSignatureCounts = maxSignatureCounts;
            MaxPatternCounts = maxPatternCounts;
            MaxRetainedFacts = maxRetainedFacts;
        }
    }

    public sealed class SifterDiagnostics
    {
        public int LivePartials { get; }
        public long EvictedPartials { get; }
        public long ExpiredPartials { get; }
        public long CompletedTotal { get; }
        public long EvictedThreads { get; }
        public int CompletedThreads { get; }
        public long ProcessedCommits { get; }

        public SifterDiagnostics(
            int livePartials,
            long evictedPartials,
            long expiredPartials,
            long completedTotal,
            long evictedThreads,
            int completedThreads,
            long processedCommits)
        {
            LivePartials = livePartials;
            EvictedPartials = evictedPartials;
            ExpiredPartials = expiredPartials;
            CompletedTotal = completedTotal;
            EvictedThreads = evictedThreads;
            CompletedThreads = completedThreads;
            ProcessedCommits = processedCommits;
        }
    }

    public sealed class DetectedArc
    {
        private readonly ulong[] _supportingRevisions;
        private readonly ObservableClause[] _observableRequirements;

        public WorldId WorldId { get; }
        public ThreadId ThreadId { get; }
        public PatternId PatternId { get; }
        public uint PatternVersion { get; }
        public uint SalienceStu { get; }
        public int Specificity { get; }
        public ulong AnchorRevision { get; }
        public ulong CompletedAtRevision { get; }
        public IReadOnlyList<ulong> SupportingRevisions => _supportingRevisions;
        public ThreadBindings Bindings { get; }
        public IReadOnlyList<ObservableClause> ObservableRequirements => _observableRequirements;

        public DetectedArc(
            WorldId worldId,
            ThreadId threadId,
            PatternId patternId,
            uint patternVersion,
            uint salienceStu,
            int specificity,
            ulong anchorRevision,
            ulong completedAtRevision,
            IReadOnlyList<ulong> supportingRevisions,
            ThreadBindings bindings,
            IReadOnlyList<ObservableClause> observableRequirements)
        {
            WorldId = worldId;
            ThreadId = threadId;
            PatternId = patternId;
            PatternVersion = patternVersion;
            SalienceStu = salienceStu;
            Specificity = specificity;
            AnchorRevision = anchorRevision;
            CompletedAtRevision = completedAtRevision;

            if (supportingRevisions == null || supportingRevisions.Count == 0)
            {
                _supportingRevisions = Array.Empty<ulong>();
            }
            else
            {
                var copy = new ulong[supportingRevisions.Count];
                for (int i = 0; i < supportingRevisions.Count; i++)
                {
                    copy[i] = supportingRevisions[i];
                }
                _supportingRevisions = copy;
            }

            Bindings = bindings ?? throw new ArgumentNullException(nameof(bindings));

            if (observableRequirements == null || observableRequirements.Count == 0)
            {
                _observableRequirements = Array.Empty<ObservableClause>();
            }
            else
            {
                var copy = new ObservableClause[observableRequirements.Count];
                for (int i = 0; i < observableRequirements.Count; i++)
                {
                    copy[i] = observableRequirements[i] ?? throw new ArgumentNullException(nameof(observableRequirements));
                }
                _observableRequirements = copy;
            }
        }

        public bool IsObservableBy(ObserverSnapshot snap, Confidence minConfidence = Confidence.Believed)
        {
            return IsObservableBy(snap, index: null, minConfidence);
        }

        internal bool IsObservableBy(
            ObserverSnapshot snap,
            ObserverSnapshotIndex index,
            Confidence minConfidence)
        {
            if (snap == null) return false;
            if (snap.WorldId != WorldId) return false;
            if (snap.Revision < CompletedAtRevision) return false;
            if (snap.Retired) return false;
            if (_observableRequirements.Length == 0) return false;

            for (int i = 0; i < _observableRequirements.Length; i++)
            {
                if (!_observableRequirements[i].IsSatisfiedBy(snap, index, minConfidence))
                {
                    return false;
                }
            }

            return true;
        }

        public bool IsObservableBy(
            AetherlightObserverView observerView,
            SubjectId observer,
            Confidence minConfidence = Confidence.Believed)
        {
            if (observerView == null) throw new ArgumentNullException(nameof(observerView));
            ObserverSnapshot snap = observerView.GetKnowledge(observer);
            return IsObservableBy(snap, minConfidence);
        }
    }

    public sealed class SifterSnapshot
    {
        public WorldId WorldId { get; }
        public ulong NextRevision { get; }
        public IReadOnlyList<DetectedArc> RankedThreads { get; }
        public SifterDiagnostics Diagnostics { get; }

        public SifterSnapshot(
            WorldId worldId,
            ulong nextRevision,
            IReadOnlyList<DetectedArc> rankedThreads,
            SifterDiagnostics diagnostics)
        {
            WorldId = worldId;
            NextRevision = nextRevision;
            RankedThreads = rankedThreads ?? Array.Empty<DetectedArc>();
            Diagnostics = diagnostics ?? throw new ArgumentNullException(nameof(diagnostics));
        }
    }
}
