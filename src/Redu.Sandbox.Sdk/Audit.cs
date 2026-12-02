using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Redu.Sandbox;

// A sandbox's own audit log: GET /v1/sandboxes/{id}/audit?since=&limit=&kind=, each record as the sandbox service wrote
// it, and the check of its hash chain. It needs the API version of 20 Nov 2026 that adds it; an API from before answers
// 404 not_found.

/// <summary>
/// One event of a sandbox's audit log, as redu answered it: a record exactly as the sandbox service wrote it, or a
/// record withheld in its place (<see cref="Withheld"/> set), with its chain fields. Nothing of a record is renamed or
/// left out: <see cref="Record"/> is the whole record, and <see cref="Text"/> its own JSON text, which the chain hashes
/// (<see cref="AuditChain"/>). Its ToString shows no record's text or data, which can hold command lines.
/// </summary>
public sealed record AuditEvent
{
    /// <summary>Its place in the log: 1, 2, 3 without gaps.</summary>
    public long Seq { get; init; }

    /// <summary>
    /// What happened: exec.request, exec.result, exec.kill, file.write, file.read, egress.connect, egress.close,
    /// egress.error, egress.refused, rule.deny, rule.match, proc.exec, proc.exit, sandbox.claim, vm.paused, vm.resumed,
    /// vm.suspended, vm.snapshot, vm.destroyed and others.
    /// </summary>
    public string? Kind { get; init; }

    /// <summary>"api", "net", "rule", "engine" or "guest".</summary>
    public string? Source { get; init; }

    /// <summary>
    /// "host": written by the host from what it saw (an exec.result's exit code, durations and output are what the
    /// agent inside the sandbox answered); "guest": reported from inside the sandbox, which a program with root there
    /// can stop or forge.
    /// </summary>
    public string? Trust { get; init; }

    /// <summary>The h of the record before (64 zeros for seq 1).</summary>
    public string? Prev { get; init; }

    /// <summary>Its own h.</summary>
    public string? H { get; init; }

    /// <summary>The host's wall clock, in nanoseconds.</summary>
    public long? TNs { get; init; }

    /// <summary>The host's monotonic clock, in nanoseconds.</summary>
    public long? MonoNs { get; init; }

    /// <summary>The sandbox.</summary>
    public string? SandboxId { get; init; }

    /// <summary>What the record says, every number as written (never a command's env, its output or a file's content).</summary>
    public JsonNode? Data { get; init; }

    /// <summary>A withheld record's time (ISO 8601).</summary>
    public string? At { get; init; }

    /// <summary>Why the record is withheld ("platform_detail", "too_large" or "not_json"), or null for a whole record.</summary>
    public string? Withheld { get; init; }

    /// <summary>A withheld record's size, in bytes.</summary>
    public long? Bytes { get; init; }

    /// <summary>Its own JSON text, exactly as redu answered it.</summary>
    public string Text { get; init; } = "";

    /// <summary>The whole record (or the withheld record's fields), every number as written.</summary>
    public JsonObject Record { get; init; } = new();

    /// <summary>Whether the record is withheld: its own text is not answered, so its h cannot be checked.</summary>
    public bool IsWithheld => Withheld is not null;

    /// <summary>An event from its JSON text (an object), as redu answered it. FormatException for any other text.</summary>
    public static AuditEvent Of(string text)
    {
        AuditJson.Node n = AuditJson.Parse(text);
        if (n.Type != AuditJson.Kind.Object)
        {
            throw new AuditJson.InvalidException("an audit event is a JSON object");
        }
        return Of(text, n);
    }

    internal static AuditEvent Of(string text, AuditJson.Node n)
    {
        var f = new Dictionary<string, AuditJson.Node>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, AuditJson.Node> kv in n.Fields!)
        {
            f[kv.Key] = kv.Value;
        }
        string? Str(string k) => f.TryGetValue(k, out AuditJson.Node? v) && v.Type == AuditJson.Kind.String ? v.Text : null;
        long? Lng(string k) => f.TryGetValue(k, out AuditJson.Node? v) && v.Type == AuditJson.Kind.Number && !AuditJson.IsFloat(v.Text!) &&
            long.TryParse(v.Text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long x) ? x : null;
        return new AuditEvent
        {
            Seq = Lng("seq") ?? 0,
            Kind = Str("kind"),
            Source = Str("source"),
            Trust = Str("trust"),
            Prev = Str("prev"),
            H = Str("h"),
            TNs = Lng("t_ns"),
            MonoNs = Lng("mono_ns"),
            SandboxId = Str("sandbox_id"),
            Data = f.TryGetValue("data", out AuditJson.Node? d) ? AuditJson.ToJsonNode(d) : null,
            At = Str("at"),
            Withheld = Str("withheld"),
            Bytes = Lng("bytes"),
            Text = text,
            Record = (JsonObject)AuditJson.ToJsonNode(n)!,
        };
    }

    /// <summary>What places it in the log, never its text or data.</summary>
    public override string ToString() =>
        $"AuditEvent {{ Seq = {Seq}, Kind = {Kind}, Source = {Source}, Trust = {Trust}, Prev = {Prev}, H = {H}" +
        (Withheld is null ? "" : $", Withheld = {Withheld}") + " }";
}

/// <summary>One page of a sandbox's audit log. Ask again from <see cref="NextSince"/> while <see cref="More"/> is true.</summary>
public sealed record AuditLog
{
    /// <summary>The events after the since asked for, oldest first.</summary>
    public IReadOnlyList<AuditEvent> Events { get; init; } = Array.Empty<AuditEvent>();

    /// <summary>Where the next read starts: give it as since.</summary>
    public long NextSince { get; init; }

    /// <summary>Whether more of the log may follow <see cref="NextSince"/>.</summary>
    public bool More { get; init; }

    /// <summary>A page from the text of redu's answer, or null when the text is not one.</summary>
    internal static AuditLog? Parse(string text)
    {
        AuditJson.Node n;
        try
        {
            n = AuditJson.Parse(text);
        }
        catch (FormatException)
        {
            return null;
        }
        if (n.Type != AuditJson.Kind.Object)
        {
            return null;
        }
        var f = new Dictionary<string, AuditJson.Node>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, AuditJson.Node> kv in n.Fields!)
        {
            f[kv.Key] = kv.Value;
        }
        if (!f.TryGetValue("events", out AuditJson.Node? events) || events.Type != AuditJson.Kind.Array ||
            !f.TryGetValue("next_since", out AuditJson.Node? since) || since.Type != AuditJson.Kind.Number ||
            !long.TryParse(since.Text, NumberStyles.None, CultureInfo.InvariantCulture, out long next) ||
            !f.TryGetValue("more", out AuditJson.Node? more) || (more.Type != AuditJson.Kind.True && more.Type != AuditJson.Kind.False))
        {
            return null;
        }
        var list = new List<AuditEvent>();
        foreach (AuditJson.Node e in events.Items!)
        {
            if (e.Type != AuditJson.Kind.Object)
            {
                return null;
            }
            list.Add(AuditEvent.Of(text.Substring(e.From, e.To - e.From), e));
        }
        return new AuditLog { Events = list, NextSince = next, More = more.Type == AuditJson.Kind.True };
    }
}

/// <summary>What failed where an audit log's hash chain breaks.</summary>
public enum AuditChainBreak
{
    /// <summary>Its seq does not follow the record before.</summary>
    Seq,

    /// <summary>Its prev is not the h of the record before: a record before it was changed or removed.</summary>
    Prev,

    /// <summary>Its h is not the SHA-256 of its text: it was changed.</summary>
    Hash,

    /// <summary>Its text is not a record, or a withheld record carries no h to go on from.</summary>
    Unreadable,
}

/// <summary>
/// A break in an audit log's hash chain (<see cref="AuditChain"/>), at the first record where it does not hold:
/// <see cref="Seq"/> is that record's, and <see cref="Reason"/> says what failed. Not an answer of redu's, so not a
/// <see cref="ReduException"/>.
/// </summary>
public sealed class AuditChainException : Exception
{
    internal AuditChainException(long seq, AuditChainBreak reason, string message) : base(message)
    {
        Seq = seq;
        Reason = reason;
    }

    /// <summary>The seq of the record where the chain breaks.</summary>
    public long Seq { get; }

    /// <summary>What failed there.</summary>
    public AuditChainBreak Reason { get; }
}

/// <summary>
/// A check of a sandbox's audit log's hash chain, exactly as redu describes it (GET /v1/capabilities, sandboxes
/// audit_log): seq counts 1, 2, 3 without gaps; prev is the h of the record before, 64 zeros for seq 1; and h is the
/// SHA-256, in lowercase hex, of the record without its h, written as Python's json.dumps(record, sort_keys=True,
/// separators=(",", ":")) writes it (keys sorted at every level, no white space, ASCII only with \uXXXX escapes in
/// lowercase hex, floats as Python writes them), as UTF-8.
/// </summary>
/// <remarks>
/// A withheld record's own text is not answered, so its h cannot be checked; the order across it can (its seq, prev
/// and h). Read from since 0 to check from the first record, or start from the seq and h of the last record checked
/// before. A page read with kinds leaves the records of other kinds out: check each record's own h with
/// <see cref="VerifyEach"/>. The chain has no key or signature: it shows a record changed or removed in the middle, not a
/// log cut at its end or replaced as a whole. Not safe to share across threads.
/// </remarks>
public sealed class AuditChain
{
    /// <summary>The prev of the log's first record.</summary>
    public static readonly string Genesis = new('0', 64);

    private static readonly Regex HashShape = new("^[0-9a-f]{64}$", RegexOptions.CultureInvariant);

    /// <summary>A check that goes on after the record <paramref name="seq"/>, whose h is <paramref name="h"/> (0 and null: the log's start).</summary>
    public AuditChain(long seq = 0, string? h = null)
    {
        h ??= Genesis;
        if (seq < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(seq), "redu: seq cannot be negative");
        }
        if (!HashShape.IsMatch(h))
        {
            throw new ArgumentException("redu: h is 64 lowercase hex characters", nameof(h));
        }
        Seq = seq;
        H = h;
    }

    /// <summary>The seq of the last record checked.</summary>
    public long Seq { get; private set; }

    /// <summary>The h of the last record checked.</summary>
    public string H { get; private set; }

    /// <summary>How many records' own h were checked.</summary>
    public long Checked { get; private set; }

    /// <summary>How many withheld records the order was checked across.</summary>
    public long WithheldCount { get; private set; }

    /// <summary>The next event of the log, in order. Throws <see cref="AuditChainException"/> at a break, and then nothing changes.</summary>
    public AuditChain Add(AuditEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);
        long s = e.Seq;
        if (s != Seq + 1)
        {
            throw new AuditChainException(s, AuditChainBreak.Seq, $"Record {s} does not follow record {Seq}.");
        }
        if (!string.Equals(e.Prev, H, StringComparison.Ordinal))
        {
            throw new AuditChainException(s, AuditChainBreak.Prev,
                $"Record {s}'s prev is not the h of record {Seq}: a record before it was changed or removed.");
        }
        if (e.IsWithheld)
        {
            if (e.H is null || !HashShape.IsMatch(e.H))
            {
                throw new AuditChainException(s, AuditChainBreak.Unreadable, $"Withheld record {s} carries no h to go on from.");
            }
            WithheldCount++;
        }
        else
        {
            Check(e);
            Checked++;
        }
        Seq = s;
        H = e.H!;
        return this;
    }

    /// <summary>
    /// The chain of <paramref name="events"/>, in order, from the record after <paramref name="seq"/> (whose h is
    /// <paramref name="h"/>; 0 and null: the log's start): the AuditChain at their end, or
    /// <see cref="AuditChainException"/> at the first break.
    /// </summary>
    public static AuditChain Verify(IEnumerable<AuditEvent> events, long seq = 0, string? h = null)
    {
        ArgumentNullException.ThrowIfNull(events);
        var chain = new AuditChain(seq, h);
        foreach (AuditEvent e in events)
        {
            chain.Add(e);
        }
        return chain;
    }

    /// <summary>
    /// Each record's own h only, not the order: for a page read with kinds, which leaves the other kinds out. Withheld
    /// records are passed over. Returns how many records were checked, or throws <see cref="AuditChainException"/>
    /// (Hash or Unreadable).
    /// </summary>
    public static long VerifyEach(IEnumerable<AuditEvent> events)
    {
        ArgumentNullException.ThrowIfNull(events);
        long n = 0;
        foreach (AuditEvent e in events)
        {
            if (!e.IsWithheld)
            {
                Check(e);
                n++;
            }
        }
        return n;
    }

    /// <summary>One whole record's own h: throws <see cref="AuditChainException"/> (Hash, or Unreadable when its text is not one).</summary>
    public static void Check(AuditEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);
        string got;
        try
        {
            got = Digest(e.Text);
        }
        catch (FormatException x)
        {
            throw new AuditChainException(e.Seq, AuditChainBreak.Unreadable, $"Record {e.Seq} cannot be read: {x.Message}.");
        }
        if (!string.Equals(got, e.H, StringComparison.Ordinal))
        {
            throw new AuditChainException(e.Seq, AuditChainBreak.Hash, $"Record {e.Seq}'s h is not the SHA-256 of its text: it was changed.");
        }
    }

    /// <summary>The h a record's JSON text gives: the SHA-256, in lowercase hex, of <see cref="Canonical"/>. FormatException when the text is not a JSON object.</summary>
    public static string Digest(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Canonical(text)))).ToLowerInvariant();

    /// <summary>
    /// What the h of a record's JSON text covers: the record without its h, as Python's json.dumps(record,
    /// sort_keys=True, separators=(",", ":")) writes it. FormatException when the text is not a JSON object.
    /// </summary>
    public static string Canonical(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        AuditJson.Node n = AuditJson.Parse(text);
        if (n.Type != AuditJson.Kind.Object)
        {
            throw new AuditJson.InvalidException("a record is a JSON object");
        }
        return AuditJson.Canonical(n, "h");
    }
}

public sealed partial class SandboxService
{
    /// <summary>
    /// Reads GET /v1/sandboxes/{id}/audit once: the sandbox's own event log after <paramref name="since"/> (0, or the
    /// NextSince of the last page), at most <paramref name="limit"/> events (1 to 500; 0 for redu's default, 200), of
    /// <paramref name="kinds"/> (each an event kind or a family of kinds, such as "exec", "exec.request", "file",
    /// "file.write", "egress", "proc", "rule" or "vm", up to 10; null or empty: every kind), oldest first.
    /// </summary>
    /// <remarks>
    /// The log holds each command sent through the API, each file read or write through the API, the sandbox's outbound
    /// connections, the programs started and ended inside it as it reports them, the rule decisions that refuse
    /// something, and the machine's own life; never a command's env, its output or a file's content. Each event is passed
    /// on as redu answered it (<see cref="AuditEvent"/>: the record, its text, its prev and h), so that
    /// <see cref="AuditChain"/> can check the chain: read without kinds for that. The answer is read by the client's own
    /// JSON reader, so a record keeps its exact text. Read only while the sandbox exists. A read that answers 202, gets no
    /// answer, or is refused 429 too_many_log_reads (at most 2 reads of your account's logs run at once; asked again
    /// after its Retry-After) is read again, up to three times in all. 502 event_log_unreadable: the log cannot be read
    /// past this since.
    /// </remarks>
    public async Task<AuditLog> GetAuditLogAsync(string id, long since = 0, int limit = 0, IEnumerable<string>? kinds = null, CancellationToken cancellationToken = default)
    {
        string path = AuditLogPath(id, since, limit, kinds);
        Answer a = await ReadAsync(path, "the audit log", cancellationToken, jsonText: true).ConfigureAwait(false);
        AuditLog? log = null;
        if (a.Status == 200)
        {
            try
            {
                log = AuditLog.Parse(AuditJson.Utf8(a.Body));
            }
            catch (FormatException)
            {
                log = null;
            }
        }
        return log ?? throw Transport.Unexpected(a, "GET", path, "the audit log");
    }

    /// <summary>
    /// Reads a sandbox's audit log from <see cref="AuditLogOptions.Since"/> to its end, page after page
    /// (GetAuditLogAsync), yielding each event in order, as ReadEgressLogAsync reads the connection log.
    /// </summary>
    /// <remarks>
    /// It reads on from each page's NextSince while redu says more may follow, ends at a page that says no more or at a
    /// NextSince that does not move past the since it asked from (it never asks the same since twice), and never yields
    /// an event at or before the since of its page. To read on later, ask again with Since set to the Seq of the last
    /// event it yielded.
    /// </remarks>
    public IAsyncEnumerable<AuditEvent> ReadAuditLogAsync(string id, AuditLogOptions? options = null, CancellationToken cancellationToken = default)
    {
        long since = options?.Since ?? 0;
        int limit = options?.Limit ?? 0;
        IReadOnlyList<string>? kinds = options?.Kinds;
        AuditLogPath(id, since, limit, kinds);
        return ReadAuditLogCore(id, since, limit, kinds, cancellationToken);
    }

    private async IAsyncEnumerable<AuditEvent> ReadAuditLogCore(string id, long since, int limit, IReadOnlyList<string>? kinds, [EnumeratorCancellation] CancellationToken ct)
    {
        while (true)
        {
            AuditLog page = await GetAuditLogAsync(id, since, limit, kinds, ct).ConfigureAwait(false);
            foreach (AuditEvent e in page.Events)
            {
                if (e.Seq > since)
                {
                    yield return e;
                }
            }
            if (page.NextSince <= since || !page.More)
            {
                yield break;
            }
            since = page.NextSince;
        }
    }

    private static string AuditLogPath(string id, long since, int limit, IEnumerable<string>? kinds)
    {
        string path = "/v1/sandboxes/" + Seg(id, nameof(id)) + "/audit";
        if (since < 0 || limit < 0)
        {
            throw new ArgumentOutOfRangeException(since < 0 ? nameof(since) : nameof(limit), "redu: since and limit cannot be negative");
        }
        var query = new List<string>();
        if (since > 0)
        {
            query.Add("since=" + since.ToString(CultureInfo.InvariantCulture));
        }
        if (limit > 0)
        {
            query.Add("limit=" + limit.ToString(CultureInfo.InvariantCulture));
        }
        if (kinds is not null)
        {
            var list = new List<string>();
            foreach (string? k in kinds)
            {
                if (k is null)
                {
                    throw new ArgumentException("redu: a kind cannot be null", nameof(kinds));
                }
                list.Add(k);
            }
            if (list.Count > 0)
            {
                query.Add("kind=" + Uri.EscapeDataString(string.Join(",", list)));
            }
        }
        return query.Count > 0 ? path + "?" + string.Join("&", query) : path;
    }
}
