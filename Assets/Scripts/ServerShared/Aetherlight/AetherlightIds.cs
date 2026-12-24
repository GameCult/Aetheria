using System;

namespace Aetheria.Aetherlight
{
    public enum Confidence
    {
        Doubted = 0,
        Believed = 1,
        Certain = 2,
    }

    public enum SubjectKind
    {
        Person = 0,
        Institution = 1,
        Population = 2,
    }

    public enum EntityKind
    {
        Place = 0,
        Resource = 1,
        Fact = 2,
        Channel = 3,
    }

    public enum EdgeKind
    {
        Route = 0,
    }

    public enum CommitmentKind
    {
        Routine = 0,
        Obligation = 1,
        Goal = 2,
    }

    public enum CustodySlot
    {
        Carrier = 0,
        Pod = 1,
        Airlock = 2,
        Aboard = 3,
    }

    public enum ReputationAspect
    {
        Capability = 0,
        Discretion = 1,
    }

    public readonly struct WorldId : IEquatable<WorldId>, IComparable<WorldId>
    {
        public static readonly WorldId Empty = new WorldId(Guid.Empty);
        public Guid Value { get; }

        public WorldId(Guid value) { Value = value; }
        public bool IsEmpty => Value == Guid.Empty;
        public static WorldId Parse(string value) => new WorldId(Guid.Parse(value));
        public static bool TryParse(string value, out WorldId id)
        {
            if (Guid.TryParse(value, out Guid guid)) { id = new WorldId(guid); return true; }
            id = default; return false;
        }
        public bool Equals(WorldId other) => Value.Equals(other.Value);
        public override bool Equals(object obj) => obj is WorldId other && Equals(other);
        public override int GetHashCode() => Value.GetHashCode();
        public int CompareTo(WorldId other) => Value.CompareTo(other.Value);
        public override string ToString() => Value.ToString("D");
        public static bool operator ==(WorldId left, WorldId right) => left.Equals(right);
        public static bool operator !=(WorldId left, WorldId right) => !left.Equals(right);
    }

    public readonly struct CommandId : IEquatable<CommandId>, IComparable<CommandId>
    {
        public static readonly CommandId Empty = new CommandId(Guid.Empty);
        public Guid Value { get; }

        public CommandId(Guid value) { Value = value; }
        public bool IsEmpty => Value == Guid.Empty;
        public static CommandId Parse(string value) => new CommandId(Guid.Parse(value));
        public static bool TryParse(string value, out CommandId id)
        {
            if (Guid.TryParse(value, out Guid guid)) { id = new CommandId(guid); return true; }
            id = default; return false;
        }
        public bool Equals(CommandId other) => Value.Equals(other.Value);
        public override bool Equals(object obj) => obj is CommandId other && Equals(other);
        public override int GetHashCode() => Value.GetHashCode();
        public int CompareTo(CommandId other) => Value.CompareTo(other.Value);
        public override string ToString() => Value.ToString("D");
        public static bool operator ==(CommandId left, CommandId right) => left.Equals(right);
        public static bool operator !=(CommandId left, CommandId right) => !left.Equals(right);
    }

    public readonly struct SubjectId : IEquatable<SubjectId>, IComparable<SubjectId>
    {
        public static readonly SubjectId Empty = new SubjectId(Guid.Empty);
        public Guid Value { get; }

        public SubjectId(Guid value) { Value = value; }
        public bool IsEmpty => Value == Guid.Empty;
        public static SubjectId Parse(string value) => new SubjectId(Guid.Parse(value));
        public static bool TryParse(string value, out SubjectId id)
        {
            if (Guid.TryParse(value, out Guid guid)) { id = new SubjectId(guid); return true; }
            id = default; return false;
        }
        public bool Equals(SubjectId other) => Value.Equals(other.Value);
        public override bool Equals(object obj) => obj is SubjectId other && Equals(other);
        public override int GetHashCode() => Value.GetHashCode();
        public int CompareTo(SubjectId other) => Value.CompareTo(other.Value);
        public override string ToString() => Value.ToString("D");
        public static bool operator ==(SubjectId left, SubjectId right) => left.Equals(right);
        public static bool operator !=(SubjectId left, SubjectId right) => !left.Equals(right);
    }

    public readonly struct EntityId : IEquatable<EntityId>, IComparable<EntityId>
    {
        public static readonly EntityId Empty = new EntityId(Guid.Empty);
        public Guid Value { get; }

        public EntityId(Guid value) { Value = value; }
        public bool IsEmpty => Value == Guid.Empty;
        public static EntityId Parse(string value) => new EntityId(Guid.Parse(value));
        public static bool TryParse(string value, out EntityId id)
        {
            if (Guid.TryParse(value, out Guid guid)) { id = new EntityId(guid); return true; }
            id = default; return false;
        }
        public bool Equals(EntityId other) => Value.Equals(other.Value);
        public override bool Equals(object obj) => obj is EntityId other && Equals(other);
        public override int GetHashCode() => Value.GetHashCode();
        public int CompareTo(EntityId other) => Value.CompareTo(other.Value);
        public override string ToString() => Value.ToString("D");
        public static bool operator ==(EntityId left, EntityId right) => left.Equals(right);
        public static bool operator !=(EntityId left, EntityId right) => !left.Equals(right);
    }

    public readonly struct EdgeId : IEquatable<EdgeId>, IComparable<EdgeId>
    {
        public static readonly EdgeId Empty = new EdgeId(Guid.Empty);
        public Guid Value { get; }

        public EdgeId(Guid value) { Value = value; }
        public bool IsEmpty => Value == Guid.Empty;
        public static EdgeId Parse(string value) => new EdgeId(Guid.Parse(value));
        public static bool TryParse(string value, out EdgeId id)
        {
            if (Guid.TryParse(value, out Guid guid)) { id = new EdgeId(guid); return true; }
            id = default; return false;
        }
        public bool Equals(EdgeId other) => Value.Equals(other.Value);
        public override bool Equals(object obj) => obj is EdgeId other && Equals(other);
        public override int GetHashCode() => Value.GetHashCode();
        public int CompareTo(EdgeId other) => Value.CompareTo(other.Value);
        public override string ToString() => Value.ToString("D");
        public static bool operator ==(EdgeId left, EdgeId right) => left.Equals(right);
        public static bool operator !=(EdgeId left, EdgeId right) => !left.Equals(right);
    }

    public readonly struct AffordanceId : IEquatable<AffordanceId>, IComparable<AffordanceId>
    {
        public static readonly AffordanceId Empty = new AffordanceId(Guid.Empty);
        public Guid Value { get; }

        public AffordanceId(Guid value) { Value = value; }
        public bool IsEmpty => Value == Guid.Empty;
        public static AffordanceId Parse(string value) => new AffordanceId(Guid.Parse(value));
        public static bool TryParse(string value, out AffordanceId id)
        {
            if (Guid.TryParse(value, out Guid guid)) { id = new AffordanceId(guid); return true; }
            id = default; return false;
        }
        public bool Equals(AffordanceId other) => Value.Equals(other.Value);
        public override bool Equals(object obj) => obj is AffordanceId other && Equals(other);
        public override int GetHashCode() => Value.GetHashCode();
        public int CompareTo(AffordanceId other) => Value.CompareTo(other.Value);
        public override string ToString() => Value.ToString("D");
        public static bool operator ==(AffordanceId left, AffordanceId right) => left.Equals(right);
        public static bool operator !=(AffordanceId left, AffordanceId right) => !left.Equals(right);
    }

    public readonly struct EventId : IEquatable<EventId>, IComparable<EventId>
    {
        public static readonly EventId Empty = new EventId(Guid.Empty);
        public Guid Value { get; }

        public EventId(Guid value) { Value = value; }
        public bool IsEmpty => Value == Guid.Empty;
        public static EventId Parse(string value) => new EventId(Guid.Parse(value));
        public static bool TryParse(string value, out EventId id)
        {
            if (Guid.TryParse(value, out Guid guid)) { id = new EventId(guid); return true; }
            id = default; return false;
        }
        public bool Equals(EventId other) => Value.Equals(other.Value);
        public override bool Equals(object obj) => obj is EventId other && Equals(other);
        public override int GetHashCode() => Value.GetHashCode();
        public int CompareTo(EventId other) => Value.CompareTo(other.Value);
        public override string ToString() => Value.ToString("D");
        public static bool operator ==(EventId left, EventId right) => left.Equals(right);
        public static bool operator !=(EventId left, EventId right) => !left.Equals(right);
    }

    public readonly struct PrincipalId : IEquatable<PrincipalId>, IComparable<PrincipalId>
    {
        private readonly string _value;
        public string Value => _value ?? string.Empty;

        public PrincipalId(string value)
        {
            _value = value ?? throw new ArgumentNullException(nameof(value));
        }

        public bool Equals(PrincipalId other) => string.Equals(Value, other.Value, StringComparison.Ordinal);
        public override bool Equals(object obj) => obj is PrincipalId other && Equals(other);
        public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Value);
        public int CompareTo(PrincipalId other) => StringComparer.Ordinal.Compare(Value, other.Value);
        public override string ToString() => Value;
        public static bool operator ==(PrincipalId left, PrincipalId right) => left.Equals(right);
        public static bool operator !=(PrincipalId left, PrincipalId right) => !left.Equals(right);
    }

    public readonly struct Statement : IEquatable<Statement>, IComparable<Statement>
    {
        private readonly string _value;
        public string Value => _value ?? string.Empty;

        public Statement(string value)
        {
            _value = value ?? throw new ArgumentNullException(nameof(value));
        }

        public bool Equals(Statement other) => string.Equals(Value, other.Value, StringComparison.Ordinal);
        public override bool Equals(object obj) => obj is Statement other && Equals(other);
        public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Value);
        public int CompareTo(Statement other) => StringComparer.Ordinal.Compare(Value, other.Value);
        public override string ToString() => Value;
        public static bool operator ==(Statement left, Statement right) => left.Equals(right);
        public static bool operator !=(Statement left, Statement right) => !left.Equals(right);
    }

    public readonly struct AffordanceKindName : IEquatable<AffordanceKindName>, IComparable<AffordanceKindName>
    {
        private readonly string _value;
        public string Value => _value ?? string.Empty;

        public AffordanceKindName(string value)
        {
            _value = value ?? throw new ArgumentNullException(nameof(value));
        }

        public bool Equals(AffordanceKindName other) => string.Equals(Value, other.Value, StringComparison.Ordinal);
        public override bool Equals(object obj) => obj is AffordanceKindName other && Equals(other);
        public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Value);
        public int CompareTo(AffordanceKindName other) => StringComparer.Ordinal.Compare(Value, other.Value);
        public override string ToString() => Value;
        public static bool operator ==(AffordanceKindName left, AffordanceKindName right) => left.Equals(right);
        public static bool operator !=(AffordanceKindName left, AffordanceKindName right) => !left.Equals(right);
    }

    public readonly struct Role : IEquatable<Role>, IComparable<Role>
    {
        private readonly string _value;
        public string Value => _value ?? string.Empty;

        public Role(string value)
        {
            _value = value ?? throw new ArgumentNullException(nameof(value));
        }

        public bool Equals(Role other) => string.Equals(Value, other.Value, StringComparison.Ordinal);
        public override bool Equals(object obj) => obj is Role other && Equals(other);
        public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Value);
        public int CompareTo(Role other) => StringComparer.Ordinal.Compare(Value, other.Value);
        public override string ToString() => Value;
        public static bool operator ==(Role left, Role right) => left.Equals(right);
        public static bool operator !=(Role left, Role right) => !left.Equals(right);
    }

    public readonly struct OfficeName : IEquatable<OfficeName>, IComparable<OfficeName>
    {
        private readonly string _value;
        public string Value => _value ?? string.Empty;

        public OfficeName(string value)
        {
            _value = value ?? throw new ArgumentNullException(nameof(value));
        }

        public bool Equals(OfficeName other) => string.Equals(Value, other.Value, StringComparison.Ordinal);
        public override bool Equals(object obj) => obj is OfficeName other && Equals(other);
        public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Value);
        public int CompareTo(OfficeName other) => StringComparer.Ordinal.Compare(Value, other.Value);
        public override string ToString() => Value;
        public static bool operator ==(OfficeName left, OfficeName right) => left.Equals(right);
        public static bool operator !=(OfficeName left, OfficeName right) => !left.Equals(right);
    }

    public readonly struct AuthorityKindName : IEquatable<AuthorityKindName>, IComparable<AuthorityKindName>
    {
        private readonly string _value;
        public string Value => _value ?? string.Empty;

        public AuthorityKindName(string value)
        {
            _value = value ?? throw new ArgumentNullException(nameof(value));
        }

        public bool Equals(AuthorityKindName other) => string.Equals(Value, other.Value, StringComparison.Ordinal);
        public override bool Equals(object obj) => obj is AuthorityKindName other && Equals(other);
        public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Value);
        public int CompareTo(AuthorityKindName other) => StringComparer.Ordinal.Compare(Value, other.Value);
        public override string ToString() => Value;
        public static bool operator ==(AuthorityKindName left, AuthorityKindName right) => left.Equals(right);
        public static bool operator !=(AuthorityKindName left, AuthorityKindName right) => !left.Equals(right);
    }

    public readonly struct GrievanceKindName : IEquatable<GrievanceKindName>, IComparable<GrievanceKindName>
    {
        private readonly string _value;
        public string Value => _value ?? string.Empty;

        public GrievanceKindName(string value)
        {
            _value = value ?? throw new ArgumentNullException(nameof(value));
        }

        public bool Equals(GrievanceKindName other) => string.Equals(Value, other.Value, StringComparison.Ordinal);
        public override bool Equals(object obj) => obj is GrievanceKindName other && Equals(other);
        public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Value);
        public int CompareTo(GrievanceKindName other) => StringComparer.Ordinal.Compare(Value, other.Value);
        public override string ToString() => Value;
        public static bool operator ==(GrievanceKindName left, GrievanceKindName right) => left.Equals(right);
        public static bool operator !=(GrievanceKindName left, GrievanceKindName right) => !left.Equals(right);
    }

    public readonly struct DraftHandle : IEquatable<DraftHandle>, IComparable<DraftHandle>
    {
        private readonly string _value;
        public string Value => _value ?? string.Empty;

        public DraftHandle(string value)
        {
            _value = value ?? throw new ArgumentNullException(nameof(value));
        }

        public bool Equals(DraftHandle other) => string.Equals(Value, other.Value, StringComparison.Ordinal);
        public override bool Equals(object obj) => obj is DraftHandle other && Equals(other);
        public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Value);
        public int CompareTo(DraftHandle other) => StringComparer.Ordinal.Compare(Value, other.Value);
        public override string ToString() => Value;
        public static bool operator ==(DraftHandle left, DraftHandle right) => left.Equals(right);
        public static bool operator !=(DraftHandle left, DraftHandle right) => !left.Equals(right);
    }

    public readonly struct ImportKey : IEquatable<ImportKey>, IComparable<ImportKey>
    {
        private readonly string _schema;
        private readonly string _recordKey;

        public string Schema => _schema ?? string.Empty;
        public string RecordKey => _recordKey ?? string.Empty;

        public ImportKey(string schema, string recordKey)
        {
            _schema = schema ?? throw new ArgumentNullException(nameof(schema));
            _recordKey = recordKey ?? throw new ArgumentNullException(nameof(recordKey));
        }

        public bool Equals(ImportKey other) =>
            string.Equals(Schema, other.Schema, StringComparison.Ordinal) &&
            string.Equals(RecordKey, other.RecordKey, StringComparison.Ordinal);

        public override bool Equals(object obj) => obj is ImportKey other && Equals(other);

        public override int GetHashCode() => HashCode.Combine(
            StringComparer.Ordinal.GetHashCode(Schema),
            StringComparer.Ordinal.GetHashCode(RecordKey));

        public int CompareTo(ImportKey other)
        {
            int cmp = StringComparer.Ordinal.Compare(Schema, other.Schema);
            return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(RecordKey, other.RecordKey);
        }

        public override string ToString() => $"{Schema}:{RecordKey}";
        public static bool operator ==(ImportKey left, ImportKey right) => left.Equals(right);
        public static bool operator !=(ImportKey left, ImportKey right) => !left.Equals(right);
    }

    public readonly struct FictionalMinutes : IEquatable<FictionalMinutes>, IComparable<FictionalMinutes>
    {
        public ulong Value { get; }

        public FictionalMinutes(ulong value) { Value = value; }
        public bool Equals(FictionalMinutes other) => Value == other.Value;
        public override bool Equals(object obj) => obj is FictionalMinutes other && Equals(other);
        public override int GetHashCode() => Value.GetHashCode();
        public int CompareTo(FictionalMinutes other) => Value.CompareTo(other.Value);
        public override string ToString() => Value.ToString();
        public static bool operator ==(FictionalMinutes left, FictionalMinutes right) => left.Equals(right);
        public static bool operator !=(FictionalMinutes left, FictionalMinutes right) => !left.Equals(right);
    }

    public readonly struct TickMinutes : IEquatable<TickMinutes>, IComparable<TickMinutes>
    {
        public const uint MinMinutes = 1;
        public const uint MaxMinutes = 525_600;

        public uint Value { get; }

        public TickMinutes(uint value) { Value = value; }
        public bool IsInRange => Value >= MinMinutes && Value <= MaxMinutes;
        public bool Equals(TickMinutes other) => Value == other.Value;
        public override bool Equals(object obj) => obj is TickMinutes other && Equals(other);
        public override int GetHashCode() => Value.GetHashCode();
        public int CompareTo(TickMinutes other) => Value.CompareTo(other.Value);
        public override string ToString() => Value.ToString();
        public static bool operator ==(TickMinutes left, TickMinutes right) => left.Equals(right);
        public static bool operator !=(TickMinutes left, TickMinutes right) => !left.Equals(right);
    }

    public readonly struct Cost : IEquatable<Cost>, IComparable<Cost>
    {
        public uint Value { get; }

        public Cost(uint value) { Value = value; }
        public bool Equals(Cost other) => Value == other.Value;
        public override bool Equals(object obj) => obj is Cost other && Equals(other);
        public override int GetHashCode() => Value.GetHashCode();
        public int CompareTo(Cost other) => Value.CompareTo(other.Value);
        public override string ToString() => Value.ToString();
        public static bool operator ==(Cost left, Cost right) => left.Equals(right);
        public static bool operator !=(Cost left, Cost right) => !left.Equals(right);
    }

    public readonly struct Quantity : IEquatable<Quantity>, IComparable<Quantity>
    {
        public ulong Value { get; }

        public Quantity(ulong value) { Value = value; }
        public bool Equals(Quantity other) => Value == other.Value;
        public override bool Equals(object obj) => obj is Quantity other && Equals(other);
        public override int GetHashCode() => Value.GetHashCode();
        public int CompareTo(Quantity other) => Value.CompareTo(other.Value);
        public override string ToString() => Value.ToString();
        public static bool operator ==(Quantity left, Quantity right) => left.Equals(right);
        public static bool operator !=(Quantity left, Quantity right) => !left.Equals(right);
    }

    public readonly struct PressureMagnitude : IEquatable<PressureMagnitude>, IComparable<PressureMagnitude>
    {
        public uint Value { get; }

        public PressureMagnitude(uint value) { Value = value; }
        public bool Equals(PressureMagnitude other) => Value == other.Value;
        public override bool Equals(object obj) => obj is PressureMagnitude other && Equals(other);
        public override int GetHashCode() => Value.GetHashCode();
        public int CompareTo(PressureMagnitude other) => Value.CompareTo(other.Value);
        public override string ToString() => Value.ToString();
        public static bool operator ==(PressureMagnitude left, PressureMagnitude right) => left.Equals(right);
        public static bool operator !=(PressureMagnitude left, PressureMagnitude right) => !left.Equals(right);
    }

    public readonly struct CommitmentKey : IEquatable<CommitmentKey>, IComparable<CommitmentKey>
    {
        public CommandId Command { get; }
        public uint Index { get; }

        public CommitmentKey(CommandId command, uint index)
        {
            Command = command;
            Index = index;
        }

        public bool Equals(CommitmentKey other) => Command.Equals(other.Command) && Index == other.Index;
        public override bool Equals(object obj) => obj is CommitmentKey other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(Command, Index);

        public int CompareTo(CommitmentKey other)
        {
            int cmp = Command.CompareTo(other.Command);
            return cmp != 0 ? cmp : Index.CompareTo(other.Index);
        }

        public override string ToString() => $"{Command}:{Index}";
        public static bool operator ==(CommitmentKey left, CommitmentKey right) => left.Equals(right);
        public static bool operator !=(CommitmentKey left, CommitmentKey right) => !left.Equals(right);
    }
}
