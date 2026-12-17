using System.Collections.ObjectModel;

namespace Qx.Protocol;

/// <summary>Represents the registry of declared messages, looked up by key or by Flash name.</summary>
public sealed class MessageRegistry
{
    private readonly Dictionary<MessageKey, MessageDescriptor> _by_key;
    private readonly Dictionary<(MessageDirection Direction, string Name), MessageDescriptor> _by_name;
    private Dictionary<MessageKey, MessageDescriptor>? _legacy_by_key;

    public MessageRegistry(IEnumerable<MessageDescriptor> descriptors)
    {
        ArgumentNullException.ThrowIfNull(descriptors);

        MessageDescriptor[] ordered = descriptors as MessageDescriptor[] ?? descriptors.ToArray();
        var by_key = new Dictionary<MessageKey, MessageDescriptor>(600);
        var by_name = new Dictionary<(MessageDirection, string), MessageDescriptor>(ordered.Length + 64, DirectionNameComparer.Instance);

        foreach (MessageDescriptor descriptor in ordered)
        {
            ArgumentNullException.ThrowIfNull(descriptor);
            if (descriptor.HasExplicitKey && !by_key.TryAdd(descriptor.Key, descriptor))
                throw new InvalidDataException($"Message key '{descriptor.Key}' is declared more than once.");

            foreach (string name in descriptor.Names)
            {
                var lookup = (descriptor.Direction, name);
                if (by_name.TryGetValue(lookup, out MessageDescriptor? existing))
                {
                    throw new InvalidDataException(
                        $"Name '{name}' for {descriptor.Direction} belongs to both '{existing.Key}' and '{descriptor.Key}'.");
                }
                by_name.Add(lookup, descriptor);
            }
        }

        Descriptors = Array.AsReadOnly(ordered);
        _by_key = by_key;
        _by_name = by_name;
    }

    public IReadOnlyList<MessageDescriptor> Descriptors { get; }

    public int Count => Descriptors.Count;

    public int NameCount => _by_name.Count;

    public bool TryGet(MessageKey key, out MessageDescriptor descriptor)
    {
        if (_by_key.TryGetValue(key, out descriptor!))
            return true;
        if (key.Value.StartsWith("legacy.", StringComparison.Ordinal))
            return GetLegacyIndex().TryGetValue(key, out descriptor!);
        return false;
    }

    public bool TryGet(
        MessageDirection direction,
        string name,
        out MessageDescriptor descriptor)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            descriptor = null!;
            return false;
        }

        return _by_name.TryGetValue((direction, name), out descriptor!);
    }

    private Dictionary<MessageKey, MessageDescriptor> GetLegacyIndex()
    {
        Dictionary<MessageKey, MessageDescriptor>? existing = Volatile.Read(ref _legacy_by_key);
        if (existing is not null)
            return existing;
        var built = new Dictionary<MessageKey, MessageDescriptor>();
        foreach (MessageDescriptor descriptor in Descriptors)
        {
            if (!descriptor.HasExplicitKey)
                built.TryAdd(descriptor.Key, descriptor);
        }
        return Interlocked.CompareExchange(ref _legacy_by_key, built, null) ?? built;
    }
}

internal sealed class DirectionNameComparer : IEqualityComparer<(MessageDirection Direction, string Name)>
{
    public static readonly DirectionNameComparer Instance = new();

    public bool Equals((MessageDirection Direction, string Name) x, (MessageDirection Direction, string Name) y) =>
        x.Direction == y.Direction && string.Equals(x.Name, y.Name, StringComparison.OrdinalIgnoreCase);

    public int GetHashCode((MessageDirection Direction, string Name) obj) =>
        HashCode.Combine(obj.Direction, StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Name));
}
