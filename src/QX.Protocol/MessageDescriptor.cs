namespace Qx.Protocol;

/// <summary>Represents a message declared in the message registry, with its key, direction and Flash names.</summary>
public sealed class MessageDescriptor
{
    private MessageKey _key;
    private readonly string? _legacy_identity;
    private readonly int _legacy_occurrence;

    public MessageDescriptor(
        MessageKey key,
        MessageDirection direction,
        IEnumerable<string> names,
        bool hasExplicitKey)
    {
        if (key.IsEmpty)
            throw new ArgumentException("A message descriptor requires a key.", nameof(key));
        if (direction is not (MessageDirection.In or MessageDirection.Out))
            throw new ArgumentOutOfRangeException(nameof(direction), direction, "A message descriptor requires one direction.");
        ArgumentNullException.ThrowIfNull(names);

        var declared = new List<string>();
        foreach (string name in names)
        {
            if (string.IsNullOrWhiteSpace(name) || name != name.Trim())
                throw new ArgumentException("A message name must be trimmed and not empty.", nameof(names));
            if (declared.Contains(name, StringComparer.OrdinalIgnoreCase))
                throw new InvalidDataException($"Message '{key}' declares duplicate name '{name}'.");
            declared.Add(name);
        }

        if (declared.Count == 0)
            throw new ArgumentException("A message descriptor requires at least one name.", nameof(names));

        _key = key;
        Direction = direction;
        HasExplicitKey = hasExplicitKey;
        Names = declared.AsReadOnly();
    }

    internal MessageDescriptor(
        MessageDirection direction,
        IReadOnlyList<string> names,
        string legacyIdentity,
        int legacyOccurrence)
    {
        Direction = direction;
        HasExplicitKey = false;
        Names = names;
        _legacy_identity = legacyIdentity;
        _legacy_occurrence = legacyOccurrence;
    }

    public MessageKey Key
    {
        get
        {
            if (!_key.IsEmpty)
                return _key;
            MessageKey computed = MessageKey.Legacy(Direction, _legacy_identity!, _legacy_occurrence);
            _key = computed;
            return computed;
        }
    }

    public MessageDirection Direction { get; }

    public bool HasExplicitKey { get; }

    public string Name => Names[0];

    public IReadOnlyList<string> Names { get; }
}
