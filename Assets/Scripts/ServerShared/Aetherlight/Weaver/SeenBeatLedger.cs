using System;
using System.Collections.Generic;
using Aetheria.Aetherlight;
using Aetheria.Aetherlight.Sifter;

namespace Aetheria.Aetherlight.Weaver
{
    public sealed class SeenBeatRecord : IEquatable<SeenBeatRecord>
    {
        public SubjectId Observer { get; }
        public StoryletId StoryletId { get; }
        public ThreadId ThreadId { get; }
        public SubjectId AnchorSubject { get; }
        public DeliverySurface Surface { get; }
        public StoryletRepeatability Repeatability { get; }
        public FictionalMinutes LastFiredAt { get; }
        public ulong LastFiredRevision { get; }
        public uint FireCount { get; }

        public SeenBeatRecord(
            SubjectId observer,
            StoryletId storyletId,
            ThreadId threadId,
            SubjectId anchorSubject,
            DeliverySurface surface,
            StoryletRepeatability repeatability,
            FictionalMinutes lastFiredAt,
            ulong lastFiredRevision,
            uint fireCount)
        {
            Observer = observer;
            StoryletId = storyletId;
            ThreadId = threadId;
            AnchorSubject = anchorSubject;
            Surface = surface;
            Repeatability = repeatability;
            LastFiredAt = lastFiredAt;
            LastFiredRevision = lastFiredRevision;
            FireCount = fireCount;
        }

        public bool Equals(SeenBeatRecord other)
        {
            if (ReferenceEquals(this, other)) return true;
            if (other == null) return false;

            return Observer == other.Observer
                && StoryletId == other.StoryletId
                && ThreadId == other.ThreadId
                && AnchorSubject == other.AnchorSubject
                && Surface == other.Surface
                && Repeatability == other.Repeatability
                && LastFiredAt == other.LastFiredAt
                && LastFiredRevision == other.LastFiredRevision
                && FireCount == other.FireCount;
        }

        public override bool Equals(object obj) => Equals(obj as SeenBeatRecord);

        public override int GetHashCode()
        {
            var hc = new HashCode();
            hc.Add(Observer);
            hc.Add(StoryletId.Value, StringComparer.Ordinal);
            hc.Add(ThreadId);
            hc.Add(AnchorSubject);
            hc.Add((int)Surface);
            hc.Add((int)Repeatability);
            hc.Add(LastFiredAt);
            hc.Add(LastFiredRevision);
            hc.Add(FireCount);
            return hc.ToHashCode();
        }
    }

    public sealed class SeenBeatLedger
    {
        private readonly struct SeenBeatKey : IEquatable<SeenBeatKey>, IComparable<SeenBeatKey>
        {
            public SubjectId Observer { get; }
            public StoryletId StoryletId { get; }
            public ThreadId ThreadId { get; }
            public DeliverySurface Surface { get; }

            public SeenBeatKey(
                SubjectId observer,
                StoryletId storyletId,
                ThreadId threadId,
                DeliverySurface surface)
            {
                Observer = observer;
                StoryletId = storyletId;
                ThreadId = threadId;
                Surface = surface;
            }

            public bool Equals(SeenBeatKey other) =>
                Observer == other.Observer
                && StoryletId == other.StoryletId
                && ThreadId == other.ThreadId
                && Surface == other.Surface;

            public override bool Equals(object obj) => obj is SeenBeatKey other && Equals(other);

            public override int GetHashCode()
            {
                var hc = new HashCode();
                hc.Add(Observer);
                hc.Add(StoryletId.Value, StringComparer.Ordinal);
                hc.Add(ThreadId);
                hc.Add((int)Surface);
                return hc.ToHashCode();
            }

            public int CompareTo(SeenBeatKey other)
            {
                int cmp = Observer.CompareTo(other.Observer);
                if (cmp != 0) return cmp;
                cmp = StoryletId.CompareTo(other.StoryletId);
                if (cmp != 0) return cmp;
                cmp = ThreadId.CompareTo(other.ThreadId);
                if (cmp != 0) return cmp;
                return ((int)Surface).CompareTo((int)other.Surface);
            }
        }

        private readonly Dictionary<SeenBeatKey, SeenBeatRecord> _entries =
            new Dictionary<SeenBeatKey, SeenBeatRecord>();

        public int Count => _entries.Count;

        public bool IsEligible(
            SubjectId observer,
            StoryletId storyletId,
            ThreadId threadId,
            SubjectId anchorSubject,
            DeliverySurface surface,
            StoryletRepeatability repeatability,
            ulong cooldownMinutes,
            FictionalMinutes now)
        {
            if (!Enum.IsDefined(typeof(DeliverySurface), surface))
            {
                throw new ArgumentOutOfRangeException(nameof(surface));
            }

            if (!Enum.IsDefined(typeof(StoryletRepeatability), repeatability))
            {
                throw new ArgumentOutOfRangeException(nameof(repeatability));
            }

            if (observer.IsEmpty || storyletId.IsEmpty || threadId.IsEmpty || anchorSubject.IsEmpty)
            {
                return false;
            }

            foreach (KeyValuePair<SeenBeatKey, SeenBeatRecord> kvp in _entries)
            {
                SeenBeatRecord entry = kvp.Value;

                if (repeatability == StoryletRepeatability.OncePerThread
                    && entry.Observer == observer
                    && entry.ThreadId == threadId
                    && entry.Surface == surface)
                {
                    return false;
                }

                bool sameAnchorSlot = entry.Observer == observer
                    && entry.StoryletId == storyletId
                    && entry.AnchorSubject == anchorSubject;

                bool samePrimaryKey = kvp.Key.Observer == observer
                    && kvp.Key.StoryletId == storyletId
                    && kvp.Key.ThreadId == threadId
                    && kvp.Key.Surface == surface;

                if (sameAnchorSlot || samePrimaryKey)
                {
                    // Check clock rollback BEFORE cooldown == 0 shortcut.
                    if (now.Value < entry.LastFiredAt.Value)
                    {
                        return false;
                    }

                    // Subtraction is overflow-safe because now.Value >= entry.LastFiredAt.Value.
                    if (cooldownMinutes > 0UL && (now.Value - entry.LastFiredAt.Value) < cooldownMinutes)
                    {
                        return false;
                    }
                }
            }

            return true;
        }

        public void MarkDelivered(WovenBeat beat, FictionalMinutes firedAt, ulong firedRevision)
        {
            if (beat == null) throw new ArgumentNullException(nameof(beat));

            MarkDelivered(
                beat.Observer,
                beat.StoryletId,
                beat.CausalReceipt.ThreadId,
                beat.AnchorSubject,
                beat.Surface,
                beat.Repeatability,
                firedAt,
                firedRevision);
        }

        public void MarkDelivered(
            SubjectId observer,
            StoryletId storyletId,
            ThreadId threadId,
            SubjectId anchorSubject,
            DeliverySurface surface,
            StoryletRepeatability repeatability,
            FictionalMinutes firedAt,
            ulong firedRevision)
        {
            if (observer.IsEmpty) throw new ArgumentException("Observer SubjectId cannot be empty.", nameof(observer));
            if (storyletId.IsEmpty) throw new ArgumentException("StoryletId cannot be empty.", nameof(storyletId));
            if (threadId.IsEmpty) throw new ArgumentException("ThreadId cannot be empty.", nameof(threadId));
            if (anchorSubject.IsEmpty) throw new ArgumentException("AnchorSubject cannot be empty.", nameof(anchorSubject));
            if (!Enum.IsDefined(typeof(DeliverySurface), surface)) throw new ArgumentOutOfRangeException(nameof(surface));
            if (!Enum.IsDefined(typeof(StoryletRepeatability), repeatability)) throw new ArgumentOutOfRangeException(nameof(repeatability));

            var key = new SeenBeatKey(observer, storyletId, threadId, surface);
            if (_entries.TryGetValue(key, out SeenBeatRecord existing))
            {
                if (existing.Repeatability != repeatability)
                {
                    throw new InvalidOperationException(
                        $"Repeatability mismatch for '{storyletId}' on '{threadId}': existing '{existing.Repeatability}', delivered '{repeatability}'.");
                }

                if (existing.AnchorSubject != anchorSubject)
                {
                    throw new InvalidOperationException(
                        $"AnchorSubject mismatch for '{storyletId}' on '{threadId}': existing '{existing.AnchorSubject}', delivered '{anchorSubject}'.");
                }

                var nextFiredAt = new FictionalMinutes(Math.Max(existing.LastFiredAt.Value, firedAt.Value));
                ulong nextRevision = Math.Max(existing.LastFiredRevision, firedRevision);
                uint nextFireCount = existing.FireCount == uint.MaxValue ? uint.MaxValue : existing.FireCount + 1u;

                _entries[key] = new SeenBeatRecord(
                    observer,
                    storyletId,
                    threadId,
                    anchorSubject,
                    surface,
                    repeatability,
                    nextFiredAt,
                    nextRevision,
                    nextFireCount);
            }
            else
            {
                _entries.Add(
                    key,
                    new SeenBeatRecord(
                        observer,
                        storyletId,
                        threadId,
                        anchorSubject,
                        surface,
                        repeatability,
                        firedAt,
                        firedRevision,
                        1u));
            }
        }

        public bool TryGetRecord(
            SubjectId observer,
            StoryletId storyletId,
            ThreadId threadId,
            DeliverySurface surface,
            out SeenBeatRecord value)
        {
            return _entries.TryGetValue(new SeenBeatKey(observer, storyletId, threadId, surface), out value);
        }

        public IReadOnlyList<SeenBeatRecord> CaptureRecords()
        {
            if (_entries.Count == 0)
            {
                return Array.Empty<SeenBeatRecord>();
            }

            var list = new List<SeenBeatRecord>(_entries.Count);
            foreach (SeenBeatRecord item in _entries.Values)
            {
                list.Add(item);
            }

            list.Sort(static (a, b) =>
            {
                int cmp = a.Observer.CompareTo(b.Observer);
                if (cmp != 0) return cmp;
                cmp = a.StoryletId.CompareTo(b.StoryletId);
                if (cmp != 0) return cmp;
                cmp = a.ThreadId.CompareTo(b.ThreadId);
                if (cmp != 0) return cmp;
                return ((int)a.Surface).CompareTo((int)b.Surface);
            });

            return list;
        }

        public static SeenBeatLedger FromRecords(IEnumerable<SeenBeatRecord> entries)
        {
            if (entries == null) throw new ArgumentNullException(nameof(entries));

            var ledger = new SeenBeatLedger();
            foreach (SeenBeatRecord item in entries)
            {
                if (item == null)
                {
                    throw new ArgumentException("SeenBeatRecord element cannot be null.", nameof(entries));
                }

                if (item.Observer.IsEmpty)
                {
                    throw new ArgumentException("SeenBeatRecord.Observer cannot be empty.", nameof(entries));
                }

                if (item.StoryletId.IsEmpty)
                {
                    throw new ArgumentException("SeenBeatRecord.StoryletId cannot be empty.", nameof(entries));
                }

                if (item.ThreadId.IsEmpty)
                {
                    throw new ArgumentException("SeenBeatRecord.ThreadId cannot be empty.", nameof(entries));
                }

                if (item.AnchorSubject.IsEmpty)
                {
                    throw new ArgumentException("SeenBeatRecord.AnchorSubject cannot be empty.", nameof(entries));
                }

                if (!Enum.IsDefined(typeof(DeliverySurface), item.Surface))
                {
                    throw new ArgumentException($"Invalid DeliverySurface '{item.Surface}'.", nameof(entries));
                }

                if (!Enum.IsDefined(typeof(StoryletRepeatability), item.Repeatability))
                {
                    throw new ArgumentException($"Invalid StoryletRepeatability '{item.Repeatability}'.", nameof(entries));
                }

                if (item.FireCount == 0u)
                {
                    throw new ArgumentException("SeenBeatRecord.FireCount must be at least 1.", nameof(entries));
                }

                var key = new SeenBeatKey(item.Observer, item.StoryletId, item.ThreadId, item.Surface);
                if (ledger._entries.ContainsKey(key))
                {
                    throw new ArgumentException(
                        $"Duplicate SeenBeatRecord key ({item.Observer}, {item.StoryletId}, {item.ThreadId}, {item.Surface}).",
                        nameof(entries));
                }

                ledger._entries.Add(key, item);
            }

            return ledger;
        }
    }
}
