using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Redu.Sandbox;

// Snapshots of sandboxes (POST /v1/sandboxes/{id}/snapshots, GET and DELETE /v1/sandboxes/snapshots) and forks (POST
// /v1/sandboxes/{id}/fork), as the API of 20 Nov 2026 answers them. They need the API version of 20 Nov 2026
// that adds them; an API from before answers 404 not_found.

public sealed partial class SandboxService
{
    /// <summary>
    /// Sends POST /v1/sandboxes/{id}/snapshots: a snapshot of a running or paused sandbox (its files, memory and running
    /// programs), returned once it is taken (201). The sandbox pauses for about a second while it is written. The
    /// snapshot is kept until it is deleted, also after the sandbox is gone. <paramref name="name"/> is optional (1 to 255
    /// characters). A 202 is waited on through GET /v1/sandboxes/requests/{workflow_id}, as a create's;
    /// StartTakeSnapshotAsync does not wait.
    /// </summary>
    /// <remarks>
    /// A take is never sent again by this client: one whose answer was lost may have taken the snapshot.
    /// <see cref="SandboxErrorCodes.SnapshotNotTaken"/> says nothing was kept (taking it again is safe);
    /// <see cref="SandboxErrorCodes.SnapshotOutcomeUnknown"/>, a lost answer (network_error) and a wait_timeout say it may
    /// exist: list the snapshots before taking another. 409 snapshot_in_progress while a take of the same sandbox runs,
    /// sandbox_busy_for_snapshot, snapshot_not_possible, snapshot_limit_reached.
    /// </remarks>
    public async Task<SandboxSnapshot> TakeSnapshotAsync(string id, string? name = null, CreateOptions? options = null, CancellationToken cancellationToken = default)
    {
        Started<SandboxSnapshot> s = await StartTakeSnapshotAsync(id, name, options, cancellationToken).ConfigureAwait(false);
        if (s.Value is not null)
        {
            return s.Value;
        }
        RequestState st = await WaitForRequestAsync(s.Pending!.WorkflowId, options?.WaitTimeout, cancellationToken).ConfigureAwait(false);
        return st.Snapshot ?? throw EndedWithout(201, s.Pending.WorkflowId, "redu ended the snapshot's take without a snapshot.");
    }

    /// <summary>
    /// Sends POST /v1/sandboxes/{id}/snapshots and does not wait: the snapshot (201), or the 202's PendingRequest (its
    /// WorkflowId is "sandbox-snapshot-&lt;id&gt;").
    /// </summary>
    public async Task<Started<SandboxSnapshot>> StartTakeSnapshotAsync(string id, string? name = null, CreateOptions? options = null, CancellationToken cancellationToken = default)
    {
        string path = "/v1/sandboxes/" + Seg(id, nameof(id)) + "/snapshots";
        // Always a body, {} without a name (the route takes it as no name): SocketsHttpHandler sends a request that has
        // no content again by itself when its kept-alive connection closes before any answer, and a take must reach
        // redu once (ReplayTests).
        var body = new JsonObject();
        if (!string.IsNullOrEmpty(name))
        {
            body["name"] = name;
        }
        Answer a = await _t.RequestAsync("POST", path, body, KeyHeader(options?.IdempotencyKey), cancellationToken).ConfigureAwait(false);
        if (DecodeObject<SandboxSnapshot>(a, 201, "id", "status") is SandboxSnapshot snap)
        {
            return new Started<SandboxSnapshot>(snap, null);
        }
        if (PendingOf(a) is PendingRequest p)
        {
            return new Started<SandboxSnapshot>(null, p);
        }
        throw Transport.Unexpected(a, "POST", path, "the snapshot's take");
    }

    /// <summary>Reads GET /v1/sandboxes/snapshots: your snapshots, oldest first, each with its status.</summary>
    public async Task<IReadOnlyList<SandboxSnapshot>> ListSnapshotsAsync(CancellationToken cancellationToken = default)
    {
        const string path = "/v1/sandboxes/snapshots";
        Answer a = await ReadAsync(path, "the snapshots", cancellationToken).ConfigureAwait(false);
        if (a.Status == 200 && Json.ObjectOf(a.Body) is JsonElement m && Json.TryField(m, "snapshots", out JsonElement arr) &&
            arr.ValueKind == JsonValueKind.Array && Json.Decode<List<SandboxSnapshot>>(arr) is List<SandboxSnapshot> list)
        {
            return list;
        }
        throw Transport.Unexpected(a, "GET", path, "the snapshots");
    }

    /// <summary>Reads GET /v1/sandboxes/snapshots/{snapshot_id}: one snapshot. 404 snapshot_not_found.</summary>
    public async Task<SandboxSnapshot> GetSnapshotAsync(string snapshotId, CancellationToken cancellationToken = default)
    {
        string path = "/v1/sandboxes/snapshots/" + Seg(snapshotId, nameof(snapshotId));
        Answer a = await ReadAsync(path, "the snapshot", cancellationToken).ConfigureAwait(false);
        return DecodeObject<SandboxSnapshot>(a, 200, "id", "status") ?? throw Transport.Unexpected(a, "GET", path, "the snapshot");
    }

    /// <summary>
    /// Sends DELETE /v1/sandboxes/snapshots/{snapshot_id} and returns once the snapshot is gone (204). A 202 is waited
    /// on; StartDeleteSnapshotAsync does not wait. Sandboxes made from it keep running. 409 snapshot_deleting while it is
    /// still being taken or another delete holds it: try again in a minute.
    /// </summary>
    public async Task DeleteSnapshotAsync(string snapshotId, WaitOptions? options = null, CancellationToken cancellationToken = default)
    {
        PendingRequest? p = await StartDeleteSnapshotAsync(snapshotId, cancellationToken).ConfigureAwait(false);
        if (p is not null)
        {
            await WaitForRequestAsync(p.WorkflowId, options?.WaitTimeout, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Sends DELETE /v1/sandboxes/snapshots/{snapshot_id} and does not wait: null once it is gone (204), or the 202's PendingRequest.</summary>
    public Task<PendingRequest?> StartDeleteSnapshotAsync(string snapshotId, CancellationToken cancellationToken = default)
    {
        string path = "/v1/sandboxes/snapshots/" + Seg(snapshotId, nameof(snapshotId));
        // No body: the route refuses any field.
        return NoContentAsync("DELETE", path, "the snapshot's delete", cancellationToken);
    }

    /// <summary>
    /// Sends POST /v1/sandboxes/{id}/fork: a NEW sandbox that is a running copy of a running or paused one as it is now
    /// (its files, memory and running programs), at its template and size, public when it is, with the original's egress
    /// rules. It returns the copy once it runs (201): its own Id, ForkedFrom the original. The original goes on, pausing a
    /// moment while its memory is copied. Programs keep running in the copy, so what they do outside happens twice. The
    /// copy is billed as any sandbox. A 202 is waited on, as a create's; StartForkAsync does not wait.
    /// </summary>
    /// <remarks>
    /// A fork is never sent again by this client: one whose answer was lost may still make the copy, and a second fork
    /// makes a second copy (ListAsync shows the first once it runs). See <see cref="CreateOptions.IdempotencyKey"/>. 409
    /// fork_not_now (a command or a file transfer runs in it), fork_unsupported, sandbox_not_running; 503 fork_no_room.
    /// </remarks>
    public async Task<Sandbox> ForkAsync(string id, ForkInput? input = null, CreateOptions? options = null, CancellationToken cancellationToken = default)
    {
        Started<Sandbox> s = await StartForkAsync(id, input, options, cancellationToken).ConfigureAwait(false);
        if (s.Value is not null)
        {
            return s.Value;
        }
        RequestState st = await WaitForRequestAsync(s.Pending!.WorkflowId, options?.WaitTimeout, cancellationToken).ConfigureAwait(false);
        return st.Sandbox ?? throw EndedWithout(201, s.Pending.WorkflowId, "redu ended the fork without a sandbox.");
    }

    /// <summary>
    /// Sends POST /v1/sandboxes/{id}/fork and does not wait: the copy (201), or the 202's PendingRequest (its WorkflowId
    /// is "sandbox-fork-&lt;uuid&gt;"). A null input forks with every default (it sends {}).
    /// </summary>
    public async Task<Started<Sandbox>> StartForkAsync(string id, ForkInput? input = null, CreateOptions? options = null, CancellationToken cancellationToken = default)
    {
        string path = "/v1/sandboxes/" + Seg(id, nameof(id)) + "/fork";
        // Always a body, {} for every default, as a take's: a request with no content can be sent again by the HTTP
        // stack, and a second fork is a second copy.
        JsonObject body = input?.ToJson() ?? new JsonObject();
        Answer a = await _t.RequestAsync("POST", path, body, KeyHeader(options?.IdempotencyKey), cancellationToken).ConfigureAwait(false);
        if (DecodeWith<Sandbox>(a, 201, "id") is Sandbox sb)
        {
            return new Started<Sandbox>(sb, null);
        }
        if (PendingOf(a) is PendingRequest p)
        {
            return new Started<Sandbox>(null, p);
        }
        throw Transport.Unexpected(a, "POST", path, "the fork");
    }
}
