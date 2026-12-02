using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Redu.Sandbox.Tests;

// A local HTTP server (Kestrel, on a free loopback port) that answers /v1/sandboxes as the redu API does, for the
// tests. It is a C# port of redu-sandbox-sdk-go fake_test.go (itself a port of redu-sandbox-sdk-ts test/fake-redu.ts).
// Its answers follow the redu API as of 1 Dec 2026: each route with its checks in their order, the shapes of its
// answers, its error codes, messages and hints, and the requests that answer 202 and are read again until they end.
// Files and background commands answer as the sandbox service's own API does, since redu forwards those. The platform's
// own protocol names are placeholders here (fake.terminal.v1). Memory sizes start at 1024 MB. The free sandbox never
// has no end, and lives at most 30 days after its create.
//
// Kestrel rather than HttpListener: a lost answer needs the connection closed with no answer at all, and the managed
// HttpListener's Abort() still writes a 200 before it closes.
//
// What the fake does NOT model: how the platform runs a request (a request is "running" for a number of reads the test
// chooses), the sandbox service, billing gates other than an injected answer, and the real wait of about 40 s (a 202
// comes at once).

/// <summary>An error the fake answers: Extra holds the fields beyond code, message and hint (a lifecycle's applied, a template's snapshots).</summary>
internal sealed record FakeAnswer(int Status, string Code, string Message, string? Hint = null, JsonObject? Extra = null);

/// <summary>What the fake sends back: a status, a body, its type and headers.</summary>
internal sealed class Reply
{
    public int Status { get; init; }
    public byte[]? Body { get; init; }
    public string ContentType { get; init; } = "application/json; charset=utf-8";
    public Dictionary<string, string> Headers { get; } = new(StringComparer.OrdinalIgnoreCase);

    public static Reply Json(int status, JsonNode? body) =>
        new() { Status = status, Body = body is null ? null : Encoding.UTF8.GetBytes(body.ToJsonString()) };

    public static Reply Text(int status, string text, string contentType = "text/plain") =>
        new() { Status = status, Body = Encoding.UTF8.GetBytes(text), ContentType = contentType };

    public static Reply Bytes(int status, byte[] data) =>
        new() { Status = status, Body = data, ContentType = "application/octet-stream" };
}

/// <summary>A one-off answer placed in front of the routes: a dropped connection, a proxy's page, a rate limit, a slow answer.</summary>
internal sealed class Injection
{
    public string? Method { get; init; }
    public Regex? Path { get; init; }
    public int Times { get; set; } = 1;
    public TimeSpan Delay { get; init; }
    /// <summary>The connection is closed before the route runs.</summary>
    public bool Drop { get; init; }
    /// <summary>This answer instead of the route.</summary>
    public Reply? Respond { get; init; }
    /// <summary>The route runs (a command starts), then the connection is closed: a lost answer.</summary>
    public bool DropAfter { get; init; }
    /// <summary>The route runs, then this answer is sent instead of its own (a proxy's page after the run).</summary>
    public Reply? ReplaceAfter { get; init; }
}

internal sealed record Seen(string Method, string Path, NameValueCollection Query, NameValueCollection Headers, byte[] Raw)
{
    public string? Header(string name) => Headers[name];
    public JsonNode? Body => Raw.Length == 0 ? null : JsonNode.Parse(Raw);
    /// <summary>The body as it was sent.</summary>
    public string Text => Encoding.UTF8.GetString(Raw);
}

internal sealed class ExecStep
{
    public bool Pending { get; init; }
    public FakeAnswer? Answer { get; init; }
    /// <summary>The fields of the result, over the defaults.</summary>
    public JsonObject? Result { get; init; }
}

internal sealed class CommandStep
{
    public string Stdout { get; init; } = "";
    public string Stderr { get; init; } = "";
    public int? Exit { get; init; }
    public string? Lost { get; init; }
}

internal sealed class FakeRedu : IDisposable
{
    // The fake's API keys: 64 hex characters, as redu makes them (randomBytes(32).toString("hex")).
    public static readonly string Key = new('a', 64);
    public static readonly string KeyFullAccess = new('b', 64);
    public static readonly string KeyNotAdmitted = new('c', 64);
    public static readonly string KeyOther = new('d', 64);
    /// <summary>A key that may add and remove SSH keys and read a sandbox (sandbox:ssh, sandbox:get), and nothing else.</summary>
    public static readonly string KeySsh = new('1', 64);
    /// <summary>A key that may open an SSH connection (sandbox:ssh_connect), and nothing else.</summary>
    public static readonly string KeySshConnect = new('2', 64);
    public const string SessionToken = "session-token-of-p1";

    public const string ExecRerun = "A command is sent to its sandbox within 30 seconds of its request or never, " +
        "and one already sent may still start later: check its effects with another command before running it again.";

    // the ones the fake answers with.
    public static readonly FakeAnswer NotFound = new(404, "sandbox_not_found", "No such sandbox in your account.",
        "GET /v1/sandboxes lists your sandboxes. A sandbox is deleted by itself when its timeout_s runs out.");
    public static readonly FakeAnswer TemplateNotFound = new(400, "template_not_found", "No such sandbox template.",
        "GET /v1/sandboxes/templates lists the templates you can use.");
    public static readonly FakeAnswer NotRunning = new(409, "sandbox_not_running", "The sandbox is not running.",
        "GET /v1/sandboxes/:id shows its status. Create a new sandbox if this one has ended.");
    public static readonly FakeAnswer Quota = new(409, "quota_exceeded", "Your account has reached its sandbox limits (sandboxes, vCPUs, memory or disk).",
        "Delete a sandbox you no longer need (DELETE /v1/sandboxes/:id), then try again.");
    public static readonly FakeAnswer Busy = new(429, "sandbox_busy", "Too many commands are running in your sandboxes at once.",
        "Retry in a moment, or run fewer commands at the same time.");
    public static readonly FakeAnswer OutcomeUnknown = new(502, "exec_outcome_unknown", "The command may have run, or may still run, but its result was lost.", ExecRerun);
    public static readonly FakeAnswer NotStarted = new(503, "exec_not_started", "The command was not run: it was never sent to its sandbox.",
        "Nothing ran, so it is safe to run it again. If this keeps happening, try again in a few minutes.");
    public static readonly FakeAnswer ResultLost = new(502, "exec_result_lost", "The command ran, but the sandbox could not return its result.",
        "It ran: check its effects with another command before running it again.");
    public static readonly FakeAnswer NotPublic = new(409, "sandbox_not_public", "This sandbox cannot have a public name: it was created without \"public\": true.",
        "Create a sandbox with \"public\": true (POST /v1/sandboxes), then give it a name with POST /v1/sandboxes/:id/dns.");
    public static readonly FakeAnswer Ending = new(409, "sandbox_ending", "The sandbox is being deleted or has ended, so it cannot have a new public name.",
        "Create a new public sandbox (POST /v1/sandboxes with \"public\": true) and name that one.");
    public static readonly FakeAnswer RequestFailed = new(500, "sandbox_request_failed", "The sandbox request failed.",
        "Try again in a moment. If it keeps failing, write to support@redu.cloud.");
    public static readonly FakeAnswer Deleting = new(409, "sandbox_deleting", "The sandbox is being deleted.", "GET /v1/sandboxes/:id shows it until it is gone.");
    public static readonly FakeAnswer Suspended = new(409, "sandbox_suspended", "The sandbox is suspended to disk, so it cannot be paused.",
        "It is not charged for memory while suspended. POST /v1/sandboxes/:id/resume runs it again.");
    public static readonly FakeAnswer CannotSuspend = new(409, "sandbox_cannot_suspend", "The sandbox cannot be suspended right now.",
        "A command or a file transfer may be running in it, it may be changing state, or it was created a moment ago: try again in a minute.");
    public static readonly FakeAnswer ResumeUnavailable = new(409, "sandbox_resume_unavailable", "The sandbox cannot be resumed right now. It stays suspended, with its memory and files kept.",
        "Try again in a few minutes.");
    public static readonly FakeAnswer FileNotFound = new(404, "file_not_found", "No such file in the sandbox.");
    public static readonly FakeAnswer CommandNotFound = new(404, "command_not_found", "No such command in this sandbox.",
        "GET /v1/sandboxes/:id/commands lists the running commands and the last 32 that ended.");
    public static readonly FakeAnswer CommandsBusy = new(429, "sandbox_busy", "16 commands are running in this sandbox already.",
        "Wait for one to end, or stop one (DELETE /v1/sandboxes/:id/commands/:command_id).");
    public static readonly FakeAnswer RequestNotFound = new(404, "sandbox_request_not_found", "No such sandbox request in your account.",
        "Use the workflow_id that a create or a delete answered with 202.");
    public static readonly FakeAnswer KeyReused = new(409, "idempotency_key_reused", "This Idempotency-Key was already used for a different command.",
        "Send a new Idempotency-Key with each new command. A retry repeats its first request exactly: the same sandbox, command and options.");
    public static readonly FakeAnswer PortNamed = new(409, "port_already_named", "That port of the sandbox already has a public name, or one is being added.",
        "GET /v1/sandboxes/:id lists its names (dns). Remove one with DELETE /v1/sandboxes/:id/dns/:dns_id.");
    public static readonly FakeAnswer NameNotFound = new(404, "sandbox_dns_not_found", "No such public name on this sandbox.",
        "GET /v1/sandboxes/:id lists its names (dns), each with its id.");

    // snapshots, a create from a snapshot, and forks
    public static readonly FakeAnswer SnapshotNotFound = new(404, "snapshot_not_found", "No such snapshot in your account.",
        "GET /v1/sandboxes/snapshots lists your snapshots.");
    public static readonly FakeAnswer SnapshotLimitReached = new(409, "snapshot_limit_reached", "Your account holds the most snapshots it can.",
        "Delete a snapshot you no longer need (DELETE /v1/sandboxes/snapshots/:snapshot_id), then take this one again.");
    public static readonly FakeAnswer SnapshotSandboxBusy = new(409, "sandbox_busy_for_snapshot", "A snapshot cannot be taken while a command runs in the sandbox.",
        "Take it when its commands and file transfers have ended (GET /v1/sandboxes/:id/commands lists the ones in the background). Nothing was taken.");
    public static readonly FakeAnswer SnapshotNotPossible = new(409, "snapshot_not_possible", "This sandbox cannot be snapshotted now: it is not running, or its template does not support snapshots.",
        "A snapshot is taken of a running or paused sandbox: resume a suspended one first (POST /v1/sandboxes/:id/resume). GET /v1/sandboxes/:id shows its status.");
    public static readonly FakeAnswer SnapshotNotTaken = new(503, "snapshot_not_taken", "The snapshot was not taken. Nothing was kept.", "It is safe to try again.");
    public static readonly FakeAnswer SnapshotOutcomeUnknown = new(503, "snapshot_outcome_unknown", "The snapshot may have been taken, but its answer was lost and it could not be confirmed.",
        "Wait a few minutes before you take another. If it was taken, it counts against your account's snapshot limit without being listed: if snapshot_limit_reached answers while fewer snapshots are listed, write to support@redu.cloud.");
    public static readonly FakeAnswer SnapshotUnavailable = new(409, "snapshot_unavailable", "That snapshot cannot be used now: it is being taken, deleted, or failed.",
        "GET /v1/sandboxes/snapshots shows its status: a sandbox is created from an available one.");
    public static readonly FakeAnswer SnapshotServerUnavailable = new(503, "snapshot_server_unavailable", "The server that keeps this snapshot cannot start a sandbox from it right now.",
        "Nothing was made. Try again in a few minutes, or create the sandbox from a template.");
    public static readonly FakeAnswer SnapshotDeleting = new(409, "snapshot_deleting", "The snapshot is being taken or deleted right now.",
        "Try again in a minute. GET /v1/sandboxes/snapshots shows its status.");
    public static readonly FakeAnswer ForkNotNow = new(409, "fork_not_now", "The sandbox cannot be copied right now: a command or a file transfer is running in it.",
        "Fork it again once that has ended: a sandbox is copied between commands.");
    public static readonly FakeAnswer ForkUnsupported = new(409, "fork_unsupported", "This sandbox cannot be copied.",
        "Its template does not take copies, or no longer takes new sandboxes. Create a new sandbox from GET /v1/sandboxes/templates.");
    public static readonly FakeAnswer ForkNoRoom = new(503, "fork_no_room", "There is no room for a copy of this sandbox right now.",
        "Try again in a few minutes, or create a new sandbox.");

    /// <summary>A take of this sandbox already under way (one at a time per sandbox).</summary>
    // a create's network, a resize
    public static readonly FakeAnswer NetworkNotFound = new(404, "network_not_found", "No such private network in your account.",
        "GET /v1/private_networks lists your private networks: give the id of one of them as network_id. Nothing was made.");
    public static readonly FakeAnswer ResizeNotAvailable = new(409, "resize_not_available",
        "This sandbox cannot be resized: its template does not allow resizing. Nothing changed.",
        "Its size was set when it was created: create a new sandbox at the size you need.");
    public static readonly FakeAnswer ResizeBusy = new(409, "resize_busy", "This sandbox is being resized already.", "Wait for it, then try again.");
    public static readonly FakeAnswer ResizeOutOfRange = new(400, "resize_out_of_range", "That size is outside what this sandbox can be resized to. Nothing changed.",
        "Its template sets the range: vCPUs from 1 up to a maximum, memory from a floor up to a maximum in 2 MB steps.");
    // a change of egress rules
    public static readonly FakeAnswer EgressChangeUnavailable = new(409, "egress_change_unavailable",
        "A sandbox's egress rules cannot be changed while it runs on this platform yet: that needs a platform update. Nothing changed.",
        "The sandbox keeps the rules it was created with. To use other rules now, create a sandbox with them (POST /v1/sandboxes with \"egress\").");
    public static readonly FakeAnswer EgressChangeBusy = new(409, "egress_change_busy", "A change of this sandbox's egress rules is already under way.",
        "Wait for it, then send yours again.");
    public static readonly FakeAnswer EgressEnding = new(409, "sandbox_ending", "The sandbox is being deleted or has ended, so its egress rules cannot be changed.",
        "Create a new sandbox with the egress rules you need (POST /v1/sandboxes with \"egress\").");
    public static readonly FakeAnswer EgressSuspended = new(409, "sandbox_suspended", "The sandbox is suspended to disk, so its egress rules cannot be changed now. Nothing changed.",
        "Resume it (POST /v1/sandboxes/:id/resume), then change them.");
    // volumes at create
    public static readonly FakeAnswer VolumeNotFound = new(404, "volume_not_found", "No such volume in your account.", "GET /v1/volumes/list lists your volumes. Nothing was made.");
    public static readonly FakeAnswer VolumeInUse = new(409, "volume_in_use", "That volume is attached to something else.", "Detach it first, or give another volume. Nothing was made.");
    public static readonly FakeAnswer VolumesUnavailable = new(409, "volumes_unavailable", "Volumes cannot be attached to sandboxes yet.",
        "Create the sandbox without volumes, and copy files in with PUT /v1/sandboxes/:id/files. Nothing was made.");

    // a lifecycle change, ended sandboxes, template builds, secrets and SSH
    public static readonly FakeAnswer IdlePauseNotChangeable = new(409, "idle_pause_not_changeable",
        "A sandbox's idle pause cannot be changed while it lives on this platform yet: that needs a platform update. Nothing changed.",
        "Leave idle_pause_s out to change the rest. For another idle pause now, create a sandbox with it, or fork this one with it.");
    public static readonly FakeAnswer IdlePauseOutcomeUnknown = new(502, "idle_pause_outcome_unknown", "The idle pause may have been changed, but the answer was lost.",
        "Send the same change again: it is safe. GET /v1/sandboxes/:id/lifecycle shows the idle pause the sandbox has.");
    public static readonly FakeAnswer UsageNotCurrent = new(503, "usage_not_current",
        "This sandbox's usage has not been reported recently enough to change its max_spend safely. Nothing changed.",
        "Try again in a few minutes: its usage is reported every few minutes.");
    public static readonly FakeAnswer EndedNotFound = new(404, "sandbox_not_found", "No sandbox of your account by this id ended in the last 7 days.",
        "GET /v1/sandboxes?state=ended lists the sandboxes that ended in the last 7 days; GET /v1/sandboxes lists the live ones.");
    public static readonly FakeAnswer TemplateBuildInProgress = new(409, "template_build_in_progress",
        "Another template build of your account is still running: one runs at a time. Nothing was built.",
        "GET /v1/sandboxes/templates/builds shows it: wait for it to finish, or cancel it (DELETE /v1/sandboxes/templates/builds/:build_id), then build again.");
    public static readonly FakeAnswer TemplateNameTaken = new(409, "template_name_taken", "Your account already has a template with that name. Nothing was built.",
        "Pick another name, or delete that template first (DELETE /v1/sandboxes/templates/:template_id).");
    public static readonly FakeAnswer TemplateBuildRateLimited = new(429, "template_build_rate_limited",
        "Your account has started as many template builds in the last 24 hours as it can. Nothing was started.",
        "Try again later: builds started in the last 24 hours count, finished, failed or cancelled.");
    public static readonly FakeAnswer TemplateBuildNotFound = new(404, "template_build_not_found", "No such template build in your account.",
        "GET /v1/sandboxes/templates/builds lists your builds.");
    public static readonly FakeAnswer PrivateTemplateNotFound = new(404, "template_not_found", "No such template of yours: only a template your account built can be deleted.",
        "GET /v1/sandboxes/templates/builds lists your builds, each with the template_id of the template it made.");
    public static readonly FakeAnswer TemplateInUse = new(409, "template_in_use",
        "Snapshots of your account were made from sandboxes of this template, and need it. Nothing was deleted.",
        "Delete those snapshots first (DELETE /v1/sandboxes/snapshots/:snapshot_id; snapshots names them), then delete the template.");
    public static readonly FakeAnswer SecretsUnsupported = new(409, "secrets_unsupported", "This sandbox started before it could have secrets bound to hosts. Nothing was set.",
        "Create a new sandbox with its secrets (POST /v1/sandboxes with \"secrets\").");
    public static readonly FakeAnswer SecretsOutcomeUnknown = new(502, "secrets_outcome_unknown", "The sandbox's secrets may have been changed, but the answer was lost.",
        "Send the same secrets again: the same list twice is one change. GET /v1/sandboxes/:id lists the names it has.");
    public static readonly FakeAnswer SshUnavailable = new(409, "ssh_unavailable", "SSH into sandboxes is not available on this platform yet. Nothing changed.",
        "Run commands with POST /v1/sandboxes/:id/exec, or open a terminal with POST /v1/sandboxes/:id/terminal.");
    public static readonly FakeAnswer SshUnsupported = new(409, "ssh_unsupported",
        "This sandbox cannot take SSH keys: its template has no SSH server, or the machine it runs on cannot set keys yet. Nothing changed.",
        "Open a terminal instead (POST /v1/sandboxes/:id/terminal), or create a sandbox from a template with an SSH server (openssh-server).");
    public static readonly FakeAnswer SshOutcomeUnknown = new(502, "ssh_outcome_unknown", "The SSH change may have been made, but the answer was lost.",
        "GET /v1/sandboxes/:id/ssh shows its keys: send the change again if it is not there.");

    /// <summary>A change already under way: one change of each per sandbox at a time.</summary>
    private static FakeAnswer ChangeBusy(string code, string message, string wf) =>
        new(409, code, message, "Wait for it (GET /v1/sandboxes/requests/" + wf + "), then send yours again.");

    private const string IdlePauseText = "idle_pause_s is a whole number of seconds from 0 (never) to 86400";
    private const string SshConnectNote = "To connect: add your public key (POST /v1/sandboxes/:id/ssh/keys), add the lines of known_hosts to ~/.ssh/known_hosts, add ssh_config to ~/.ssh/config, and run ssh.";
    private const string StreamSshNote = "One SSH connection to the sandbox's SSH server, over a websocket: open url within 60 seconds, once.";
    private const string StreamTerminalNote = "A root shell in the sandbox, over a websocket: open url within 60 seconds, once.";
    private const string PlatformTerminalsNotClosed = "This closes the web terminal only. A terminal opened through the platform (kind websocket) is not ended by it: it ends when its connection closes, after its idle_timeout_s with no byte either way (at most 3600 seconds), or when the sandbox is deleted. To end every session for certain, delete the sandbox.";
    private static readonly HashSet<string> BuildActive = new() { "queued", "pulling", "unpacking", "building", "uploading", "registering" };
    private static readonly Regex SecretNameRe = new("^[A-Z_][A-Z0-9_]{0,63}$");
    private static readonly Regex SecretValueRe = new("^[\\x20-\\x7e]{1,8192}$");
    private static readonly Regex SecretHostRe = new("^(?=.{1,253}$)[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?(?:\\.[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?)+$");
    private static readonly Regex AddressRe = new("^[\\d.]+$");
    private static readonly Regex BuildNameRe = new("^[A-Za-z0-9][A-Za-z0-9._-]{0,99}$");
    private static readonly Regex ImageRe = new("^[A-Za-z0-9][A-Za-z0-9._\\-/:]*(@sha256:[0-9a-f]{64})?$");
    private static readonly Regex PublicKeyRe = new("^(ssh-ed25519|ssh-rsa|ecdsa-sha2-nistp(?:256|384|521)|sk-ssh-ed25519@openssh\\.com|sk-ecdsa-sha2-nistp256@openssh\\.com) +([A-Za-z0-9+/]+={0,3})(?: +(.*))?$");
    private static readonly Regex FingerprintRe = new("^SHA256:[A-Za-z0-9+/]{43}$");

    /// <summary>
    /// Volumes of p1's for a create's volumes: every other well-formed id is one of its available volumes, this one is not
    /// in its account, and this one is attached to something else.
    /// </summary>
    public const string MissingVolume = "44444444-4444-4444-8444-444444444444";
    public const string BusyVolume = "55555555-5555-4555-8555-555555555555";

    /// <summary>A private network of p1's (GET /v1/private_networks), for a create's network_id.</summary>
    public const string NetworkId = "22222222-2222-4222-8222-222222222222";
    private static readonly Regex AuditKindRe = new(@"^[a-z][a-z0-9_]*(\.[a-z0-9_]+)*$");
    private static readonly Regex AuditSeqRe = new(@"^\{""seq"": (\d+)");
    private static readonly Regex AuditKindOfRe = new(@"""kind"": ""([^""]*)""");

    public static FakeAnswer SnapshotInProgress(string wf) => new(409, "snapshot_in_progress", "A snapshot of this sandbox is already being taken.",
        "Wait for it (GET /v1/sandboxes/requests/" + wf + "), then try again.");

    public static FakeAnswer StateBusy(string wf) => new(409, "sandbox_state_busy", "A pause, suspend or resume of this sandbox is already under way.",
        "Wait for it (GET /v1/sandboxes/requests/" + wf + "), then try again.");

    public static FakeAnswer TerminalBusy(string wf) => new(409, "terminal_busy", "The terminal of this sandbox is being opened or closed already.",
        "Wait for that request to finish (GET /v1/sandboxes/requests/" + wf + "), then try again.");

    /// <summary>The hint of a keyed run that ran nothing.</summary>
    public const string KeyedRanNothingHint = "Nothing ran, so it is safe to run it again with a new Idempotency-Key: this key keeps this answer for about a day.";

    /// <summary>The codes of a run that ran nothing, for the codes the fake can end a run with.</summary>
    private static readonly HashSet<string> RanNothing = new() { "sandbox_not_found", "sandbox_not_running", "sandbox_busy", "sandboxes_unavailable", "exec_not_started", "sandbox_request_failed" };

    public const string TerminalNote = "Open the url in a browser and sign in with username and password: a root shell in the sandbox. " +
        "The password is shown only now and is not kept anywhere.";

    // a sandbox of an account with no card (and the free sandbox) lives at most 30 days, whatever the
    // platform's setting; one request asks for at most 365 days at once
    public const int NoCardLifetimeS = 30 * 86400;
    public const int LifetimeCeilingS = 365 * 86400;

    // the answers about a sandbox with no end
    public static readonly FakeAnswer NoEndNeedsCard = new(403, "no_end_needs_card",
        "A sandbox with no end (timeout_s 0) needs a card on the account. Nothing was made or changed.",
        "Add a payment method on the console billing page (/category/user/payment), or give timeout_s in seconds: a sandbox of an account with no card lives at most 30 days.");
    public static readonly FakeAnswer NoEndUnavailable = new(503, "no_end_unavailable",
        "A sandbox with no end cannot be made or kept right now. No sandbox was kept, and an existing one keeps the end it had.",
        "Try again in a few minutes, or give timeout_s in seconds instead (GET /v1/sandboxes/limits says how long) and extend it later.");
    public const string NoEndWithVolumesText = "timeout_s 0 (a sandbox with no end) cannot be given to a sandbox with volumes attached: give timeout_s in seconds instead.";

    // the free sandbox's size, its hours, and its refusals
    public const int FreeHours = 50;
    public const double FreeSeconds = FreeHours * 3600.0;
    private const string CardHint = "connect a payment method on the console billing page (/category/user/payment) to create paid sandboxes";
    public static readonly FakeAnswer FreeMcpOnly = new(403, "free_sandbox_mcp_only", "The free sandbox is created through the redu MCP only.",
        "Ask your agent to create it with the redu MCP (create_sandbox), or " + CardHint + ".");
    public static readonly FakeAnswer FreeOptions = new(403, "free_sandbox_options",
        "The free sandbox is 1 vCPU and 1 GB of memory, made from a template with its template's disk: it takes no snapshot, other vcpus or memory_mb, disk_gb, public, network_id, volumes or max_spend, and no end (timeout_s 0).",
        "Leave those out (or ask vcpus 1 and memory_mb 1024); or " + CardHint + ", of any size.");
    // timeout_s 0 at the free sandbox's extend, the same code as what its create does not take
    public static readonly FakeAnswer FreeNoEnd = new(403, "free_sandbox_options",
        "The free sandbox takes no end (timeout_s 0): it lives at most 30 days after its create, and its hours are limited each month. Nothing was changed.",
        "Give timeout_s in seconds, 60 to " + NoCardLifetimeS + "; a paid sandbox can have no end where the platform offers it.");
    public static readonly FakeAnswer FreeNoMaxSpend = new(403, "free_sandbox_options", "The free sandbox costs nothing, so it takes no max_spend.",
        "Leave max_spend out; its hours are limited instead (GET /v1/sandboxes/limits free_sandbox).");
    public static readonly FakeAnswer FreeNotResizable = new(403, "free_sandbox_size", "The free sandbox stays at 1 vCPU and 1 GB of memory.",
        "Create a paid sandbox of the size you need (it needs a payment method on the account), or fork this one into a paid copy.");
    public static readonly FakeAnswer FreeUnavailable = new(403, "free_sandbox_unavailable", "This account has no free sandbox: its setup is not complete.",
        "Complete the account's setup, then try again.");
    public static readonly FakeAnswer TrialExhausted = new(402, "trial_exhausted", "Your seven-day free trial has expired, and with it the free sandbox.",
        "Add a verified card to continue: " + CardHint + ", and the free sandbox comes back every month.");
    public const string FreeCountedText = "Running and paused time counts (asleep is paused); suspended time does not. 50 hours a calendar month (UTC), across the account's free sandboxes of that month.";
    public const string FreeAtLimitText = "When the month's 50 hours are used, the free sandbox is deleted (within a few minutes) and no new one can be made until the 1st of the next month (UTC).";

    public static FakeAnswer FreeExists(string id) => new(403, "free_sandbox_exists", "This account already has its free sandbox (" + id + "): one at a time.",
        "Use it, or delete it (DELETE /v1/sandboxes/" + id + ") to make another; or " + CardHint + ".");

    public static FakeAnswer FreeCreating(string wf) => new(409, "free_sandbox_creating", "This account's free sandbox is being created.",
        "GET /v1/sandboxes/requests/" + wf + " answers with it once it is running, or says why the create failed.");

    /// <summary>The next month's start: when the free sandbox's hours count again.</summary>
    public static DateTimeOffset NextMonthStart()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        return new DateTimeOffset(now.Year, now.Month, 1, 0, 0, 0, TimeSpan.Zero).AddMonths(1);
    }

    /// <summary>Seconds as hours, two decimals, never below 0.</summary>
    public static double HoursOf(double seconds) => Math.Round(Math.Max(0, seconds) / 3600 * 100) / 100;

    public static FakeAnswer FreeHoursUsed(double seconds) => new(402, "free_sandbox_hours_used",
        "This account's free sandbox has used its " + FreeHours + " hours for this month (" + HoursOf(seconds).ToString(CultureInfo.InvariantCulture) + " hours counted).",
        "A new one can be made from " + NextMonthStart().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture) + " (the 1st, UTC); or " + CardHint + ".");

    private static readonly Dictionary<string, int> SignalNumbers = new() { ["TERM"] = 15, ["KILL"] = 9, ["INT"] = 2, ["HUP"] = 1, ["QUIT"] = 3, ["USR1"] = 10, ["USR2"] = 12 };

    private const string UuidPat = "[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}";
    private static readonly Regex UuidRe = new("^" + UuidPat + "$", RegexOptions.IgnoreCase);
    private static readonly Regex Hex64 = new("^[0-9a-f]{64}$", RegexOptions.IgnoreCase);
    // by prefix: "snapshot-" covers a take (sandbox-snapshot-<sandbox id>) and a
    // snapshot's delete (sandbox-snapshot-delete-<snapshot id>-<uuid>)
    private static readonly Regex RequestIdRe = new("^sandbox-(create|delete|dns-add|dns-remove|terminal|extend|state|snapshot|fork|resize|egress-rules|lifecycle|template-build|template-delete|secrets|ssh-keys|ssh-revoke)-", RegexOptions.IgnoreCase);
    private static readonly Regex SinceRe = new(@"^\d{1,16}$");
    private static readonly Regex LimitRe = new(@"^\d{1,3}$");
    private static readonly Regex HostRe = new(@"^(\*\.)?[a-z0-9-]{1,63}(\.[a-z0-9-]{1,63})+$");
    private static readonly Regex CidrRe = new(@"^\d{1,3}(\.\d{1,3}){3}(/\d{1,2})?$");
    private static readonly Regex PortRe = new(@"^\s*(\d{1,5})\s*(?:-\s*(\d{1,5})\s*)?$");
    private static readonly Regex RangeRe = new(@"^bytes=(\d+)-(\d*)$");

    private sealed class Account
    {
        public string Project = "";
        public string[] Scopes = Array.Empty<string>();
        public bool Allowed;
    }

    internal sealed class Row
    {
        public JsonObject Sb = new();
        public string Project = "";
        public bool Deleted;
        public bool Deleting;
        public bool Terminal;
        /// <summary>Its SSH server ("running" or "stopped") and its authorized keys, once a key was added.</summary>
        public string SshServer = "stopped";
        public List<JsonObject> SshKeys = new();
        public string Id => (string)Sb["id"]!;
        public string Status { get => (string)Sb["status"]!; set => Sb["status"] = value; }
    }

    private sealed class Workflow
    {
        public string Project = "";
        public int Reads;
        public string Type = "";
        public JsonNode? Value;
        public FakeAnswer? Failure;
        public Action? OnDone;
    }

    private sealed class Run
    {
        public string Project = "";
        public string Digest = "";
        public List<ExecStep> Steps = new();
        public int Served;
        public FakeCommand? Command;
    }

    /// <summary>A snapshot, as redu keeps it and answers it.</summary>
    internal sealed class FakeSnapshot
    {
        public string Id = Guid.NewGuid().ToString();
        public string Project = "p1";
        public string? Name;
        public string SandboxId = Guid.NewGuid().ToString();
        public string Template = "ubuntu-node";
        public string Status = "available";
        public int Vcpus = 1;
        public int MemoryMb = 1024;
        public int DiskGb = 10;
        public string CreatedAt = Now();

        public JsonObject View() => new()
        {
            ["id"] = Id,
            ["name"] = Name,
            ["sandbox_id"] = SandboxId,
            ["template"] = Template,
            ["status"] = Status,
            ["vcpus"] = Vcpus,
            ["memory_mb"] = MemoryMb,
            ["disk_gb"] = DiskGb,
            ["size_bytes"] = 5368709120L, // past an int
            ["created_at"] = CreatedAt,
            // GBP 0.07 per GB-month of its size
            ["price"] = new JsonObject { ["currency"] = "GBP", ["per_gb_month"] = 0.07m, ["per_month"] = 0.35m },
        };
    }

    internal sealed class FakeCommand
    {
        public string Id = "";
        public string Sandbox = "";
        public string Cmdline = "";
        public string Status = "running";
        public int? Pid;
        public int? ExitCode;
        public int? Signal;
        public string? Error;
        public string StartedAt = "";
        public string? EndedAt;
        public double? DurationMs;
        public Dictionary<string, byte[]> Out = new() { ["stdout"] = Array.Empty<byte>(), ["stderr"] = Array.Empty<byte>() };
        public Dictionary<string, long> Dropped = new() { ["stdout"] = 0, ["stderr"] = 0 };
        public Queue<CommandStep> Script = new();

        public JsonObject View() => new()
        {
            ["id"] = Id,
            ["status"] = Status,
            ["cmdline"] = Cmdline,
            ["pid"] = Pid,
            ["exit_code"] = ExitCode,
            ["signal"] = Signal,
            ["error"] = Error,
            ["started_at"] = StartedAt,
            ["ended_at"] = EndedAt,
            ["duration_ms"] = DurationMs,
            ["stdout_bytes"] = Dropped["stdout"] + Out["stdout"].Length,
            ["stderr_bytes"] = Dropped["stderr"] + Out["stderr"].Length,
        };
    }

    private readonly WebApplication _app;
    private readonly object _mu = new();
    private readonly Dictionary<string, Account> _accounts = new();
    private readonly Dictionary<string, Account> _tokens = new();
    private readonly Dictionary<string, Row> _rows = new();
    private readonly List<string> _rowOrder = new();
    private readonly Dictionary<string, Workflow> _workflows = new();
    private readonly Dictionary<string, Run> _runs = new();
    private readonly Dictionary<string, Run> _startRuns = new();
    private readonly Dictionary<string, Dictionary<string, (byte[] Data, string Mode)>> _files = new();
    private readonly Dictionary<string, FakeCommand> _commands = new();
    private readonly List<string> _commandOrder = new();
    private readonly List<Injection> _injections = new();
    private readonly List<Seen> _seen = new();
    private readonly Dictionary<string, FakeSnapshot> _snapshots = new();
    private readonly List<string> _snapshotOrder = new();
    // each sandbox's event log: a connection event, or null for a record of another kind (a command's)
    private readonly Dictionary<string, List<(long Seq, JsonObject? Event)>> _logs = new();
    // each sandbox's audit log: a record's own text, or a withheld record (as redu answers it), with its seq and kind
    private readonly Dictionary<string, List<(long Seq, string? Kind, string? Text, JsonObject? Withheld)>> _audit = new();

    // What the tests set.
    public bool SpendCaps { get; set; } = true;
    public int PendingTemplates { get; set; }
    public int PendingCreate { get; set; }
    public int PendingDelete { get; set; }
    public int PendingDnsAdd { get; set; }
    public int PendingDnsRemove { get; set; }
    public int PendingTerminalOpen { get; set; }
    public int PendingTerminalClose { get; set; }
    public int PendingExtend { get; set; }
    public int PendingState { get; set; }
    public FakeAnswer? NextCreateFailure { get; set; }
    public Queue<List<ExecStep>> ExecPlans { get; } = new();
    public Queue<List<ExecStep>> StartPlans { get; } = new();
    public Queue<List<CommandStep>> CommandScripts { get; } = new();
    public int FileReadMax { get; set; } = 8 << 20;
    public bool UnknownSize { get; set; }
    public int MaxOutputBytes { get; set; } = 65536;
    public int KeepBytes { get; set; } = 1 << 20;
    public bool CannotSuspendNext { get; set; }
    public bool ResumeUnavailableNext { get; set; }

    // Snapshots, forks and egress rules. False: an API from before them, whose views carry no egress and whose create
    // refuses snapshot and egress.
    public bool EgressRules { get; set; } = true;
    public int SnapshotLimit { get; set; } = 10; // the sandbox service's max_snapshots_per_project
    public int PendingSnapshot { get; set; }
    public int PendingSnapshotDelete { get; set; }
    public int PendingSnapshotList { get; set; }
    public int PendingFork { get; set; }
    public int PendingEgressLog { get; set; }
    public FakeAnswer? NextSnapshotFailure { get; set; }
    public FakeAnswer? NextForkFailure { get; set; }
    /// <summary>The records one read of the log scans at most (3 pages of 1000).</summary>
    public int EgressScan { get; set; } = 3000;

    // A create's size and network, the resize and the audit log. False: an API from before them.
    public bool Sizes { get; set; } = true;
    public bool ResizeOffered { get; set; } = true;
    public int PendingResize { get; set; }
    public int PendingAuditLog { get; set; }

    // A change of egress rules and volumes at create. False: the platform cannot do them yet.
    public bool EgressChangeOffered { get; set; } = true;
    public bool VolumesOffered { get; set; } = true;
    public int PendingEgress { get; set; }
    public int ConnectionsClosed { get; set; }
    public int AuditScan { get; set; } = 3000;
    /// <summary>The audit log every sandbox a create makes starts with: records' texts, or withheld records.</summary>
    public List<JsonNode> AuditSeed { get; } = new();
    public List<string> Passwords { get; } = new();

    // a sandbox's lifecycle, the account's limits, ended sandboxes, template builds, secrets, SSH and sessions
    // through the platform's websocket. How many reads the next change of each kind stays running for (0: at once).
    public int PendingLifecycle { get; set; }
    public int PendingLifecycleRead { get; set; }
    public int PendingLimits { get; set; }
    public int PendingSecrets { get; set; }
    public int PendingSshChange { get; set; }
    public int PendingSshRead { get; set; }
    public int PendingBuild { get; set; }
    public int PendingTemplateDelete { get; set; }
    /// <summary>How the next change of each kind ends (at once, or at its request's end), else it succeeds.</summary>
    public FakeAnswer? NextLifecycleFailure { get; set; }
    public FakeAnswer? NextSecretsFailure { get; set; }
    public FakeAnswer? NextSshFailure { get; set; }
    public FakeAnswer? NextBuildFailure { get; set; }
    /// <summary>Whether the idle pause can change.</summary>
    public bool IdlePauseChangeable { get; set; } = true;
    /// <summary>The account's limits, as the API reads them.</summary>
    public JsonObject LimitsOf { get; } = new() { ["sandboxes"] = 10, ["vcpus"] = 16, ["memory_mb"] = 32768, ["disk_gb"] = 100 };
    /// <summary>Whether the platform offers sessions through its websocket: terminals for any sandbox, and SSH.</summary>
    public bool Streams { get; set; }
    /// <summary>How many 202s the next session opens answer before one is ready.</summary>
    public int PendingSessions { get; set; }
    /// <summary>A build is done as soon as it is accepted (the README's example then reads no build that runs).</summary>
    public bool BuildsFinishAtOnce { get; set; }
    /// <summary>The one-time tokens handed out, in order.</summary>
    public List<string> SessionTokens { get; } = new();
    private readonly List<(string Sandbox, string Token, string Kind)> _openSessions = new();
    private readonly Dictionary<string, (JsonObject Sb, string Project)> _ended = new();
    private readonly Dictionary<string, FakeBuild> _builds = new();
    private readonly List<string> _buildOrder = new();
    private readonly Dictionary<string, PrivateTemplate> _privateTemplates = new();

    // -- a sandbox's lifetime and the account's free sandbox ----------------------------------------------------
    /// <summary>The platform's SANDBOX_MAX_LIFETIME_DAYS: 30 (unset) to 365, or 0 for no cap, which offers no end to an account with a card.</summary>
    public int MaxLifetimeDays { get; set; } = 30;
    /// <summary>The projects whose account has no card: 30 days at most, never no end, and a create without "free" is its free sandbox.</summary>
    public HashSet<string> NoCard { get; } = new();
    /// <summary>False: an API from before 1 Dec 2026, which takes neither timeout_s 0 nor free, and whose limits say neither.</summary>
    public bool Lifetimes { get; set; } = true;
    /// <summary>The next create or extend that asks for no end ends 503 no_end_unavailable (the service could not give it).</summary>
    public bool NoEndUnavailableNext { get; set; }
    /// <summary>Whether requests come signed by the redu MCP: only then is a free create made.</summary>
    public bool ViaMcp { get; set; }
    /// <summary>A project's refusal of its free tier (a trial ended, a setup not complete), or none.</summary>
    public Dictionary<string, FakeAnswer> FreeRefusals { get; } = new();
    /// <summary>The seconds a project's free sandboxes counted this calendar month.</summary>
    public Dictionary<string, double> FreeSecondsUsed { get; } = new();
    /// <summary>A project's free create under way (sandbox_free_claims): its workflow id, until its request ends.</summary>
    private readonly Dictionary<string, string> _freeCreating = new();

    /// <summary>A template build as the platform keeps it, with its project and log.</summary>
    internal sealed class FakeBuild
    {
        public JsonObject B = new();
        public string Project = "p1";
        public string Log = "";
        public string Id => (string)B["id"]!;
        public string Status => (string)B["status"]!;
    }

    /// <summary>A template an account built, with the snapshots that need it.</summary>
    internal sealed class PrivateTemplate
    {
        public string Project = "p1";
        public string Name = "";
        public JsonArray Snapshots = new();
    }

    // What the tests read.
    public int RunsStarted { get; private set; }
    public int CommandsStarted { get; private set; }

    public JsonArray Templates { get; } = new()
    {
        new JsonObject { ["id"] = "tpl-node", ["name"] = "ubuntu-node", ["vcpus"] = 1, ["memory_mb"] = 1024, ["disk_gb"] = 10 },
        new JsonObject { ["id"] = "tpl-python", ["name"] = "ubuntu-python", ["vcpus"] = 2, ["memory_mb"] = 2048, ["disk_gb"] = 10 },
    };

    public FakeRedu()
    {
        _accounts[Key] = new Account { Project = "p1", Scopes = new[] { "sandbox:*" }, Allowed = true };
        _accounts[KeyFullAccess] = new Account { Project = "p1", Scopes = new[] { "*" }, Allowed = true };
        _accounts[KeyNotAdmitted] = new Account { Project = "p3", Scopes = new[] { "sandbox:*" }, Allowed = false };
        _accounts[KeyOther] = new Account { Project = "p2", Scopes = new[] { "sandbox:*" }, Allowed = true };
        _accounts[KeySsh] = new Account { Project = "p1", Scopes = new[] { "sandbox:ssh", "sandbox:get" }, Allowed = true };
        _accounts[KeySshConnect] = new Account { Project = "p1", Scopes = new[] { "sandbox:ssh_connect" }, Allowed = true };
        _tokens[SessionToken] = _accounts[Key];

        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(o =>
        {
            o.Listen(IPAddress.Loopback, 0);
            o.Limits.MaxRequestBodySize = 64 << 20;
        });
        _app = builder.Build();
        _app.Run(HandleAsync);
        _app.StartAsync().GetAwaiter().GetResult();
        string address = _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        Url = address.Replace("localhost", "127.0.0.1").TrimEnd('/');
    }

    public string Url { get; }

    public void Dispose()
    {
        _app.StopAsync().GetAwaiter().GetResult();
        ((IDisposable)_app).Dispose();
    }

    // -- what the tests use ---------------------------------------------------------------------------------------

    public void Inject(Injection i)
    {
        lock (_mu)
        {
            _injections.Add(i);
        }
    }

    public List<Seen> Requests(string method, string pathPattern)
    {
        var re = new Regex(pathPattern);
        lock (_mu)
        {
            return _seen.Where(s => s.Method == method && re.IsMatch(s.Path)).ToList();
        }
    }

    public List<Seen> All()
    {
        lock (_mu)
        {
            return _seen.ToList();
        }
    }

    public Seen Last()
    {
        lock (_mu)
        {
            return _seen[^1];
        }
    }

    /// <summary>A running sandbox of the project, as the create workflow records it.</summary>
    public Row AddSandbox(string project = "p1", Action<JsonObject>? edit = null)
    {
        lock (_mu)
        {
            return AddSandboxLocked(project, edit);
        }
    }

    public Row RowOf(string id)
    {
        lock (_mu)
        {
            return _rows[id];
        }
    }

    public void PutFile(string sandboxId, string path, byte[] data)
    {
        lock (_mu)
        {
            if (!_files.TryGetValue(sandboxId, out var m))
            {
                _files[sandboxId] = m = new();
            }
            m[path] = (data, "");
        }
    }

    public (byte[] Data, string Mode)? FileOf(string sandboxId, string path)
    {
        lock (_mu)
        {
            return _files.TryGetValue(sandboxId, out var m) && m.TryGetValue(path, out var f) ? f : null;
        }
    }

    /// <summary>A snapshot of the project, as a take records it.</summary>
    public FakeSnapshot AddSnapshot(string project = "p1", Action<FakeSnapshot>? edit = null)
    {
        lock (_mu)
        {
            var s = new FakeSnapshot { Project = project };
            edit?.Invoke(s);
            _snapshots[s.Id] = s;
            _snapshotOrder.Add(s.Id);
            return s;
        }
    }

    /// <summary>The snapshot, or null once it is deleted.</summary>
    public FakeSnapshot? SnapshotOf(string id)
    {
        lock (_mu)
        {
            return _snapshots.TryGetValue(id, out FakeSnapshot? s) ? s : null;
        }
    }

    /// <summary>
    /// Appends records to a sandbox's event log: each a connection event (its seq is set here), or null for a record of
    /// another kind, which a read scans and never answers.
    /// </summary>
    public void Log(string sandboxId, params JsonObject?[] events)
    {
        lock (_mu)
        {
            if (!_logs.TryGetValue(sandboxId, out var log))
            {
                _logs[sandboxId] = log = new();
            }
            foreach (JsonObject? e in events)
            {
                long seq = log.Count == 0 ? 1 : log[^1].Seq + 1;
                if (e is not null)
                {
                    e["seq"] = seq;
                }
                log.Add((seq, e));
            }
        }
    }

    /// <summary>Appends records to a sandbox's audit log, in order: each a record's own text (a string), or a withheld record (an object).</summary>
    public void Audit(string sandboxId, IEnumerable<JsonNode> records)
    {
        lock (_mu)
        {
            AuditLocked(sandboxId, records);
        }
    }

    private void AuditLocked(string sandboxId, IEnumerable<JsonNode> records)
    {
        if (!_audit.TryGetValue(sandboxId, out var log))
        {
            _audit[sandboxId] = log = new();
        }
        foreach (JsonNode r in records)
        {
            if (r is JsonObject w)
            {
                log.Add(((long)w["seq"]!, (string?)w["kind"], null, (JsonObject)w.DeepClone()));
                continue;
            }
            string t = (string)r!;
            Match seq = AuditSeqRe.Match(t);
            Match kind = AuditKindOfRe.Match(t);
            log.Add((long.Parse(seq.Groups[1].Value, CultureInfo.InvariantCulture), kind.Success ? kind.Groups[1].Value : null, t, null));
        }
    }

    /// <summary>A sandbox of the project that ended a while ago, as redu's record keeps it.</summary>
    public JsonObject AddEnded(string project = "p1", Action<JsonObject>? edit = null, TimeSpan? ago = null)
    {
        lock (_mu)
        {
            DateTimeOffset ended = DateTimeOffset.UtcNow - (ago ?? TimeSpan.FromMinutes(1));
            var sb = new JsonObject
            {
                ["id"] = Guid.NewGuid().ToString(),
                ["name"] = null,
                ["template"] = "ubuntu-node",
                ["status"] = "ended",
                ["vcpus"] = 1,
                ["memory_mb"] = 1024,
                ["disk_gb"] = 10,
                ["created_at"] = (ended - TimeSpan.FromHours(1)).ToString("O", CultureInfo.InvariantCulture),
                ["ended_at"] = ended.ToString("O", CultureInfo.InvariantCulture),
                ["end_reason"] = "deleted",
                ["spend"] = 0.01m,
                ["max_spend"] = null,
                ["readable_until"] = ended.AddDays(7).ToString("O", CultureInfo.InvariantCulture),
            };
            edit?.Invoke(sb);
            _ended[(string)sb["id"]!] = (sb, project);
            return (JsonObject)sb.DeepClone();
        }
    }

    /// <summary>
    /// A build ends: done, with a template of its account's that a create can name by its id or name; failed; or it
    /// reaches registering, which a cancel no longer stops.
    /// </summary>
    public JsonObject FinishBuild(string buildId, string status = "done")
    {
        lock (_mu)
        {
            FakeBuild e = _builds[buildId];
            JsonObject b = e.B;
            string now = Now();
            b["status"] = status;
            b["started_at"] ??= now;
            if (status == "registering")
            {
                e.Log += "pulling\nunpacking\nbuilding\nuploading\nregistering\n";
                return (JsonObject)b.DeepClone();
            }
            b["finished_at"] = now;
            if (status == "done")
            {
                string tid = Guid.NewGuid().ToString();
                b["template_id"] = tid;
                b["digest"] = "sha256:" + new string('a', 64);
                b["size_bytes"] = 536870912L;
                _privateTemplates[tid] = new PrivateTemplate { Project = e.Project, Name = (string)b["name"]! };
                Templates.Add(new JsonObject
                {
                    ["id"] = tid,
                    ["name"] = b["name"]!.DeepClone(),
                    ["vcpus"] = b["vcpus"]?.DeepClone() ?? 1,
                    ["memory_mb"] = b["memory_mb"]?.DeepClone() ?? 1024,
                    ["disk_gb"] = b["disk_gb"]?.DeepClone() ?? 10,
                });
                e.Log += "pulling\nunpacking\nbuilding\nuploading\nregistering\ndone\n";
            }
            else
            {
                b["error"] = "The image could not be pulled: no such image.";
                e.Log += "pulling\nfailed\n";
            }
            return (JsonObject)b.DeepClone();
        }
    }

    /// <summary>A template the account built, or null once it is deleted.</summary>
    public PrivateTemplate? PrivateTemplateOf(string templateId)
    {
        lock (_mu)
        {
            return _privateTemplates.TryGetValue(templateId, out PrivateTemplate? t) ? t : null;
        }
    }

    /// <summary>How many sessions through the platform are open for the sandbox, of this kind ("terminal" or "ssh").</summary>
    public int OpenSessions(string sandboxId, string kind)
    {
        lock (_mu)
        {
            return _openSessions.Count(x => x.Sandbox == sandboxId && x.Kind == kind);
        }
    }

    public FakeCommand CommandOf(string id)
    {
        lock (_mu)
        {
            return _commands[id];
        }
    }

    private Row AddSandboxLocked(string project, Action<JsonObject>? edit)
    {
        string id = Guid.NewGuid().ToString();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var sb = new JsonObject
        {
            ["id"] = id,
            ["name"] = null,
            ["template"] = "ubuntu-node",
            ["status"] = "running",
            ["created_at"] = now.ToString("O", CultureInfo.InvariantCulture),
            ["expires_at"] = now.AddHours(1).ToString("O", CultureInfo.InvariantCulture),
            ["ip_address"] = "198.51.100.5",
        };
        edit?.Invoke(sb);
        var row = new Row { Sb = sb, Project = project };
        _rows[id] = row;
        _rowOrder.Add(id);
        return row;
    }

    // -- plumbing -------------------------------------------------------------------------------------------------

    private sealed class Ctx
    {
        public NameValueCollection Headers = new();
        public JsonNode? Body;
        public byte[] Raw = Array.Empty<byte>();
        public NameValueCollection Query = new();
        public Account Who = null!;
        public string? IdemKey;
    }

    private static Reply Answer(FakeAnswer a)
    {
        var err = new JsonObject { ["code"] = a.Code, ["message"] = a.Message };
        if (!string.IsNullOrEmpty(a.Hint))
        {
            err["hint"] = a.Hint;
        }
        foreach (KeyValuePair<string, JsonNode?> kv in a.Extra ?? new JsonObject())
        {
            err[kv.Key] = kv.Value?.DeepClone();
        }
        return Reply.Json(a.Status, new JsonObject { ["error"] = err });
    }

    /// <summary>A zod issue is validation_error, with every issue in details.</summary>
    private static Reply ValidationError(string message, params string[] path)
    {
        var p = new JsonArray();
        foreach (string s in path)
        {
            p.Add(s);
        }
        return Reply.Json(400, new JsonObject
        {
            ["error"] = new JsonObject
            {
                ["code"] = "validation_error",
                ["message"] = message,
                ["details"] = new JsonArray { new JsonObject { ["path"] = p, ["message"] = message } },
            },
        });
    }

    private static Reply Pending(string wf, string shows) =>
        Reply.Json(202, new JsonObject { ["status"] = "pending", ["workflow_id"] = wf, ["message"] = "Still running. " + shows });

    private static string Now() => DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);

    private async Task HandleAsync(HttpContext http)
    {
        try
        {
            await HandleCoreAsync(http).ConfigureAwait(false);
        }
        catch (Exception)
        {
            http.Abort();
        }
    }

    private async Task HandleCoreAsync(HttpContext http)
    {
        HttpRequest req = http.Request;
        byte[] raw;
        using (var ms = new MemoryStream())
        {
            await req.Body.CopyToAsync(ms).ConfigureAwait(false);
            raw = ms.ToArray();
        }
        string rawUrl = http.Features.Get<IHttpRequestFeature>()?.RawTarget ?? (req.Path.Value + req.QueryString.Value);
        int q = rawUrl.IndexOf('?');
        string path = q >= 0 ? rawUrl[..q] : rawUrl;
        NameValueCollection query = HttpUtility.ParseQueryString(q >= 0 ? rawUrl[(q + 1)..] : "");
        var headers = new NameValueCollection(StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, Microsoft.Extensions.Primitives.StringValues> h in req.Headers)
        {
            headers[h.Key] = h.Value.ToString();
        }

        Injection? inj = null;
        lock (_mu)
        {
            _seen.Add(new Seen(req.Method, path, query, headers, raw));
            foreach (Injection i in _injections)
            {
                if ((i.Method is null || i.Method == req.Method) && (i.Path is null || i.Path.IsMatch(path)) && i.Times > 0)
                {
                    inj = i;
                    i.Times--;
                    break;
                }
            }
        }
        if (inj is not null)
        {
            if (inj.Delay > TimeSpan.Zero)
            {
                try
                {
                    await Task.Delay(inj.Delay, http.RequestAborted).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
            if (inj.Drop)
            {
                http.Abort();
                return;
            }
            if (inj.Respond is not null)
            {
                await WriteAsync(http, inj.Respond).ConfigureAwait(false);
                return;
            }
        }

        Reply reply;
        lock (_mu)
        {
            reply = Route(req.Method, req.ContentType, headers, path, query, raw);
        }
        if (inj is { DropAfter: true })
        {
            http.Abort();
            return;
        }
        if (inj?.ReplaceAfter is not null)
        {
            reply = inj.ReplaceAfter;
        }
        await WriteAsync(http, reply).ConfigureAwait(false);
    }

    private static async Task WriteAsync(HttpContext http, Reply r)
    {
        HttpResponse res = http.Response;
        res.StatusCode = r.Status;
        foreach (KeyValuePair<string, string> h in r.Headers)
        {
            res.Headers[h.Key] = h.Value;
        }
        if (r.Body is not null && r.Status != 204)
        {
            res.ContentType = r.ContentType;
            res.ContentLength = r.Body.Length;
            await res.Body.WriteAsync(r.Body).ConfigureAwait(false);
        }
        else if (r.Status != 204)
        {
            res.ContentLength = 0;
        }
    }

    private Reply Route(string method, string? contentType, NameValueCollection headers, string path, NameValueCollection query, byte[] raw)
    {
        var c = new Ctx { Headers = headers, Raw = raw, Query = query };
        // express.json() reads a JSON body; the files route reads a raw one (application/octet-stream)
        bool octet = (contentType ?? "").StartsWith("application/octet-stream", StringComparison.OrdinalIgnoreCase);
        if (raw.Length > 0 && !octet)
        {
            try
            {
                c.Body = JsonNode.Parse(raw);
            }
            catch (JsonException)
            {
                return Reply.Json(400, new JsonObject { ["error"] = new JsonObject { ["code"] = "bad_json", ["message"] = "The request body is not valid JSON." } });
            }
        }

        // auth, as the API checks it: the API key (x-api-key, else "Authorization: Bearer <64 hex>") or token, then the
        // scope check, then each route's own check
        string? key = headers["X-Api-Key"];
        string auth = headers["Authorization"] ?? "";
        string bearer = auth.StartsWith("bearer ", StringComparison.OrdinalIgnoreCase) ? auth[7..].Trim() : "";
        if (string.IsNullOrEmpty(key) && Hex64.IsMatch(bearer))
        {
            key = bearer;
        }
        if (path == "/v1/capabilities" && method == "GET")
        {
            Account? who = key is not null && _accounts.TryGetValue(key, out Account? a0) ? a0 : (_tokens.TryGetValue(bearer, out Account? t0) ? t0 : null);
            JsonObject sbCap = who is { Allowed: true }
                ? new JsonObject { ["enabled"] = true, ["routes"] = new JsonArray { "GET /v1/sandboxes" } }
                : new JsonObject { ["enabled"] = false };
            return Reply.Json(200, new JsonObject { ["service"] = "redu.cloud", ["base_url"] = "/v1", ["sandboxes"] = sbCap });
        }
        if (!string.IsNullOrEmpty(key))
        {
            if (!_accounts.TryGetValue(key, out Account? who))
            {
                // res.status(401).json({ error: "Invalid API Key" }): a bare string
                return Reply.Json(401, new JsonObject { ["error"] = "Invalid API Key" });
            }
            string required = RequiredScope(method, path);
            if (!who.Scopes.Contains("sandbox:*") && !who.Scopes.Contains(required))
            {
                // the sandbox rows are explicitScope
                var granted = new JsonArray();
                foreach (string s in who.Scopes)
                {
                    granted.Add(s);
                }
                return Reply.Json(403, new JsonObject
                {
                    ["error"] = new JsonObject
                    {
                        ["code"] = "insufficient_scope",
                        ["message"] = "This API key lacks the '" + required + "' scope required for this request.",
                        ["required_scope"] = required,
                        ["granted_scopes"] = granted,
                        ["hint"] = "Sandboxes need a key granted '" + required + "' or 'sandbox:*': a full-access '*' key does not include them.",
                    },
                });
            }
            c.Who = who;
        }
        else
        {
            if (!_tokens.TryGetValue(bearer, out Account? who))
            {
                // a refused session token: a plain-text 403 from the auth layer
                return Reply.Text(403, "Access denied");
            }
            c.Who = who;
        }
        if (!path.StartsWith("/v1/sandboxes", StringComparison.Ordinal))
        {
            return Reply.Json(404, new JsonObject { ["error"] = new JsonObject { ["code"] = "not_found", ["message"] = "Not found" } });
        }
        // every sandbox route, after the token check
        if (!c.Who.Allowed)
        {
            return Reply.Json(403, new JsonObject { ["error"] = new JsonObject { ["code"] = "sandboxes_not_available", ["message"] = "Sandboxes are not available for this account yet." } });
        }
        c.IdemKey = headers["Idempotency-Key"];
        string[] parts = path["/v1/sandboxes".Length..].Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.UnescapeDataString).ToArray();
        string m = method;
        int n = parts.Length;
        // in its order
        return (m, n) switch
        {
            ("GET", 1) when parts[0] == "templates" => GetTemplates(),
            ("GET", 1) when parts[0] == "snapshots" => ListSnapshotsRoute(c),
            ("GET", 2) when parts[0] == "snapshots" => GetSnapshotRoute(c, parts[1]),
            ("DELETE", 2) when parts[0] == "snapshots" => DeleteSnapshotRoute(c, parts[1]),
            ("GET", 2) when parts[0] == "requests" => GetRequest(c, parts[1]),
            // /limits, /templates/builds and /templates/:template_id before /:id
            ("GET", 1) when parts[0] == "limits" => GetLimits(c),
            ("POST", 2) when parts[0] == "templates" && parts[1] == "builds" => PostBuild(c),
            ("GET", 2) when parts[0] == "templates" && parts[1] == "builds" => GetBuilds(c),
            ("GET", 3) when parts[0] == "templates" && parts[1] == "builds" => GetBuild(c, parts[2]),
            ("DELETE", 3) when parts[0] == "templates" && parts[1] == "builds" => DeleteBuild(c, parts[2]),
            ("DELETE", 2) when parts[0] == "templates" => DeletePrivateTemplate(c, parts[1]),
            ("GET", 2) when parts[1] == "lifecycle" => GetLifecycle(c, parts[0]),
            ("PUT", 2) when parts[1] == "lifecycle" => PutLifecycle(c, parts[0]),
            ("PUT" or "DELETE", 2) when parts[1] == "secrets" => ChangeSecrets(c, parts[0], m),
            ("GET", 2) when parts[1] == "ssh" => GetSsh(c, parts[0]),
            ("POST", 2) when parts[1] == "ssh" => PostSsh(c, parts[0]),
            ("POST" or "DELETE", 3) when parts[1] == "ssh" && parts[2] == "keys" => ChangeSshKeys(c, parts[0], m),
            ("GET", 0) => GetList(c),
            ("POST", 0) => PostCreate(c),
            ("GET", 1) => GetOne(c, parts[0]),
            ("POST", 2) when parts[1] == "exec" => PostExec(c, parts[0]),
            ("POST", 2) when parts[1] == "fork" => PostFork(c, parts[0]),
            ("GET", 3) when parts[1] == "egress" && parts[2] == "log" => GetEgressLog(c, parts[0]),
            ("GET", 2) when parts[1] == "audit" => GetAuditLog(c, parts[0]),
            ("POST", 2) when parts[1] == "resize" => PostResize(c, parts[0]),
            ("PUT", 2) when parts[1] == "egress" => PutEgress(c, parts[0]),
            ("POST", 2) when parts[1] == "snapshots" => PostSnapshot(c, parts[0]),
            ("POST", 2) when parts[1] == "dns" => PostDns(c, parts[0]),
            ("DELETE", 3) when parts[1] == "dns" => DeleteDns(c, parts[0], parts[2]),
            ("POST", 2) when parts[1] == "terminal" => PostTerminal(c, parts[0]),
            ("DELETE", 2) when parts[1] == "terminal" => DeleteTerminal(c, parts[0]),
            ("POST", 2) when parts[1] == "extend" => PostExtend(c, parts[0]),
            ("POST", 2) when parts[1] is "pause" or "resume" or "suspend" => PostState(c, parts[0], parts[1]),
            ("GET", 2) when parts[1] == "files" => GetFile(c, parts[0]),
            ("PUT", 2) when parts[1] == "files" => PutFileRoute(c, parts[0]),
            ("POST", 2) when parts[1] == "commands" => PostCommand(c, parts[0]),
            ("GET", 2) when parts[1] == "commands" => ListCommands(c, parts[0]),
            ("GET", 3) when parts[1] == "commands" => GetCommand(c, parts[0], parts[2]),
            ("DELETE", 3) when parts[1] == "commands" => DeleteCommand(c, parts[0], parts[2]),
            ("DELETE", 1) => DeleteOne(c, parts[0]),
            _ => Reply.Json(404, new JsonObject { ["error"] = new JsonObject { ["code"] = "not_found", ["message"] = "Not found" } }),
        };
    }

    private Row? LiveRow(string id, string project) =>
        // the project's row, not deleted
        _rows.TryGetValue(id, out Row? r) && r.Project == project && !r.Deleted ? r : null;

    /// <summary>
    /// Max_expires_at is its start plus the platform's longest life, or null for a sandbox
    /// With no end and where the platform has no cap.
    /// </summary>
    private string? MaxExpiresAtOf(JsonObject s)
    {
        if (s["expires_at"] is null || MaxLifetimeDays == 0)
        {
            return null;
        }
        DateTimeOffset began = DateTimeOffset.Parse((string)s["created_at"]!, CultureInfo.InvariantCulture);
        return began.AddSeconds(MaxLifetimeDays * 86400).ToString("O", CultureInfo.InvariantCulture);
    }

    /// <summary>The sandbox as the API answers it: with spend fields only once the API has spend caps.</summary>
    private JsonObject Shown(Row r)
    {
        var o = (JsonObject)r.Sb.DeepClone();
        if (!o.ContainsKey("max_expires_at"))
        {
            o["max_expires_at"] = MaxExpiresAtOf(r.Sb);
        }
        if (!EgressRules)
        {
            o.Remove("egress");
            o.Remove("from_snapshot");
            o.Remove("forked_from");
        }
        else if (!o.ContainsKey("egress"))
        {
            // a sandbox created without rules reads as allow-all, updated_at null
            o["egress"] = new JsonObject { ["default_action"] = "allow", ["rules"] = new JsonArray(), ["updated_at"] = null };
        }
        if (!SpendCaps)
        {
            o.Remove("spend");
            o.Remove("max_spend");
            return o;
        }
        if (!o.ContainsKey("spend")) o["spend"] = 0;
        if (!o.ContainsKey("max_spend")) o["max_spend"] = null;
        if (!o.ContainsKey("spend_updated_at")) o["spend_updated_at"] = null;
        return o;
    }

    private static IEnumerable<string> UnknownKeys(JsonObject b, params string[] known) => b.Select(kv => kv.Key).Where(k => !known.Contains(k));

    private static bool EmptyBody(Ctx c) => c.Body is null || (c.Body is JsonObject o && o.Count == 0);

    // -- routes ---------------------------------------------------------------------------------------------------

    private Reply GetTemplates()
    {
        // 200 {templates}, or 202 under a sandbox-templates-... id
        if (PendingTemplates > 0)
        {
            PendingTemplates--;
            return Pending("sandbox-templates-p1-" + Guid.NewGuid(), "Ask again in a moment.");
        }
        var list = (JsonArray)Templates.DeepClone();
        if (SpendCaps)
        {
            // billing: GBP 0.038 per busy vCPU-hour, GBP 0.012 per GB-hour of memory
            foreach (JsonNode? t in list)
            {
                int vcpus = (int)t!["vcpus"]!;
                int mem = (int)t["memory_mb"]!;
                decimal memGb = mem / 1024m;
                t["price"] = new JsonObject
                {
                    ["currency"] = "GBP",
                    ["cpu_per_vcpu_hour_busy"] = 0.038m,
                    ["memory_per_gb_hour"] = 0.012m,
                    ["included_disk_gb"] = 10,
                    ["idle_per_hour"] = 0.012m * memGb,
                    ["busy_per_hour"] = 0.038m * vcpus + 0.012m * memGb,
                    // and storage (GBP 0.07 per GB-month) for its memory while paused or suspended
                    ["storage_per_gb_month"] = 0.07m,
                    ["paused_or_suspended_per_hour"] = Math.Round(0.07m * memGb / 730m, 6),
                    ["paused_or_suspended_per_month"] = Math.Round(0.07m * memGb, 6),
                };
            }
        }
        return Reply.Json(200, new JsonObject { ["templates"] = list });
    }

    private Reply GetList(Ctx c)
    {
        // state live (the default) or ended; limit and cursor with state=ended only
        string state = c.Query["state"] ?? "live";
        if (state is not ("live" or "ended"))
        {
            return ValidationError("state is live (the default) or ended", "state");
        }
        if (state != "ended" && (c.Query["limit"] is not null || c.Query["cursor"] is not null))
        {
            return ValidationError("limit and cursor page through ended sandboxes: send them with state=ended", "state");
        }
        if (state == "ended")
        {
            return ListEnded(c);
        }
        var arr = new JsonArray();
        foreach (string id in _rowOrder)
        {
            Row r = _rows[id];
            if (r.Project == c.Who.Project && !r.Deleted)
            {
                arr.Add(Shown(r));
            }
        }
        return Reply.Json(200, new JsonObject { ["sandboxes"] = arr });
    }

    private Reply GetOne(Ctx c, string id)
    {
        if (!UuidRe.IsMatch(id))
        {
            return ValidationError("A sandbox id is a UUID (see GET /v1/sandboxes)", "id");
        }
        string state = c.Query["state"] ?? "live";
        if (state is not ("live" or "ended"))
        {
            return ValidationError("state is live (the default) or ended", "state");
        }
        if (state == "ended")
        {
            return _ended.TryGetValue(id, out var e) && e.Project == c.Who.Project ? Reply.Json(200, e.Sb.DeepClone()) : Answer(EndedNotFound);
        }
        Row? r = LiveRow(id, c.Who.Project);
        return r is null ? Answer(NotFound) : Reply.Json(200, Shown(r));
    }

    private Reply PostCreate(Ctx c)
    {
        // a create's body (strict), plus max_spend once the API has spend caps
        if (c.Body is not JsonObject b)
        {
            return ValidationError("Expected object, received undefined");
        }
        var known = new List<string> { "template", "name", "timeout_s", "env", "public" };
        if (Lifetimes)
        {
            // free, the account's free sandbox
            known.Add("free");
        }
        if (SpendCaps)
        {
            known.Add("max_spend");
        }
        if (EgressRules)
        {
            known.Add("snapshot");
            known.Add("egress");
        }
        if (Sizes)
        {
            known.AddRange(new[] { "vcpus", "memory_mb", "disk_gb", "network_id", "volumes", "idle_pause_s", "secrets" });
        }
        string[] unknown = UnknownKeys(b, known.ToArray()).ToArray();
        if (unknown.Length > 0)
        {
            return ValidationError("Unrecognized key(s) in object: " + string.Join(", ", unknown));
        }
        bool fromSnapshot = b.ContainsKey("snapshot");
        if (EgressRules && b.ContainsKey("template") == fromSnapshot)
        {
            return ValidationError("Give exactly one of template (see GET /v1/sandboxes/templates) or snapshot (see GET /v1/sandboxes/snapshots)");
        }
        string snapshotId = b["snapshot"] is JsonValue sv && sv.TryGetValue(out string? ss) ? ss : "";
        if (fromSnapshot && !UuidRe.IsMatch(snapshotId))
        {
            return ValidationError("snapshot is a snapshot id (see GET /v1/sandboxes/snapshots)", "snapshot");
        }
        string tmpl = b["template"] is JsonValue tv && tv.TryGetValue(out string? ts) ? ts : "";
        if (!fromSnapshot && string.IsNullOrWhiteSpace(tmpl))
        {
            return ValidationError("Required", "template");
        }
        // a create's size and network (bounds)
        if (b.ContainsKey("vcpus") && (b["vcpus"] is not JsonValue vv || !vv.TryGetValue(out int vcpus) || vcpus < 1 || vcpus > 4))
        {
            return ValidationError("vcpus is 1 to 4", "vcpus");
        }
        if (b.ContainsKey("memory_mb") && (b["memory_mb"] is not JsonValue mmv || !mmv.TryGetValue(out int memMb) || !new[] { 1024, 2048, 4096, 8192 }.Contains(memMb)))
        {
            return ValidationError("memory_mb is one of 1024, 2048, 4096, 8192", "memory_mb");
        }
        // idle_pause_s and the secrets list (1 to 16 at create, each name once, not in env)
        if (b.ContainsKey("idle_pause_s") && !IdlePauseOk(b["idle_pause_s"]))
        {
            return ValidationError(IdlePauseText, "idle_pause_s");
        }
        List<(string Name, string Value, List<string> Hosts)>? secrets = null;
        if (b.ContainsKey("secrets"))
        {
            if (CheckSecrets(b["secrets"], false, out secrets) is Reply badSecrets)
            {
                return badSecrets;
            }
            var env = b["env"] as JsonObject;
            int clash = secrets!.FindIndex(x => env is not null && env.ContainsKey(x.Name));
            if (clash >= 0)
            {
                return ValidationError("A secret's name is its own env variable: leave it out of env", "secrets", clash.ToString(CultureInfo.InvariantCulture), "name");
            }
        }
        if (b.ContainsKey("disk_gb") && (b["disk_gb"] is not JsonValue dv || !dv.TryGetValue(out int diskGb) || diskGb < 1 || diskGb > 10))
        {
            return ValidationError("disk_gb is 1 to 10", "disk_gb");
        }
        string networkId = b["network_id"] is JsonValue nv && nv.TryGetValue(out string? ns) ? ns : "";
        if (b.ContainsKey("network_id") && !UuidRe.IsMatch(networkId))
        {
            return ValidationError("network_id is the id of one of your private networks (see GET /v1/private_networks)", "network_id");
        }
        if (fromSnapshot && (b.ContainsKey("vcpus") || b.ContainsKey("memory_mb") || b.ContainsKey("disk_gb")))
        {
            return ValidationError("A sandbox made from a snapshot has the snapshot's size: leave out vcpus, memory_mb and disk_gb", "snapshot");
        }
        if (b["public"] is JsonValue pub0 && pub0.TryGetValue(out bool isPub) && isPub && b.ContainsKey("network_id"))
        {
            return ValidationError("Give public or network_id, not both: public puts the sandbox on your default network, where your machines are", "network_id");
        }
        List<(string Id, string MountPath)>? volumes = null;
        if (b.ContainsKey("volumes") && VolumeRequests(b, out volumes) is Reply badVolumes)
        {
            return badVolumes;
        }
        JsonObject? egress = null;
        if (b.ContainsKey("egress") && EgressPolicyOf(b["egress"], out egress) is Reply badEgress)
        {
            return badEgress;
        }
        // 60 up to the platform's longest life, or 0 (no end) where the platform offers it;
        // never no end with volumes (a create's own issue on timeout_s)
        int lifeS = 3600;
        if (b.ContainsKey("timeout_s"))
        {
            if (LifetimeIssue(b["timeout_s"], true, out lifeS) is string lifeIssue)
            {
                return ValidationError(lifeIssue, "timeout_s");
            }
            if (Lifetimes && lifeS == 0 && b["volumes"] is JsonArray noEndVolumes && noEndVolumes.Count > 0)
            {
                return ValidationError(NoEndWithVolumesText, "timeout_s");
            }
        }
        if (Lifetimes && b.ContainsKey("free") && (b["free"] is not JsonValue fv || fv.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False)))
        {
            return ValidationError("Expected boolean", "free");
        }
        if (SpendCaps && b["max_spend"] is JsonNode ms)
        {
            if (ms is not JsonValue mv || !mv.TryGetValue(out double spend))
            {
                return ValidationError("Expected number", "max_spend");
            }
            if (spend < 0.1)
            {
                return ValidationError("A spend cap is at least GBP 0.10", "max_spend");
            }
            if (spend > 1000)
            {
                return ValidationError("A spend cap is at most GBP 1000", "max_spend");
            }
        }
        string project = c.Who.Project;
        // a create that is the free sandbox ("free": true, or any
        // create of an account with no card that does not say "free": false) meets the free sandbox's own gate, in this
        // order, in place of the billing gates: the account's free tier, what it takes, the MCP's signature, the one free
        // create at a time, the one free sandbox, the month's hours
        bool askedFree = b["free"] is JsonValue fq && fq.GetValueKind() == JsonValueKind.True;
        bool isFree = Lifetimes && (askedFree || (!b.ContainsKey("free") && NoCard.Contains(project)));
        if (isFree)
        {
            double usedS = FreeSecondsUsed.TryGetValue(project, out double counted) ? counted : 0;
            FakeAnswer? freeRefusal = null;
            if (FreeRefusals.TryGetValue(project, out FakeAnswer? tier))
            {
                freeRefusal = tier;
            }
            else if (FreeOptionsProblem(b))
            {
                freeRefusal = FreeOptions;
            }
            else if (!ViaMcp)
            {
                freeRefusal = FreeMcpOnly;
            }
            else if (_freeCreating.TryGetValue(project, out string? holder))
            {
                freeRefusal = FreeCreating(holder);
            }
            else if (LiveFreeSandbox(project) is string live)
            {
                freeRefusal = FreeExists(live);
            }
            else if (usedS >= FreeSeconds)
            {
                freeRefusal = FreeHoursUsed(usedS);
            }
            if (freeRefusal is not null)
            {
                return Answer(freeRefusal);
            }
        }
        // its lifetime for this caller, the free sandbox's own
        // or the account's; nothing is started on a refusal
        if (LifetimeRefusal(PolicyOf(project, isFree), lifeS, b["volumes"] is JsonArray lifeVolumes && lifeVolumes.Count > 0) is Reply lifeRefused)
        {
            return lifeRefused;
        }
        FakeAnswer? noEndFailure = null;
        if (Lifetimes && lifeS == 0 && NoEndUnavailableNext)
        {
            // the service could not give it no end: no sandbox is kept
            NoEndUnavailableNext = false;
            noEndFailure = NoEndUnavailable;
        }
        if (fromSnapshot)
        {
            // the snapshot's live row first, available only, and the sandbox is recorded with its
            // template
            FakeSnapshot? snap = LiveSnapshot(snapshotId, c.Who.Project);
            if (snap is null)
            {
                return Answer(SnapshotNotFound);
            }
            if (snap.Status != "available")
            {
                return Answer(SnapshotUnavailable);
            }
            tmpl = snap.Template;
        }
        JsonNode? template = Templates.FirstOrDefault(t => (string?)t!["name"] == tmpl || (string?)t!["id"] == tmpl);
        string wf = "sandbox-create-" + Guid.NewGuid();
        Row MakeSb() => AddSandboxLocked(project, s =>
        {
            if (b["name"] is JsonNode nm)
            {
                s["name"] = nm.DeepClone();
            }
            s["template"] = template is not null ? (string)template["name"]! : tmpl;
            if (b["public"] is JsonValue pv && pv.TryGetValue(out bool pub) && pub)
            {
                s["public"] = true;
                s["dns"] = new JsonArray();
            }
            if (SpendCaps && b["max_spend"] is JsonNode cap)
            {
                s["max_spend"] = cap.DeepClone();
                s["spend"] = 0;
            }
            if (b.ContainsKey("timeout_s"))
            {
                // 0 is no end, expires_at null in every read
                s["expires_at"] = lifeS == 0 ? null : DateTimeOffset.UtcNow.AddSeconds(lifeS).ToString("O", CultureInfo.InvariantCulture);
            }
            if (fromSnapshot)
            {
                s["from_snapshot"] = snapshotId;
            }
            if (Sizes && template is not null)
            {
                // its size, as the sandbox service has it (20 Nov 2026)
                s["vcpus"] = b["vcpus"]?.DeepClone() ?? template["vcpus"]!.DeepClone();
                s["memory_mb"] = b["memory_mb"]?.DeepClone() ?? template["memory_mb"]!.DeepClone();
                s["disk_gb"] = Math.Max(b["disk_gb"] is JsonValue dgv && dgv.TryGetValue(out int dg) ? dg : 0, (int)template["disk_gb"]!);
            }
            if (b.ContainsKey("network_id"))
            {
                s["network_id"] = networkId.ToLowerInvariant();
            }
            if (volumes is not null)
            {
                var list = new JsonArray();
                foreach ((string vid, string mount) in volumes)
                {
                    list.Add(new JsonObject { ["volume_id"] = vid, ["mount_path"] = mount, ["status"] = "attached" });
                }
                s["volumes"] = list;
            }
            if (Sizes && template is not null && !fromSnapshot)
            {
                // the sandbox service's own resize range, set by the size it was made at
                int made = (int)s["memory_mb"]!;
                s["resize_range"] = new JsonObject { ["min_vcpus"] = 1, ["max_vcpus"] = 4, ["min_memory_mb"] = 256, ["max_memory_mb"] = Math.Min(made * 4, 8192), ["memory_step_mb"] = 2 };
            }
            if (egress is not null)
            {
                // the normalized policy, kept on the sandbox's row with when it was set
                s["egress"] = new JsonObject { ["default_action"] = egress["default_action"]!.DeepClone(), ["rules"] = egress["rules"]!.DeepClone(), ["updated_at"] = Now() };
            }
            // its idle pause, and its secrets' names and hosts (the values go to the sandbox, never into a read)
            if (b["idle_pause_s"] is JsonNode idle)
            {
                s["idle_pause_s"] = idle.DeepClone();
            }
            if (secrets is not null)
            {
                s["secrets"] = SecretsView(secrets);
            }
            if (isFree)
            {
                // the free sandbox's size, whatever the template's own; its 201 and
                // every read say "free": true
                s["free"] = true;
                s["vcpus"] = 1;
                s["memory_mb"] = 1024;
            }
        });
        // checked with the caller's token in the create's workflow: one answer for another account's network
        bool networkOk = !b.ContainsKey("network_id") || (project == "p1" && string.Equals(networkId, NetworkId, StringComparison.OrdinalIgnoreCase));
        // so are the volumes, after the network
        FakeAnswer? volumeFailure = null;
        if (volumes is not null)
        {
            if (!VolumesOffered)
            {
                volumeFailure = VolumesUnavailable;
            }
            else if (project != "p1" || volumes.Any(v => v.Id == MissingVolume))
            {
                volumeFailure = VolumeNotFound;
            }
            else if (volumes.Any(v => v.Id == BusyVolume))
            {
                volumeFailure = VolumeInUse;
            }
        }
        Row Made()
        {
            Row r = MakeSb();
            if (AuditSeed.Count > 0)
            {
                AuditLocked(r.Id, AuditSeed);
            }
            return r;
        }
        if (PendingCreate > 0)
        {
            // 202 with where its outcome shows; the workflow runs on and ends with the sandbox or a failure
            var w = new Workflow { Project = project, Reads = PendingCreate, Type = "create", Failure = NextCreateFailure };
            PendingCreate = 0;
            NextCreateFailure = null;
            if (w.Failure is null && template is null)
            {
                w.Failure = TemplateNotFound;
            }
            if (w.Failure is null && !networkOk)
            {
                w.Failure = NetworkNotFound;
            }
            w.Failure ??= volumeFailure;
            w.Failure ??= noEndFailure;
            if (w.Failure is null)
            {
                w.OnDone = () => w.Value = Shown(Made());
            }
            _workflows[wf] = w;
            if (isFree)
            {
                // the account's claim on its one free create, held while its request runs
                _freeCreating[project] = wf;
            }
            return Pending(wf, "GET /v1/sandboxes/requests/" + wf + " answers 201 with the sandbox once it is running, or why the create failed.");
        }
        if (template is null)
        {
            return Answer(TemplateNotFound);
        }
        if (!networkOk)
        {
            return Answer(NetworkNotFound);
        }
        if (volumeFailure is not null)
        {
            return Answer(volumeFailure);
        }
        if (noEndFailure is not null)
        {
            return Answer(noEndFailure);
        }
        if (NextCreateFailure is FakeAnswer failed)
        {
            // the create's workflow failed within the route's wait
            NextCreateFailure = null;
            return Answer(failed);
        }
        return Reply.Json(201, Shown(Made()));
    }

    private static string Digest(string id, JsonObject b, JsonNode? timeoutMs)
    {
        var arr = new JsonArray { id, b["argv"]?.DeepClone(), b["command"]?.DeepClone(), b["env"]?.DeepClone(), b["cwd"]?.DeepClone(), b["stdin"]?.DeepClone(), timeoutMs?.DeepClone() };
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(arr.ToJsonString())));
    }

    private static string KeyedId(string prefix, string project, string key) =>
        prefix + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(new JsonArray { project, key }.ToJsonString()))).ToLowerInvariant();

    private static string CmdlineOf(JsonObject b) =>
        b["argv"] is JsonArray argv ? string.Join(" ", argv.Select(a => a?.ToString())) : b["command"]?.ToString() ?? "";

    private Reply? CommandBodyError(JsonObject b, out bool ok)
    {
        ok = false;
        string[] unknown = UnknownKeys(b, "argv", "command", "env", "cwd", "stdin", "timeout_ms").ToArray();
        if (unknown.Length > 0)
        {
            return ValidationError("Unrecognized key(s) in object: " + string.Join(", ", unknown));
        }
        if (b.ContainsKey("argv") == b.ContainsKey("command"))
        {
            return ValidationError("Send either argv (a program and its arguments) or command (run by /bin/sh -c), not both");
        }
        ok = true;
        return null;
    }

    private Reply PostExec(Ctx c, string id)
    {
        if (!UuidRe.IsMatch(id))
        {
            return ValidationError("A sandbox id is a UUID (see GET /v1/sandboxes)", "id");
        }
        var b = c.Body as JsonObject ?? new JsonObject();
        if (CommandBodyError(b, out bool ok) is Reply bad && !ok)
        {
            return bad;
        }
        Row? row = LiveRow(id, c.Who.Project);
        if (row is null)
        {
            return Answer(NotFound);
        }
        // a paused sandbox refuses a command; a suspended one is resumed by it (resumed: true)
        if (row.Status == "paused")
        {
            return Answer(NotRunning);
        }
        bool resumed = row.Status == "suspended";
        if (resumed)
        {
            row.Status = "running";
        }
        JsonNode timeoutMs = b["timeout_ms"]?.DeepClone() ?? JsonValue.Create(30000);
        string digest = Digest(id, b, timeoutMs);
        bool keyed = !string.IsNullOrEmpty(c.IdemKey);
        string wf = keyed ? KeyedId("sandbox-exec-key-", c.Who.Project, c.IdemKey!) : "sandbox-exec-" + id + "-" + Guid.NewGuid();
        if (_runs.TryGetValue(wf, out Run? run))
        {
            // another project's run, or another command's, is never answered from
            if (run.Project != c.Who.Project || run.Digest != digest)
            {
                return Answer(keyed ? KeyReused : OutcomeUnknown);
            }
        }
        else
        {
            // the command runs once per id
            RunsStarted++;
            List<ExecStep> steps = ExecPlans.Count > 0 ? ExecPlans.Dequeue() : new List<ExecStep> { new() { Result = new JsonObject() } };
            run = new Run { Project = c.Who.Project, Digest = digest, Steps = steps };
            _runs[wf] = run;
        }
        ExecStep step = run.Steps[Math.Min(run.Served, run.Steps.Count - 1)];
        run.Served++;
        if (step.Pending)
        {
            return Reply.Json(202, new JsonObject
            {
                ["status"] = "pending",
                ["workflow_id"] = wf,
                ["message"] = "No result yet. " + ExecRerun,
            });
        }
        if (step.Answer is FakeAnswer a)
        {
            // the run's own failure; a keyed failure that ran nothing carries the keyed hint
            return Answer(keyed && RanNothing.Contains(a.Code) ? a with { Hint = KeyedRanNothingHint } : a);
        }
        // duration_ms carries a fraction, as production's does: the API passes the engine's figure through untruncated.
        var res = new JsonObject
        {
            ["exit_code"] = 0,
            ["signal"] = null,
            ["stdout"] = "ran: " + CmdlineOf(b) + "\n",
            ["stderr"] = "",
            ["stdout_truncated"] = false,
            ["stderr_truncated"] = false,
            ["duration_ms"] = 12.5,
        };
        if (resumed)
        {
            res["resumed"] = true;
        }
        foreach (KeyValuePair<string, JsonNode?> kv in step.Result ?? new JsonObject())
        {
            res[kv.Key] = kv.Value?.DeepClone();
        }
        return Reply.Json(200, res);
    }

    private Reply DeleteOne(Ctx c, string id)
    {
        if (!UuidRe.IsMatch(id))
        {
            return ValidationError("A sandbox id is a UUID (see GET /v1/sandboxes)", "id");
        }
        if (!EmptyBody(c))
        {
            return ValidationError("Unrecognized key(s) in object");
        }
        Row? r = LiveRow(id, c.Who.Project);
        if (r is null)
        {
            return Answer(NotFound);
        }
        string wf = "sandbox-delete-" + id + "-" + Guid.NewGuid();
        if (PendingDelete > 0)
        {
            r.Deleting = true;
            var w = new Workflow { Project = c.Who.Project, Reads = PendingDelete, Type = "delete" };
            PendingDelete = 0;
            w.OnDone = () => r.Deleted = true;
            _workflows[wf] = w;
            return Pending(wf, "GET /v1/sandboxes/requests/" + wf + " answers 204 once it is gone.");
        }
        r.Deleted = true;
        return Reply.Json(204, null);
    }

    private Reply GetRequest(Ctx c, string wf)
    {
        if (!RequestIdRe.IsMatch(wf))
        {
            return ValidationError("A request id is the workflow_id that a request answered with 202", "workflow_id");
        }
        if (!_workflows.TryGetValue(wf, out Workflow? w) || w.Project != c.Who.Project)
        {
            return Answer(RequestNotFound);
        }
        if (w.Reads > 0)
        {
            // still RUNNING
            w.Reads--;
            return Pending(wf, "Ask again in a moment: GET /v1/sandboxes/requests/" + wf + ".");
        }
        // a free create's claim is given back once its request has ended
        if (_freeCreating.TryGetValue(w.Project, out string? holder) && holder == wf)
        {
            _freeCreating.Remove(w.Project);
        }
        if (w.OnDone is not null && w.Failure is null)
        {
            w.OnDone();
            w.OnDone = null;
        }
        if (w.Failure is not null)
        {
            return Answer(w.Failure);
        }
        return w.Type switch
        {
            "close" or "extend" or "state" or "resize" or "egress" => Reply.Json(200, w.Value!.DeepClone()),
            // a lifecycle change, a change of secrets and of SSH keys answer 200 as the change does
            "lifecycle" or "secrets" or "ssh" => Reply.Json(200, w.Value!.DeepClone()),
            // a fork answers 201 with the copy, as a create does; a snapshot's take 201 with the snapshot, its delete 204;
            // a template build's start 201 with the build, a template's delete 204
            "open" or "create" or "dnsadd" or "fork" or "snapshot" or "build" => Reply.Json(201, w.Value!.DeepClone()),
            _ => Reply.Json(204, null),
        };
    }

    private Reply PostDns(Ctx c, string id)
    {
        if (!UuidRe.IsMatch(id))
        {
            return ValidationError("A sandbox id is a UUID (see GET /v1/sandboxes)", "id");
        }
        if (c.Body is not JsonObject b || b["port"] is not JsonValue pv || !pv.TryGetValue(out int port) || port < 1 || port > 65535)
        {
            return ValidationError("Number must be between 1 and 65535", "port");
        }
        string[] unknown = UnknownKeys(b, "port", "domain").ToArray();
        if (unknown.Length > 0)
        {
            return ValidationError("Unrecognized key(s) in object: " + string.Join(", ", unknown));
        }
        Row? r = LiveRow(id, c.Who.Project);
        if (r is null)
        {
            return Answer(NotFound);
        }
        if (r.Sb["public"] is not JsonValue pub || !pub.GetValue<bool>())
        {
            return Answer(NotPublic);
        }
        if (r.Deleting)
        {
            return Answer(Ending);
        }
        var dns = (JsonArray)(r.Sb["dns"] ??= new JsonArray());
        if (dns.Any(d => (int)d!["port"]! == port))
        {
            return Answer(PortNamed);
        }
        string domain = b["domain"]?.ToString() ?? ("sb-" + id[..8] + "-" + port.ToString(CultureInfo.InvariantCulture) + ".redu.cloud");
        JsonObject Add()
        {
            var name = new JsonObject { ["id"] = Guid.NewGuid().ToString(), ["domain"] = domain, ["port"] = port, ["url"] = "https://" + domain };
            dns.Add(name);
            return (JsonObject)name.DeepClone();
        }
        string wf = "sandbox-dns-add-" + id + "-" + port.ToString(CultureInfo.InvariantCulture);
        if (PendingDnsAdd > 0)
        {
            var w = new Workflow { Project = c.Who.Project, Reads = PendingDnsAdd, Type = "dnsadd" };
            PendingDnsAdd = 0;
            w.OnDone = () => w.Value = Add();
            _workflows[wf] = w;
            return Pending(wf, "GET /v1/sandboxes/requests/" + wf + " answers 201 with the name once it serves.");
        }
        return Reply.Json(201, Add());
    }

    private Reply DeleteDns(Ctx c, string id, string dnsId)
    {
        if (!UuidRe.IsMatch(id))
        {
            return ValidationError("A sandbox id is a UUID (see GET /v1/sandboxes)", "id");
        }
        // It also works on a deleted sandbox that kept a name.
        if (!_rows.TryGetValue(id, out Row? r) || r.Project != c.Who.Project)
        {
            return Answer(NotFound);
        }
        var dns = r.Sb["dns"] as JsonArray ?? new JsonArray();
        JsonNode? name = dns.FirstOrDefault(d => (string?)d!["id"] == dnsId);
        if (name is null)
        {
            return Answer(NameNotFound);
        }
        string wf = "sandbox-dns-remove-" + id + "-" + ((int)name["port"]!).ToString(CultureInfo.InvariantCulture) + "-" + dnsId;
        if (PendingDnsRemove > 0)
        {
            var w = new Workflow { Project = c.Who.Project, Reads = PendingDnsRemove, Type = "dnsremove" };
            PendingDnsRemove = 0;
            w.OnDone = () => dns.Remove(name);
            _workflows[wf] = w;
            return Pending(wf, "GET /v1/sandboxes/requests/" + wf + " answers 204 once it no longer serves.");
        }
        dns.Remove(name);
        return Reply.Json(204, null);
    }

    private bool IsTerminalBusy(string wf) => _workflows.TryGetValue(wf, out Workflow? w) && w.Reads > 0;

    private Reply PostTerminal(Ctx c, string id)
    {
        // the checks of a public name's, then a terminal's request
        if (!UuidRe.IsMatch(id))
        {
            return ValidationError("A sandbox id is a UUID (see GET /v1/sandboxes)", "id");
        }
        // cols and rows 1 to 1000, idle_timeout_s 60 to 3600 (strict; no body is fine)
        if (CheckStreamBody(c.Body, "cols", "rows", "idle_timeout_s") is Reply badBody)
        {
            return badBody;
        }
        Row? r = LiveRow(id, c.Who.Project);
        if (r is null)
        {
            return Answer(NotFound);
        }
        // through the platform's websocket first, any live sandbox, private ones included
        if (Streams)
        {
            return r.Deleting ? Answer(NotRunning) : OpenStream(c, id, "terminal");
        }
        if (r.Sb["public"] is not JsonValue pub || !pub.GetValue<bool>())
        {
            return Answer(NotPublic);
        }
        if (r.Deleting)
        {
            return Answer(Ending);
        }
        string wf = "sandbox-terminal-" + id;
        if (IsTerminalBusy(wf))
        {
            return Answer(TerminalBusy(wf));
        }
        string password = Convert.ToBase64String(RandomNumberGenerator.GetBytes(18)).Replace('+', '-').Replace('/', '_');
        Passwords.Add(password);
        JsonObject Open()
        {
            // the name for port 7681 (kept when the terminal is opened again)
            var dns = (JsonArray)(r.Sb["dns"] ??= new JsonArray());
            JsonNode? name = dns.FirstOrDefault(d => (int)d!["port"]! == 7681);
            if (name is null)
            {
                string domain = "terminal-" + id[..8] + ".redu.cloud";
                name = new JsonObject { ["id"] = Guid.NewGuid().ToString(), ["domain"] = domain, ["port"] = 7681, ["url"] = "https://" + domain };
                dns.Add(name);
            }
            r.Terminal = true;
            return new JsonObject { ["dns_id"] = name["id"]!.DeepClone(), ["domain"] = name["domain"]!.DeepClone(), ["port"] = 7681, ["url"] = name["url"]!.DeepClone(), ["username"] = "redu" };
        }
        if (PendingTerminalOpen > 0)
        {
            var w = new Workflow { Project = c.Who.Project, Reads = PendingTerminalOpen, Type = "open" };
            PendingTerminalOpen = 0;
            w.OnDone = () => w.Value = Open();
            _workflows[wf] = w;
            Reply p = Pending(wf, "GET /v1/sandboxes/requests/" + wf + " answers 201 with the terminal's url once it serves. The username and password are here, and only here.");
            var body = JsonNode.Parse(p.Body!)!.AsObject();
            body["kind"] = "web";
            body["username"] = "redu";
            body["password"] = password;
            body["note"] = TerminalNote;
            return Reply.Json(202, body);
        }
        JsonObject v = Open();
        v["kind"] = "web";
        v["password"] = password;
        v["note"] = TerminalNote;
        return Reply.Json(201, v);
    }

    private Reply DeleteTerminal(Ctx c, string id)
    {
        if (!UuidRe.IsMatch(id))
        {
            return ValidationError("A sandbox id is a UUID (see GET /v1/sandboxes)", "id");
        }
        Row? r = LiveRow(id, c.Who.Project);
        if (r is null)
        {
            return Answer(NotFound);
        }
        string wf = "sandbox-terminal-" + id;
        if (IsTerminalBusy(wf))
        {
            return Answer(TerminalBusy(wf));
        }
        JsonObject Close()
        {
            var dns = r.Sb["dns"] as JsonArray ?? new JsonArray();
            JsonNode? name = dns.FirstOrDefault(d => (int)d!["port"]! == 7681);
            string state = r.Terminal ? (r.Status == "paused" ? "not_stopped" : "stopped") : "none";
            r.Terminal = false;
            string? dnsId = (string?)name?["id"];
            if (name is not null)
            {
                dns.Remove(name);
            }
            // what the stop found, with its note
            var v = new JsonObject { ["id"] = id, ["terminal"] = state, ["stopped"] = state == "stopped", ["dns_id"] = dnsId, ["note"] = "The terminal is " + state + "." };
            // what a close says of the terminals through the platform (its sessions ended)
            if (Streams)
            {
                int ended = _openSessions.RemoveAll(x => x.Sandbox == id && x.Kind == "terminal");
                v["platform_terminals"] = "ended";
                v["platform_terminals_ended"] = ended;
                v["platform_terminals_note"] = ended == 0
                    ? "No terminal through the platform was open: none was ended. A token handed out before this no longer opens one."
                    : ended.ToString(CultureInfo.InvariantCulture) + " terminal(s) through the platform ended now; a token handed out before this no longer opens one.";
            }
            else
            {
                v["platform_terminals"] = "not_closed";
                v["platform_terminals_note"] = PlatformTerminalsNotClosed;
            }
            if (state == "not_stopped")
            {
                v["hint"] = "Close it again once the sandbox runs, or delete the sandbox.";
            }
            return v;
        }
        if (PendingTerminalClose > 0)
        {
            var w = new Workflow { Project = c.Who.Project, Reads = PendingTerminalClose, Type = "close" };
            PendingTerminalClose = 0;
            w.OnDone = () => w.Value = Close();
            _workflows[wf] = w;
            return Pending(wf, "GET /v1/sandboxes/requests/" + wf + " answers 200 with what the close found.");
        }
        return Reply.Json(200, Close());
    }

    // -- a sandbox's lifetime ------------------------------

    /// <summary>The largest finite timeout_s the platform takes: its longest life, or with no cap the ceiling (365 days).</summary>
    private int PlatformMaxTimeoutS() => MaxLifetimeDays == 0 ? LifetimeCeilingS : MaxLifetimeDays * 86400;

    /// <summary>The API's seconds text: "2592000 (30 days)".</summary>
    private static string SecondsText(int s) =>
        s.ToString(CultureInfo.InvariantCulture) + " (" + Math.Round(s / 86400.0).ToString(CultureInfo.InvariantCulture) + " days)";

    /// <summary>
    /// A create's or an extend's timeout_s (0 is no end where the platform offers it) and a fork's or a lifecycle
    /// change's timeout_s: the issue on timeout_s, or null, and the seconds read. An API from before 1 Dec 2026 takes
    /// 60 up to 30 days only.
    /// </summary>
    private string? LifetimeIssue(JsonNode? t, bool noEndField, out int secs)
    {
        secs = 0;
        if (t is not JsonValue v || !v.TryGetValue(out double d) || d != Math.Floor(d) || d < int.MinValue || d > int.MaxValue)
        {
            return "Expected an integer";
        }
        secs = (int)d;
        if (!Lifetimes)
        {
            return secs < 60 || secs > NoCardLifetimeS ? "Number must be greater than or equal to 60" : null;
        }
        bool offered = MaxLifetimeDays == 0;
        if (noEndField && secs == 0)
        {
            return offered ? null : "timeout_s 0 asks for a sandbox with no end, which is not offered yet: give timeout_s in seconds, 60 to " + SecondsText(PlatformMaxTimeoutS()) + ".";
        }
        if (secs < 60)
        {
            return "timeout_s is at least 60" + (noEndField && offered ? ", or 0 for a sandbox with no end" : "") + ".";
        }
        if (secs > PlatformMaxTimeoutS())
        {
            return "timeout_s is at most " + SecondsText(PlatformMaxTimeoutS());
        }
        return null;
    }

    /// <summary>
    /// The longest a sandbox lives after its start (null: no longest life), the
    /// largest finite timeout_s, and whether no end may be asked for ("yes", "needs_card", "not_for_free" or "not_offered").
    /// </summary>
    private sealed record Policy(int? MaxLifetimeS, int MaxTimeoutS, string NoEnd);

    /// <summary>
    /// The free sandbox 30 days and never no end,
    /// whatever the account and the platform's setting; an account with a card the platform's (30 to 365 days, or no cap
    /// with no end on offer); an account with no card 30 days and never no end.
    /// </summary>
    private Policy PolicyOf(string project, bool free)
    {
        bool offered = MaxLifetimeDays == 0;
        int? platform = offered ? null : MaxLifetimeDays * 86400;
        if (free || NoCard.Contains(project))
        {
            int max = platform is int p ? Math.Min(p, NoCardLifetimeS) : NoCardLifetimeS;
            return new Policy(max, max, free ? "not_for_free" : offered ? "needs_card" : "not_offered");
        }
        return new Policy(platform, platform ?? LifetimeCeilingS, offered ? "yes" : "not_offered");
    }

    /// <summary>The lifetime check: why this caller may not have this lifetime, or null.</summary>
    private Reply? LifetimeRefusal(Policy p, int secs, bool volumes)
    {
        if (!Lifetimes)
        {
            return null;
        }
        if (secs == 0)
        {
            if (p.NoEnd == "not_for_free")
            {
                return Answer(FreeNoEnd);
            }
            if (p.NoEnd == "needs_card")
            {
                return Answer(NoEndNeedsCard);
            }
            if (p.NoEnd != "yes")
            {
                return ValidationError("timeout_s 0 asks for a sandbox with no end, which is not offered yet: give timeout_s in seconds, 60 to " + SecondsText(PlatformMaxTimeoutS()) + ".", "timeout_s");
            }
            return volumes ? ValidationError(NoEndWithVolumesText, "timeout_s") : null;
        }
        if (secs > p.MaxTimeoutS)
        {
            return ValidationError(p.NoEnd == "not_for_free"
                ? "timeout_s is at most " + SecondsText(p.MaxTimeoutS) + " for the free sandbox: give a shorter timeout_s, or create a paid sandbox for a longer life."
                : "timeout_s is at most " + SecondsText(p.MaxTimeoutS) + " for an account with no card: add a payment method for longer lives, or give a shorter timeout_s.", "timeout_s");
        }
        return null;
    }

    /// <summary>The row's volumes, as every read shows them.</summary>
    private static bool HasVolumes(Row r) => r.Sb["volumes"] is JsonArray v && v.Count > 0;

    /// <summary>Whether the row is the account's free sandbox (its row says free).</summary>
    private static bool IsFree(Row r) => r.Sb["free"] is JsonValue f && f.TryGetValue(out bool b) && b;

    /// <summary>Whether a create's body asks for what the free sandbox does not take, no end included.</summary>
    private static bool FreeOptionsProblem(JsonObject b) =>
        b.ContainsKey("snapshot")
        || (b["vcpus"] is JsonValue v && (!v.TryGetValue(out int vcpus) || vcpus != 1))
        || (b["memory_mb"] is JsonValue m && (!m.TryGetValue(out int mem) || mem != 1024))
        || b.ContainsKey("disk_gb")
        || (b["public"] is JsonValue p && p.TryGetValue(out bool pub) && pub)
        || b.ContainsKey("network_id")
        || (b["volumes"] is JsonArray vols && vols.Count > 0)
        || b.ContainsKey("max_spend")
        || (b["timeout_s"] is JsonValue t && t.TryGetValue(out double secs) && secs == 0);

    /// <summary>The project's live free sandbox (the oldest), or null.</summary>
    private string? LiveFreeSandbox(string project) =>
        _rowOrder.Select(id => _rows[id]).FirstOrDefault(r => r.Project == project && !r.Deleted && IsFree(r))?.Id;

    /// <summary>The free sandbox's view: whether the account can have it now, and its hours this month.</summary>
    private JsonObject FreeSandboxView(string project)
    {
        FreeRefusals.TryGetValue(project, out FakeAnswer? refusal);
        double used = HoursOf(FreeSecondsUsed.TryGetValue(project, out double seconds) ? seconds : 0);
        JsonObject? reason = null;
        if (refusal is not null)
        {
            reason = new JsonObject { ["code"] = refusal.Code, ["message"] = refusal.Message };
            if (refusal.Hint is not null)
            {
                reason["hint"] = refusal.Hint;
            }
        }
        return new JsonObject
        {
            ["available"] = refusal is null,
            ["reason"] = reason,
            ["size"] = new JsonObject { ["vcpus"] = 1, ["memory_mb"] = 1024 },
            ["hours_per_month"] = FreeHours,
            ["hours_used"] = used,
            ["hours_left"] = Math.Max(0, Math.Round((FreeHours - used) * 100) / 100),
            ["month"] = DateTimeOffset.UtcNow.ToString("yyyy-MM", CultureInfo.InvariantCulture),
            ["resets_at"] = NextMonthStart().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
            ["sandbox_id"] = LiveFreeSandbox(project),
            ["counted"] = FreeCountedText,
            ["at_limit"] = FreeAtLimitText,
            ["max_lifetime_s"] = PolicyOf(project, true).MaxTimeoutS,
        };
    }

    /// <summary>A free sandbox of the project, as the redu MCP's create records it (1 vCPU, 1 GB, never charged).</summary>
    public Row AddFreeSandbox(string project = "p1", Action<JsonObject>? edit = null)
    {
        lock (_mu)
        {
            return AddSandboxLocked(project, s =>
            {
                s["free"] = true;
                s["vcpus"] = 1;
                s["memory_mb"] = 1024;
                s["disk_gb"] = 10;
                edit?.Invoke(s);
            });
        }
    }

    // -- extend (no end: an extend) ------------------------------

    private Reply PostExtend(Ctx c, string id)
    {
        // the sandbox id, then the body: strict, timeout_s required
        if (!UuidRe.IsMatch(id))
        {
            return ValidationError("A sandbox id is a UUID (see GET /v1/sandboxes)", "id");
        }
        if (c.Body is not JsonObject b || !b.ContainsKey("timeout_s"))
        {
            return ValidationError("Required", "timeout_s");
        }
        string[] unknown = UnknownKeys(b, "timeout_s").ToArray();
        if (unknown.Length > 0)
        {
            return ValidationError("Unrecognized key(s) in object: " + string.Join(", ", unknown));
        }
        if (LifetimeIssue(b["timeout_s"], true, out int t) is string issue)
        {
            return ValidationError(issue, "timeout_s");
        }
        Row? r = LiveRow(id, c.Who.Project);
        if (r is null)
        {
            return Answer(NotFound);
        }
        if (r.Deleting)
        {
            return Answer(Deleting);
        }
        // its lifetime for this caller: the account's free sandbox its own (30 days, never no end: 403
        // free_sandbox_options), any other this caller's account's
        Policy pol = PolicyOf(c.Who.Project, IsFree(r));
        if (LifetimeRefusal(pol, t, HasVolumes(r)) is Reply refused)
        {
            return refused;
        }
        FakeAnswer? failure = null;
        if (Lifetimes && t == 0 && r.Sb["expires_at"] is not null && NoEndUnavailableNext)
        {
            // the service could not take its end away: nothing changed
            NoEndUnavailableNext = false;
            failure = NoEndUnavailable;
        }
        string wf = "sandbox-extend-" + id + "-" + Guid.NewGuid();
        JsonObject Apply()
        {
            JsonObject v;
            if (r.Sb["expires_at"] is null)
            {
                // a sandbox with no end keeps it: answered as it is, still with none
                v = Shown(r);
                v["previous_expires_at"] = null;
                v["capped"] = false;
                v["extended"] = false;
                return v;
            }
            string before = (string)r.Sb["expires_at"]!;
            DateTimeOffset old = DateTimeOffset.Parse(before, CultureInfo.InvariantCulture);
            if (t == 0)
            {
                // its end taken away: no end now (expires_at and max_expires_at null)
                r.Sb["expires_at"] = null;
                v = Shown(r);
                v["previous_expires_at"] = before;
                v["capped"] = false;
                v["extended"] = true;
                return v;
            }
            // the sandbox service's extend: the later of the current end and min(now + timeout_s, began + the caller's
            // longest life), with no cut where there is none
            DateTimeOffset began = DateTimeOffset.Parse((string)r.Sb["created_at"]!, CultureInfo.InvariantCulture);
            DateTimeOffset? most = pol.MaxLifetimeS is int life ? began.AddSeconds(life) : null;
            DateTimeOffset asked = DateTimeOffset.UtcNow.AddSeconds(t);
            DateTimeOffset end = most is DateTimeOffset cut && asked > cut ? cut : asked;
            if (old > end)
            {
                end = old;
            }
            r.Sb["expires_at"] = end.ToString("O", CultureInfo.InvariantCulture);
            v = Shown(r);
            v["previous_expires_at"] = before;
            v["capped"] = most is DateTimeOffset m && asked > m;
            v["extended"] = end > old;
            return v;
        }
        if (PendingExtend > 0)
        {
            var w = new Workflow { Project = c.Who.Project, Reads = PendingExtend, Type = "extend", Failure = failure };
            PendingExtend = 0;
            if (failure is null)
            {
                w.OnDone = () => w.Value = Apply();
            }
            _workflows[wf] = w;
            return Pending(wf, "GET /v1/sandboxes/requests/" + wf + " answers 200 with the sandbox and its new expires_at once the extend is applied.");
        }
        if (failure is not null)
        {
            return Answer(failure);
        }
        return Reply.Json(200, Apply());
    }

    // -- pause, resume, suspend ----------------------------------------------------------------

    private Reply PostState(Ctx c, string id, string action)
    {
        if (!UuidRe.IsMatch(id))
        {
            return ValidationError("A sandbox id is a UUID (see GET /v1/sandboxes)", "id");
        }
        if (!EmptyBody(c))
        {
            return ValidationError("Unrecognized key(s) in object");
        }
        Row? r = LiveRow(id, c.Who.Project);
        if (r is null)
        {
            return Answer(NotFound);
        }
        if (r.Deleting)
        {
            return Answer(NotRunning);
        }
        string wf = "sandbox-state-" + id; // one id per sandbox
        if (_workflows.TryGetValue(wf, out Workflow? busy) && busy.Reads > 0)
        {
            return Answer(StateBusy(wf));
        }
        string before = r.Status;
        FakeAnswer? failure = null;
        if (action == "pause" && before == "suspended")
        {
            failure = Suspended;
        }
        else if (action == "suspend" && CannotSuspendNext)
        {
            failure = CannotSuspend;
            CannotSuspendNext = false;
        }
        else if (action == "resume" && before == "suspended" && ResumeUnavailableNext)
        {
            failure = ResumeUnavailable;
            ResumeUnavailableNext = false;
        }
        string target = action switch { "pause" => "paused", "suspend" => "suspended", _ => "running" };
        JsonObject Apply()
        {
            r.Status = target;
            // a sandbox with no end reads expires_at null
            var v = new JsonObject { ["id"] = id, ["action"] = action, ["status"] = target, ["expires_at"] = r.Sb["expires_at"]?.DeepClone() };
            if (before == target)
            {
                v["already"] = true;
            }
            if (action == "resume" && before == "suspended")
            {
                v["from"] = "disk";
            }
            return v;
        }
        if (PendingState > 0)
        {
            var w = new Workflow { Project = c.Who.Project, Reads = PendingState, Type = "state", Failure = failure };
            PendingState = 0;
            if (failure is null)
            {
                w.OnDone = () => w.Value = Apply();
            }
            _workflows[wf] = w;
            return Pending(wf, "GET /v1/sandboxes/requests/" + wf + " answers 200 with the sandbox's state once it is done.");
        }
        return failure is not null ? Answer(failure) : Reply.Json(200, Apply());
    }

    // -- files ----------------------------------------------------------------------------------------------------

    private Reply? FileTarget(Ctx c, string id, out string path)
    {
        path = c.Query["path"] ?? "";
        if (!UuidRe.IsMatch(id))
        {
            return ValidationError("A sandbox id is a UUID (see GET /v1/sandboxes)", "id");
        }
        if (!path.StartsWith("/", StringComparison.Ordinal))
        {
            return ValidationError("path is an absolute path", "path");
        }
        return LiveRow(id, c.Who.Project) is null ? Answer(NotFound) : null;
    }

    private Reply GetFile(Ctx c, string id)
    {
        if (FileTarget(c, id, out string path) is Reply bad)
        {
            return bad;
        }
        if (!_files.TryGetValue(id, out var m) || !m.TryGetValue(path, out var file))
        {
            return Answer(FileNotFound);
        }
        int size = file.Data.Length;
        string? rng = c.Headers["Range"];
        Reply reply;
        if (string.IsNullOrEmpty(rng))
        {
            if (size > FileReadMax)
            {
                reply = Reply.Json(413, new JsonObject
                {
                    ["error"] = new JsonObject
                    {
                        ["code"] = "file_too_large",
                        ["message"] = $"The file is {size} bytes, more than one read answers ({FileReadMax}).",
                        ["hint"] = "Read it in ranges: send a Range header (bytes=0-8388607, then on).",
                    },
                });
            }
            else
            {
                reply = Reply.Bytes(200, file.Data.ToArray());
            }
            reply.Headers["Accept-Ranges"] = "bytes";
            return reply;
        }
        Match mm = RangeRe.Match(rng);
        if (!mm.Success)
        {
            return ValidationError("Range is one range: bytes=start-end or bytes=start-", "range");
        }
        long first = long.Parse(mm.Groups[1].Value, CultureInfo.InvariantCulture);
        long askedLast = mm.Groups[2].Value.Length > 0 ? long.Parse(mm.Groups[2].Value, CultureInfo.InvariantCulture) : size - 1;
        if (first >= size || askedLast < first)
        {
            reply = Reply.Json(416, new JsonObject { ["error"] = new JsonObject { ["code"] = "range_not_satisfiable", ["message"] = $"The range starts at or after the end of the file ({size} bytes)." } });
            reply.Headers["Content-Range"] = $"bytes */{size}";
            return reply;
        }
        long last = Math.Min(askedLast, size - 1);
        last = Math.Min(last, first + FileReadMax - 1);
        reply = Reply.Bytes(206, file.Data[(int)first..(int)(last + 1)]);
        reply.Headers["Content-Range"] = $"bytes {first}-{last}/{(UnknownSize ? "*" : size.ToString(CultureInfo.InvariantCulture))}";
        reply.Headers["Accept-Ranges"] = "bytes";
        return reply;
    }

    private Reply PutFileRoute(Ctx c, string id)
    {
        if (FileTarget(c, id, out string path) is Reply bad)
        {
            return bad;
        }
        string? mode = c.Query["mode"];
        if (mode is not null && !Regex.IsMatch(mode, "^[0-7]{3,4}$"))
        {
            return ValidationError("mode is 3 or 4 octal digits", "mode");
        }
        if (c.Raw.Length > 12517376)
        {
            return Reply.Json(413, new JsonObject { ["error"] = new JsonObject { ["code"] = "file_too_large", ["message"] = "A file is at most 12517376 bytes." } });
        }
        if (!_files.TryGetValue(id, out var m))
        {
            _files[id] = m = new();
        }
        m[path] = (c.Raw.ToArray(), mode ?? "");
        return Reply.Json(200, new JsonObject { ["path"] = path, ["bytes"] = c.Raw.Length });
    }

    // -- background commands ----------------------------------------------------------------------------------------

    private Reply PostCommand(Ctx c, string id)
    {
        if (!UuidRe.IsMatch(id))
        {
            return ValidationError("A sandbox id is a UUID (see GET /v1/sandboxes)", "id");
        }
        var b = c.Body as JsonObject ?? new JsonObject();
        if (CommandBodyError(b, out bool ok) is Reply bad && !ok)
        {
            return bad;
        }
        double timeoutMs = 3600000;
        if (b["timeout_ms"] is JsonNode tn)
        {
            if (tn is not JsonValue tv || !tv.TryGetValue(out timeoutMs) || timeoutMs != Math.Floor(timeoutMs) || timeoutMs < 1000 || timeoutMs > 3600000)
            {
                return ValidationError("Number must be less than or equal to 3600000", "timeout_ms");
            }
        }
        Row? row = LiveRow(id, c.Who.Project);
        if (row is null)
        {
            return Answer(NotFound);
        }
        if (row.Status == "paused")
        {
            return Answer(NotRunning);
        }
        string digest = Digest(id, b, JsonValue.Create(timeoutMs));
        bool keyed = !string.IsNullOrEmpty(c.IdemKey);
        string wf = keyed ? KeyedId("sandbox-command-key-", c.Who.Project, c.IdemKey!) : "sandbox-command-" + id + "-" + Guid.NewGuid();
        if (_startRuns.TryGetValue(wf, out Run? run))
        {
            if (run.Project != c.Who.Project || run.Digest != digest)
            {
                return Answer(keyed ? KeyReused : OutcomeUnknown);
            }
        }
        else
        {
            List<ExecStep> steps = StartPlans.Count > 0 ? StartPlans.Dequeue() : new List<ExecStep> { new() };
            run = new Run { Project = c.Who.Project, Digest = digest, Steps = steps };
            _startRuns[wf] = run;
        }
        ExecStep step = run.Steps[Math.Min(run.Served, run.Steps.Count - 1)];
        run.Served++;
        if (step.Pending)
        {
            return Reply.Json(202, new JsonObject { ["status"] = "pending", ["workflow_id"] = wf, ["message"] = "No result yet. " + ExecRerun });
        }
        if (step.Answer is FakeAnswer a)
        {
            return Answer(keyed && RanNothing.Contains(a.Code) ? a with { Hint = KeyedRanNothingHint } : a);
        }
        if (run.Command is null)
        {
            // the command starts once per id; 16 running per sandbox at most
            if (_commands.Values.Count(x => x.Sandbox == id && x.Status == "running") >= 16)
            {
                return Answer(CommandsBusy);
            }
            if (row.Status == "suspended")
            {
                row.Status = "running";
            }
            CommandsStarted++;
            string cmdline = CmdlineOf(b);
            List<CommandStep> script = CommandScripts.Count > 0 ? CommandScripts.Dequeue() : new List<CommandStep> { new() { Stdout = "ran: " + cmdline + "\n", Exit = 0 } };
            run.Command = new FakeCommand
            {
                Id = Guid.NewGuid().ToString(),
                Sandbox = id,
                Cmdline = cmdline,
                StartedAt = Now(),
                Script = new Queue<CommandStep>(script),
            };
            _commands[run.Command.Id] = run.Command;
            _commandOrder.Add(run.Command.Id);
        }
        return Reply.Json(202, new JsonObject { ["command"] = run.Command.View() });
    }

    private Reply? CommandRow(Ctx c, string id)
    {
        if (!UuidRe.IsMatch(id))
        {
            return ValidationError("A sandbox id is a UUID (see GET /v1/sandboxes)", "id");
        }
        return LiveRow(id, c.Who.Project) is null ? Answer(NotFound) : null;
    }

    private Reply ListCommands(Ctx c, string id)
    {
        if (CommandRow(c, id) is Reply bad)
        {
            return bad;
        }
        var arr = new JsonArray();
        foreach (string cid in _commandOrder)
        {
            if (_commands[cid].Sandbox == id)
            {
                arr.Add(_commands[cid].View());
            }
        }
        return Reply.Json(200, new JsonObject { ["commands"] = arr });
    }

    /// <summary>One step of the command's script: its output so far, and perhaps its end.</summary>
    private void Advance(FakeCommand x)
    {
        if (x.Status != "running")
        {
            return;
        }
        x.Pid ??= 4242;
        if (x.Script.Count == 0)
        {
            return;
        }
        CommandStep step = x.Script.Dequeue();
        foreach ((string k, string add) in new[] { ("stdout", step.Stdout), ("stderr", step.Stderr) })
        {
            byte[] buf = x.Out[k].Concat(Encoding.UTF8.GetBytes(add)).ToArray();
            if (buf.Length > KeepBytes)
            {
                // only the last KeepBytes are kept: what goes before is lost
                int drop = buf.Length - KeepBytes;
                x.Dropped[k] += drop;
                buf = buf[drop..];
            }
            x.Out[k] = buf;
        }
        if (step.Lost is not null)
        {
            x.Status = "lost";
            x.Error = step.Lost;
        }
        if (step.Exit is int code)
        {
            x.Status = "exited";
            x.ExitCode = code;
        }
        if (x.Status != "running")
        {
            x.EndedAt = Now();
            x.DurationMs = 1234.5;
        }
    }

    private Reply GetCommand(Ctx c, string id, string cid)
    {
        if (CommandRow(c, id) is Reply bad)
        {
            return bad;
        }
        if (!_commands.TryGetValue(cid, out FakeCommand? x) || x.Sandbox != id)
        {
            return Answer(CommandNotFound);
        }
        var nums = new Dictionary<string, long>();
        foreach ((string k, long most) in new[] { ("stdout_offset", 1L << 53), ("stderr_offset", 1L << 53), ("wait_ms", 20000L) })
        {
            string v = c.Query[k] ?? "0";
            if (!long.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out long num) || num < 0 || num > most)
            {
                return ValidationError("An offset is a whole number, wait_ms 0 to 20000", "query");
            }
            nums[k] = num;
        }
        Advance(x);
        var o = new JsonObject { ["command"] = x.View() };
        foreach (string k in new[] { "stdout", "stderr" })
        {
            long asked = nums[k + "_offset"];
            long @base = x.Dropped[k];
            long end = @base + x.Out[k].Length;
            long from = Math.Min(Math.Max(asked, @base), end);
            long upto = Math.Min(from + MaxOutputBytes, end);
            long lost = asked < @base ? @base - asked : 0;
            o[k] = Encoding.UTF8.GetString(x.Out[k], (int)(from - @base), (int)(upto - from));
            o[k + "_offset"] = from;
            o[k + "_next"] = upto;
            o[k + "_lost"] = lost;
            o[k + "_more"] = upto < end;
        }
        return Reply.Json(200, o);
    }

    private Reply DeleteCommand(Ctx c, string id, string cid)
    {
        if (CommandRow(c, id) is Reply bad)
        {
            return bad;
        }
        string sig = (c.Query["signal"] ?? "TERM").ToUpperInvariant();
        if (sig.StartsWith("SIG", StringComparison.Ordinal))
        {
            sig = sig[3..];
        }
        if (!SignalNumbers.TryGetValue(sig, out int num))
        {
            return ValidationError("signal is one of TERM, KILL, INT, HUP, QUIT, USR1, USR2", "signal");
        }
        if (!_commands.TryGetValue(cid, out FakeCommand? x) || x.Sandbox != id)
        {
            return Answer(CommandNotFound);
        }
        if (x.Status == "running")
        {
            x.Status = "exited";
            x.Signal = num;
            x.EndedAt = Now();
            x.DurationMs = 25.4;
            x.Script.Clear();
        }
        return Reply.Json(202, new JsonObject { ["command"] = x.View() });
    }

    // -- snapshots ---

    private FakeSnapshot? LiveSnapshot(string sid, string project) =>
        // the project's snapshot, not deleted
        _snapshots.TryGetValue(sid, out FakeSnapshot? s) && s.Project == project ? s : null;

    private Reply PostSnapshot(Ctx c, string id)
    {
        if (!UuidRe.IsMatch(id))
        {
            return ValidationError("A sandbox id is a UUID (see GET /v1/sandboxes)", "id");
        }
        // no body, or {name?}, strict
        if (c.Body is not null && c.Body is not JsonObject)
        {
            return ValidationError("Expected object");
        }
        var b = c.Body as JsonObject ?? new JsonObject();
        string[] unknown = UnknownKeys(b, "name").ToArray();
        if (unknown.Length > 0)
        {
            return ValidationError("Unrecognized key(s) in object: " + string.Join(", ", unknown));
        }
        string? name = null;
        if (b.ContainsKey("name"))
        {
            if (b["name"] is not JsonValue nv || !nv.TryGetValue(out string? given) || string.IsNullOrWhiteSpace(given) || given.Trim().Length > 255)
            {
                return ValidationError("String must contain at least 1 character(s)", "name");
            }
            name = given.Trim();
        }
        Row? r = LiveRow(id, c.Who.Project);
        if (r is null)
        {
            return Answer(NotFound);
        }
        if (r.Deleting)
        {
            return Answer(SnapshotNotPossible);
        }
        string wf = "sandbox-snapshot-" + id; // one take at a time per sandbox
        if (_workflows.TryGetValue(wf, out Workflow? running) && running.Reads > 0)
        {
            return Answer(SnapshotInProgress(wf));
        }
        FakeAnswer? failure = NextSnapshotFailure;
        NextSnapshotFailure = null;
        if (failure is null && r.Status == "suspended")
        {
            failure = SnapshotNotPossible;
        }
        if (failure is null && _snapshots.Values.Count(s => s.Project == c.Who.Project) >= SnapshotLimit)
        {
            failure = SnapshotLimitReached;
        }
        string project = c.Who.Project;
        JsonObject Take()
        {
            // recorded with the sandbox's template, at its template's size
            string tmpl = (string)r.Sb["template"]!;
            JsonNode? t = Templates.FirstOrDefault(x => (string?)x!["name"] == tmpl);
            var s = new FakeSnapshot
            {
                Project = project,
                Name = name,
                SandboxId = id,
                Template = tmpl,
                Vcpus = t is null ? 1 : (int)t["vcpus"]!,
                MemoryMb = t is null ? 1024 : (int)t["memory_mb"]!,
                DiskGb = t is null ? 10 : (int)t["disk_gb"]!,
            };
            _snapshots[s.Id] = s;
            _snapshotOrder.Add(s.Id);
            return s.View();
        }
        if (PendingSnapshot > 0)
        {
            var w = new Workflow { Project = project, Reads = PendingSnapshot, Type = "snapshot", Failure = failure };
            PendingSnapshot = 0;
            if (failure is null)
            {
                w.OnDone = () => w.Value = Take();
            }
            _workflows[wf] = w;
            return Pending(wf, "GET /v1/sandboxes/requests/" + wf + " answers 201 with the snapshot once it is taken, or why it was not.");
        }
        return failure is not null ? Answer(failure) : Reply.Json(201, Take());
    }

    private Reply ListSnapshotsRoute(Ctx c)
    {
        // 200 {snapshots}, oldest first, or 202 under a sandbox-snapshots-... id
        if (PendingSnapshotList > 0)
        {
            PendingSnapshotList--;
            return Pending("sandbox-snapshots-" + c.Who.Project + "-" + Guid.NewGuid(), "Ask again in a moment.");
        }
        var arr = new JsonArray();
        foreach (string sid in _snapshotOrder)
        {
            if (_snapshots.TryGetValue(sid, out FakeSnapshot? s) && s.Project == c.Who.Project)
            {
                arr.Add(s.View());
            }
        }
        return Reply.Json(200, new JsonObject { ["snapshots"] = arr });
    }

    private Reply GetSnapshotRoute(Ctx c, string sid)
    {
        if (!UuidRe.IsMatch(sid))
        {
            return ValidationError("A snapshot id is a UUID (see GET /v1/sandboxes/snapshots)", "snapshot_id");
        }
        FakeSnapshot? s = LiveSnapshot(sid, c.Who.Project);
        return s is null ? Answer(SnapshotNotFound) : Reply.Json(200, s.View());
    }

    private Reply DeleteSnapshotRoute(Ctx c, string sid)
    {
        if (!UuidRe.IsMatch(sid))
        {
            return ValidationError("A snapshot id is a UUID (see GET /v1/sandboxes/snapshots)", "snapshot_id");
        }
        if (!EmptyBody(c))
        {
            return ValidationError("Unrecognized key(s) in object");
        }
        FakeSnapshot? s = LiveSnapshot(sid, c.Who.Project);
        if (s is null)
        {
            return Answer(SnapshotNotFound);
        }
        if (s.Status != "available" && s.Status != "error")
        {
            // the sandbox service's 409: still being taken, or another delete holds it
            return Answer(SnapshotDeleting);
        }
        string wf = "sandbox-snapshot-delete-" + sid + "-" + Guid.NewGuid();
        void Gone()
        {
            _snapshots.Remove(sid);
            _snapshotOrder.Remove(sid);
        }
        if (PendingSnapshotDelete > 0)
        {
            s.Status = "deleting";
            var w = new Workflow { Project = c.Who.Project, Reads = PendingSnapshotDelete, Type = "snapshotdelete", OnDone = Gone };
            PendingSnapshotDelete = 0;
            _workflows[wf] = w;
            return Pending(wf, "GET /v1/sandboxes/requests/" + wf + " answers 204 once the snapshot is gone, or why the delete failed.");
        }
        Gone();
        return Reply.Json(204, null);
    }

    // -- fork ----------------------------------------------------------

    private Reply PostFork(Ctx c, string id)
    {
        if (!UuidRe.IsMatch(id))
        {
            return ValidationError("A sandbox id is a UUID (see GET /v1/sandboxes)", "id");
        }
        if (c.Body is not null && c.Body is not JsonObject)
        {
            return ValidationError("Expected object");
        }
        var b = c.Body as JsonObject ?? new JsonObject(); // no body is a fork with every default
        string[] unknown = UnknownKeys(b, "name", "timeout_s", "env", "max_spend", "idle_pause_s").ToArray();
        if (unknown.Length > 0)
        {
            return ValidationError("Unrecognized key(s) in object: " + string.Join(", ", unknown));
        }
        if (b.ContainsKey("idle_pause_s") && !IdlePauseOk(b["idle_pause_s"]))
        {
            return ValidationError(IdlePauseText, "idle_pause_s");
        }
        // the finite rule only: a copy is never given no end at its
        // fork (extend it with timeout_s 0 once it runs)
        int secs = 3600;
        if (b.ContainsKey("timeout_s") && LifetimeIssue(b["timeout_s"], false, out secs) is string lifeIssue)
        {
            return ValidationError(lifeIssue, "timeout_s");
        }
        if (b["max_spend"] is JsonNode ms && (ms is not JsonValue mv || !mv.TryGetValue(out double spend) || spend < 0.1 || spend > 1000))
        {
            return ValidationError("A spend cap is at least GBP 0.10", "max_spend");
        }
        Row? r = LiveRow(id, c.Who.Project);
        if (r is null)
        {
            return Answer(NotFound);
        }
        if (r.Deleting)
        {
            return Answer(NotRunning);
        }
        // the copy is a paid sandbox of this caller's account, held to its longest life (an
        // account with no card: 30 days)
        if (LifetimeRefusal(PolicyOf(c.Who.Project, false), secs, false) is Reply lifeRefused)
        {
            return lifeRefused;
        }
        FakeAnswer? failure = NextForkFailure;
        NextForkFailure = null;
        string project = c.Who.Project;
        JsonObject Copy()
        {
            // a running copy at the original's template, public when it is (with no names yet), with its egress rules
            Row copy = AddSandboxLocked(project, s =>
            {
                s["template"] = r.Sb["template"]!.DeepClone();
                if (r.Sb["public"] is JsonValue pv && pv.TryGetValue(out bool pub) && pub)
                {
                    s["public"] = true;
                    s["dns"] = new JsonArray();
                }
                s["forked_from"] = id;
                if (r.Sb["egress"] is JsonNode eg)
                {
                    s["egress"] = eg.DeepClone();
                }
                if (b["name"] is JsonNode nm)
                {
                    s["name"] = nm.DeepClone();
                }
                s["expires_at"] = DateTimeOffset.UtcNow.AddSeconds(secs).ToString("O", CultureInfo.InvariantCulture);
                if (b["max_spend"] is JsonNode cap)
                {
                    // its own cap: the original's is not copied
                    s["max_spend"] = cap.DeepClone();
                    s["spend"] = 0;
                }
                // the copy's own idle pause, else the original's
                if ((b["idle_pause_s"] ?? r.Sb["idle_pause_s"]) is JsonNode idle)
                {
                    s["idle_pause_s"] = idle.DeepClone();
                }
            });
            return Shown(copy);
        }
        string wf = "sandbox-fork-" + Guid.NewGuid();
        if (PendingFork > 0)
        {
            var w = new Workflow { Project = project, Reads = PendingFork, Type = "fork", Failure = failure };
            PendingFork = 0;
            if (failure is null)
            {
                w.OnDone = () => w.Value = Copy();
            }
            _workflows[wf] = w;
            return Pending(wf, "GET /v1/sandboxes/requests/" + wf + " answers 201 with the new sandbox once it is running, or why the fork failed.");
        }
        return failure is not null ? Answer(failure) : Reply.Json(201, Copy());
    }

    // -- helpers: scopes, the idle pause, secrets, sessions through the platform -------------------------------------

    /// <summary>
    /// The scope a key needs for a request: the SSH routes have their own (sandbox:get to read,
    /// sandbox:ssh to add or remove keys, sandbox:ssh_connect to connect); the fake names sandbox:list for every other.
    /// </summary>
    private static string RequiredScope(string method, string path)
    {
        if (Regex.IsMatch(path, "^/v1/sandboxes/[^/]+/ssh/keys$"))
        {
            return "sandbox:ssh";
        }
        if (Regex.IsMatch(path, "^/v1/sandboxes/[^/]+/ssh$"))
        {
            return method == "POST" ? "sandbox:ssh_connect" : "sandbox:get";
        }
        return "sandbox:list";
    }

    /// <summary>The idle_pause_s rule: 0 (never) to 86400 seconds.</summary>
    private static bool IdlePauseOk(JsonNode? v) =>
        v is JsonValue jv && jv.TryGetValue(out double d) && d == Math.Floor(d) && d >= 0 && d <= 86400;

    /// <summary>The names and hosts of secrets: what a read shows, never a value.</summary>
    private static JsonArray SecretsView(List<(string Name, string Value, List<string> Hosts)> secrets)
    {
        var a = new JsonArray();
        foreach ((string name, string _, List<string> hosts) in secrets)
        {
            a.Add(new JsonObject { ["name"] = name, ["hosts"] = new JsonArray(hosts.Select(h => (JsonNode?)JsonValue.Create(h)).ToArray()) });
        }
        return a;
    }

    /// <summary>
    /// At most 16, each name once; allowEmpty for PUT (where [] removes them). Its messages
    /// are fixed words: a refusal never holds a value.
    /// </summary>
    private static Reply? CheckSecrets(JsonNode? raw, bool allowEmpty, out List<(string Name, string Value, List<string> Hosts)> secrets)
    {
        secrets = new();
        if (raw is not JsonArray arr)
        {
            return ValidationError("Expected array", "secrets");
        }
        if (!allowEmpty && arr.Count == 0)
        {
            return ValidationError("secrets lists at least one secret, or is left out", "secrets");
        }
        if (arr.Count > 16)
        {
            return ValidationError("At most 16 secrets", "secrets");
        }
        var seen = new HashSet<string>();
        for (int i = 0; i < arr.Count; i++)
        {
            string at = i.ToString(CultureInfo.InvariantCulture);
            if (arr[i] is not JsonObject x || UnknownKeys(x, "name", "value", "hosts").Any())
            {
                return ValidationError("A secret is { name, value, hosts }", "secrets", at);
            }
            if (x["name"] is not JsonValue nv || !nv.TryGetValue(out string? name) || !SecretNameRe.IsMatch(name))
            {
                return ValidationError("A secret's name is an env variable name: capitals, digits and _, not starting with a digit, at most 64", "secrets", at, "name");
            }
            if (x["value"] is not JsonValue vv || !vv.TryGetValue(out string? value) || !SecretValueRe.IsMatch(value))
            {
                return ValidationError("A secret's value is 1 to 8192 printable ASCII characters (it goes into a request header)", "secrets", at, "value");
            }
            var hosts = new List<string>();
            foreach (JsonNode? h in x["hosts"] as JsonArray ?? new JsonArray())
            {
                hosts.Add(h is JsonValue hv && hv.TryGetValue(out string? hs) ? hs.Trim().ToLowerInvariant().TrimEnd('.') : "");
            }
            if (hosts.Count < 1 || hosts.Count > 16)
            {
                return ValidationError("A secret lists 1 to 16 hosts", "secrets", at, "hosts");
            }
            if (hosts.Any(h => !SecretHostRe.IsMatch(h) || AddressRe.IsMatch(h)))
            {
                return ValidationError("A secret's host is a host name such as api.anthropic.com: no wildcards", "secrets", at, "hosts");
            }
            if (!seen.Add(name))
            {
                return ValidationError("Each secret's name may be given once", "secrets", at, "name");
            }
            secrets.Add((name, value, hosts.Distinct().ToList()));
        }
        return null;
    }

    /// <summary>A terminal's body and an SSH session's body: strict, no body is fine. Null when it passes.</summary>
    private static Reply? CheckStreamBody(JsonNode? body, params string[] allowed)
    {
        if (body is null)
        {
            return null;
        }
        if (body is not JsonObject b)
        {
            return ValidationError("Expected object");
        }
        string[] unknown = UnknownKeys(b, allowed).ToArray();
        if (unknown.Length > 0)
        {
            return ValidationError("Unrecognized key(s) in object: " + string.Join(", ", unknown));
        }
        foreach (string k in new[] { "cols", "rows" })
        {
            if (b.ContainsKey(k) && (b[k] is not JsonValue v || !v.TryGetValue(out int n) || n < 1 || n > 1000))
            {
                return ValidationError(k + " is 1 to 1000", k);
            }
        }
        if (b.ContainsKey("idle_timeout_s") && (b["idle_timeout_s"] is not JsonValue t || !t.TryGetValue(out int s) || s < 60 || s > 3600))
        {
            return ValidationError("idle_timeout_s is 60 to 3600 seconds", "idle_timeout_s");
        }
        return null;
    }

    /// <summary>
    /// A session through the platform's websocket, its one-time token answered once, or a 202
    /// that says to open it again (the token is not kept for later).
    /// </summary>
    private Reply OpenStream(Ctx c, string id, string kind)
    {
        string wf = "sandbox-stream-" + kind + "-" + id + "-" + Guid.NewGuid();
        if (PendingSessions > 0)
        {
            PendingSessions--;
            return Pending(wf, "Its token is good for a minute and opens one session, so it is not kept for you: open it again in a moment (POST /v1/sandboxes/" + id + "/" + kind + " again). A suspended sandbox is woken first, which can take a minute or two.");
        }
        string token = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
        SessionTokens.Add(token);
        _openSessions.Add((id, token, kind));
        string protocol = "fake." + kind + ".v1";
        string sessionId = Guid.NewGuid().ToString();
        string url = "wss://streams.example.test/v1/sessions/" + sessionId;
        var o = new JsonObject
        {
            ["id"] = id,
            ["kind"] = "websocket",
            ["session_id"] = sessionId,
            ["url"] = url,
            ["token"] = token,
            ["protocol"] = protocol,
            ["subprotocols"] = new JsonArray { protocol, "fake.token." + token },
            ["expires_at"] = DateTimeOffset.UtcNow.AddSeconds(60).ToString("O", CultureInfo.InvariantCulture),
            ["idle_timeout_s"] = (c.Body as JsonObject)?["idle_timeout_s"]?.DeepClone() ?? 900,
        };
        if (kind == "terminal")
        {
            o["note"] = StreamTerminalNote;
        }
        else
        {
            o["user"] = "root";
            o["host_key_alias"] = id;
            o["known_hosts"] = new JsonArray { id + " ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIFakeHostKeyOfTheSandbox" };
            o["ssh"] = "ssh -a -x -o HostKeyAlias=" + id + " -o ProxyCommand=\"websocat --binary --protocol " + protocol + " -H='Authorization: Bearer " + token + "' " + url + "\" root@" + id;
            o["note"] = StreamSshNote;
        }
        var reply = Reply.Json(201, o);
        reply.Headers["Cache-Control"] = "no-store";
        return reply;
    }

    /// <summary>A change that ran past redu's wait: kept as a request, read at GET /v1/sandboxes/requests/{wf}.</summary>
    private Reply PendingChange(Ctx c, string wf, int reads, string type, FakeAnswer? failure, Func<JsonNode?> apply, string shows)
    {
        var w = new Workflow { Project = c.Who.Project, Reads = reads, Type = type, Failure = failure };
        if (failure is null)
        {
            w.OnDone = () => w.Value = apply();
        }
        _workflows[wf] = w;
        return Pending(wf, shows);
    }

    // -- a sandbox's lifecycle -------

    private JsonObject LifecycleView(Row r)
    {
        JsonObject s = r.Sb;
        return new JsonObject
        {
            ["id"] = r.Id,
            ["status"] = r.Status,
            ["idle_pause_s"] = s["idle_pause_s"]?.DeepClone(),
            ["idle_pause_changeable"] = IdlePauseChangeable,
            ["created_at"] = s["created_at"]!.DeepClone(),
            // null for a sandbox with no end, and max_expires_at null where there is no latest end
            ["expires_at"] = s["expires_at"]?.DeepClone(),
            ["max_expires_at"] = MaxExpiresAtOf(s),
            ["spend"] = s["spend"]?.DeepClone() ?? 0,
            ["max_spend"] = s["max_spend"]?.DeepClone(),
            ["spend_updated_at"] = s["spend_updated_at"]?.DeepClone(),
            ["key_spend_cap"] = null,
        };
    }

    private Reply GetLifecycle(Ctx c, string id)
    {
        if (!UuidRe.IsMatch(id))
        {
            return ValidationError("A sandbox id is a UUID (see GET /v1/sandboxes)", "id");
        }
        Row? r = LiveRow(id, c.Who.Project);
        if (r is null)
        {
            return Answer(NotFound);
        }
        if (PendingLifecycleRead > 0)
        {
            PendingLifecycleRead--;
            return Pending("sandbox-get-" + id + "-" + Guid.NewGuid(), "Ask again in a moment.");
        }
        return Reply.Json(200, LifecycleView(r));
    }

    private Reply PutLifecycle(Ctx c, string id)
    {
        if (!UuidRe.IsMatch(id))
        {
            return ValidationError("A sandbox id is a UUID (see GET /v1/sandboxes)", "id");
        }
        // a lifecycle change's body (strict): timeout_s the extend's, max_spend the create's or null, idle_pause_s
        if (c.Body is not JsonObject b)
        {
            return ValidationError("Expected object, received undefined");
        }
        string[] unknown = UnknownKeys(b, "timeout_s", "max_spend", "idle_pause_s").ToArray();
        if (unknown.Length > 0)
        {
            return ValidationError("Unrecognized key(s) in object: " + string.Join(", ", unknown));
        }
        // the finite rule only (never 0: no end is the extend's own)
        int t = 0;
        if (b.ContainsKey("timeout_s") && LifetimeIssue(b["timeout_s"], false, out t) is string lifeIssue)
        {
            return ValidationError(lifeIssue, "timeout_s");
        }
        decimal? cap = null;
        if (b["max_spend"] is JsonNode ms)
        {
            if (ms is not JsonValue mv || !mv.TryGetValue(out decimal m))
            {
                return ValidationError("Expected number", "max_spend");
            }
            if (m < 0.1m)
            {
                return ValidationError("A spend cap is at least GBP 0.10", "max_spend");
            }
            if (m > 1000)
            {
                return ValidationError("A spend cap is at most GBP 1000", "max_spend");
            }
            cap = m;
        }
        if (b.ContainsKey("idle_pause_s") && !IdlePauseOk(b["idle_pause_s"]))
        {
            return ValidationError(IdlePauseText, "idle_pause_s");
        }
        if (b.Count == 0)
        {
            return ValidationError("Send timeout_s, max_spend or both (a field left out stays as it is)");
        }
        if (b.ContainsKey("idle_pause_s") && !IdlePauseChangeable)
        {
            return Answer(IdlePauseNotChangeable);
        }
        Row? r = LiveRow(id, c.Who.Project);
        if (r is null)
        {
            return Answer(NotFound);
        }
        if (r.Deleting)
        {
            return Answer(Deleting);
        }
        // the free sandbox costs nothing, so no cap to set or lift (max_spend null included)
        if (b.ContainsKey("max_spend") && IsFree(r))
        {
            return Answer(FreeNoMaxSpend);
        }
        // its lifetime by the extend's finite rule: the free sandbox held to its own 30 days, any other to this
        // caller's account's
        Policy pol = PolicyOf(c.Who.Project, IsFree(r));
        if (b.ContainsKey("timeout_s") && LifetimeRefusal(pol, t, HasVolumes(r)) is Reply lifeRefused)
        {
            return lifeRefused;
        }
        decimal spent = r.Sb["spend"] is JsonValue sv && sv.TryGetValue(out decimal sp) ? sp : 0;
        if (cap is decimal asked && asked <= spent)
        {
            return Answer(new FakeAnswer(409, "max_spend_below_spend",
                "That max_spend (GBP " + asked.ToString(CultureInfo.InvariantCulture) + ") is not above what the sandbox has cost so far (GBP " + spent.ToString(CultureInfo.InvariantCulture) + "), so it would be deleted at once. Nothing changed.",
                "GET /v1/sandboxes/:id/lifecycle shows its spend: give a max_spend comfortably above it, or null for no cap."));
        }
        string wf = "sandbox-lifecycle-" + id; // one change per sandbox at a time
        if (_workflows.TryGetValue(wf, out Workflow? running) && running.Reads > 0)
        {
            return Answer(ChangeBusy("lifecycle_busy", "A change of this sandbox's lifecycle is already under way.", wf));
        }
        FakeAnswer? failure = NextLifecycleFailure;
        NextLifecycleFailure = null;
        JsonNode Apply()
        {
            JsonObject s = r.Sb;
            var changed = new JsonObject();
            if (b["idle_pause_s"] is JsonNode idle)
            {
                changed["idle_pause_s"] = new JsonObject { ["from"] = s["idle_pause_s"]?.DeepClone(), ["to"] = idle.DeepClone() };
                s["idle_pause_s"] = idle.DeepClone();
            }
            if (b.ContainsKey("max_spend"))
            {
                changed["max_spend"] = new JsonObject { ["from"] = s["max_spend"]?.DeepClone(), ["to"] = b["max_spend"]?.DeepClone() };
                s["max_spend"] = b["max_spend"]?.DeepClone();
            }
            if (b.ContainsKey("timeout_s") && s["expires_at"] is null)
            {
                // a sandbox with no end keeps it
                changed["expires_at"] = new JsonObject { ["from"] = null, ["to"] = null, ["capped"] = false, ["extended"] = false };
            }
            else if (b.ContainsKey("timeout_s"))
            {
                // the extend's own rule: never shorter, never past the caller's longest life from its start (none: no cut)
                DateTimeOffset began = DateTimeOffset.Parse((string)s["created_at"]!, CultureInfo.InvariantCulture);
                DateTimeOffset? most = pol.MaxLifetimeS is int life ? began.AddSeconds(life) : null;
                DateTimeOffset want = DateTimeOffset.UtcNow.AddSeconds(t);
                string from = (string)s["expires_at"]!;
                DateTimeOffset old = DateTimeOffset.Parse(from, CultureInfo.InvariantCulture);
                DateTimeOffset end = most is DateTimeOffset cut && want > cut ? cut : want;
                if (old > end)
                {
                    end = old;
                }
                s["expires_at"] = end.ToString("O", CultureInfo.InvariantCulture);
                changed["expires_at"] = new JsonObject
                {
                    ["from"] = from,
                    ["to"] = s["expires_at"]!.DeepClone(),
                    ["capped"] = most is DateTimeOffset m && want > m,
                    ["extended"] = end > old,
                };
            }
            JsonObject v = LifecycleView(r);
            v["changed"] = changed;
            return v;
        }
        if (PendingLifecycle > 0)
        {
            int reads = PendingLifecycle;
            PendingLifecycle = 0;
            return PendingChange(c, wf, reads, "lifecycle", failure, Apply, "GET /v1/sandboxes/requests/" + wf + " answers 200 with the sandbox's lifecycle once the change is made, or why it failed. Do not send another change of it meanwhile (409 lifecycle_busy).");
        }
        return failure is not null ? Answer(failure) : Reply.Json(200, Apply());
    }

    // -- the account's limits ---------------------------------

    private Reply GetLimits(Ctx c)
    {
        if (PendingLimits > 0)
        {
            PendingLimits--;
            return Pending("sandbox-limits-" + c.Who.Project + "-" + Guid.NewGuid(), "Ask again in a moment.");
        }
        List<Row> live = _rows.Values.Where(r => r.Project == c.Who.Project && !r.Deleted).ToList();
        static int Of(Row r, string k, int dflt) => r.Sb[k] is JsonValue v && v.TryGetValue(out int n) ? n : dflt;
        var used = new JsonObject
        {
            ["sandboxes"] = live.Count,
            ["vcpus"] = live.Sum(r => Of(r, "vcpus", 1)),
            ["memory_mb"] = live.Sum(r => Of(r, "memory_mb", 1024)),
            ["disk_gb"] = live.Sum(r => Of(r, "disk_gb", 10)),
        };
        var available = new JsonObject();
        foreach (string k in new[] { "sandboxes", "vcpus", "memory_mb", "disk_gb" })
        {
            available[k] = Math.Max(0, (int)LimitsOf[k]! - (int)used[k]!);
        }
        var answer = new JsonObject
        {
            ["limits"] = LimitsOf.DeepClone(),
            ["used"] = used,
            ["available"] = available,
            ["by_status"] = new JsonObject
            {
                ["starting"] = live.Count(r => r.Status == "starting"),
                ["running"] = live.Count(r => r.Status == "running"),
                ["paused"] = live.Count(r => r.Status == "paused"),
                ["suspended"] = live.Count(r => r.Status == "suspended"),
            },
            ["snapshots"] = new JsonObject { ["limit"] = SnapshotLimit, ["used"] = _snapshots.Values.Count(x => x.Project == c.Who.Project) },
            ["counted"] = "Every sandbox of your account that is starting, running, paused or suspended counts against these limits, with its vCPUs, memory and disk; a sandbox that has ended or been deleted does not. A sandbox asleep (idle_pause_s) still counts.",
            ["raise"] = "To raise a limit, write to support@redu.cloud with your account's email and the limits you need.",
        };
        if (Lifetimes)
        {
            Policy p = PolicyOf(c.Who.Project, false);
            answer["max_lifetime_s"] = p.MaxTimeoutS;
            answer["no_end"] = p.NoEnd == "yes";
            answer["free_sandbox"] = FreeSandboxView(c.Who.Project);
        }
        return Reply.Json(200, answer);
    }

    // -- ended sandboxes (a sandbox's read with state=ended) ------------

    /// <summary>A next_cursor: the last ended sandbox of a page.</summary>
    private static string EndedCursor(JsonObject s) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes((string)s["ended_at"]! + "|" + (string)s["id"]!)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private Reply ListEnded(Ctx c)
    {
        string? limitText = c.Query["limit"];
        int limit = 50;
        if (limitText is not null && (!LimitRe.IsMatch(limitText) || (limit = int.Parse(limitText, CultureInfo.InvariantCulture)) < 1 || limit > 100))
        {
            return ValidationError("limit is a whole number from 1 to 100", "limit");
        }
        // newest end first
        List<JsonObject> all = _ended.Values.Where(e => e.Project == c.Who.Project).Select(e => e.Sb)
            .OrderByDescending(x => (string)x["ended_at"]!, StringComparer.Ordinal).ThenByDescending(x => (string)x["id"]!, StringComparer.Ordinal).ToList();
        int start = 0;
        string? cursor = c.Query["cursor"];
        if (cursor is not null)
        {
            int i = all.FindIndex(x => EndedCursor(x) == cursor);
            if (i < 0)
            {
                return ValidationError("cursor is the next_cursor of the last page of GET /v1/sandboxes?state=ended", "cursor");
            }
            start = i + 1;
        }
        List<JsonObject> page = all.Skip(start).Take(limit).ToList();
        bool more = all.Count > start + limit;
        return Reply.Json(200, new JsonObject
        {
            ["sandboxes"] = new JsonArray(page.Select(x => (JsonNode?)x.DeepClone()).ToArray()),
            ["next_cursor"] = more && page.Count > 0 ? EndedCursor(page[^1]) : null,
        });
    }

    // -- templates built from container images (a template build and the routes after it) ---------------

    private static JsonObject BuildView(FakeBuild e, bool withLog)
    {
        var v = (JsonObject)e.B.DeepClone();
        // a built template is billed as a snapshot is
        decimal? perMonth = e.B["size_bytes"] is JsonValue sz && sz.TryGetValue(out long bytes) ? Math.Round(0.07m * bytes / 1073741824m, 6) : null;
        v["price"] = new JsonObject { ["currency"] = "GBP", ["per_gb_month"] = 0.07m, ["per_month"] = perMonth };
        if (withLog)
        {
            v["log"] = e.Log;
        }
        return v;
    }

    private Reply PostBuild(Ctx c)
    {
        // a template build's body (strict)
        if (c.Body is not JsonObject b)
        {
            return ValidationError("Expected object, received undefined");
        }
        string[] unknown = UnknownKeys(b, "name", "image", "vcpus", "memory_mb", "disk_gb", "registry_auth").ToArray();
        if (unknown.Length > 0)
        {
            return ValidationError("Unrecognized key(s) in object: " + string.Join(", ", unknown));
        }
        if (b["name"] is not JsonValue nv || !nv.TryGetValue(out string? name) || !BuildNameRe.IsMatch(name))
        {
            return ValidationError("name is 1 to 100 letters, digits, '.', '_' and '-', starting with a letter or a digit", "name");
        }
        if (b["image"] is not JsonValue iv || !iv.TryGetValue(out string? image) || image.Length > 512 || !ImageRe.IsMatch(image) || image.Contains("..", StringComparison.Ordinal))
        {
            return ValidationError("image is a container image reference, such as python:3.12, ghcr.io/owner/app:1.0 or one with @sha256:<digest>; registry credentials go in registry_auth, never in image", "image");
        }
        if (b.ContainsKey("vcpus") && (b["vcpus"] is not JsonValue vv || !vv.TryGetValue(out int vcpus) || vcpus < 1 || vcpus > 4))
        {
            return ValidationError("vcpus is 1 to 4", "vcpus");
        }
        if (b.ContainsKey("memory_mb") && (b["memory_mb"] is not JsonValue mv || !mv.TryGetValue(out int mem) || !new[] { 1024, 2048, 4096, 8192 }.Contains(mem)))
        {
            return ValidationError("memory_mb is one of 1024, 2048, 4096, 8192", "memory_mb");
        }
        if (b.ContainsKey("disk_gb") && (b["disk_gb"] is not JsonValue dv || !dv.TryGetValue(out int disk) || disk < 1 || disk > 10))
        {
            return ValidationError("disk_gb is 1 to 10", "disk_gb");
        }
        if (b.ContainsKey("registry_auth"))
        {
            static bool OkText(JsonNode? v) => v is JsonValue x && x.TryGetValue(out string? t) && t.Length >= 1 && t.Length <= 4096;
            if (b["registry_auth"] is not JsonObject ra || UnknownKeys(ra, "username", "password").Any() || !OkText(ra["username"]) || !OkText(ra["password"]))
            {
                return ValidationError("registry_auth.username is 1 to 4096 characters", "registry_auth");
            }
        }
        // one build at a time per account, and a name the account has once
        if (_builds.Values.Any(x => x.Project == c.Who.Project && BuildActive.Contains(x.Status)))
        {
            return Answer(TemplateBuildInProgress);
        }
        if (_privateTemplates.Values.Any(t => t.Project == c.Who.Project && t.Name == name))
        {
            return Answer(TemplateNameTaken);
        }
        FakeAnswer? failure = NextBuildFailure;
        NextBuildFailure = null;
        string project = c.Who.Project;
        JsonNode Accept()
        {
            var e = new FakeBuild
            {
                Project = project,
                B = new JsonObject
                {
                    ["id"] = Guid.NewGuid().ToString(),
                    ["name"] = name,
                    ["image"] = image,
                    ["status"] = "queued",
                    ["template_id"] = null,
                    ["digest"] = null,
                    ["error"] = null,
                    ["size_bytes"] = null,
                    ["vcpus"] = b["vcpus"]?.DeepClone(),
                    ["memory_mb"] = b["memory_mb"]?.DeepClone() ?? 1024,
                    ["disk_gb"] = b["disk_gb"]?.DeepClone(),
                    ["cancel_requested"] = false,
                    ["created_at"] = Now(),
                    ["started_at"] = null,
                    ["finished_at"] = null,
                },
            };
            _builds[e.Id] = e;
            _buildOrder.Add(e.Id);
            if (BuildsFinishAtOnce)
            {
                FinishBuild(e.Id);
            }
            return BuildView(e, false);
        }
        string wf = "sandbox-template-build-" + Guid.NewGuid();
        if (PendingBuild > 0)
        {
            int reads = PendingBuild;
            PendingBuild = 0;
            return PendingChange(c, wf, reads, "build", failure, Accept, "GET /v1/sandboxes/requests/" + wf + " answers 201 with the build once the platform has accepted it, or why it did not. GET /v1/sandboxes/templates/builds lists it then.");
        }
        return failure is not null ? Answer(failure) : Reply.Json(201, Accept());
    }

    private Reply GetBuilds(Ctx c)
    {
        // newest first
        var arr = new JsonArray();
        foreach (string id in Enumerable.Reverse(_buildOrder))
        {
            if (_builds.TryGetValue(id, out FakeBuild? e) && e.Project == c.Who.Project)
            {
                arr.Add(BuildView(e, false));
            }
        }
        return Reply.Json(200, new JsonObject { ["builds"] = arr });
    }

    private Reply GetBuild(Ctx c, string buildId)
    {
        if (!UuidRe.IsMatch(buildId))
        {
            return ValidationError("A build id is a UUID (see GET /v1/sandboxes/templates/builds)", "build_id");
        }
        return _builds.TryGetValue(buildId, out FakeBuild? e) && e.Project == c.Who.Project ? Reply.Json(200, BuildView(e, true)) : Answer(TemplateBuildNotFound);
    }

    private Reply DeleteBuild(Ctx c, string buildId)
    {
        if (!UuidRe.IsMatch(buildId))
        {
            return ValidationError("A build id is a UUID (see GET /v1/sandboxes/templates/builds)", "build_id");
        }
        if (!EmptyBody(c))
        {
            return ValidationError("Unrecognized key(s) in object");
        }
        if (!_builds.TryGetValue(buildId, out FakeBuild? e) || e.Project != c.Who.Project)
        {
            return Answer(TemplateBuildNotFound);
        }
        if (e.Status == "registering")
        {
            return Reply.Json(202, new JsonObject
            {
                ["id"] = buildId,
                ["status"] = "finishing",
                ["message"] = "The build was registering its template, which a cancel no longer stops: it will be done in a moment, and its template is billed as stored data until you delete it.",
                ["hint"] = "Read it at GET /v1/sandboxes/templates/builds/:build_id, then delete its template with DELETE /v1/sandboxes/templates/:template_id.",
            });
        }
        if (BuildActive.Contains(e.Status))
        {
            e.B["cancel_requested"] = true;
            return Reply.Json(202, new JsonObject
            {
                ["id"] = buildId,
                ["status"] = "cancelling",
                ["message"] = "The build stops at its next step and cleans up after itself; it then reads failed. Delete it again to forget it.",
            });
        }
        _builds.Remove(buildId);
        _buildOrder.Remove(buildId);
        return Reply.Json(204, null);
    }

    private Reply DeletePrivateTemplate(Ctx c, string templateId)
    {
        if (!UuidRe.IsMatch(templateId))
        {
            return ValidationError("A template id is a UUID: the template_id of one of your builds (see GET /v1/sandboxes/templates/builds)", "template_id");
        }
        if (!EmptyBody(c))
        {
            return ValidationError("Unrecognized key(s) in object");
        }
        if (!_privateTemplates.TryGetValue(templateId, out PrivateTemplate? t) || t.Project != c.Who.Project)
        {
            return Answer(PrivateTemplateNotFound);
        }
        FakeAnswer? failure = t.Snapshots.Count > 0 ? TemplateInUse with { Extra = new JsonObject { ["snapshots"] = t.Snapshots.DeepClone() } } : null;
        JsonNode? Delete()
        {
            _privateTemplates.Remove(templateId);
            JsonNode? row = Templates.FirstOrDefault(x => (string?)x!["id"] == templateId);
            if (row is not null)
            {
                Templates.Remove(row);
            }
            return null;
        }
        string wf = "sandbox-template-delete-" + templateId + "-" + Guid.NewGuid();
        if (PendingTemplateDelete > 0)
        {
            int reads = PendingTemplateDelete;
            PendingTemplateDelete = 0;
            return PendingChange(c, wf, reads, "tpldelete", failure, Delete, "GET /v1/sandboxes/requests/" + wf + " answers 204 once the template is gone, or why the delete failed.");
        }
        if (failure is not null)
        {
            return Answer(failure);
        }
        Delete();
        return Reply.Json(204, null);
    }

    // -- secrets bound to hosts ---------------------------------------------------------

    private Reply ChangeSecrets(Ctx c, string id, string method)
    {
        if (!UuidRe.IsMatch(id))
        {
            return ValidationError("A sandbox id is a UUID (see GET /v1/sandboxes)", "id");
        }
        var list = new List<(string Name, string Value, List<string> Hosts)>();
        if (method == "PUT")
        {
            if (c.Body is not JsonObject b)
            {
                return ValidationError("Required", "secrets");
            }
            string[] unknown = UnknownKeys(b, "secrets").ToArray();
            if (unknown.Length > 0)
            {
                return ValidationError("Unrecognized key(s) in object: " + string.Join(", ", unknown));
            }
            if (CheckSecrets(b["secrets"], true, out list) is Reply bad)
            {
                return bad;
            }
        }
        else if (!EmptyBody(c))
        {
            return ValidationError("Unrecognized key(s) in object");
        }
        Row? r = LiveRow(id, c.Who.Project);
        if (r is null)
        {
            return Answer(NotFound);
        }
        if (r.Deleting)
        {
            return Answer(NotRunning);
        }
        string wf = "sandbox-secrets-" + id;
        if (_workflows.TryGetValue(wf, out Workflow? running) && running.Reads > 0)
        {
            return Answer(ChangeBusy("secrets_change_busy", "A change of this sandbox's secrets is already under way.", wf));
        }
        FakeAnswer? failure = NextSecretsFailure;
        NextSecretsFailure = null;
        // the names and hosts only: a value is never answered
        JsonNode Apply()
        {
            r.Sb["secrets"] = SecretsView(list);
            return new JsonObject { ["id"] = id, ["secrets"] = r.Sb["secrets"]!.DeepClone() };
        }
        if (PendingSecrets > 0)
        {
            int reads = PendingSecrets;
            PendingSecrets = 0;
            return PendingChange(c, wf, reads, "secrets", failure, Apply, "GET /v1/sandboxes/requests/" + wf + " answers 200 with the sandbox's secrets (names and hosts) once they are changed, or why the change failed. Do not send another change of them meanwhile (409 secrets_change_busy).");
        }
        return failure is not null ? Answer(failure) : Reply.Json(200, Apply());
    }

    // -- SSH --------------------------------

    private JsonObject SshView(Row r)
    {
        string id = r.Id;
        const string hostKey = "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIFakeHostKeyOfTheSandbox";
        return new JsonObject
        {
            ["id"] = id,
            ["server"] = r.SshServer,
            ["keys"] = new JsonArray(r.SshKeys.Select(k => (JsonNode?)k.DeepClone()).ToArray()),
            ["host_keys"] = new JsonArray { new JsonObject { ["type"] = "ssh-ed25519", ["fingerprint"] = "SHA256:" + new string('H', 43), ["key"] = hostKey } },
            ["known_hosts"] = new JsonArray { id + " " + hostKey },
            ["connect"] = new JsonObject
            {
                ["user"] = "root",
                ["host_key_alias"] = id,
                ["ssh"] = "ssh -a -x " + id,
                ["ssh_config"] = "Host " + id + "\n  User root\n  HostKeyAlias " + id + "\n",
                ["note"] = SshConnectNote,
            },
        };
    }

    /// <summary>One line of a .pub file: its type, SHA256 fingerprint (as ssh-keygen -lf) and comment; null when it is not one.</summary>
    private static JsonObject? PublicKeyOf(JsonNode? line)
    {
        if (line is not JsonValue v || !v.TryGetValue(out string? text))
        {
            return null;
        }
        Match m = PublicKeyRe.Match(text.Trim());
        if (!m.Success)
        {
            return null;
        }
        byte[] blob;
        try
        {
            blob = Convert.FromBase64String(m.Groups[2].Value);
        }
        catch (FormatException)
        {
            return null;
        }
        string fp = "SHA256:" + Convert.ToBase64String(SHA256.HashData(blob)).TrimEnd('=');
        return new JsonObject { ["type"] = m.Groups[1].Value, ["fingerprint"] = fp, ["comment"] = m.Groups[3].Success ? m.Groups[3].Value : "" };
    }

    private Reply GetSsh(Ctx c, string id)
    {
        if (!UuidRe.IsMatch(id))
        {
            return ValidationError("A sandbox id is a UUID (see GET /v1/sandboxes)", "id");
        }
        Row? r = LiveRow(id, c.Who.Project);
        if (r is null)
        {
            return Answer(NotFound);
        }
        if (!Streams)
        {
            return Answer(SshUnavailable);
        }
        if (PendingSshRead > 0)
        {
            PendingSshRead--;
            return Pending("sandbox-ssh-get-" + id + "-" + Guid.NewGuid(), "Ask again in a moment.");
        }
        return Reply.Json(200, SshView(r));
    }

    private Reply ChangeSshKeys(Ctx c, string id, string method)
    {
        if (!UuidRe.IsMatch(id))
        {
            return ValidationError("A sandbox id is a UUID (see GET /v1/sandboxes)", "id");
        }
        JsonObject? add = null;
        string? remove = null;
        bool all = false;
        if (method == "POST")
        {
            // one line of a .pub file; a refusal never echoes the line
            if (c.Body is not JsonObject b)
            {
                return ValidationError("key is one public key: the one line of a .pub file", "key");
            }
            string[] unknown = UnknownKeys(b, "key").ToArray();
            if (unknown.Length > 0)
            {
                return ValidationError("Unrecognized key(s) in object: " + string.Join(", ", unknown));
            }
            add = PublicKeyOf(b["key"]);
            if (add is null)
            {
                return ValidationError("key is one public key: the one line of a .pub file, such as ssh-ed25519 AAAA... me@laptop", "key");
            }
        }
        else
        {
            // fingerprint=SHA256:... or all=true, exactly one
            if (!EmptyBody(c))
            {
                return ValidationError("Unrecognized key(s) in object");
            }
            string[] unknown = c.Query.AllKeys.Where(k => k is not ("fingerprint" or "all")).Select(k => k ?? "").ToArray();
            if (unknown.Length > 0)
            {
                return ValidationError("Unrecognized key(s) in object: " + string.Join(", ", unknown));
            }
            string? fp = c.Query["fingerprint"];
            string? a = c.Query["all"];
            if ((fp is null) == (a is null))
            {
                return ValidationError("Send fingerprint=SHA256:... to remove one key, or all=true to remove every key");
            }
            if (a is not null && a != "true")
            {
                return ValidationError("all=true removes every key", "all");
            }
            if (fp is not null)
            {
                string f = fp.Replace(' ', '+');
                if (!FingerprintRe.IsMatch(f))
                {
                    return ValidationError("fingerprint is a key's SHA256 fingerprint (SHA256: and 43 characters), as GET /v1/sandboxes/:id/ssh lists it", "fingerprint");
                }
                remove = f;
            }
            all = a == "true";
        }
        Row? r = LiveRow(id, c.Who.Project);
        if (r is null)
        {
            return Answer(NotFound);
        }
        if (r.Deleting)
        {
            return Answer(NotRunning);
        }
        if (add is not null && !Streams)
        {
            return Answer(SshUnavailable);
        }
        string wf = (all ? "sandbox-ssh-revoke-" : "sandbox-ssh-keys-") + id;
        if (!all && _workflows.TryGetValue(wf, out Workflow? running) && running.Reads > 0)
        {
            return Answer(ChangeBusy("ssh_keys_busy", "A change of this sandbox's SSH keys is already under way.", wf));
        }
        FakeAnswer? failure = NextSshFailure;
        NextSshFailure = null;
        JsonNode Apply()
        {
            if (add is not null)
            {
                if (!r.SshKeys.Any(k => (string?)k["fingerprint"] == (string?)add["fingerprint"]))
                {
                    r.SshKeys.Add(add);
                }
                r.SshServer = "running";
            }
            else if (remove is not null)
            {
                r.SshKeys.RemoveAll(k => (string?)k["fingerprint"] == remove);
                if (r.SshKeys.Count == 0)
                {
                    r.SshServer = "stopped";
                }
            }
            else
            {
                r.SshKeys.Clear();
                r.SshServer = "stopped";
                _openSessions.RemoveAll(x => x.Sandbox == id && x.Kind == "ssh");
            }
            return SshView(r);
        }
        if (PendingSshChange > 0)
        {
            int reads = PendingSshChange;
            PendingSshChange = 0;
            return PendingChange(c, wf, reads, "ssh", failure, Apply, "GET /v1/sandboxes/requests/" + wf + " answers 200 with the sandbox's SSH once its keys are changed, or why the change failed. Do not send another change of them meanwhile (409 ssh_keys_busy).");
        }
        return failure is not null ? Answer(failure) : Reply.Json(200, Apply());
    }

    private Reply PostSsh(Ctx c, string id)
    {
        if (!UuidRe.IsMatch(id))
        {
            return ValidationError("A sandbox id is a UUID (see GET /v1/sandboxes)", "id");
        }
        // idle_timeout_s 60 to 3600 (strict; no body is fine)
        if (CheckStreamBody(c.Body, "idle_timeout_s") is Reply bad)
        {
            return bad;
        }
        Row? r = LiveRow(id, c.Who.Project);
        if (r is null)
        {
            return Answer(NotFound);
        }
        if (r.Deleting)
        {
            return Answer(NotRunning);
        }
        return Streams ? OpenStream(c, id, "ssh") : Answer(SshUnavailable);
    }

    // -- egress rules (in the parts a client reaches) ----------------------------------------

    /// <summary>The policy as the API stores it (lowercase names, a bare address as a /32, ports as a number or "a-b"), or the 400.</summary>
    /// <summary>A field's path: the policy's own prefix ("egress" at a create, none as a PUT's whole body), then the rest.</summary>
    private static string[] At(bool wholeBody, params string[] rest) => wholeBody ? rest : new[] { "egress" }.Concat(rest).ToArray();

    private static Reply? EgressPolicyOf(JsonNode? e, out JsonObject? policy, bool wholeBody = false)
    {
        policy = null;
        if (e is not JsonObject o)
        {
            return ValidationError("Expected object", At(wholeBody));
        }
        string[] unknown = UnknownKeys(o, "default_action", "rules").ToArray();
        if (unknown.Length > 0)
        {
            return ValidationError("Unrecognized key(s) in object: " + string.Join(", ", unknown), At(wholeBody));
        }
        string def = o["default_action"] is JsonValue dv && dv.TryGetValue(out string? d) ? d : "";
        if (def != "allow" && def != "deny")
        {
            return ValidationError("default_action is \"allow\" or \"deny\": what happens to a connection no rule matches", At(wholeBody, "default_action"));
        }
        var rules = new JsonArray();
        if (o["rules"] is JsonNode rs)
        {
            if (rs is not JsonArray arr || arr.Count > 32)
            {
                return ValidationError("At most 32 rules", At(wholeBody, "rules"));
            }
            foreach (JsonNode? r in arr)
            {
                if (EgressRuleOf(r, out JsonObject? rule, wholeBody) is Reply bad)
                {
                    return bad;
                }
                rules.Add(rule);
            }
        }
        policy = new JsonObject { ["default_action"] = def, ["rules"] = rules };
        return null;
    }

    private static Reply? EgressRuleOf(JsonNode? r, out JsonObject? rule, bool wholeBody = false)
    {
        rule = null;
        if (r is not JsonObject o || UnknownKeys(o, "action", "hosts", "cidrs", "ports").Any())
        {
            return ValidationError("Unrecognized key(s) in object", At(wholeBody, "rules"));
        }
        string action = o["action"] is JsonValue av && av.TryGetValue(out string? a) ? a : "";
        if (action != "allow" && action != "deny")
        {
            return ValidationError("A rule's action is \"allow\" or \"deny\"", At(wholeBody, "rules", "action"));
        }
        if (!o.ContainsKey("hosts") && !o.ContainsKey("cidrs") && !o.ContainsKey("ports"))
        {
            return ValidationError("A rule matches something: give hosts, cidrs or ports", At(wholeBody, "rules"));
        }
        if (o.ContainsKey("hosts") && o.ContainsKey("cidrs"))
        {
            return ValidationError("A rule gives hosts or cidrs, not both: write two rules", At(wholeBody, "rules"));
        }
        var n = new JsonObject { ["action"] = action };
        foreach (string field in new[] { "hosts", "cidrs", "ports" })
        {
            if (!o.ContainsKey(field))
            {
                continue;
            }
            if (o[field] is not JsonArray list || list.Count == 0)
            {
                return ValidationError(field + ", when given, lists at least one", At(wholeBody, "rules", field));
            }
            var kept = new JsonArray();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (JsonNode? x in list)
            {
                JsonNode? v = field == "ports" ? PortOf(x) : field == "hosts" ? HostOf(x) : CidrOf(x);
                if (v is null)
                {
                    return ValidationError((x?.ToJsonString() ?? "null") + " is not a valid entry of " + field, At(wholeBody, "rules", field));
                }
                if (seen.Add(v.ToJsonString()))
                {
                    kept.Add(v);
                }
            }
            n[field] = kept;
        }
        rule = n;
        return null;
    }

    /// <summary>A name, lowercase and without a trailing dot: two labels at least, letters, digits and hyphens.</summary>
    private static JsonNode? HostOf(JsonNode? x)
    {
        string h = x is JsonValue v && v.TryGetValue(out string? s) ? s.Trim().ToLowerInvariant().TrimEnd('.') : "";
        return HostRe.IsMatch(h) ? JsonValue.Create(h) : null;
    }

    /// <summary>An IPv4 network: a bare address is a /32.</summary>
    private static JsonNode? CidrOf(JsonNode? x)
    {
        string c = x is JsonValue v && v.TryGetValue(out string? s) ? s.Trim() : "";
        return CidrRe.IsMatch(c) ? JsonValue.Create(c.Contains('/') ? c : c + "/32") : null;
    }

    /// <summary>A port: 1 to 65535, or a range "a-b" (a &lt;= b); "443" and "443-443" come out as 443.</summary>
    private static JsonNode? PortOf(JsonNode? x)
    {
        if (x is JsonValue nv && nv.TryGetValue(out double d))
        {
            return d == Math.Floor(d) && d >= 1 && d <= 65535 ? JsonValue.Create((int)d) : null;
        }
        Match m = PortRe.Match(x is JsonValue sv && sv.TryGetValue(out string? s) ? s : "");
        if (!m.Success)
        {
            return null;
        }
        int lo = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        int hi = m.Groups[2].Success ? int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) : lo;
        if (lo < 1 || hi > 65535 || hi < lo)
        {
            return null;
        }
        return lo == hi ? JsonValue.Create(lo) : JsonValue.Create(lo.ToString(CultureInfo.InvariantCulture) + "-" + hi.ToString(CultureInfo.InvariantCulture));
    }

    // -- the connection log --

    private Reply GetEgressLog(Ctx c, string id)
    {
        if (!UuidRe.IsMatch(id))
        {
            return ValidationError("A sandbox id is a UUID (see GET /v1/sandboxes)", "id");
        }
        foreach (string? k in c.Query.AllKeys)
        {
            if (k != "since" && k != "limit")
            {
                return ValidationError("Unrecognized key(s) in object: '" + k + "'");
            }
        }
        string sinceText = c.Query["since"] ?? "0";
        if (!SinceRe.IsMatch(sinceText))
        {
            return ValidationError("since is a whole number: 0, or the next_since of the last answer", "since");
        }
        string limitText = c.Query["limit"] ?? "200";
        if (!LimitRe.IsMatch(limitText) || int.Parse(limitText, CultureInfo.InvariantCulture) < 1 || int.Parse(limitText, CultureInfo.InvariantCulture) > 500)
        {
            return ValidationError("limit is a whole number from 1 to 500", "limit");
        }
        long since = long.Parse(sinceText, CultureInfo.InvariantCulture);
        int limit = int.Parse(limitText, CultureInfo.InvariantCulture);
        if (LiveRow(id, c.Who.Project) is null)
        {
            return Answer(NotFound);
        }
        if (PendingEgressLog > 0)
        {
            // 202 under sandbox-egress-log-<id>-<since>-<limit>, which GET /v1/sandboxes/requests does not read
            PendingEgressLog--;
            return Pending("sandbox-egress-log-" + id + "-" + since.ToString(CultureInfo.InvariantCulture) + "-" + limit.ToString(CultureInfo.InvariantCulture), "Ask again in a moment.");
        }
        // Scans at most EgressScan records after since; next_since is the last record scanned, a connection or not.
        List<(long Seq, JsonObject? Event)> recs = _logs.TryGetValue(id, out var log) ? log : new();
        var events = new JsonArray();
        long cursor = since;
        bool more = false;
        int scanned = 0;
        for (int i = 0; i < recs.Count; i++)
        {
            (long seq, JsonObject? ev) = recs[i];
            if (seq <= cursor)
            {
                continue;
            }
            if (scanned >= EgressScan)
            {
                more = true;
                break;
            }
            scanned++;
            cursor = seq;
            if (ev is not null)
            {
                events.Add(ev.DeepClone());
                if (events.Count >= limit)
                {
                    more = i < recs.Count - 1;
                    break;
                }
            }
        }
        return Reply.Json(200, new JsonObject { ["events"] = events, ["next_since"] = cursor, ["more"] = more });
    }

    // -- resize and the audit log ------------------------------------------------------------------------

    /// <summary>The sandbox at its new size, its resize and its price (a resize's 200).</summary>
    private JsonObject Resized(Row r, JsonObject b)
    {
        int vcpus = r.Sb["vcpus"] is JsonValue v0 && v0.TryGetValue(out int vc) ? vc : 1;
        int memoryMb = r.Sb["memory_mb"] is JsonValue m0 && m0.TryGetValue(out int mm) ? mm : 1024;
        var from = new JsonObject { ["vcpus"] = vcpus, ["memory_mb"] = memoryMb };
        if (b["vcpus"] is JsonValue nv && nv.TryGetValue(out int nvc))
        {
            vcpus = nvc;
        }
        if (b["memory_mb"] is JsonValue nm && nm.TryGetValue(out int nmm))
        {
            memoryMb = nmm;
        }
        r.Sb["vcpus"] = vcpus;
        r.Sb["memory_mb"] = memoryMb;
        JsonObject o = Shown(r);
        o["resize"] = new JsonObject { ["from"] = from, ["to"] = new JsonObject { ["vcpus"] = vcpus, ["memory_mb"] = memoryMb } };
        o["price"] = new JsonObject
        {
            ["currency"] = "GBP",
            ["cpu_per_vcpu_hour_busy"] = 0.038,
            ["memory_per_gb_hour"] = 0.012,
            ["included_disk_gb"] = 10,
            ["idle_per_hour"] = Math.Round(0.012 * memoryMb / 1024, 6),
            ["busy_per_hour"] = Math.Round(0.038 * vcpus + 0.012 * memoryMb / 1024, 6),
        };
        return o;
    }

    private Reply PostResize(Ctx c, string id)
    {
        // vcpus 1 to 4, memory_mb 1024 to 8192, at least one; one resize
        // at a time per sandbox (409 resize_busy)
        if (!UuidRe.IsMatch(id))
        {
            return ValidationError("A sandbox id is a UUID (see GET /v1/sandboxes)", "id");
        }
        if (c.Body is not JsonObject b)
        {
            return ValidationError("Expected object, received undefined");
        }
        string[] unknown = UnknownKeys(b, "vcpus", "memory_mb").ToArray();
        if (unknown.Length > 0)
        {
            return ValidationError("Unrecognized key(s) in object: " + string.Join(", ", unknown));
        }
        if (b.Count == 0)
        {
            return ValidationError("Send vcpus, memory_mb or both");
        }
        if (b.ContainsKey("vcpus") && (b["vcpus"] is not JsonValue vv || !vv.TryGetValue(out int vcpus) || vcpus < 1 || vcpus > 4))
        {
            return ValidationError("vcpus is 1 to 4", "vcpus");
        }
        if (b.ContainsKey("memory_mb") && (b["memory_mb"] is not JsonValue mv || !mv.TryGetValue(out int mem) || mem < 1024 || mem > 8192))
        {
            return ValidationError("memory_mb is 1024 to 8192", "memory_mb");
        }
        Row? r = LiveRow(id, c.Who.Project);
        if (r is null)
        {
            return Answer(NotFound);
        }
        if (IsFree(r))
        {
            // the free sandbox keeps its size
            return Answer(FreeNotResizable);
        }
        if (!ResizeOffered)
        {
            return Answer(ResizeNotAvailable);
        }
        // the sandbox service refuses a size outside the sandbox's own range
        if (r.Sb["resize_range"] is JsonObject rr)
        {
            int lo = (int)rr["min_memory_mb"]!;
            bool outV = b["vcpus"] is JsonValue rv && rv.TryGetValue(out int askV) && (askV < (int)rr["min_vcpus"]! || askV > (int)rr["max_vcpus"]!);
            bool outM = b["memory_mb"] is JsonValue rm && rm.TryGetValue(out int askM)
                && (askM < lo || askM > (int)rr["max_memory_mb"]! || (askM - lo) % (int)rr["memory_step_mb"]! != 0);
            if (outV || outM)
            {
                return Answer(ResizeOutOfRange);
            }
        }
        string wf = "sandbox-resize-" + id;
        if (_workflows.TryGetValue(wf, out Workflow? running) && running.Reads > 0)
        {
            return Answer(ResizeBusy);
        }
        if (PendingResize > 0)
        {
            var w = new Workflow { Project = c.Who.Project, Reads = PendingResize, Type = "resize" };
            PendingResize = 0;
            w.OnDone = () => w.Value = Resized(r, b);
            _workflows[wf] = w;
            return Pending(wf, "GET /v1/sandboxes/requests/" + wf + " answers 200 with the sandbox at its new size once it is resized, or why it failed.");
        }
        return Reply.Json(200, Resized(r, b));
    }

    /// <summary>
    /// A create's volumes, in short: 1 to 2, each {id, mount_path?, format?} strict, an
    /// id once, no snapshot. The volumes with their mount paths (default /mnt/volumes/&lt;id&gt;), or the 400 answer.
    /// </summary>
    private static Reply? VolumeRequests(JsonObject b, out List<(string Id, string MountPath)>? volumes)
    {
        volumes = null;
        if (b["volumes"] is not JsonArray arr)
        {
            return ValidationError("Expected array", "volumes");
        }
        if (arr.Count == 0)
        {
            return ValidationError("volumes lists at least one volume, or is left out", "volumes");
        }
        if (arr.Count > 2)
        {
            return ValidationError("At most 2 volumes", "volumes");
        }
        if (b.ContainsKey("snapshot"))
        {
            return ValidationError("A sandbox made from a snapshot cannot be given volumes at its create: create it from a template", "volumes");
        }
        var out_ = new List<(string Id, string MountPath)>();
        for (int i = 0; i < arr.Count; i++)
        {
            string at = i.ToString(CultureInfo.InvariantCulture);
            if (arr[i] is not JsonObject o || UnknownKeys(o, "id", "mount_path", "format").Any())
            {
                return ValidationError("Unrecognized key(s) in object", "volumes", at);
            }
            string id = o["id"] is JsonValue iv && iv.TryGetValue(out string? ids) ? ids : "";
            if (!UuidRe.IsMatch(id))
            {
                return ValidationError("Volume ID must be a valid UUID", "volumes", at, "id");
            }
            string? mount = null;
            if (o.ContainsKey("mount_path"))
            {
                if (o["mount_path"] is not JsonValue mv || !mv.TryGetValue(out mount) || !mount.StartsWith('/'))
                {
                    return ValidationError("mount_path is an absolute path", "volumes", at, "mount_path");
                }
            }
            if (o.ContainsKey("format") && (o["format"] is not JsonValue fv || !fv.TryGetValue(out bool _)))
            {
                return ValidationError("Expected boolean", "volumes", at, "format");
            }
            string lower = id.ToLowerInvariant();
            if (out_.Any(v => v.Id == lower))
            {
                return ValidationError("Each volume may be given once", "volumes", at, "id");
            }
            out_.Add((lower, mount ?? "/mnt/volumes/" + lower));
        }
        volumes = out_;
        return null;
    }

    /// <summary>The sandbox's rules replaced, and the change's answer (a change of egress rules's 200).</summary>
    private JsonObject EgressChanged(Row r, JsonObject policy)
    {
        r.Sb["egress"] = new JsonObject { ["default_action"] = policy["default_action"]!.DeepClone(), ["rules"] = policy["rules"]!.DeepClone(), ["updated_at"] = Now() };
        return new JsonObject { ["id"] = r.Id, ["egress"] = r.Sb["egress"]!.DeepClone(), ["connections_closed"] = ConnectionsClosed };
    }

    private Reply PutEgress(Ctx c, string id)
    {
        // the egress policy (the create's egress rule, the body itself), the live row (404; 409
        // sandbox_ending while it is being deleted), then the change under the sandbox's one workflow id (409
        // egress_change_busy while one runs): 200 {id, egress, connections_closed}, or 202 while it runs
        if (!UuidRe.IsMatch(id))
        {
            return ValidationError("A sandbox id is a UUID (see GET /v1/sandboxes)", "id");
        }
        if (EgressPolicyOf(c.Body, out JsonObject? policy, wholeBody: true) is Reply bad)
        {
            return bad;
        }
        Row? r = LiveRow(id, c.Who.Project);
        if (r is null)
        {
            return Answer(NotFound);
        }
        if (r.Deleting)
        {
            return Answer(EgressEnding);
        }
        string wf = "sandbox-egress-rules-" + id;
        if (_workflows.TryGetValue(wf, out Workflow? running) && running.Reads > 0)
        {
            return Answer(EgressChangeBusy);
        }
        FakeAnswer? failure = !EgressChangeOffered ? EgressChangeUnavailable : r.Status == "suspended" ? EgressSuspended : null;
        if (PendingEgress > 0)
        {
            var w = new Workflow { Project = c.Who.Project, Reads = PendingEgress, Type = "egress", Failure = failure };
            PendingEgress = 0;
            if (failure is null)
            {
                w.OnDone = () => w.Value = EgressChanged(r, policy!);
            }
            _workflows[wf] = w;
            return Pending(wf, "GET /v1/sandboxes/requests/" + wf + " answers 200 with the sandbox's egress rules once they are changed, or why the change failed.");
        }
        if (failure is not null)
        {
            return Answer(failure);
        }
        return Reply.Json(200, EgressChanged(r, policy!));
    }

    private Reply GetAuditLog(Ctx c, string id)
    {
        // the records
        // after since of the kinds asked for, at most limit, scanning at most AuditScan records, each record's own text
        // written in as it is
        if (!UuidRe.IsMatch(id))
        {
            return ValidationError("A sandbox id is a UUID (see GET /v1/sandboxes)", "id");
        }
        foreach (string? k in c.Query.AllKeys)
        {
            if (k != "since" && k != "limit" && k != "kind")
            {
                return ValidationError("Unrecognized key(s) in object: '" + k + "'");
            }
        }
        string sinceText = c.Query["since"] ?? "0";
        if (!SinceRe.IsMatch(sinceText))
        {
            return ValidationError("since is a whole number: 0, or the next_since of the last answer", "since");
        }
        string limitText = c.Query["limit"] ?? "200";
        if (!LimitRe.IsMatch(limitText) || int.Parse(limitText, CultureInfo.InvariantCulture) < 1 || int.Parse(limitText, CultureInfo.InvariantCulture) > 500)
        {
            return ValidationError("limit is a whole number from 1 to 500", "limit");
        }
        var kinds = new SortedSet<string>(StringComparer.Ordinal);
        if (c.Query["kind"] is string kindText)
        {
            foreach (string k in kindText.Split(','))
            {
                if (k.Trim().Length > 0)
                {
                    kinds.Add(k.Trim());
                }
            }
            if (kinds.Count < 1 || kinds.Count > 10 || kinds.Any(k => k.Length > 64 || !AuditKindRe.IsMatch(k)))
            {
                return ValidationError("kind is an event kind or a family of kinds (exec, exec.request, file.write, egress, proc, vm.paused), or up to 10 of them comma-separated", "kind");
            }
        }
        long since = long.Parse(sinceText, CultureInfo.InvariantCulture);
        int limit = int.Parse(limitText, CultureInfo.InvariantCulture);
        if (LiveRow(id, c.Who.Project) is null)
        {
            return Answer(NotFound);
        }
        if (PendingAuditLog > 0)
        {
            PendingAuditLog--;
            return Pending("sandbox-audit-log-" + id + "-" + since.ToString(CultureInfo.InvariantCulture) + "-" + limit.ToString(CultureInfo.InvariantCulture) + "-" +
                (kinds.Count == 0 ? "all" : "kind-" + string.Join("+", kinds)), "Ask again in a moment.");
        }
        var recs = _audit.TryGetValue(id, out var log) ? log : new();
        var parts = new List<string>();
        long cursor = since;
        bool more = false;
        int scanned = 0;
        for (int i = 0; i < recs.Count; i++)
        {
            var rec = recs[i];
            if (rec.Seq <= cursor)
            {
                continue;
            }
            if (scanned >= AuditScan)
            {
                more = true;
                break;
            }
            scanned++;
            cursor = rec.Seq;
            bool match = kinds.Count == 0 || kinds.Any(k => rec.Kind is not null && (rec.Kind == k || rec.Kind.StartsWith(k + ".", StringComparison.Ordinal)));
            if (!match)
            {
                continue;
            }
            parts.Add(rec.Text ?? rec.Withheld!.ToJsonString());
            if (parts.Count >= limit)
            {
                more = i < recs.Count - 1;
                break;
            }
        }
        string body = "{\"events\":[" + string.Join(",", parts) + "],\"next_since\":" + cursor.ToString(CultureInfo.InvariantCulture) + ",\"more\":" + (more ? "true" : "false") + "}";
        return Reply.Text(200, body, "application/json; charset=utf-8");
    }
}
