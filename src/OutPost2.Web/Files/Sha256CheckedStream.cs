using System.Security.Cryptography;

namespace OutPost2.Web.Files.Internal;

/// <summary>Thrown when an upload's bytes do not hash to what its sender said they would.</summary>
public sealed class ContentHashMismatchException()
    : Exception("The body did not match the SHA-256 its sender gave.");

/// <summary>
/// A read-only wrapper that hashes what passes through it and, at the end of the body,
/// throws if the digest is not the one promised in <c>X-Content-SHA256</c> (OP2-308).
/// <para>
/// Throwing at the end rather than checking afterwards is the point. The staging service
/// reads the body to its end before it stores anything, so an exception from the last read
/// leaves nothing behind — no object, no row — exactly as <see cref="CappedStream"/> does for
/// a body that runs long. A check made after the upload returned would have to undo a file
/// that was briefly real.
/// </para>
/// </summary>
public sealed class Sha256CheckedStream(Stream inner, byte[] expected) : Stream
{
    private readonly IncrementalHash _sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private bool _checked;

    /// <summary>
    /// The header's value as a digest, or null when it is not one: exactly 64 hex digits.
    /// Upper case is taken too — the header is specified lower case, but refusing a correct
    /// digest over its case would only teach senders to stop sending it.
    /// </summary>
    public static byte[]? Parse(string? header)
    {
        var s = header?.Trim();
        if (s is not { Length: 64 } || !s.All(Uri.IsHexDigit)) return null;
        return Convert.FromHexString(s);
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count) =>
        Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        var n = inner.Read(buffer);
        if (buffer.Length > 0) Take(buffer[..Math.Max(n, 0)]);
        return n;
    }

    public override async ValueTask<int> ReadAsync(
        Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var n = await inner.ReadAsync(buffer, cancellationToken);
        if (buffer.Length > 0) Take(buffer.Span[..Math.Max(n, 0)]);
        return n;
    }

    public override Task<int> ReadAsync(
        byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    private void Take(ReadOnlySpan<byte> read)
    {
        if (read.Length > 0)
        {
            _sha.AppendData(read);
            return;
        }

        // Nothing read into a buffer that had room is the end of the body. Checked once: a
        // caller that reads past the end again must not re-run it on a finalised hash.
        if (_checked) return;
        _checked = true;

        if (!CryptographicOperations.FixedTimeEquals(_sha.GetHashAndReset(), expected))
            throw new ContentHashMismatchException();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _sha.Dispose();
        base.Dispose(disposing);
    }

    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
