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

        private readonly struct ThreadSurfaceKey : IEquatable<ThreadSurfaceKey>
        {
            public SubjectId Observer { get; }
            public ThreadId ThreadId { get; }
            public DeliverySurface Surface { get; }

            public ThreadSurfaceKey(SubjectId observer, ThreadId threadId, DeliverySurface surface)
            {
                Observer = observer;
                ThreadId = threadId;
                Surface = surface;
            }

            public bool Equals(ThreadSurfaceKey other) =>
                Observer == other.Observer
                && ThreadId == other.ThreadId
                && Surface == other.Surface;

            public override bool Equals(object obj) => obj is ThreadSurfaceKey other && Equals(other);

            public override int GetHashCode()
            {
                var hc = new HashCode();
                hc.Add(Observer);
                hc.Add(ThreadId);
                hc.Add((int)Surface);
                return hc.ToHashCode();
            }
        }

        private readonly struct AnchorSlotKey : IEquatable<AnchorSlotKey>
        {
            public SubjectId Observer { get; }
            public StoryletId StoryletId { get; }
            public SubjectId AnchorSubject { get; }

            public AnchorSlotKey(SubjectId observer, StoryletId storyletId, SubjectId anchorSubject)
            {
                Observer = observer;
                StoryletId = storyletId;
                AnchorSubject = anchorSubject;
            }

            public bool Equals(AnchorSlotKey other) =>
                Observer == other.Observer
                && StoryletId == other.StoryletId
                && AnchorSubject == other.AnchorSubject;

            public override bool Equals(object obj) => obj is AnchorSlotKey other && Equals(other);

            public override int GetHashCode()
            {
                var hc = new HashCode();
                hc.Add(Observer);
                hc.Add(StoryletId.Value, StringComparer.Ordinal);
                hc.Add(AnchorSubject);
                return hc.ToHashCode();
            }
        }

        public const int DefaultMaxEntries = 4096;

        private readonly Dictionary<SeenBeatKey, SeenBeatRecord> _entries =
            new Dictionary<SeenBeatKey, SeenBeatRecord>();

        private readonly Dictionary<ThreadSurfaceKey, int> _deliveredThreadSurfaceCounts =
            new Dictionary<ThreadSurfaceKey, int>();

        private readonly Dictionary<AnchorSlotKey, FictionalMinutes> _maxFiredAtByAnchor =
            new Dictionary<AnchorSlotKey, FictionalMinutes>();

        private readonly Dictionary<AnchorSlotKey, int> _anchorCounts =
            new Dictionary<AnchorSlotKey, int>();

        private readonly int _maxEntries;

        public SeenBeatLedger(int maxEntries = DefaultMaxEntries)
        {
            if (maxEntries <= 0) throw new ArgumentOutOfRangeException(nameof(maxEntries));
            _maxEntries = maxEntries;
        }

        public int MaxEntries => _maxEntries;

        public int Count => _entries.Count;

        internal int AnchorIndexCount => _maxFiredAtByAnchor.Count;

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

            if (repeatability == StoryletRepeatability.OncePerThread
                && _deliveredThreadSurfaceCounts.ContainsKey(new ThreadSurfaceKey(observer, threadId, surface)))
            {
                return false;
            }

            if (_maxFiredAtByAnchor.TryGetValue(
                    new AnchorSlotKey(observer, storyletId, anchorSubject),
                    out FictionalMinutes anchorLastFiredAt)
                && !IsCooldownSatisfied(anchorLastFiredAt, cooldownMinutes, now))
            {
                return false;
            }

            if (_entries.TryGetValue(
                    new SeenBeatKey(observer, storyletId, threadId, surface),
                    out SeenBeatRecord primaryRecord)
                && !IsCooldownSatisfied(primaryRecord.LastFiredAt, cooldownMinutes, now))
            {
                return false;
            }

            return true;
        }

        private static bool IsCooldownSatisfied(
            FictionalMinutes lastFiredAt,
            ulong cooldownMinutes,
            FictionalMinutes now)
        {
            // Check clock rollback BEFORE cooldown == 0 shortcut.
            if (now.Value < lastFiredAt.Value)
            {
                return false;
            }

            // Subtraction is overflow-safe because now.Value >= lastFiredAt.Value.
            return cooldownMinutes == 0UL || (now.Value - lastFiredAt.Value) >= cooldownMinutes;
        }

        private void IndexEntry(SeenBeatRecord record, bool isNewEntry)
        {
            if (isNewEntry && record.Repeatability == StoryletRepeatability.OncePerThread)
            {
                var tsKey = new ThreadSurfaceKey(record.Observer, record.ThreadId, record.Surface);
                _deliveredThreadSurfaceCounts.TryGetValue(tsKey, out int count);
                _deliveredThreadSurfaceCounts[tsKey] = count + 1;
            }

            var anchorKey = new AnchorSlotKey(record.Observer, record.StoryletId, record.AnchorSubject);
            if (isNewEntry)
            {
                _anchorCounts.TryGetValue(anchorKey, out int anchorCount);
                _anchorCounts[anchorKey] = anchorCount + 1;
            }

            if (!_maxFiredAtByAnchor.TryGetValue(anchorKey, out FictionalMinutes existing)
                || record.LastFiredAt.Value > existing.Value)
            {
                _maxFiredAtByAnchor[anchorKey] = record.LastFiredAt;
            }
        }

        private void EvictIfOverCap()
        {
            while (_entries.Count > _maxEntries)
            {
                bool hasVictim = false;
                SeenBeatKey victimKey = default;
                SeenBeatRecord victimRecord = null;

                foreach (KeyValuePair<SeenBeatKey, SeenBeatRecord> kvp in _entries)
                {
                    if (!hasVictim || CompareEvictionOrder(kvp.Key, kvp.Value, victimKey, victimRecord) < 0)
                    {
                        hasVictim = true;
                        victimKey = kvp.Key;
                        victimRecord = kvp.Value;
                    }
                }

                if (!hasVictim)
                {
                    break;
                }

                _entries.Remove(victimKey);
                if (victimRecord.Repeatability == StoryletRepeatability.OncePerThread)
                {
                    var tsKey = new ThreadSurfaceKey(victimRecord.Observer, victimRecord.ThreadId, victimRecord.Surface);
                    if (_deliveredThreadSurfaceCounts.TryGetValue(tsKey, out int count))
                    {
                        if (count <= 1)
                        {
                            _deliveredThreadSurfaceCounts.Remove(tsKey);
                        }
                        else
                        {
                            _deliveredThreadSurfaceCounts[tsKey] = count - 1;
                        }
                    }
                }

                var anchorKey = new AnchorSlotKey(victimRecord.Observer, victimRecord.StoryletId, victimRecord.AnchorSubject);
                if (_anchorCounts.TryGetValue(anchorKey, out int anchorCount))
                {
                    if (anchorCount <= 1)
                    {
                        _anchorCounts.Remove(anchorKey);
                        _maxFiredAtByAnchor.Remove(anchorKey);
                    }
                    else
                    {
                        _anchorCounts[anchorKey] = anchorCount - 1;
                        if (_maxFiredAtByAnchor.TryGetValue(anchorKey, out FictionalMinutes curMax)
                            && victimRecord.LastFiredAt.Value >= curMax.Value)
                        {
                            FictionalMinutes recomputed = default;
                            bool found = false;
                            foreach (SeenBeatRecord remaining in _entries.Values)
                            {
                                if (remaining.Observer == anchorKey.Observer
                                    && remaining.StoryletId == anchorKey.StoryletId
                                    && remaining.AnchorSubject == anchorKey.AnchorSubject
                                    && (!found || remaining.LastFiredAt.Value > recomputed.Value))
                                {
                                    recomputed = remaining.LastFiredAt;
                                    found = true;
                                }
                            }

                            if (found)
                            {
                                _maxFiredAtByAnchor[anchorKey] = recomputed;
                            }
                            else
                            {
                                _maxFiredAtByAnchor.Remove(anchorKey);
                            }
                        }
                    }
                }
            }
        }

        private static int CompareEvictionOrder(
            SeenBeatKey keyA,
            SeenBeatRecord a,
            SeenBeatKey keyB,
            SeenBeatRecord b)
        {
            int cmp = a.LastFiredRevision.CompareTo(b.LastFiredRevision);
            if (cmp != 0) return cmp;
            cmp = a.LastFiredAt.Value.CompareTo(b.LastFiredAt.Value);
            if (cmp != 0) return cmp;
            return keyA.CompareTo(keyB);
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

                var nextRecord = new SeenBeatRecord(
                    observer,
                    storyletId,
                    threadId,
                    anchorSubject,
                    surface,
                    repeatability,
                    nextFiredAt,
                    nextRevision,
                    nextFireCount);
                _entries[key] = nextRecord;
                IndexEntry(nextRecord, isNewEntry: false);
            }
            else
            {
                var nextRecord = new SeenBeatRecord(
                    observer,
                    storyletId,
                    threadId,
                    anchorSubject,
                    surface,
                    repeatability,
                    firedAt,
                    firedRevision,
                    1u);
                _entries.Add(key, nextRecord);
                IndexEntry(nextRecord, isNewEntry: true);
                EvictIfOverCap();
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

        public static SeenBeatLedger FromRecords(IEnumerable<SeenBeatRecord> entries, int maxEntries = DefaultMaxEntries)
        {
            if (entries == null) throw new ArgumentNullException(nameof(entries));

            var ledger = new SeenBeatLedger(maxEntries);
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
                ledger.IndexEntry(item, isNewEntry: true);
            }

            ledger.EvictIfOverCap();
            return ledger;
        }
    }
}
