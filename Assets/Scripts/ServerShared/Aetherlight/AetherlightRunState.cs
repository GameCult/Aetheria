using System;
using System.Collections.Generic;
using Aetheria.Aetherlight.Sifter;
using Aetheria.Aetherlight.Weaver;
using GameCult.Caching;
using MessagePack;

namespace Aetheria.Aetherlight
{
    [CultDocument("aetheria.aetherlightrunstate", "1"), CultGlobal, MessagePackObject]
    public sealed class AetherlightRunState
    {
        [Key(0)]
        public byte[] JournalBytes;

        [Key(1)]
        public ulong ExpectedRevision;

        [Key(2)]
        public string ExpectedStateDigest;

        [Key(3)]
        public List<SavedSeenBeat> SeenBeats = new List<SavedSeenBeat>();

        public IReadOnlyList<SeenBeatRecord> ToSeenBeatRecords()
        {
            if (SeenBeats == null || SeenBeats.Count == 0)
            {
                return Array.Empty<SeenBeatRecord>();
            }

            var seenKeys = new HashSet<SavedSeenBeatKey>();
            var converted = new List<SeenBeatRecord>(SeenBeats.Count);

            for (int i = 0; i < SeenBeats.Count; i++)
            {
                SavedSeenBeat entry = SeenBeats[i];
                if (entry == null)
                {
                    throw new InvalidOperationException($"SavedSeenBeat at index {i} is null.");
                }

                if (entry.Observer == Guid.Empty)
                {
                    throw new InvalidOperationException($"SavedSeenBeat at index {i} has empty Observer.");
                }

                if (entry.AnchorSubject == Guid.Empty)
                {
                    throw new InvalidOperationException($"SavedSeenBeat at index {i} has empty AnchorSubject.");
                }

                if ((entry.ThreadP0 | entry.ThreadP1 | entry.ThreadP2 | entry.ThreadP3) == 0UL)
                {
                    throw new InvalidOperationException($"SavedSeenBeat at index {i} has empty ThreadId.");
                }

                if (string.IsNullOrWhiteSpace(entry.StoryletId))
                {
                    throw new InvalidOperationException($"SavedSeenBeat at index {i} has empty StoryletId.");
                }

                if (!Enum.IsDefined(typeof(DeliverySurface), entry.Surface))
                {
                    throw new InvalidOperationException($"SavedSeenBeat at index {i} has invalid Surface '{entry.Surface}'.");
                }

                if (!Enum.IsDefined(typeof(StoryletRepeatability), entry.Repeatability))
                {
                    throw new InvalidOperationException($"SavedSeenBeat at index {i} has invalid Repeatability '{entry.Repeatability}'.");
                }

                if (entry.FireCount < 1u)
                {
                    throw new InvalidOperationException($"SavedSeenBeat at index {i} must have FireCount >= 1.");
                }

                var key = new SavedSeenBeatKey(
                    entry.Observer,
                    entry.StoryletId,
                    entry.ThreadP0,
                    entry.ThreadP1,
                    entry.ThreadP2,
                    entry.ThreadP3,
                    entry.Surface);

                if (!seenKeys.Add(key))
                {
                    throw new InvalidOperationException(
                        $"Duplicate SavedSeenBeat key ({entry.Observer}, '{entry.StoryletId}', {entry.Surface}).");
                }

                converted.Add(new SeenBeatRecord(
                    new SubjectId(entry.Observer),
                    new StoryletId(entry.StoryletId),
                    new ThreadId(entry.ThreadP0, entry.ThreadP1, entry.ThreadP2, entry.ThreadP3),
                    new SubjectId(entry.AnchorSubject),
                    (DeliverySurface)entry.Surface,
                    (StoryletRepeatability)entry.Repeatability,
                    new FictionalMinutes(entry.LastFiredAt),
                    entry.LastFiredRevision,
                    entry.FireCount));
            }

            return converted;
        }

        public static AetherlightRunState FromSeenBeatRecords(
            byte[] journalBytes,
            ulong expectedRevision,
            string expectedStateDigest,
            IReadOnlyList<SeenBeatRecord> seen)
        {
            if (journalBytes == null || journalBytes.Length == 0)
            {
                throw new ArgumentException("JournalBytes cannot be null or empty.", nameof(journalBytes));
            }

            if (string.IsNullOrWhiteSpace(expectedStateDigest))
            {
                throw new ArgumentException("ExpectedStateDigest cannot be null or whitespace.", nameof(expectedStateDigest));
            }

            var savedBeats = new List<SavedSeenBeat>(seen != null ? seen.Count : 0);
            if (seen != null)
            {
                for (int i = 0; i < seen.Count; i++)
                {
                    SeenBeatRecord item = seen[i] ?? throw new ArgumentException("Seen beat element cannot be null.", nameof(seen));
                    savedBeats.Add(new SavedSeenBeat
                    {
                        Observer = item.Observer.Value,
                        StoryletId = item.StoryletId.Value,
                        ThreadP0 = item.ThreadId.P0,
                        ThreadP1 = item.ThreadId.P1,
                        ThreadP2 = item.ThreadId.P2,
                        ThreadP3 = item.ThreadId.P3,
                        AnchorSubject = item.AnchorSubject.Value,
                        Surface = (int)item.Surface,
                        Repeatability = (int)item.Repeatability,
                        LastFiredAt = item.LastFiredAt.Value,
                        LastFiredRevision = item.LastFiredRevision,
                        FireCount = item.FireCount,
                    });
                }
            }

            return new AetherlightRunState
            {
                JournalBytes = journalBytes,
                ExpectedRevision = expectedRevision,
                ExpectedStateDigest = expectedStateDigest,
                SeenBeats = savedBeats,
            };
        }

        private readonly struct SavedSeenBeatKey : IEquatable<SavedSeenBeatKey>
        {
            private readonly Guid _observer;
            private readonly string _storyletId;
            private readonly ulong _p0;
            private readonly ulong _p1;
            private readonly ulong _p2;
            private readonly ulong _p3;
            private readonly int _surface;

            public SavedSeenBeatKey(
                Guid observer,
                string storyletId,
                ulong p0,
                ulong p1,
                ulong p2,
                ulong p3,
                int surface)
            {
                _observer = observer;
                _storyletId = storyletId;
                _p0 = p0;
                _p1 = p1;
                _p2 = p2;
                _p3 = p3;
                _surface = surface;
            }

            public bool Equals(SavedSeenBeatKey other) =>
                _observer == other._observer
                && string.Equals(_storyletId, other._storyletId, StringComparison.Ordinal)
                && _p0 == other._p0
                && _p1 == other._p1
                && _p2 == other._p2
                && _p3 == other._p3
                && _surface == other._surface;

            public override bool Equals(object obj) => obj is SavedSeenBeatKey other && Equals(other);

            public override int GetHashCode()
            {
                var hc = new HashCode();
                hc.Add(_observer);
                hc.Add(_storyletId, StringComparer.Ordinal);
                hc.Add(_p0);
                hc.Add(_p1);
                hc.Add(_p2);
                hc.Add(_p3);
                hc.Add(_surface);
                return hc.ToHashCode();
            }
        }
    }

    [MessagePackObject]
    public sealed class SavedSeenBeat
    {
        [Key(0)]
        public Guid Observer;

        [Key(1)]
        public string StoryletId;

        [Key(2)]
        public ulong ThreadP0;

        [Key(3)]
        public ulong ThreadP1;

        [Key(4)]
        public ulong ThreadP2;

        [Key(5)]
        public ulong ThreadP3;

        [Key(6)]
        public Guid AnchorSubject;

        [Key(7)]
        public int Surface;

        [Key(8)]
        public int Repeatability;

        [Key(9)]
        public ulong LastFiredAt;

        [Key(10)]
        public ulong LastFiredRevision;

        [Key(11)]
        public uint FireCount;

        [Key(12)]
        [CultElementId]
        public string Id = "";
    }
}
