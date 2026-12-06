using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Redu.Sandbox;

/// <summary>
/// Every /v1/sandboxes route, answered as
/// Answers them. An account that sandboxes are not open to gets 403
/// sandboxes_not_available on every route (<see cref="ReduClient.SandboxesEnabledAsync"/> tells).
/// </summary>
public sealed partial class SandboxService
{
    private readonly Transport _t;

    internal SandboxService(Transport t)
    {
        _t = t;
    }

    /// <summary>
    /// The codes the sandbox routes answer a failure of their own with (the bind layer's
    /// refusals of a name, the terminal's refusals, and those of snapshots and forks, <see cref="SandboxErrorCodes"/>). A
    /// 5xx with one of these is redu's answer about the request; a 5xx without one (a proxy's page, a gateway timeout)
    /// says nothing about it.
    /// </summary>
    internal static readonly HashSet<string> SandboxAnswerCodes = new(StringComparer.Ordinal)
    {
        "sandboxes_not_available", "sandbox_not_found", "template_not_found", "template_unavailable",
        "sandbox_not_running", "sandbox_deleting", "quota_exceeded", "sandbox_busy",
        "invalid_request", "sandboxes_unavailable", "exec_outcome_unknown", "exec_not_started",
        "exec_result_lost", "sandbox_not_public", "address_quota_exceeded", "sandbox_ending",
        "name_in_use", "sandbox_request_failed", "DOMAIN_TAKEN", "DOMAIN_UNVERIFIED",
        "TARGET_NOT_ALLOWED", "domain_check_failed", "terminal_busy", "terminal_download_failed",
        "terminal_checksum_mismatch", "terminal_port_in_use", "terminal_unsupported",
        "terminal_not_started",
        // pause, suspend, resume, extend, files and background commands
        "sandbox_suspended", "sandbox_cannot_suspend", "sandbox_resume_unavailable",
        "sandbox_state_busy", "max_spend_reached", "file_not_found", "file_too_large",
        "range_not_satisfiable", "command_not_found",
        // snapshots, a create from a snapshot, and forks: a 503 with one of these is the request's outcome
        SandboxErrorCodes.SnapshotNotFound, SandboxErrorCodes.SnapshotLimitReached, SandboxErrorCodes.SandboxBusyForSnapshot,
        SandboxErrorCodes.SnapshotNotPossible, SandboxErrorCodes.SnapshotInProgress, SandboxErrorCodes.SnapshotNotTaken,
        SandboxErrorCodes.SnapshotOutcomeUnknown, SandboxErrorCodes.SnapshotUnavailable, SandboxErrorCodes.SnapshotServerUnavailable,
        SandboxErrorCodes.SnapshotDeleting, SandboxErrorCodes.ForkNotNow, SandboxErrorCodes.ForkUnsupported, SandboxErrorCodes.ForkNoRoom,
        // a create's size and network, a resize, the event logs (connections and audit), and the refusals redu has for
        // volumes and for groups: a 502 with one of these is the request's outcome
        SandboxErrorCodes.SizeUnsupported, SandboxErrorCodes.NetworkNotFound, SandboxErrorCodes.NetworkUnusable,
        SandboxErrorCodes.ResizeNotAvailable, SandboxErrorCodes.ResizeOutOfRange, SandboxErrorCodes.ResizeRefused,
        SandboxErrorCodes.ResizeBusy, SandboxErrorCodes.ResizeLimitReached, SandboxErrorCodes.ResizeFailed,
        SandboxErrorCodes.ResizeIncomplete, SandboxErrorCodes.ResizeOutcomeUnknown, SandboxErrorCodes.EventLogUnreadable,
        SandboxErrorCodes.TooManyLogReads, SandboxErrorCodes.VolumeNotFound, SandboxErrorCodes.VolumeInUse,
        SandboxErrorCodes.VolumeNotAvailable, SandboxErrorCodes.VolumeUnsupported, SandboxErrorCodes.TooManyVolumes,
        SandboxErrorCodes.VolumesUnavailable, SandboxErrorCodes.VolumeAttachFailed, SandboxErrorCodes.SandboxHasVolumes,
        "security_group_quota_exceeded", SandboxErrorCodes.CommandStopUnconfirmed,
        // a change of a running sandbox's egress rules: a 502 egress_change_outcome_unknown is how it ended
        SandboxErrorCodes.EgressChangeUnavailable, SandboxErrorCodes.EgressChangeUnsupported, SandboxErrorCodes.EgressChangeBusy,
        SandboxErrorCodes.EgressChangeOutcomeUnknown, SandboxErrorCodes.EgressNotFiltered, SandboxErrorCodes.EgressRulesRefused,
        SandboxErrorCodes.SandboxChanging,
        // a sandbox's lifecycle and the account's limits:
        // idle_pause_outcome_unknown is a 502 and usage_not_current a 503, redu's answer and never a lost one
        SandboxErrorCodes.LifecycleBusy, SandboxErrorCodes.IdlePauseNotChangeable, SandboxErrorCodes.IdlePauseChangeUnsupported,
        SandboxErrorCodes.IdlePauseOutcomeUnknown, SandboxErrorCodes.MaxSpendBelowSpend, SandboxErrorCodes.UsageNotCurrent,
        SandboxErrorCodes.SpendCapReached,
        // templates built from container images
        SandboxErrorCodes.TemplateBuildInProgress, SandboxErrorCodes.TemplateBuildNotFound, SandboxErrorCodes.TemplateBuildRateLimited,
        SandboxErrorCodes.TemplateBuildRefused, SandboxErrorCodes.TemplateBuildsUnavailable, SandboxErrorCodes.TemplateInUse,
        SandboxErrorCodes.TemplateLimitReached, SandboxErrorCodes.TemplateNameTaken,
        // secrets bound to hosts: two of them are 502s
        SandboxErrorCodes.SecretsChangeBusy, SandboxErrorCodes.SecretsUnavailable, SandboxErrorCodes.SecretsUnsupported,
        SandboxErrorCodes.SecretsRefused, SandboxErrorCodes.SecretsNeedEgressFiltering, SandboxErrorCodes.SecretsFailed,
        SandboxErrorCodes.SecretsOutcomeUnknown,
        // SSH and the sessions through the platform: two of them are 502s
        SandboxErrorCodes.SshKeysBusy, SandboxErrorCodes.SshUnavailable, SandboxErrorCodes.SshUnsupported,
        SandboxErrorCodes.SshKeysRevoked, SandboxErrorCodes.SshKeyRefused, SandboxErrorCodes.SshFailed,
        SandboxErrorCodes.SshOutcomeUnknown, SandboxErrorCodes.DeniedBySandboxRules, SandboxErrorCodes.TerminalUnavailable,
        SandboxErrorCodes.SessionsNotClosable,
        // a sandbox with no end and the free sandbox (the API of 1 Dec 2026):
        // a 503 no_end_unavailable is redu's answer about the request (nothing kept or changed), never a lost one
        SandboxErrorCodes.NoEndNeedsCard, SandboxErrorCodes.NoEndUnavailable, SandboxErrorCodes.FreeSandboxOptions,
        SandboxErrorCodes.FreeSandboxMcpOnly, SandboxErrorCodes.FreeSandboxExists, SandboxErrorCodes.FreeSandboxCreating,
        SandboxErrorCodes.FreeSandboxHoursUsed, SandboxErrorCodes.FreeSandboxSize, SandboxErrorCodes.FreeSandboxUnavailable,
    };

    /// <summary>The most volumes a create attaches. redu checks it.</summary>
    public const int VolumesMax = 2;

    /// <summary>
    /// The memory sizes a create or a template build may ask, in MB: 1024 is the smallest. A
    /// resize takes any size from 1024 to 8192 within the sandbox's own range. redu checks them.
    /// </summary>
    public static IReadOnlyList<int> SandboxMemoryMb { get; } = Array.AsReadOnly(new[] { 1024, 2048, 4096, 8192 });

    /// <summary>The most ended sandboxes one page answers; 50 when no limit is asked.</summary>
    public const int EndedPageMaxLimit = 100;

    /// <summary>
    /// How many requests a session through the platform (OpenSshAsync, a terminal over the websocket) takes at most when
    /// redu answers 202: its token is good for a minute and opens one session, so redu keeps none for later and says to
    /// open it again, which the client does after the poll interval.
    /// </summary>
    public const int SessionOpenAttempts = 3;

    /// <summary>
    /// How long each kind of request can run at most: its workflow's execution timeout in (create
    /// 40 m, delete 30 m, a name's add 20 m, a name's removal 15 m, a terminal's open or close 30 m, an extend 10 m, a
    /// pause, suspend or resume 35 m, a fork 45 m, a snapshot's take 40 m and its delete 30 m, a resize 20 m, a change of
    /// egress rules 15 m, a lifecycle change 25 m, a change of secrets 55 m, a change of SSH keys 170 m (a removal of every
    /// key's, which shares the kind; an add's ends by 55 m), a template build's start 12 m, a template's delete 10 m).
    /// Waiting longer cannot help: the workflow has ended by then.
    /// </summary>
    public static IReadOnlyDictionary<RequestKind, TimeSpan> RequestLimits { get; } = new Dictionary<RequestKind, TimeSpan>
    {
        [RequestKind.Create] = TimeSpan.FromMinutes(40),
        [RequestKind.Delete] = TimeSpan.FromMinutes(30),
        [RequestKind.AddPublicName] = TimeSpan.FromMinutes(20),
        [RequestKind.RemovePublicName] = TimeSpan.FromMinutes(15),
        [RequestKind.Terminal] = TimeSpan.FromMinutes(30),
        [RequestKind.Extend] = TimeSpan.FromMinutes(10),
        [RequestKind.StateChange] = TimeSpan.FromMinutes(35),
        [RequestKind.Fork] = TimeSpan.FromMinutes(45),
        [RequestKind.TakeSnapshot] = TimeSpan.FromMinutes(40),
        [RequestKind.DeleteSnapshot] = TimeSpan.FromMinutes(30),
        [RequestKind.Resize] = TimeSpan.FromMinutes(20),
        [RequestKind.ChangeEgress] = TimeSpan.FromMinutes(15),
        [RequestKind.Lifecycle] = TimeSpan.FromMinutes(25),
        [RequestKind.Secrets] = TimeSpan.FromMinutes(55),
        [RequestKind.SshKeys] = TimeSpan.FromMinutes(170),
        [RequestKind.TemplateBuild] = TimeSpan.FromMinutes(12),
        [RequestKind.DeleteTemplate] = TimeSpan.FromMinutes(10),
    };

    /// <summary>A take's whole id, as the API tells it from a delete's (never by its prefix alone).</summary>
    private static readonly Regex TakeShape = new("^sandbox-snapshot-[0-9a-f-]{36}$", RegexOptions.CultureInvariant);

    /// <summary>A template build's start, by its whole shape: its read and its delete are not requests read at /requests.</summary>
    private static readonly Regex BuildShape = new("^sandbox-template-build-[0-9a-f-]{36}$", RegexOptions.CultureInvariant);

    /// <summary>A template's delete: sandbox-template-delete-&lt;template id&gt;-&lt;uuid&gt;.</summary>
    private static readonly Regex TemplateDeleteShape = new("^sandbox-template-delete-[0-9a-f-]{36}-[0-9a-f-]{36}$", RegexOptions.CultureInvariant);

    /// <summary>What a request is from its workflow id (the shapes gives them).</summary>
    public static RequestKind RequestKindOf(string workflowId)
    {
        string id = (workflowId ?? "").ToLowerInvariant();
        if (id.StartsWith("sandbox-create-", StringComparison.Ordinal)) return RequestKind.Create;
        if (id.StartsWith("sandbox-delete-", StringComparison.Ordinal)) return RequestKind.Delete;
        if (id.StartsWith("sandbox-dns-add-", StringComparison.Ordinal)) return RequestKind.AddPublicName;
        if (id.StartsWith("sandbox-dns-remove-", StringComparison.Ordinal)) return RequestKind.RemovePublicName;
        if (id.StartsWith("sandbox-terminal-", StringComparison.Ordinal)) return RequestKind.Terminal;
        if (id.StartsWith("sandbox-extend-", StringComparison.Ordinal)) return RequestKind.Extend;
        if (id.StartsWith("sandbox-state-", StringComparison.Ordinal)) return RequestKind.StateChange;
        if (id.StartsWith("sandbox-fork-", StringComparison.Ordinal)) return RequestKind.Fork;
        if (id.StartsWith("sandbox-snapshot-delete-", StringComparison.Ordinal)) return RequestKind.DeleteSnapshot;
        if (id.StartsWith("sandbox-resize-", StringComparison.Ordinal)) return RequestKind.Resize;
        if (id.StartsWith("sandbox-egress-rules-", StringComparison.Ordinal)) return RequestKind.ChangeEgress;
        if (id.StartsWith("sandbox-lifecycle-", StringComparison.Ordinal)) return RequestKind.Lifecycle;
        if (id.StartsWith("sandbox-secrets-", StringComparison.Ordinal)) return RequestKind.Secrets;
        if (id.StartsWith("sandbox-ssh-keys-", StringComparison.Ordinal) || id.StartsWith("sandbox-ssh-revoke-", StringComparison.Ordinal)) return RequestKind.SshKeys;
        if (BuildShape.IsMatch(id)) return RequestKind.TemplateBuild;
        if (TemplateDeleteShape.IsMatch(id)) return RequestKind.DeleteTemplate;
        if (TakeShape.IsMatch(id)) return RequestKind.TakeSnapshot;
        return RequestKind.Unknown;
    }

    /// <summary>One path segment, escaped.</summary>
    internal static string Seg(string? v, string what)
    {
        if (string.IsNullOrEmpty(v))
        {
            throw new ArgumentException($"redu: {what} must be a non-empty string", what);
        }
        return Uri.EscapeDataString(v);
    }

    /// <summary>No HTTP answer at all, or a 5xx whose body was not redu's own answer.</summary>
    internal static bool IsNoAnswer(ReduException e)
    {
        if (e.Code == ReduErrorCodes.Canceled)
        {
            return false;
        }
        if (e.Status == 0)
        {
            return true;
        }
        return e.Status >= 500 && !SandboxAnswerCodes.Contains(e.Code);
    }

    /// <summary>
    /// A read refused with 429 sandbox_busy: too many of the account's commands are running or being waited on at
    /// once (a read with wait_ms counts as one), and redu's hint is to retry in a moment. A read changes nothing.
    /// </summary>
    internal static bool IsBusyRead(ReduException e) => e.Status == 429 && e.Code == "sandbox_busy";

    /// <summary>
    /// A read of a log refused with 429 too_many_log_reads: at most 2 reads of the account's logs run at once. A read
    /// changes nothing, so it is read again after its Retry-After.
    /// </summary>
    internal static bool IsBusyLogRead(ReduException e) => e.Status == 429 && e.Code == SandboxErrorCodes.TooManyLogReads;

    /// <summary>The 202 of redu's: no answer within its wait. A sandbox carries an id and a command's result an exit code, so neither is mistaken for one.</summary>
    internal static PendingRequest? PendingOf(Answer a)
    {
        if (a.Status != 202)
        {
            return null;
        }
        if (Json.ObjectOf(a.Body) is not JsonElement m)
        {
            return null;
        }
        if (Json.Has(m, "id") || Json.Has(m, "exit_code"))
        {
            return null;
        }
        PendingRequest? p = Json.Decode<PendingRequest>(m);
        if (p is null || p.Status != "pending" || string.IsNullOrEmpty(p.WorkflowId))
        {
            return null;
        }
        return p;
    }

    /// <summary>The answer decoded as T when it has this status and the named string field.</summary>
    internal static T? DecodeWith<T>(Answer a, int status, string requiredString) where T : class
    {
        if (a.Status != status)
        {
            return null;
        }
        if (Json.ObjectOf(a.Body) is not JsonElement m || !Json.HasString(m, requiredString))
        {
            return null;
        }
        return Json.Decode<T>(m);
    }

    /// <summary>A resize's 200: the sandbox at its new size, with its resize and price.</summary>
    internal static ResizedSandbox? DecodeResized(Answer a) =>
        DecodeWith<ResizedSandbox>(a, 200, "id") is ResizedSandbox r && r.Resize?.From is not null && r.Resize.To is not null ? r : null;

    /// <summary>A change of egress rules' 200: the sandbox's id and its rules now.</summary>
    internal static EgressChange? DecodeEgressChange(Answer a) =>
        DecodeWith<EgressChange>(a, 200, "id") is EgressChange e && e.Egress is not null ? e : null;

    /// <summary>A lifecycle's 200 (a read, or a change with its Changed): its id, and idle_pause_changeable as every lifecycle answer has it.</summary>
    internal static T? DecodeLifecycle<T>(Answer a) where T : SandboxLifecycle =>
        a.Status == 200 && Json.ObjectOf(a.Body) is JsonElement m && Json.HasString(m, "id") &&
        m.TryGetProperty("idle_pause_changeable", out JsonElement c) && c.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? Json.Decode<T>(m)
            : null;

    /// <summary>A change of secrets' 200: the sandbox's id and its secrets (names and hosts).</summary>
    internal static SandboxSecrets? DecodeSecrets(Answer a) =>
        a.Status == 200 && Json.ObjectOf(a.Body) is JsonElement m && Json.HasString(m, "id") &&
        Json.TryField(m, "secrets", out JsonElement l) && l.ValueKind == JsonValueKind.Array
            ? Json.Decode<SandboxSecrets>(m)
            : null;

    /// <summary>A sandbox's SSH (a read, or a change of its keys): its id and its keys.</summary>
    internal static SandboxSsh? DecodeSsh(Answer a) =>
        a.Status == 200 && Json.ObjectOf(a.Body) is JsonElement m && Json.HasString(m, "id") &&
        Json.TryField(m, "keys", out JsonElement k) && k.ValueKind == JsonValueKind.Array
            ? Json.Decode<SandboxSsh>(m)
            : null;

    /// <summary>A template build: its id, its image and its status.</summary>
    internal static TemplateBuild? DecodeBuild(JsonElement m) =>
        Json.HasString(m, "id") && Json.HasString(m, "image") && Json.HasString(m, "status") ? Json.Decode<TemplateBuild>(m) : null;

    private static T? DecodeObject<T>(Answer a, int status, params string[] requiredStrings) where T : class
    {
        if (a.Status != status || Json.ObjectOf(a.Body) is not JsonElement m)
        {
            return null;
        }
        foreach (string k in requiredStrings)
        {
            if (!Json.HasString(m, k))
            {
                return null;
            }
        }
        return Json.Decode<T>(m);
    }

    private static Dictionary<string, string>? KeyHeader(string? key) =>
        string.IsNullOrEmpty(key) ? null : new Dictionary<string, string> { ["Idempotency-Key"] = key! };

    /// <summary>
    /// A GET of templates, the list or one sandbox, or of a background command. Its 202 has a workflow id that GET
    /// /v1/sandboxes/requests does not read, and says "Ask again in a moment", so a 202 is asked again, and so is an
    /// answer that never came (a read changes nothing) or a busy one (429 sandbox_busy, or 429 too_many_log_reads after
    /// its Retry-After), up to three times in all. jsonText: the caller reads the answer from its text (the audit log).
    /// </summary>
    internal async Task<Answer> ReadAsync(string path, string what, CancellationToken ct, bool jsonText = false)
    {
        const int attempts = 3;
        ReduException? last = null;
        for (int i = 0; i < attempts; i++)
        {
            if (i > 0)
            {
                TimeSpan wait = _t.PollInterval;
                if (last is not null && IsBusyLogRead(last) && last.RetryAfter is TimeSpan ra)
                {
                    if (ra > Transport.MaxRetryAfter)
                    {
                        throw last;
                    }
                    if (ra > wait)
                    {
                        wait = ra;
                    }
                }
                await Transport.SleepAsync(wait, "GET", path, ct).ConfigureAwait(false);
            }
            Answer a;
            try
            {
                a = jsonText
                    ? await _t.SendAsync("GET", path, Payload.Text, null, ct).ConfigureAwait(false)
                    : await _t.RequestAsync("GET", path, null, null, ct).ConfigureAwait(false);
            }
            catch (ReduException e) when (IsNoAnswer(e) || IsBusyRead(e) || IsBusyLogRead(e))
            {
                last = e;
                continue;
            }
            if (PendingOf(a) is PendingRequest p)
            {
                last = new ReduException(202, ReduErrorCodes.StillPending, $"redu had no answer for {what} after {attempts} tries.")
                {
                    Method = "GET",
                    Path = path,
                    WorkflowId = p.WorkflowId,
                    Hint = "The sandbox service is slow right now. Try again in a minute.",
                };
                continue;
            }
            return a;
        }
        throw last!;
    }

    /// <summary>Reads GET /v1/sandboxes/templates: the templates a sandbox can be made from, each with the size its sandboxes get.</summary>
    public async Task<IReadOnlyList<Template>> TemplatesAsync(CancellationToken cancellationToken = default)
    {
        const string path = "/v1/sandboxes/templates";
        Answer a = await ReadAsync(path, "the templates", cancellationToken).ConfigureAwait(false);
        if (a.Status == 200 && Json.ObjectOf(a.Body) is JsonElement m && Json.TryField(m, "templates", out JsonElement arr) &&
            arr.ValueKind == JsonValueKind.Array && Json.Decode<List<Template>>(arr) is List<Template> list)
        {
            return list;
        }
        throw Transport.Unexpected(a, "GET", path, "the templates");
    }

    /// <summary>Reads GET /v1/sandboxes: the caller's live sandboxes.</summary>
    public async Task<IReadOnlyList<Sandbox>> ListAsync(CancellationToken cancellationToken = default)
    {
        const string path = "/v1/sandboxes";
        Answer a = await ReadAsync(path, "the list of sandboxes", cancellationToken).ConfigureAwait(false);
        if (a.Status == 200 && Json.ObjectOf(a.Body) is JsonElement m && Json.TryField(m, "sandboxes", out JsonElement arr) &&
            arr.ValueKind == JsonValueKind.Array && Json.Decode<List<Sandbox>>(arr) is List<Sandbox> list)
        {
            return list;
        }
        throw Transport.Unexpected(a, "GET", path, "the list");
    }

    /// <summary>Reads GET /v1/sandboxes/{id}: one sandbox. 404 sandbox_not_found once it is deleted or has ended.</summary>
    public async Task<Sandbox> GetAsync(string id, CancellationToken cancellationToken = default)
    {
        string path = "/v1/sandboxes/" + Seg(id, nameof(id));
        Answer a = await ReadAsync(path, "the sandbox", cancellationToken).ConfigureAwait(false);
        return DecodeWith<Sandbox>(a, 200, "id") ?? throw Transport.Unexpected(a, "GET", path, "the sandbox");
    }

    /// <summary>
    /// Sends POST /v1/sandboxes and returns the sandbox once it is running (201). When redu answers 202 (still being
    /// made after about 40 s), the request is waited on through GET /v1/sandboxes/requests/{workflow_id}.
    /// StartCreateAsync does not wait.
    /// </summary>
    /// <remarks>
    /// A create whose answer was lost is never sent again by this client: it may still be running, and a second one
    /// makes a second sandbox (ListAsync shows the first once it is ready). See <see cref="CreateOptions.IdempotencyKey"/>.
    /// </remarks>
    public async Task<Sandbox> CreateAsync(CreateSandboxInput input, CreateOptions? options = null, CancellationToken cancellationToken = default)
    {
        Started<Sandbox> s = await StartCreateAsync(input, options, cancellationToken).ConfigureAwait(false);
        if (s.Value is not null)
        {
            return s.Value;
        }
        RequestState st = await WaitForRequestAsync(s.Pending!.WorkflowId, options?.WaitTimeout, cancellationToken).ConfigureAwait(false);
        return st.Sandbox ?? throw EndedWithout(201, s.Pending.WorkflowId, "redu ended the create without a sandbox.");
    }

    /// <summary>
    /// Sends POST /v1/sandboxes and does not wait: the running sandbox (201), or the 202's
    /// <see cref="PendingRequest"/>, whose WorkflowId is read with GetRequestAsync or WaitForRequestAsync.
    /// </summary>
    public async Task<Started<Sandbox>> StartCreateAsync(CreateSandboxInput input, CreateOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (input is null)
        {
            throw new ArgumentNullException(nameof(input));
        }
        if (string.IsNullOrEmpty(input.Template) == string.IsNullOrEmpty(input.Snapshot))
        {
            throw new ArgumentException("redu: CreateAsync needs a Template or a Snapshot, exactly one of the two", nameof(input));
        }
        const string path = "/v1/sandboxes";
        Answer a = await _t.RequestAsync("POST", path, input.ToJson(), KeyHeader(options?.IdempotencyKey), cancellationToken).ConfigureAwait(false);
        if (DecodeWith<Sandbox>(a, 201, "id") is Sandbox sb)
        {
            return new Started<Sandbox>(sb, null);
        }
        if (PendingOf(a) is PendingRequest p)
        {
            return new Started<Sandbox>(null, p);
        }
        throw Transport.Unexpected(a, "POST", path, "the create");
    }

    /// <summary>
    /// Sends DELETE /v1/sandboxes/{id} and returns once the sandbox is gone (204). A 202 is waited on through GET
    /// /v1/sandboxes/requests/{workflow_id}. StartDeleteAsync does not wait.
    /// </summary>
    public async Task DeleteAsync(string id, WaitOptions? options = null, CancellationToken cancellationToken = default)
    {
        PendingRequest? p = await StartDeleteAsync(id, cancellationToken).ConfigureAwait(false);
        if (p is not null)
        {
            await WaitForRequestAsync(p.WorkflowId, options?.WaitTimeout, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Sends DELETE /v1/sandboxes/{id} and does not wait: null once the sandbox is gone (204), or the 202's PendingRequest.</summary>
    public Task<PendingRequest?> StartDeleteAsync(string id, CancellationToken cancellationToken = default)
    {
        string path = "/v1/sandboxes/" + Seg(id, nameof(id));
        // No body: the API refuses any field.
        return NoContentAsync("DELETE", path, "the delete", cancellationToken);
    }

    /// <summary>A request answered 204 when done, or 202 while it runs.</summary>
    private async Task<PendingRequest?> NoContentAsync(string method, string path, string what, CancellationToken ct)
    {
        Answer a = await _t.RequestAsync(method, path, null, null, ct).ConfigureAwait(false);
        if (a.Status == 204)
        {
            return null;
        }
        return PendingOf(a) ?? throw Transport.Unexpected(a, method, path, what);
    }

    /// <summary>
    /// Sends POST /v1/sandboxes/{id}/dns: a public https name for one port of a sandbox made with Public (201 with its
    /// id, domain, port and url, once it serves). The program must listen on 0.0.0.0:&lt;port&gt;. A 202 is waited on.
    /// 409 sandbox_not_public for a sandbox made without Public, 409 port_already_named for a port that has one.
    /// </summary>
    public async Task<PublicName> AddPublicNameAsync(string id, PublicNameInput input, CreateOptions? options = null, CancellationToken cancellationToken = default)
    {
        Started<PublicName> s = await StartAddPublicNameAsync(id, input, options, cancellationToken).ConfigureAwait(false);
        if (s.Value is not null)
        {
            return s.Value;
        }
        RequestState st = await WaitForRequestAsync(s.Pending!.WorkflowId, options?.WaitTimeout, cancellationToken).ConfigureAwait(false);
        return st.Name ?? throw EndedWithout(201, s.Pending.WorkflowId, "redu ended the public name's add without a name.");
    }

    /// <summary>Sends POST /v1/sandboxes/{id}/dns and does not wait: the name (201), or the 202's PendingRequest.</summary>
    public async Task<Started<PublicName>> StartAddPublicNameAsync(string id, PublicNameInput input, CreateOptions? options = null, CancellationToken cancellationToken = default)
    {
        string path = "/v1/sandboxes/" + Seg(id, nameof(id)) + "/dns";
        if (input is null)
        {
            throw new ArgumentNullException(nameof(input));
        }
        Answer a = await _t.RequestAsync("POST", path, input.ToJson(), KeyHeader(options?.IdempotencyKey), cancellationToken).ConfigureAwait(false);
        if (DecodeWith<PublicName>(a, 201, "domain") is PublicName n)
        {
            return new Started<PublicName>(n, null);
        }
        if (PendingOf(a) is PendingRequest p)
        {
            return new Started<PublicName>(null, p);
        }
        throw Transport.Unexpected(a, "POST", path, "the public name");
    }

    /// <summary>
    /// Sends DELETE /v1/sandboxes/{id}/dns/{dns_id} (dnsId is a PublicName's Id) and returns once the name no longer
    /// serves. A 202 is waited on. It also works on a deleted sandbox that kept a name.
    /// </summary>
    public async Task RemovePublicNameAsync(string id, string dnsId, WaitOptions? options = null, CancellationToken cancellationToken = default)
    {
        PendingRequest? p = await StartRemovePublicNameAsync(id, dnsId, cancellationToken).ConfigureAwait(false);
        if (p is not null)
        {
            await WaitForRequestAsync(p.WorkflowId, options?.WaitTimeout, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Sends DELETE /v1/sandboxes/{id}/dns/{dns_id} and does not wait: null once the name is gone (204), or the 202's PendingRequest.</summary>
    public Task<PendingRequest?> StartRemovePublicNameAsync(string id, string dnsId, CancellationToken cancellationToken = default)
    {
        string path = "/v1/sandboxes/" + Seg(id, nameof(id)) + "/dns/" + Seg(dnsId, nameof(dnsId));
        return NoContentAsync("DELETE", path, "the removal", cancellationToken);
    }

    private static ReduException EndedWithout(int status, string workflowId, string message) =>
        new(status, ReduErrorCodes.UnexpectedAnswer, message) { Method = "GET", WorkflowId = workflowId, Path = "/v1/sandboxes/requests/" + Uri.EscapeDataString(workflowId) };

    /// <summary>
    /// Reads GET /v1/sandboxes/requests/{workflow_id} once: still running (Done false), or how it ended. A request that
    /// ended in a failure is thrown as the <see cref="ReduException"/> it ended with (redu answers it as the request
    /// itself would have been answered), with WorkflowId set. Only the caller's own requests are found. redu holds
    /// this read up to about 10 s while the request runs, and answers as soon as it ends: keep the client's
    /// RequestTimeout well above that (the default, 120 s, is).
    /// </summary>
    public async Task<RequestState> GetRequestAsync(string workflowId, CancellationToken cancellationToken = default)
    {
        string path = "/v1/sandboxes/requests/" + Seg(workflowId, nameof(workflowId));
        RequestKind kind = RequestKindOf(workflowId);
        Answer a;
        try
        {
            a = await _t.RequestAsync("GET", path, null, null, cancellationToken).ConfigureAwait(false);
        }
        catch (ReduException e)
        {
            ReduException c = e.Clone();
            c.WorkflowId = workflowId;
            throw c;
        }
        if (PendingOf(a) is PendingRequest pd)
        {
            return new RequestState { Kind = kind, WorkflowId = workflowId, Message = pd.Message };
        }
        var st = new RequestState { Done = true, Kind = kind, WorkflowId = workflowId };
        switch (kind)
        {
            case RequestKind.Create or RequestKind.Fork when DecodeWith<Sandbox>(a, 201, "id") is Sandbox sb:
                return st with { Sandbox = sb };
            case RequestKind.AddPublicName when DecodeWith<PublicName>(a, 201, "domain") is PublicName n:
                return st with { Name = n };
            case RequestKind.TakeSnapshot when DecodeObject<SandboxSnapshot>(a, 201, "id", "status") is SandboxSnapshot snap:
                return st with { Snapshot = snap };
            case RequestKind.Delete or RequestKind.RemovePublicName or RequestKind.DeleteSnapshot when a.Status == 204:
                return st;
            case RequestKind.Terminal when DecodeWith<Terminal>(a, 201, "url") is Terminal t:
                return st with { Terminal = t };
            case RequestKind.Terminal when DecodeWith<TerminalClosed>(a, 200, "terminal") is TerminalClosed tc:
                return st with { TerminalClosed = tc };
            case RequestKind.Extend when DecodeWith<ExtendedSandbox>(a, 200, "id") is ExtendedSandbox x:
                return st with { Extended = x };
            case RequestKind.StateChange when DecodeObject<SandboxStateResult>(a, 200, "action", "status") is SandboxStateResult r:
                return st with { State = r };
            case RequestKind.Resize when DecodeResized(a) is ResizedSandbox rs:
                return st with { Resized = rs };
            case RequestKind.ChangeEgress when DecodeEgressChange(a) is EgressChange ec:
                return st with { Egress = ec };
            // From the API of 27 Nov 2026, a lifecycle change, a change of secrets and a change of SSH keys answer
            // 200 as the change itself does; a template build's start 201 with the build; a template's delete 204
            case RequestKind.Lifecycle when DecodeLifecycle<LifecycleChanged>(a) is LifecycleChanged lc:
                return st with { Lifecycle = lc };
            case RequestKind.Secrets when DecodeSecrets(a) is SandboxSecrets sec:
                return st with { Secrets = sec };
            case RequestKind.SshKeys when DecodeSsh(a) is SandboxSsh ssh:
                return st with { Ssh = ssh };
            case RequestKind.TemplateBuild when a.Status == 201 && Json.ObjectOf(a.Body) is JsonElement bm && DecodeBuild(bm) is TemplateBuild b:
                return st with { Build = b };
            case RequestKind.DeleteTemplate when a.Status == 204:
                return st;
        }
        ReduException err = kind == RequestKind.Terminal
            // A terminal's answers may carry its password: never copied into an error's Details.
            ? Transport.NoSecret(a, "GET", path, "the request")
            : Transport.Unexpected(a, "GET", path, "the request");
        err.WorkflowId = workflowId;
        throw err;
    }

    /// <summary>
    /// Reads GetRequestAsync until the request has ended, every poll interval, for at most timeout (null: the longest
    /// the request can run, <see cref="RequestLimits"/>). A read that got no answer of redu's (a lost connection, a
    /// proxy's page, a rate limit) is read again within the wait. redu's own 500 sandbox_request_failed cannot say
    /// whether the read failed or the request did, so it is read once more, and a second one is the request's outcome.
    /// Any other error is how the request ended, or a refusal of the read (404 sandbox_request_not_found), and is thrown.
    /// </summary>
    public async Task<RequestState> WaitForRequestAsync(string workflowId, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        string path = "/v1/sandboxes/requests/" + Seg(workflowId, nameof(workflowId));
        RequestKind kind = RequestKindOf(workflowId);
        TimeSpan limit = timeout ?? TimeSpan.Zero;
        if (limit <= TimeSpan.Zero)
        {
            limit = RequestLimits.TryGetValue(kind, out TimeSpan l) ? l : RequestLimits[RequestKind.Create];
        }
        var clock = Stopwatch.StartNew();
        TimeSpan poll = _t.PollInterval;
        bool failedOnce = false;
        ReduException? last = null;
        while (true)
        {
            TimeSpan readStarted = clock.Elapsed;
            try
            {
                RequestState st = await GetRequestAsync(workflowId, cancellationToken).ConfigureAwait(false);
                failedOnce = false;
                last = null;
                if (st.Done)
                {
                    return st;
                }
            }
            catch (ReduException e) when (e.Code != ReduErrorCodes.Canceled && (e.Code == "rate_limited" || IsNoAnswer(e)))
            {
                last = e;
            }
            catch (ReduException e) when (e.Code == "sandbox_request_failed" && !failedOnce)
            {
                failedOnce = true;
                last = e;
            }
            // redu holds a read of a request still running up to about 10 s, answering as soon as it ends: after a held
            // read the next one is sent at once, and only a quick answer waits out the rest of the poll interval.
            TimeSpan rest = poll - (clock.Elapsed - readStarted);
            if (rest < TimeSpan.Zero)
            {
                rest = TimeSpan.Zero;
            }
            if (clock.Elapsed + rest > limit)
            {
                string hint = "Read it later with GetRequestAsync or WaitForRequestAsync." + kind switch
                {
                    RequestKind.Create => " Do not create another sandbox meanwhile, or there will be two.",
                    RequestKind.Fork => " Do not fork the sandbox again meanwhile, or there will be two copies.",
                    RequestKind.TakeSnapshot => " The snapshot may still be taken: list the snapshots before taking another.",
                    RequestKind.Resize => " Do not resize it again meanwhile (409 resize_busy): GetAsync shows its size once it is resized.",
                    RequestKind.ChangeEgress => " Do not change its egress rules again meanwhile (409 egress_change_busy): GetAsync shows its rules once they are changed.",
                    RequestKind.Lifecycle => " Do not change its lifecycle again meanwhile (409 lifecycle_busy): GetLifecycleAsync shows it once it is changed.",
                    RequestKind.Secrets => " Do not change its secrets again meanwhile (409 secrets_change_busy): GetAsync lists them (names and hosts) once they are changed.",
                    RequestKind.SshKeys => " Do not change its SSH keys again meanwhile (409 ssh_keys_busy): GetSshAsync shows its keys once they are changed.",
                    RequestKind.TemplateBuild => " Do not build it again meanwhile: ListTemplateBuildsAsync lists it once it is accepted.",
                    _ => "",
                };
                throw new ReduException(last?.Status ?? 202, ReduErrorCodes.WaitTimeout,
                    $"The request was still running after {Transport.Format(limit)} of waiting.", last)
                {
                    Method = "GET",
                    Path = path,
                    WorkflowId = workflowId,
                    Hint = hint,
                };
            }
            try
            {
                await Transport.SleepAsync(rest, "GET", path, cancellationToken).ConfigureAwait(false);
            }
            catch (ReduException e)
            {
                e.WorkflowId = workflowId;
                throw;
            }
        }
    }
}
