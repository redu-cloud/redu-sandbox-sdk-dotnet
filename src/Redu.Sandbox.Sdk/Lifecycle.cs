using System;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Redu.Sandbox;

// A sandbox's lifetime and state: extend, and pause, suspend and resume. They need the redu API version that adds
// them; an API from before answers 404 not_found. Its lifecycle in one place (GET and PUT /v1/sandboxes/{id}/lifecycle)
// needs the API version of 27 Nov 2026. A sandbox with no end (timeout_s 0 at a create
// or an extend: NoEnd) and the account's own longest life need the API version of 1 Dec 2026.

public sealed partial class SandboxService
{
    /// <summary>
    /// The timeout_s that asks for a sandbox with no end: 0, at a create (<see cref="CreateSandboxInput.TimeoutS"/>) or
    /// an extend (<see cref="ExtendAsync"/>). Such a sandbox runs until it is deleted, or until its MaxSpend, its API
    /// key's monthly cap or a suspended account ends it, and it is billed by use as any sandbox; every read shows its
    /// ExpiresAt and MaxExpiresAt null. Only where <see cref="SandboxLimits.NoEnd"/> is true (the platform offers it and
    /// the account has a card: 403 no_end_needs_card otherwise), never for a sandbox with volumes (a 400 validation_error
    /// on timeout_s) and never for the free sandbox (403 free_sandbox_options). A fork and a lifecycle change never take
    /// it. The client sends it as given and leaves these checks to redu.
    /// </summary>
    public const int NoEnd = 0;

    /// <summary>
    /// Sends POST /v1/sandboxes/{id}/extend: the sandbox then lives timeoutS seconds from now (60 up to your account's
    /// longest life, <see cref="SandboxLimits.MaxLifetimeS"/>), never less than it already would, and where a longest
    /// life holds at most that long after it was made (MaxExpiresAt, null where there is no latest end; Capped says a
    /// longest life cut the ask: 30 days for an account with no card and for the free sandbox). <see cref="NoEnd"/> (0)
    /// takes its end away where <see cref="SandboxLimits.NoEnd"/> is true, for a sandbox with no volumes, never the free
    /// sandbox: ExpiresAt is then null, and a sandbox with no end keeps it. It returns the sandbox with its new ExpiresAt,
    /// PreviousExpiresAt and Extended (false when it already lived longer, or already had no end). A 202 is waited on;
    /// StartExtendAsync does not wait.
    /// </summary>
    /// <remarks>
    /// Safe to call again, so it works as a keep-alive: send no IdempotencyKey then. It is not sent again by the client
    /// on a lost answer: call it again. It keeps costing while it lives. The client sends timeoutS as given: redu checks
    /// it (403 no_end_needs_card, 403 free_sandbox_options, a 400 validation_error on timeout_s, 503 no_end_unavailable:
    /// nothing changed). 409 sandbox_deleting; 402 max_spend_reached or spend_cap_reached; 404 sandbox_not_found once it
    /// has ended.
    /// </remarks>
    public async Task<ExtendedSandbox> ExtendAsync(string id, int timeoutS, ExtendOptions? options = null, CancellationToken cancellationToken = default)
    {
        Started<ExtendedSandbox> s = await StartExtendAsync(id, timeoutS, options, cancellationToken).ConfigureAwait(false);
        if (s.Value is not null)
        {
            return s.Value;
        }
        RequestState st = await WaitForRequestAsync(s.Pending!.WorkflowId, options?.WaitTimeout, cancellationToken).ConfigureAwait(false);
        return st.Extended ?? throw EndedWithout(200, s.Pending.WorkflowId, "redu ended the extend without the sandbox.");
    }

    /// <summary>Sends POST /v1/sandboxes/{id}/extend and does not wait: the extended sandbox (200), or the 202's PendingRequest.</summary>
    public async Task<Started<ExtendedSandbox>> StartExtendAsync(string id, int timeoutS, ExtendOptions? options = null, CancellationToken cancellationToken = default)
    {
        string path = "/v1/sandboxes/" + Seg(id, nameof(id)) + "/extend";
        Answer a = await _t.RequestAsync("POST", path, new JsonObject { ["timeout_s"] = timeoutS }, KeyHeader(options?.IdempotencyKey), cancellationToken).ConfigureAwait(false);
        if (DecodeWith<ExtendedSandbox>(a, 200, "id") is ExtendedSandbox x)
        {
            return new Started<ExtendedSandbox>(x, null);
        }
        if (PendingOf(a) is PendingRequest p)
        {
            return new Started<ExtendedSandbox>(null, p);
        }
        throw Transport.Unexpected(a, "POST", path, "the extend");
    }

    /// <summary>
    /// Sends POST /v1/sandboxes/{id}/resize: a running sandbox's vCPUs (1 to 4) and memory (1024 to 8192 MB, within its
    /// template's range) changed live; nothing restarts, and its files and programs stay. It returns the sandbox at its
    /// new size, with its size before and after and its price at that size, which it is billed at from then on. A 202 is
    /// waited on through GET /v1/sandboxes/requests/sandbox-resize-&lt;id&gt;; StartResizeAsync does not wait.
    /// </summary>
    /// <remarks>
    /// The size is a target, not a step, so asking again for the same size is safe. 409 resize_not_available
    /// (<see cref="SandboxErrorCodes.ResizeNotAvailable"/>): its template cannot be resized, and nothing changed: create a
    /// sandbox at the size you need. 400 resize_out_of_range; 409 resize_refused (try again in a minute), resize_busy
    /// (another resize of it runs: the error's WorkflowId is that resize's), sandbox_not_running (resume it first),
    /// quota_exceeded; 429 resize_limit_reached; 502 resize_failed (nothing changed), resize_incomplete and
    /// resize_outcome_unknown (GetAsync shows the size it has, which is what it is billed at). The free sandbox keeps its
    /// size: 403 free_sandbox_size (a paid sandbox, or a paid fork of it, can be any size). No Idempotency-Key is sent.
    /// </remarks>
    public async Task<ResizedSandbox> ResizeAsync(string id, ResizeInput input, WaitOptions? options = null, CancellationToken cancellationToken = default)
    {
        Started<ResizedSandbox> s = await StartResizeAsync(id, input, cancellationToken).ConfigureAwait(false);
        if (s.Value is not null)
        {
            return s.Value;
        }
        RequestState st = await WaitForRequestAsync(s.Pending!.WorkflowId, options?.WaitTimeout, cancellationToken).ConfigureAwait(false);
        return st.Resized ?? throw EndedWithout(200, s.Pending.WorkflowId, "redu ended the resize without the sandbox.");
    }

    /// <summary>Sends POST /v1/sandboxes/{id}/resize and does not wait: the sandbox at its new size (200), or the 202's PendingRequest.</summary>
    public async Task<Started<ResizedSandbox>> StartResizeAsync(string id, ResizeInput input, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        string path = "/v1/sandboxes/" + Seg(id, nameof(id)) + "/resize";
        JsonObject body = input.ToJson();
        Answer a;
        try
        {
            a = await _t.RequestAsync("POST", path, body, null, cancellationToken).ConfigureAwait(false);
        }
        catch (ReduException e) when (e.Code == SandboxErrorCodes.ResizeBusy)
        {
            // one resize at a time per sandbox, under one workflow id
            ReduException c = e.Clone();
            c.WorkflowId = "sandbox-resize-" + id;
            throw c;
        }
        if (DecodeResized(a) is ResizedSandbox r)
        {
            return new Started<ResizedSandbox>(r, null);
        }
        if (PendingOf(a) is PendingRequest p)
        {
            return new Started<ResizedSandbox>(null, p);
        }
        throw Transport.Unexpected(a, "POST", path, "the resize");
    }

    /// <summary>
    /// Sends POST /v1/sandboxes/{id}/pause: its CPUs stop and it keeps its memory. While paused it runs no commands (409
    /// sandbox_not_running) and its public names do not answer; it is billed for its memory, never for CPU, and is still
    /// deleted at its ExpiresAt (a sandbox with no end has none). Already is true when it was paused. 409
    /// sandbox_suspended, 409 sandbox_state_busy. A 202 is waited on.
    /// </summary>
    /// <remarks>
    /// No Idempotency-Key is ever sent with a state change: redu keys its replay cache on the credential and the key
    /// whatever the route, so a reused key would replay a pause's answer for a resume. A lost answer is not sent again
    /// by the client: calling again is safe.
    /// </remarks>
    public Task<SandboxStateResult> PauseAsync(string id, WaitOptions? options = null, CancellationToken cancellationToken = default) =>
        ChangeStateAsync(id, "pause", options, cancellationToken);

    /// <summary>
    /// Sends POST /v1/sandboxes/{id}/resume: a paused or suspended sandbox runs again as it was (From "disk" after a
    /// suspend). Already is true when it was running. 409 sandbox_resume_unavailable: no room right now, it stays
    /// suspended with its memory and files (try again in a few minutes). Needs an account that can pay (402 otherwise).
    /// </summary>
    public Task<SandboxStateResult> ResumeAsync(string id, WaitOptions? options = null, CancellationToken cancellationToken = default) =>
        ChangeStateAsync(id, "resume", options, cancellationToken);

    /// <summary>
    /// Sends POST /v1/sandboxes/{id}/suspend: its memory and disk are saved and its memory freed, so it is not billed for
    /// memory while suspended. Its programs stop until a resume, or its next command (which resumes it first). 409
    /// sandbox_cannot_suspend while a command or file transfer runs in it, or a moment after its create.
    /// </summary>
    public Task<SandboxStateResult> SuspendAsync(string id, WaitOptions? options = null, CancellationToken cancellationToken = default) =>
        ChangeStateAsync(id, "suspend", options, cancellationToken);

    /// <summary>Sends the pause and does not wait: the state (200), or the 202's PendingRequest (its WorkflowId is "sandbox-state-&lt;id&gt;").</summary>
    public Task<Started<SandboxStateResult>> StartPauseAsync(string id, CancellationToken cancellationToken = default) =>
        StartStateAsync(id, "pause", cancellationToken);

    /// <summary>Sends the resume and does not wait: see <see cref="StartPauseAsync"/>.</summary>
    public Task<Started<SandboxStateResult>> StartResumeAsync(string id, CancellationToken cancellationToken = default) =>
        StartStateAsync(id, "resume", cancellationToken);

    /// <summary>Sends the suspend and does not wait: see <see cref="StartPauseAsync"/>.</summary>
    public Task<Started<SandboxStateResult>> StartSuspendAsync(string id, CancellationToken cancellationToken = default) =>
        StartStateAsync(id, "suspend", cancellationToken);

    /// <summary>
    /// Reads GET /v1/sandboxes/{id}/lifecycle: what puts the sandbox to sleep and what ends it, in one place: its idle
    /// pause (IdlePauseS, and whether it can be changed now), its end (ExpiresAt, MaxExpiresAt), and its spend against
    /// its cap (Spend, MaxSpend, and the API key's monthly cap). A read: a 202 or a lost answer is read again, up to
    /// three times in all. 404 sandbox_not_found.
    /// </summary>
    public async Task<SandboxLifecycle> GetLifecycleAsync(string id, CancellationToken cancellationToken = default)
    {
        string path = "/v1/sandboxes/" + Seg(id, nameof(id)) + "/lifecycle";
        Answer a = await ReadAsync(path, "the sandbox's lifecycle", cancellationToken).ConfigureAwait(false);
        return DecodeLifecycle<SandboxLifecycle>(a) ?? throw Transport.Unexpected(a, "GET", path, "the sandbox's lifecycle");
    }

    /// <summary>
    /// Sends PUT /v1/sandboxes/{id}/lifecycle: what ends the sandbox, changed in one place, each field by its own rule, a
    /// field left null staying as it is: TimeoutS as ExtendAsync does (it never shortens its life, and never gives no end:
    /// ExtendAsync with <see cref="NoEnd"/> does that), MaxSpend a new cap above what it has cost so far (RemoveMaxSpend
    /// removes it), IdlePauseS a new idle pause (0 never pauses it). It returns the lifecycle after the change and
    /// <see cref="LifecycleChanged.Changed"/>, what it did. A 202 is waited on through
    /// GET /v1/sandboxes/requests/sandbox-lifecycle-&lt;id&gt;; StartSetLifecycleAsync does not wait.
    /// </summary>
    /// <remarks>
    /// Sending the same change again is safe; the client never sends it twice by itself, and never with an
    /// Idempotency-Key. One change of a sandbox's lifecycle runs at a time: 409 lifecycle_busy (the error's WorkflowId is
    /// the change under way). 409 max_spend_below_spend, idle_pause_not_changeable, idle_pause_change_unsupported,
    /// sandbox_deleting; 402 max_spend_reached, spend_cap_reached; 502 idle_pause_outcome_unknown; 503 usage_not_current;
    /// 403 free_sandbox_options for a MaxSpend (or its removal) on the free sandbox, which costs nothing. A change that
    /// failed after its idle pause or its cap was applied says so in the error (<see cref="LifecycleChanges.AppliedOf"/>).
    /// </remarks>
    public async Task<LifecycleChanged> SetLifecycleAsync(string id, LifecycleInput input, WaitOptions? options = null, CancellationToken cancellationToken = default)
    {
        Started<LifecycleChanged> s = await StartSetLifecycleAsync(id, input, cancellationToken).ConfigureAwait(false);
        if (s.Value is not null)
        {
            return s.Value;
        }
        RequestState st = await WaitForRequestAsync(s.Pending!.WorkflowId, options?.WaitTimeout, cancellationToken).ConfigureAwait(false);
        return st.Lifecycle ?? throw EndedWithout(200, s.Pending.WorkflowId, "redu ended the lifecycle change without the sandbox's lifecycle.");
    }

    /// <summary>
    /// Sends PUT /v1/sandboxes/{id}/lifecycle and does not wait: the lifecycle after the change (200), or the 202's
    /// PendingRequest (its WorkflowId is "sandbox-lifecycle-&lt;id&gt;").
    /// </summary>
    public async Task<Started<LifecycleChanged>> StartSetLifecycleAsync(string id, LifecycleInput input, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        string path = "/v1/sandboxes/" + Seg(id, nameof(id)) + "/lifecycle";
        JsonObject body = input.ToJson();
        Answer a;
        try
        {
            a = await _t.RequestAsync("PUT", path, body, null, cancellationToken).ConfigureAwait(false);
        }
        catch (ReduException e) when (e.Code == SandboxErrorCodes.LifecycleBusy)
        {
            // one change of a sandbox's lifecycle at a time, under one workflow id
            ReduException c = e.Clone();
            c.WorkflowId = "sandbox-lifecycle-" + id;
            throw c;
        }
        if (DecodeLifecycle<LifecycleChanged>(a) is LifecycleChanged r)
        {
            return new Started<LifecycleChanged>(r, null);
        }
        if (PendingOf(a) is PendingRequest p)
        {
            return new Started<LifecycleChanged>(null, p);
        }
        throw Transport.Unexpected(a, "PUT", path, "the lifecycle change");
    }

    private async Task<SandboxStateResult> ChangeStateAsync(string id, string action, WaitOptions? options, CancellationToken ct)
    {
        Started<SandboxStateResult> s = await StartStateAsync(id, action, ct).ConfigureAwait(false);
        if (s.Value is not null)
        {
            return s.Value;
        }
        RequestState st = await WaitForRequestAsync(s.Pending!.WorkflowId, options?.WaitTimeout, ct).ConfigureAwait(false);
        return st.State ?? throw EndedWithout(200, s.Pending.WorkflowId, $"redu ended the {action} without the sandbox's state.");
    }

    private async Task<Started<SandboxStateResult>> StartStateAsync(string id, string action, CancellationToken ct)
    {
        string path = "/v1/sandboxes/" + Seg(id, nameof(id)) + "/" + action;
        // No body: the route takes none.
        Answer a = await _t.RequestAsync("POST", path, null, null, ct).ConfigureAwait(false);
        if (DecodeObject<SandboxStateResult>(a, 200, "action", "status") is SandboxStateResult r)
        {
            return new Started<SandboxStateResult>(r, null);
        }
        if (PendingOf(a) is PendingRequest p)
        {
            return new Started<SandboxStateResult>(null, p);
        }
        throw Transport.Unexpected(a, "POST", path, "the " + action);
    }
}
