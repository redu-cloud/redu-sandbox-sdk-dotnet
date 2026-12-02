using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Redu.Sandbox;

// The account's sandbox limits (GET /v1/sandboxes/limits) and the sandboxes that ended in the last 7 days (GET
// /v1/sandboxes?state=ended, GET /v1/sandboxes/{id}?state=ended). They need the API version of 27 Nov 2026.
// An API from before answers the limits 404 not_found and ignores state=ended: its answer is then
// about the live sandboxes, whose Status is not "ended". The limits' max_lifetime_s, no_end and free_sandbox need the API
// version of 1 Dec 2026: an API from before leaves them out, and they read null.

public sealed partial class SandboxService
{
    /// <summary>
    /// Reads GET /v1/sandboxes/limits: the account's sandbox limits (sandboxes, vCPUs, memory, disk, snapshots), what
    /// counts against them now and what is left, how long its sandboxes may live (<see cref="SandboxLimits.MaxLifetimeS"/>,
    /// <see cref="SandboxLimits.NoEnd"/>) and its free sandbox (<see cref="SandboxLimits.FreeSandbox"/>). A read: a 202 or
    /// a lost answer is read again, up to three times in all.
    /// </summary>
    public async Task<SandboxLimits> LimitsAsync(CancellationToken cancellationToken = default)
    {
        const string path = "/v1/sandboxes/limits";
        Answer a = await ReadAsync(path, "the sandbox limits", cancellationToken).ConfigureAwait(false);
        if (a.Status == 200 && Json.ObjectOf(a.Body) is JsonElement m &&
            Json.TryField(m, "limits", out JsonElement l) && l.ValueKind == JsonValueKind.Object &&
            Json.TryField(m, "used", out JsonElement u) && u.ValueKind == JsonValueKind.Object &&
            Json.Decode<SandboxLimits>(m) is SandboxLimits limits)
        {
            return limits;
        }
        throw Transport.Unexpected(a, "GET", path, "the sandbox limits");
    }

    /// <summary>
    /// Reads GET /v1/sandboxes?state=ended: one page of the sandboxes that ended in the last 7 days, newest end first,
    /// from redu's own record: each with when and why it ended and what it cost. <paramref name="limit"/>: 1 to
    /// <see cref="EndedPageMaxLimit"/> (0: redu's 50). <paramref name="cursor"/>: the last page's NextCursor (null for the
    /// first page); NextCursor is null on the last page. A read: a 202 or a lost answer is read again.
    /// </summary>
    public async Task<EndedSandboxPage> ListEndedAsync(int limit = 0, string? cursor = null, CancellationToken cancellationToken = default)
    {
        if (limit < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(limit), "redu: limit cannot be negative");
        }
        if (cursor is { Length: 0 })
        {
            throw new ArgumentException("redu: cursor is the NextCursor of the last page", nameof(cursor));
        }
        var query = new List<string> { "state=ended" };
        if (limit > 0)
        {
            query.Add("limit=" + limit.ToString(CultureInfo.InvariantCulture));
        }
        if (cursor is not null)
        {
            query.Add("cursor=" + Uri.EscapeDataString(cursor));
        }
        string path = "/v1/sandboxes?" + string.Join("&", query);
        Answer a = await ReadAsync(path, "the ended sandboxes", cancellationToken).ConfigureAwait(false);
        if (a.Status == 200 && Json.ObjectOf(a.Body) is JsonElement m && Json.TryField(m, "sandboxes", out JsonElement arr) &&
            arr.ValueKind == JsonValueKind.Array && Json.Decode<List<EndedSandbox>>(arr) is List<EndedSandbox> list)
        {
            return new EndedSandboxPage { Sandboxes = list, NextCursor = Json.TryString(m, "next_cursor", out string next) && next.Length > 0 ? next : null };
        }
        throw Transport.Unexpected(a, "GET", path, "the ended sandboxes");
    }

    /// <summary>
    /// Reads GET /v1/sandboxes/{id}?state=ended: one sandbox of yours that ended in the last 7 days. 404 sandbox_not_found
    /// otherwise, a live one included (GetAsync reads that).
    /// </summary>
    public async Task<EndedSandbox> GetEndedAsync(string id, CancellationToken cancellationToken = default)
    {
        string path = "/v1/sandboxes/" + Seg(id, nameof(id)) + "?state=ended";
        Answer a = await ReadAsync(path, "the ended sandbox", cancellationToken).ConfigureAwait(false);
        return DecodeWith<EndedSandbox>(a, 200, "id") ?? throw Transport.Unexpected(a, "GET", path, "the ended sandbox");
    }
}
