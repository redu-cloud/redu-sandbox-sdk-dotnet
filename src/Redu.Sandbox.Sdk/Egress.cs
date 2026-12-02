using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Redu.Sandbox;

// A sandbox's connection log: GET /v1/sandboxes/{id}/egress/log?since=&limit=. Its egress rules are set at its create
// (CreateSandboxInput.Egress), read on every sandbox (Sandbox.Egress) and changed while it runs (PUT
// /v1/sandboxes/{id}/egress, ChangeEgressAsync). They need the API version of 20 Nov 2026 that adds them, and the change
// the version of 21 Nov 2026; an API from before answers 404 not_found.

public sealed partial class SandboxService
{
    /// <summary>
    /// Sends PUT /v1/sandboxes/{id}/egress: a running or paused sandbox's egress rules replaced, live (nothing restarts;
    /// the open connections the new rules refuse are closed). The policy is what a create takes, with the same rules and
    /// limits; <see cref="EgressPolicy.AllowByDefault"/> with no rules removes every rule. It returns the rules now (every
    /// read shows them from then on) and how many connections they closed. A 202 is waited on through GET
    /// /v1/sandboxes/requests/sandbox-egress-rules-&lt;id&gt;; StartChangeEgressAsync does not wait. Sending the same
    /// rules again is safe: the same rules twice are one change. The client never sends a change twice by itself.
    /// </summary>
    /// <remarks>
    /// 409 egress_change_unavailable (<see cref="SandboxErrorCodes.EgressChangeUnavailable"/>): this platform cannot change
    /// a running sandbox's rules yet, and nothing changed: it keeps the rules it was created with, so create a sandbox with
    /// the rules you need. 409 egress_change_busy (another change of its rules runs: the error's WorkflowId is that
    /// change's), egress_change_unsupported (it started before its rules could be changed while it runs),
    /// egress_not_filtered, sandbox_suspended (resume it first), sandbox_changing (a resize, a suspend or a resume of it
    /// runs: try again in a moment), sandbox_ending, sandbox_not_running; 400 egress_rules_refused; 502
    /// egress_change_outcome_unknown (it may have been made: send the same rules again; until then GetAsync shows the
    /// rules last confirmed). No Idempotency-Key is sent.
    /// </remarks>
    public async Task<EgressChange> ChangeEgressAsync(string id, EgressPolicy egress, WaitOptions? options = null, CancellationToken cancellationToken = default)
    {
        Started<EgressChange> s = await StartChangeEgressAsync(id, egress, cancellationToken).ConfigureAwait(false);
        if (s.Value is not null)
        {
            return s.Value;
        }
        RequestState st = await WaitForRequestAsync(s.Pending!.WorkflowId, options?.WaitTimeout, cancellationToken).ConfigureAwait(false);
        return st.Egress ?? throw EndedWithout(200, s.Pending.WorkflowId, "redu ended the change of egress rules without the rules.");
    }

    /// <summary>Sends PUT /v1/sandboxes/{id}/egress and does not wait: the rules now (200), or the 202's PendingRequest.</summary>
    public async Task<Started<EgressChange>> StartChangeEgressAsync(string id, EgressPolicy egress, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(egress);
        string path = "/v1/sandboxes/" + Seg(id, nameof(id)) + "/egress";
        Answer a;
        try
        {
            a = await _t.RequestAsync("PUT", path, egress.ToJson(), null, cancellationToken).ConfigureAwait(false);
        }
        catch (ReduException e) when (e.Code == SandboxErrorCodes.EgressChangeBusy)
        {
            // one change of a sandbox's rules at a time, under one workflow id
            ReduException c = e.Clone();
            c.WorkflowId = "sandbox-egress-rules-" + id;
            throw c;
        }
        if (DecodeEgressChange(a) is EgressChange r)
        {
            return new Started<EgressChange>(r, null);
        }
        if (PendingOf(a) is PendingRequest p)
        {
            return new Started<EgressChange>(null, p);
        }
        throw Transport.Unexpected(a, "PUT", path, "the change of egress rules");
    }

    /// <summary>
    /// Reads GET /v1/sandboxes/{id}/egress/log once: the sandbox's outbound connections after <paramref name="since"/> (0,
    /// or the NextSince of the last page), at most <paramref name="limit"/> events (1 to 500; 0 for redu's default, 200).
    /// Each connection it opened, whether a rule denied it (and which), the bytes each way once it closed, and connections
    /// refused before any rule. Ask again from NextSince while More is true, or use ReadEgressLogAsync. A read that
    /// answers 202, gets no answer, or is busy is read again, up to three times in all (a read changes nothing).
    /// </summary>
    public async Task<EgressLog> GetEgressLogAsync(string id, long since = 0, int limit = 0, CancellationToken cancellationToken = default)
    {
        string path = "/v1/sandboxes/" + Seg(id, nameof(id)) + "/egress/log";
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
        if (query.Count > 0)
        {
            path += "?" + string.Join("&", query);
        }
        Answer a = await ReadAsync(path, "the connection log", cancellationToken).ConfigureAwait(false);
        if (a.Status == 200 && Json.ObjectOf(a.Body) is JsonElement m && Json.TryField(m, "events", out JsonElement ev) &&
            ev.ValueKind == JsonValueKind.Array && Json.TryField(m, "next_since", out JsonElement ns) && ns.ValueKind == JsonValueKind.Number &&
            Json.Decode<EgressLog>(m) is EgressLog log)
        {
            return log;
        }
        throw Transport.Unexpected(a, "GET", path, "the connection log");
    }

    /// <summary>
    /// Reads a sandbox's connection log from <see cref="EgressLogOptions.Since"/> to its end, page after page
    /// (GetEgressLogAsync), yielding each event in order. To read on later, ask again with Since set to the Seq of the
    /// last event it yielded.
    /// </summary>
    /// <remarks>
    /// It reads on from each page's NextSince while redu says more may follow, so a page that comes back empty with More
    /// true (its records were a command's, not connections) does not end it. It ends at a page that says no more, or at a
    /// NextSince that does not move past the since it asked from: it never asks the same since twice, and never yields
    /// an event at or before the since of its page.
    /// </remarks>
    public IAsyncEnumerable<EgressEvent> ReadEgressLogAsync(string id, EgressLogOptions? options = null, CancellationToken cancellationToken = default)
    {
        Seg(id, nameof(id));
        long since = options?.Since ?? 0;
        int limit = options?.Limit ?? 0;
        if (since < 0 || limit < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "redu: Since and Limit cannot be negative");
        }
        return ReadEgressLogCore(id, since, limit, cancellationToken);
    }

    private async IAsyncEnumerable<EgressEvent> ReadEgressLogCore(string id, long since, int limit, [EnumeratorCancellation] CancellationToken ct)
    {
        while (true)
        {
            EgressLog page = await GetEgressLogAsync(id, since, limit, ct).ConfigureAwait(false);
            foreach (EgressEvent e in page.Events ?? Array.Empty<EgressEvent>())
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
}
