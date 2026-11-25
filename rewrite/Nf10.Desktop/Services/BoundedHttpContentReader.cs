using System.Buffers;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Nf10.Desktop.Services;

internal static class BoundedHttpContentReader
{


    public static async Task<int> ReadWithStallTimeoutAsync(
        Stream input,
        Memory<byte> buffer,
        TimeSpan stallTimeout,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (stallTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(stallTimeout));
        }

        ct.ThrowIfCancellationRequested();
        using var stallCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stallCts.CancelAfter(stallTimeout);
        try
        {
            return await input.ReadAsync(buffer, stallCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"No response bytes were received within {stallTimeout.TotalSeconds:0}s; treating the download as stalled.");
        }
    }

    public static async Task<string> ReadUtf8Async(HttpContent content, int maxBytes, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (maxBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxBytes));
        }

        if (content.Headers.ContentLength is long declaredLength && (declaredLength < 0 || declaredLength > maxBytes))
        {
            throw new InvalidDataException($"Response exceeds the {maxBytes} byte limit.");
        }

        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var buffer = new MemoryStream(
            content.Headers.ContentLength is long knownLength && knownLength >= 0
                ? (int)Math.Min(knownLength, maxBytes)
                : 16 * 1024);
        var rented = ArrayPool<byte>.Shared.Rent(81_920);
        try
        {
            var total = 0;
            while (true)
            {
                var read = await stream.ReadAsync(rented.AsMemory(0, rented.Length), ct).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                if (read > maxBytes - total)
                {
                    throw new InvalidDataException($"Response exceeds the {maxBytes} byte limit.");
                }

                buffer.Write(rented, 0, read);
                total += read;
            }

            return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, total);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }
}
