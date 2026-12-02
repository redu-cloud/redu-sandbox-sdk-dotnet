using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Redu.Sandbox;

/// <summary>
/// Whether a command ran, as far as its answers say. Set only on errors of <see cref="SandboxService.ExecAsync"/>
/// and <see cref="SandboxService.StartCommandAsync"/>.
/// </summary>
public enum Ran
{
    /// <summary>Nothing ran. Running it again is safe (with a new Idempotency-Key when the key was yours).</summary>
    No,

    /// <summary>The command ran (502 exec_result_lost). Check its effects before running it again.</summary>
    Yes,

    /// <summary>
    /// It may have run, or may still run. Repeat it only with the same Idempotency-Key, which never runs it twice,
    /// or check its effects first.
    /// </summary>
    Unknown,
}

/// <summary>The codes this client gives an error that did not come from redu's error envelope, and the status names.</summary>
public static class ReduErrorCodes
{
    /// <summary>
    /// No HTTP answer at all: the connection failed, or the request was cut at the request timeout. Status is 0.
    /// </summary>
    public const string NetworkError = "network_error";

    /// <summary>
    /// The call's <see cref="System.Threading.CancellationToken"/> ended before the call finished. Status is 0, and
    /// <see cref="Exception.InnerException"/> is the <see cref="OperationCanceledException"/>.
    /// </summary>
    public const string Canceled = "canceled";

    /// <summary>
    /// A create, a delete, a public name's change, a terminal's open or close, an extend, a state change, a snapshot's
    /// take or delete, a fork, a resize, a change of egress rules, a lifecycle change, a template build's start or a
    /// template's delete, or a change of secrets or of SSH keys was still running when the client stopped waiting for it
    /// (<see cref="ReduException.WorkflowId"/> says where to read it later), or a command was still running when a
    /// follow's timeout ended.
    /// </summary>
    public const string WaitTimeout = "wait_timeout";

    /// <summary>
    /// A read kept answering "pending" after every retry, a command had no result after every attempt, or a session
    /// through the platform (OpenSshAsync, a terminal over the websocket) was not ready after
    /// <see cref="SandboxService.SessionOpenAttempts"/> requests (status 202: open it again in a moment).
    /// </summary>
    public const string StillPending = "still_pending";

    /// <summary>redu answered 2xx with a body this client does not recognise.</summary>
    public const string UnexpectedAnswer = "unexpected_answer";

    /// <summary>
    /// What redu's error envelope calls a bare status (its the names of bare statuses), used for an answer that has no
    /// envelope of its own.
    /// </summary>
    public static IReadOnlyDictionary<int, string> StatusCodeNames { get; } = new Dictionary<int, string>
    {
        [400] = "bad_request",
        [401] = "unauthorized",
        [402] = "payment_required",
        [403] = "forbidden",
        [404] = "not_found",
        [405] = "method_not_allowed",
        [409] = "conflict",
        [413] = "payload_too_large",
        [422] = "validation_error",
        [429] = "rate_limited",
        [500] = "internal_error",
        [502] = "bad_gateway",
        [503] = "service_unavailable",
        [504] = "gateway_timeout",
    };

    /// <summary>The code of an answer with this status and no envelope: <see cref="StatusCodeNames"/>, else "error".</summary>
    public static string ForStatus(int status) =>
        StatusCodeNames.TryGetValue(status, out string? c) ? c : "error";
}

/// <summary>
/// redu's codes for the refusals and failures of snapshots, of a create from a snapshot and of a fork, of a create's
/// size, network and volumes, of a resize, of the logs, of a change of egress rules, of a lifecycle change, of template
/// builds, of secrets, of SSH, of the sessions through the platform, of a sandbox with no end and of the free sandbox
/// (and the
/// controller's own snapshot_in_progress, resize_busy, egress_change_busy, lifecycle_busy, secrets_change_busy and
/// ssh_keys_busy). Compare them with
/// <see cref="ReduException.Code"/>. A take that ends in <see cref="SnapshotOutcomeUnknown"/> is not one that ends in
/// <see cref="SnapshotNotTaken"/>: the first may have left a snapshot, the second promises nothing was kept.
/// </summary>
public static class SandboxErrorCodes
{
    /// <summary>404: no such snapshot in your account (never one, another account's, or deleted).</summary>
    public const string SnapshotNotFound = "snapshot_not_found";

    /// <summary>409: your account holds the most snapshots it can. Delete one you no longer need, then take this one again.</summary>
    public const string SnapshotLimitReached = "snapshot_limit_reached";

    /// <summary>409: a command, a background command or a file transfer runs in the sandbox. Take it between them. Nothing was taken.</summary>
    public const string SandboxBusyForSnapshot = "sandbox_busy_for_snapshot";

    /// <summary>
    /// 409: the sandbox is not running or paused (resume a suspended one first), or its template does not take
    /// snapshots. Nothing was taken.
    /// </summary>
    public const string SnapshotNotPossible = "snapshot_not_possible";

    /// <summary>409: a snapshot of this sandbox is being taken already (one at a time per sandbox). Wait for it.</summary>
    public const string SnapshotInProgress = "snapshot_in_progress";

    /// <summary>503: the take's answer was lost and its snapshot was never found: nothing was kept, so taking it again is safe.</summary>
    public const string SnapshotNotTaken = "snapshot_not_taken";

    /// <summary>
    /// 503: the take's answer was lost and could not be confirmed. The snapshot MAY have been taken: then it counts
    /// against your account's snapshot limit, possibly without being listed. List the snapshots (ListSnapshotsAsync)
    /// and wait a few minutes before taking another.
    /// </summary>
    public const string SnapshotOutcomeUnknown = "snapshot_outcome_unknown";

    /// <summary>409: a create from a snapshot that cannot be used now: it is being taken, being deleted, or failed.</summary>
    public const string SnapshotUnavailable = "snapshot_unavailable";

    /// <summary>
    /// 503: the server that keeps the snapshot cannot start a sandbox from it right now. Nothing was made: try again in
    /// a few minutes, or create the sandbox from a template.
    /// </summary>
    public const string SnapshotServerUnavailable = "snapshot_server_unavailable";

    /// <summary>409: a delete of a snapshot that is still being taken, or that another delete holds. Try again in a minute.</summary>
    public const string SnapshotDeleting = "snapshot_deleting";

    /// <summary>409: a command or a file transfer runs in the sandbox: fork it between commands. Nothing was made.</summary>
    public const string ForkNotNow = "fork_not_now";

    /// <summary>409: the sandbox's template does not take copies, or no longer takes new sandboxes. Nothing was made.</summary>
    public const string ForkUnsupported = "fork_unsupported";

    /// <summary>
    /// 503: there is no room for a copy right now: a copy starts on the same server as its sandbox, which is full. Try
    /// again in a few minutes, or create a new sandbox.
    /// </summary>
    public const string ForkNoRoom = "fork_no_room";

    /// <summary>400: the template cannot be made at that size. Nothing was made.</summary>
    public const string SizeUnsupported = "size_unsupported";

    /// <summary>404: the create's network_id is not one of your private networks. Nothing was made.</summary>
    public const string NetworkNotFound = "network_not_found";

    /// <summary>409: that private network has no IPv4 subnet. Nothing was made.</summary>
    public const string NetworkUnusable = "network_unusable";

    /// <summary>
    /// 409: the sandbox's template cannot be resized (or resizing is switched off), and nothing changed. Its size was set
    /// at its create: create a new sandbox at the size you need.
    /// </summary>
    public const string ResizeNotAvailable = "resize_not_available";

    /// <summary>400: outside the range the sandbox's template allows. Nothing changed.</summary>
    public const string ResizeOutOfRange = "resize_out_of_range";

    /// <summary>409: not possible right now (no room, or created a moment ago). Nothing changed: try again in a minute.</summary>
    public const string ResizeRefused = "resize_refused";

    /// <summary>409: another resize of the sandbox runs; the error's WorkflowId is that resize.</summary>
    public const string ResizeBusy = "resize_busy";

    /// <summary>429: the sandbox has changed size the most times one sandbox can.</summary>
    public const string ResizeLimitReached = "resize_limit_reached";

    /// <summary>502: the sandbox did not take the new size, and nothing changed. Resizing again is safe.</summary>
    public const string ResizeFailed = "resize_failed";

    /// <summary>502: resized in part: GetAsync shows the size it has, which is what it is billed at.</summary>
    public const string ResizeIncomplete = "resize_incomplete";

    /// <summary>502: the resize's answer was lost: GetAsync shows its size; the same size again is safe.</summary>
    public const string ResizeOutcomeUnknown = "resize_outcome_unknown";

    /// <summary>502: the sandbox's log cannot be read past this since: asking again gets the same answer.</summary>
    public const string EventLogUnreadable = "event_log_unreadable";

    /// <summary>429: too many of your account's logs are being read at once (at most 2); a read asks again after its Retry-After.</summary>
    public const string TooManyLogReads = "too_many_log_reads";

    /// <summary>
    /// 409: this platform cannot change a running sandbox's egress rules yet, and nothing changed. The sandbox keeps the
    /// rules it was created with: create a sandbox with the rules you need.
    /// </summary>
    public const string EgressChangeUnavailable = "egress_change_unavailable";

    /// <summary>409: the sandbox started before its egress rules could be changed while it runs: it keeps them until it ends.</summary>
    public const string EgressChangeUnsupported = "egress_change_unsupported";

    /// <summary>409: another change of the sandbox's egress rules runs; the error's WorkflowId is that change.</summary>
    public const string EgressChangeBusy = "egress_change_busy";

    /// <summary>502: the change's answer was lost and it may have been made: send the same rules again (GetAsync shows the rules last confirmed).</summary>
    public const string EgressChangeOutcomeUnknown = "egress_change_outcome_unknown";

    /// <summary>409: the sandbox's outbound connections are not filtered, so egress rules would never apply to it.</summary>
    public const string EgressNotFiltered = "egress_not_filtered";

    /// <summary>400: the egress rules were refused as written. Nothing changed.</summary>
    public const string EgressRulesRefused = "egress_rules_refused";

    /// <summary>409: another change of the sandbox (a resize, a suspend or a resume) runs: try again in a moment.</summary>
    public const string SandboxChanging = "sandbox_changing";

    /// <summary>404: a volume of the create is not one of yours. Nothing was made.</summary>
    public const string VolumeNotFound = "volume_not_found";

    /// <summary>409: a volume of the create is attached to something else. Nothing was made.</summary>
    public const string VolumeInUse = "volume_in_use";

    /// <summary>409: a volume of the create is not ready. Nothing was made.</summary>
    public const string VolumeNotAvailable = "volume_not_available";

    /// <summary>400: a volume of the create cannot be attached to a sandbox (encrypted, or attachable to several machines).</summary>
    public const string VolumeUnsupported = "volume_unsupported";

    /// <summary>400: the template takes fewer volumes. Nothing was made.</summary>
    public const string TooManyVolumes = "too_many_volumes";

    /// <summary>409: volumes cannot be attached to sandboxes on this platform yet. Nothing was made.</summary>
    public const string VolumesUnavailable = "volumes_unavailable";

    /// <summary>502: the volumes could not be attached, so no sandbox was made; they stay available.</summary>
    public const string VolumeAttachFailed = "volume_attach_failed";

    /// <summary>409: a sandbox with volumes is not snapshotted, forked or suspended: pause it instead.</summary>
    public const string SandboxHasVolumes = "sandbox_has_volumes";

    /// <summary>409: another change of the sandbox's lifecycle runs; the error's WorkflowId is that change.</summary>
    public const string LifecycleBusy = "lifecycle_busy";

    /// <summary>
    /// 409: this platform cannot change a living sandbox's idle pause yet, and nothing changed. Leave IdlePauseS out to
    /// change the rest, or create or fork a sandbox with the idle pause you need.
    /// </summary>
    public const string IdlePauseNotChangeable = "idle_pause_not_changeable";

    /// <summary>409: the sandbox started before its idle pause could be changed while it lives. Nothing changed.</summary>
    public const string IdlePauseChangeUnsupported = "idle_pause_change_unsupported";

    /// <summary>502: the idle pause may have been changed, but the answer was lost: send the same change again (it is safe).</summary>
    public const string IdlePauseOutcomeUnknown = "idle_pause_outcome_unknown";

    /// <summary>409: that spend cap is not above what the sandbox has cost so far. Nothing changed.</summary>
    public const string MaxSpendBelowSpend = "max_spend_below_spend";

    /// <summary>503: the sandbox's usage was not reported recently enough to change its spend cap safely. Nothing changed: try again in a few minutes.</summary>
    public const string UsageNotCurrent = "usage_not_current";

    /// <summary>402: the API key's monthly spend cap is reached.</summary>
    public const string SpendCapReached = "spend_cap_reached";

    /// <summary>409: another template build of your account runs: one at a time. Wait for it, or cancel it.</summary>
    public const string TemplateBuildInProgress = "template_build_in_progress";

    /// <summary>404: no such template build in your account.</summary>
    public const string TemplateBuildNotFound = "template_build_not_found";

    /// <summary>
    /// 429: your account has started as many template builds in the last 24 hours as it can. Not redu's rate limit: the
    /// client never sends it again by itself.
    /// </summary>
    public const string TemplateBuildRateLimited = "template_build_rate_limited";

    /// <summary>400: the build was refused as written (an image reference that cannot be read, a registry not built from, or a size outside a template's). Nothing was built.</summary>
    public const string TemplateBuildRefused = "template_build_refused";

    /// <summary>409: templates cannot be built from images on this platform yet.</summary>
    public const string TemplateBuildsUnavailable = "template_builds_unavailable";

    /// <summary>409: snapshots need this template; the error's Details name them ("snapshots"): delete those first.</summary>
    public const string TemplateInUse = "template_in_use";

    /// <summary>409: your account holds the most templates built from images it can, or the most of their size. Delete one first.</summary>
    public const string TemplateLimitReached = "template_limit_reached";

    /// <summary>409: your account already has a template with that name. Nothing was built.</summary>
    public const string TemplateNameTaken = "template_name_taken";

    /// <summary>409: another change of the sandbox's secrets runs; the error's WorkflowId is that change.</summary>
    public const string SecretsChangeBusy = "secrets_change_busy";

    /// <summary>409: secrets bound to hosts are not available on this platform yet.</summary>
    public const string SecretsUnavailable = "secrets_unavailable";

    /// <summary>409: the sandbox started before it could have secrets bound to hosts: create a new one with them.</summary>
    public const string SecretsUnsupported = "secrets_unsupported";

    /// <summary>400: the platform refused the secrets as given. Nothing was set.</summary>
    public const string SecretsRefused = "secrets_refused";

    /// <summary>409: the sandbox's outbound connections do not pass the platform's egress filter, so its secrets could never be used. Nothing was set.</summary>
    public const string SecretsNeedEgressFiltering = "secrets_need_egress_filtering";

    /// <summary>502: the sandbox could not take its secrets. Nothing was set.</summary>
    public const string SecretsFailed = "secrets_failed";

    /// <summary>502: the secrets may have been changed, but the answer was lost: send the same list again.</summary>
    public const string SecretsOutcomeUnknown = "secrets_outcome_unknown";

    /// <summary>409: another change of the sandbox's SSH keys runs; the error's WorkflowId is that change.</summary>
    public const string SshKeysBusy = "ssh_keys_busy";

    /// <summary>409: SSH into sandboxes is not available on this platform yet. Nothing changed.</summary>
    public const string SshUnavailable = "ssh_unavailable";

    /// <summary>409: this sandbox cannot take SSH keys: its template has no SSH server. Open a terminal instead.</summary>
    public const string SshUnsupported = "ssh_unsupported";

    /// <summary>409: every SSH key of the sandbox was revoked while this one was being added, so it was not kept: add it again.</summary>
    public const string SshKeysRevoked = "ssh_keys_revoked";

    /// <summary>400: the key was refused: not a plain public key, or the sandbox would hold more than 32. Nothing changed.</summary>
    public const string SshKeyRefused = "ssh_key_refused";

    /// <summary>502: the sandbox could not set its SSH server up. GetSshAsync shows its keys and whether its server runs.</summary>
    public const string SshFailed = "ssh_failed";

    /// <summary>502: the SSH change may have been made, but the answer was lost: GetSshAsync, then send it again.</summary>
    public const string SshOutcomeUnknown = "ssh_outcome_unknown";

    /// <summary>403: the sandbox's own rules refused this (they decide terminals and SSH as they decide commands). Nothing changed.</summary>
    public const string DeniedBySandboxRules = "denied_by_sandbox_rules";

    /// <summary>409: a terminal for this sandbox is not available on this platform yet (a public sandbox can have the web terminal).</summary>
    public const string TerminalUnavailable = "terminal_unavailable";

    /// <summary>409: the sandbox's sessions through the platform cannot be ended on demand yet: they end with their connection, their idle timeout or the sandbox.</summary>
    public const string SessionsNotClosable = "sessions_not_closable";

    /// <summary>502: the signal may have been sent to the background command, but its answer was lost: read the command, and stop it again if it runs.</summary>
    public const string CommandStopUnconfirmed = "command_stop_unconfirmed";

    /// <summary>
    /// 403: a sandbox with no end (timeout_s 0, <see cref="SandboxService.NoEnd"/>) needs a card on the account. Nothing
    /// was made or changed: give timeout_s in seconds (an account with no card: at most 30 days), or add a payment method.
    /// </summary>
    public const string NoEndNeedsCard = "no_end_needs_card";

    /// <summary>
    /// 503: no end cannot be given right now. No sandbox was kept, and an existing one keeps the end it had. Try again in a
    /// few minutes, or give timeout_s in seconds and extend it later. redu's answer about the request, never read again
    /// as a lost one.
    /// </summary>
    public const string NoEndUnavailable = "no_end_unavailable";

    /// <summary>
    /// 403: the free sandbox does not take this: at its create a snapshot, another size, a disk size, public, a network,
    /// volumes, a spend cap or no end (timeout_s 0); at an extend no end; in a lifecycle change a spend cap (it costs
    /// nothing). Nothing was made or changed.
    /// </summary>
    public const string FreeSandboxOptions = "free_sandbox_options";

    /// <summary>403: the free sandbox is created through the redu MCP only. Nothing was made.</summary>
    public const string FreeSandboxMcpOnly = "free_sandbox_mcp_only";

    /// <summary>403: the account has its free sandbox already (one at a time): use it, or delete it to make another.</summary>
    public const string FreeSandboxExists = "free_sandbox_exists";

    /// <summary>409: the account's free sandbox is being created: its request answers with it once it is running.</summary>
    public const string FreeSandboxCreating = "free_sandbox_creating";

    /// <summary>402: the free sandbox's hours for this month are used: a new one can be made from the 1st (UTC).</summary>
    public const string FreeSandboxHoursUsed = "free_sandbox_hours_used";

    /// <summary>403: a resize of the free sandbox, which keeps its size (a paid sandbox, or a paid fork of it, can be any size).</summary>
    public const string FreeSandboxSize = "free_sandbox_size";

    /// <summary>403: the account has no free sandbox (its setup is not complete), or it cannot be created this way.</summary>
    public const string FreeSandboxUnavailable = "free_sandbox_unavailable";
}

/// <summary>
/// Every refusal or failure of a redu call. Branch on <see cref="Code"/>: redu's stable code (sandbox_not_found,
/// quota_exceeded, ...) or one of the client's own (<see cref="ReduErrorCodes"/>). <see cref="Exception.Message"/>
/// and <see cref="Hint"/> are redu's own sentences, for a person or an agent to read.
/// </summary>
/// <remarks>
/// redu answers every /v1 error as <c>{"error": {"code", "message", "hint"?}}</c>. A few answers come from in front of
/// that envelope and are not JSON (a refused session token is a plain-text 403 "Access denied", a proxy's 502 or 504 is
/// an HTML page): those get a code from their status (<see cref="ReduErrorCodes.ForStatus"/>).
/// </remarks>
public sealed class ReduException : Exception
{
    internal ReduException(int status, string code, string message, Exception? inner = null)
        : base(message, inner)
    {
        Status = status;
        Code = code;
    }

    /// <summary>The HTTP status, or 0 when no answer came back.</summary>
    public int Status { get; internal set; }

    /// <summary>redu's stable code, or one of the client's own (<see cref="ReduErrorCodes"/>).</summary>
    public string Code { get; internal set; }

    /// <summary>redu's hint, unchanged, or null.</summary>
    public string? Hint { get; internal set; }

    /// <summary>
    /// The rest of redu's error object, as JSON: a validation error's issues, a scope error's required_scope and
    /// granted_scopes, what a lifecycle change applied before it failed ("applied", <see cref="LifecycleChanges.AppliedOf"/>),
    /// the snapshots that need a template ("snapshots"). Null when there is none. Never holds a terminal's password, a
    /// session's token, a secret's value or registry credentials: the answers that carry one are never copied here.
    /// </summary>
    public JsonElement? Details { get; internal set; }

    /// <summary>The answer's Retry-After, or null when it had none.</summary>
    public TimeSpan? RetryAfter { get; internal set; }

    /// <summary>Set when the error is how a request that answered 202 ended, or a wait for one.</summary>
    public string? WorkflowId { get; internal set; }

    /// <summary>On errors of ExecAsync and StartCommandAsync: whether running the command again is safe. Null elsewhere.</summary>
    public Ran? Ran { get; internal set; }

    /// <summary>On errors of ExecAsync and StartCommandAsync: the Idempotency-Key the command was tried under.</summary>
    public string? IdempotencyKey { get; internal set; }

    /// <summary>The request's method.</summary>
    public string Method { get; internal set; } = "";

    /// <summary>The request's path (with its query).</summary>
    public string Path { get; internal set; } = "";

    internal ReduException Clone()
    {
        return new ReduException(Status, Code, Message, InnerException)
        {
            Hint = Hint,
            Details = Details,
            RetryAfter = RetryAfter,
            WorkflowId = WorkflowId,
            Ran = Ran,
            IdempotencyKey = IdempotencyKey,
            Method = Method,
            Path = Path,
        };
    }

    /// <summary>The message with its code and status, then the hint, as one line each.</summary>
    public string Describe()
    {
        var sb = new StringBuilder();
        sb.Append(Message).Append(" (").Append(Code);
        if (Status != 0)
        {
            sb.Append(", HTTP ").Append(Status.ToString(CultureInfo.InvariantCulture));
        }
        sb.Append(')');
        if (!string.IsNullOrEmpty(Hint))
        {
            sb.Append(' ').Append(Hint);
        }
        if (this.Ran.HasValue)
        {
            sb.Append(" [ran: ").Append(this.Ran.Value.ToString().ToLowerInvariant()).Append(", key ").Append(IdempotencyKey).Append(']');
        }
        return sb.ToString();
    }

    /// <inheritdoc />
    public override string ToString()
    {
        var sb = new StringBuilder();
        sb.Append(GetType().FullName).Append(": ").Append(Describe());
        if (InnerException is not null)
        {
            sb.Append(" ---> ").Append(InnerException.GetType().FullName).Append(": ").Append(InnerException.Message);
        }
        if (StackTrace is not null)
        {
            sb.Append(Environment.NewLine).Append(StackTrace);
        }
        return sb.ToString();
    }
}
