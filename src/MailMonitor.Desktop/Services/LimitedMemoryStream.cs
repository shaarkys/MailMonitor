namespace MailMonitor.Desktop.Services;

/// <summary>Thrown when a download exceeds the size the shell is willing to hold in memory.</summary>
internal sealed class MessageTooLargeException : IOException
{
    public MessageTooLargeException()
        : base("The message is larger than the allowed size.")
    {
    }

    public MessageTooLargeException(string message)
        : base(message)
    {
    }

    public MessageTooLargeException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// In-memory download buffer that refuses to grow beyond a cap, independently of whether the provider
/// honours the <c>maxBytes</c> argument (provider output is untrusted).
/// </summary>
internal sealed class LimitedMemoryStream : MemoryStream
{
    private readonly long _maxBytes;

    public LimitedMemoryStream(long maxBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);
        _maxBytes = maxBytes;
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        EnsureCapacityFor(count);
        base.Write(buffer, offset, count);
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        EnsureCapacityFor(buffer.Length);
        base.Write(buffer);
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        EnsureCapacityFor(count);
        return base.WriteAsync(buffer, offset, count, cancellationToken);
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        EnsureCapacityFor(buffer.Length);
        return base.WriteAsync(buffer, cancellationToken);
    }

    public override void WriteByte(byte value)
    {
        EnsureCapacityFor(1);
        base.WriteByte(value);
    }

    public override void SetLength(long value)
    {
        if (value > _maxBytes)
        {
            throw new MessageTooLargeException();
        }

        base.SetLength(value);
    }

    private void EnsureCapacityFor(int count)
    {
        if (Position + count > _maxBytes)
        {
            throw new MessageTooLargeException();
        }
    }
}
