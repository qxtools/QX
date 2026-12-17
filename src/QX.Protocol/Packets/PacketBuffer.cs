using System.Buffers;

namespace Qx.Protocol;

/// <summary>Represents a growable byte buffer that holds a packet body in memory rented from the shared pool.</summary>
/// <remarks>Dispose the buffer to return its memory to the pool.</remarks>
/// <param name="minimumCapacity">The minimum initial capacity in bytes. The default is 32.</param>
public sealed class PacketBuffer(int minimumCapacity = PacketBuffer.InitialCapacity) : IDisposable
{
    const int InitialCapacity = 32;

    private byte[]? _buffer = ArrayPool<byte>.Shared.Rent(Math.Max(minimumCapacity, InitialCapacity));

    public int Length { get; private set; }

    public Span<byte> Span
    {
        get
        {
            byte[]? buf = Volatile.Read(ref _buffer);
            ObjectDisposedException.ThrowIf(buf is null, this);
            return buf.AsSpan(0, Length);
        }
    }

    public PacketBuffer(ReadOnlySpan<byte> data)
        : this(data.Length)
    {
        Length = data.Length;
        data.CopyTo(Span);
    }

    public PacketBuffer(in ReadOnlySequence<byte> data)
        : this((int)data.Length)
    {
        Length = (int)data.Length;
        data.CopyTo(Span);
    }

    public void Grow(int min)
    {
        byte[]? buf = Volatile.Read(ref _buffer);
        ObjectDisposedException.ThrowIf(buf is null, this);
        ArgumentOutOfRangeException.ThrowIfNegative(min);

        if (buf.Length < min)
        {
            int capacity = Math.Max(buf.Length, InitialCapacity);
            while (capacity < min)
                capacity <<= 1;

            byte[] next = ArrayPool<byte>.Shared.Rent(capacity);
            buf.AsSpan(0, Length).CopyTo(next);
            byte[]? old = Interlocked.Exchange(ref _buffer, next);
            if (old is not null)
                ArrayPool<byte>.Shared.Return(old);
        }

        if (Length < min)
            Length = min;
    }

    public Span<byte> Allocate(int start, int length)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _buffer) is null, this);
        ArgumentOutOfRangeException.ThrowIfNegative(start);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(start, Length);

        Grow(start + length);
        return Span[start..(start + length)];
    }

    public Span<byte> Resize(Range range, int length)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _buffer) is null, this);
        ArgumentOutOfRangeException.ThrowIfNegative(length);

        var (start, preLen) = range.GetOffsetAndLength(Length);
        int diff = length - preLen;

        if (diff > 0)
        {
            Grow(Length + diff);
            Span[(start + preLen)..^diff].CopyTo(Span[(start + length)..]);
        }
        else if (diff < 0)
        {
            Span[(start + preLen)..].CopyTo(Span[(start + length)..^-diff]);
            Length += diff;
        }

        return Span[start..(start + length)];
    }

    public void Clear()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _buffer) is null, this);
        Length = 0;
    }

    public void Dispose()
    {
        byte[]? old = Interlocked.Exchange(ref _buffer, null);
        if (old is not null)
            ArrayPool<byte>.Shared.Return(old);
    }

    public PacketBuffer Copy() => new(Span);
}
