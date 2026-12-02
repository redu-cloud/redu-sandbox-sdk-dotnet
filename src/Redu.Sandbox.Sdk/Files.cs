using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Redu.Sandbox;

// Files in a sandbox: GET and PUT /v1/sandboxes/{id}/files?path=. They need the redu API version that adds them; an
// API from before answers 404 not_found.

public sealed partial class SandboxService
{
    /// <summary>The most one file read answers with: 8 MiB. A longer file is read in ranges.</summary>
    public const int FileReadMaxBytes = 8 << 20;

    /// <summary>The largest file WriteFileAsync sends: 12 MiB less 64 KiB (12517376 bytes), as the API takes it.</summary>
    public const int FileWriteMaxBytes = (12 << 20) - (64 << 10);

    private static readonly Regex ModeRe = new("^[0-7]{3,4}$", RegexOptions.CultureInvariant);
    private static readonly Regex ContentRangeRe = new(@"^bytes\s+(\d+)-(\d+)/(\d+|\*)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static string FileRoute(string id, string path)
    {
        string pid = Seg(id, nameof(id));
        if (path is null || !path.StartsWith("/", StringComparison.Ordinal))
        {
            throw new ArgumentException("redu: path must be an absolute path, starting with /", nameof(path));
        }
        if (path.Length > 4096)
        {
            throw new ArgumentException("redu: path must be at most 4096 characters", nameof(path));
        }
        if (path.Contains('\0'))
        {
            throw new ArgumentException("redu: path must not contain a NUL character", nameof(path));
        }
        return "/v1/sandboxes/" + pid + "/files?path=" + Uri.EscapeDataString(path);
    }

    private static ReduException FileReadUnexpected(Answer a, string route) =>
        new(a.Status, ReduErrorCodes.UnexpectedAnswer, $"redu answered HTTP {a.Status} to the file's read, which this client does not recognise.")
        {
            Method = "GET",
            Path = route,
        };

    private static readonly Payload RawRead = new() { RawAnswer = true };

    /// <summary>
    /// Sends GET /v1/sandboxes/{id}/files?path=: a whole file of at most 8 MiB. A longer one is 413 file_too_large (its
    /// message says the size): read it with ReadLargeFileAsync, ReadFileRangesAsync or ReadFileRangeAsync. 404
    /// file_not_found when the sandbox has no such file. Not sent again by the client on a lost answer.
    /// </summary>
    public async Task<byte[]> ReadFileAsync(string id, string path, CancellationToken cancellationToken = default)
    {
        string route = FileRoute(id, path);
        Answer a = await _t.SendAsync("GET", route, RawRead, null, cancellationToken).ConfigureAwait(false);
        if (a.Status == 200 || a.Status == 206)
        {
            return a.Body;
        }
        throw FileReadUnexpected(a, route);
    }

    /// <summary>
    /// Sends GET /v1/sandboxes/{id}/files?path= with a Range: length bytes from offset (to the end when length is 0), at
    /// most 8 MiB per answer: a longer range is answered with its first 8 MiB, so read Next to see where the part ended.
    /// 416 range_not_satisfiable when offset is at or past the end of the file.
    /// </summary>
    public async Task<FileRange> ReadFileRangeAsync(string id, string path, long offset, long length = 0, CancellationToken cancellationToken = default)
    {
        string route = FileRoute(id, path);
        if (offset < 0 || length < 0)
        {
            throw new ArgumentOutOfRangeException(offset < 0 ? nameof(offset) : nameof(length), "redu: offset and length cannot be negative");
        }
        string rng = "bytes=" + offset.ToString(CultureInfo.InvariantCulture) + "-";
        if (length > 0)
        {
            rng += (offset + length - 1).ToString(CultureInfo.InvariantCulture);
        }
        Answer a = await _t.SendAsync("GET", route, RawRead, new Dictionary<string, string> { ["Range"] = rng }, cancellationToken).ConfigureAwait(false);
        switch (a.Status)
        {
            case 200:
                return new FileRange(a.Body, 0, a.Body.LongLength, a.Body.LongLength);
            case 206:
                long first = offset, size = -1;
                Match m = ContentRangeRe.Match((a.ContentRange ?? "").Trim());
                if (m.Success)
                {
                    first = long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                    if (m.Groups[3].Value != "*")
                    {
                        size = long.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
                    }
                }
                return new FileRange(a.Body, first, first + a.Body.LongLength, size);
        }
        throw FileReadUnexpected(a, route);
    }

    /// <summary>
    /// Reads a file of any size part by part (at most ChunkBytes, 8 MiB, per request) from Offset, yielding each part as
    /// it comes, so a large file never has to be held whole. It ends at the end of the file (its size, an empty part, or
    /// a 416 past the end). An empty file yields nothing.
    /// </summary>
    public IAsyncEnumerable<FileRange> ReadFileRangesAsync(string id, string path, FileReadOptions? options = null, CancellationToken cancellationToken = default)
    {
        FileRoute(id, path);
        long offset = options?.Offset ?? 0;
        long chunk = options?.ChunkBytes ?? 0;
        if (offset < 0 || chunk < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "redu: Offset and ChunkBytes cannot be negative");
        }
        if (chunk == 0 || chunk > FileReadMaxBytes)
        {
            chunk = FileReadMaxBytes;
        }
        return ReadRangesCore(id, path, offset, chunk, cancellationToken);
    }

    private async IAsyncEnumerable<FileRange> ReadRangesCore(string id, string path, long offset, long chunk, [EnumeratorCancellation] CancellationToken ct)
    {
        while (true)
        {
            FileRange? part;
            try
            {
                part = await ReadFileRangeAsync(id, path, offset, chunk, ct).ConfigureAwait(false);
            }
            catch (ReduException e) when (e.Status == 416)
            {
                // The range starts at or after the end of the file: it has been read to its end.
                part = null;
            }
            if (part is null || part.Data.Length == 0)
            {
                yield break;
            }
            yield return part;
            if (part.Next <= offset || (part.Size >= 0 && part.Next >= part.Size))
            {
                yield break;
            }
            offset = part.Next;
        }
    }

    /// <summary>Reads a file of any size in ranges (ReadFileRangesAsync) and writes it to destination, returning how many bytes it wrote.</summary>
    public async Task<long> ReadLargeFileAsync(string id, string path, Stream destination, FileReadOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (destination is null)
        {
            throw new ArgumentNullException(nameof(destination));
        }
        long n = 0;
        await foreach (FileRange part in ReadFileRangesAsync(id, path, options, cancellationToken).ConfigureAwait(false))
        {
            await destination.WriteAsync(part.Data, cancellationToken).ConfigureAwait(false);
            n += part.Data.LongLength;
        }
        return n;
    }

    /// <summary>
    /// Sends PUT /v1/sandboxes/{id}/files?path=: data written to path, replacing a file that is there and creating
    /// missing parent folders; Mode sets its permission bits. At most <see cref="FileWriteMaxBytes"/> (12517376): a
    /// larger file is refused before anything is sent. Not sent again by the client on a lost answer (writing the same
    /// bytes again is safe).
    /// </summary>
    public async Task<WrittenFile> WriteFileAsync(string id, string path, ReadOnlyMemory<byte> data, WriteFileOptions? options = null, CancellationToken cancellationToken = default)
    {
        string route = FileRoute(id, path);
        if (data.Length > FileWriteMaxBytes)
        {
            throw new ArgumentException($"redu: a file written to a sandbox is at most {FileWriteMaxBytes} bytes; this one is {data.Length}", nameof(data));
        }
        if (!string.IsNullOrEmpty(options?.Mode))
        {
            if (!ModeRe.IsMatch(options!.Mode!))
            {
                throw new ArgumentException("redu: Mode must be 3 or 4 octal digits, such as \"644\" or \"0755\"", nameof(options));
            }
            route += "&mode=" + options.Mode;
        }
        var payload = new Payload { Data = data.ToArray(), ContentType = "application/octet-stream" };
        Answer a = await _t.SendAsync("PUT", route, payload, null, cancellationToken).ConfigureAwait(false);
        if (a.Status == 200 && Json.ObjectOf(a.Body) is JsonElement m && Json.TryField(m, "bytes", out _) && Json.Decode<WrittenFile>(m) is WrittenFile w)
        {
            return w;
        }
        throw Transport.Unexpected(a, "PUT", route, "the file's write");
    }
}
