using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;

namespace Redu.Sandbox;

// The bodies /v1/sandboxes takes and the options of each call. A
// null or empty value leaves its field out. The schemas are strict: a field the API does not know is refused with
// 400 validation_error.

/// <summary>
/// A volume of yours to attach and mount at a create (<see cref="CreateSandboxInput.Volumes"/>). The client checks only
/// that the id is given; what a mount path may be (absolute; not in /proc, /sys, /dev, /run, /etc, /usr, /bin, /sbin,
/// /lib, /lib64, /boot, /var, /tmp or /; no two at the same place or one inside the other) is redu's to check: 400
/// validation_error, with the field's path in the error's Details.
/// </summary>
public sealed class VolumeMount
{
    /// <summary>A volume's id (GET /v1/volumes/list).</summary>
    public string Id { get; set; } = "";

    /// <summary>Where it is mounted in the sandbox: an absolute path. Null: /mnt/volumes/&lt;id&gt;.</summary>
    public string? MountPath { get; set; }

    /// <summary>
    /// Null or true: a volume on which no filesystem, partition table or other signature is found is formatted (so a
    /// blank one, and one written raw, loses its data). False: such a volume fails the create instead. A volume with a
    /// signature is mounted as it is.
    /// </summary>
    public bool? Format { get; set; }

    internal JsonObject ToJson()
    {
        if (string.IsNullOrEmpty(Id))
        {
            throw new ArgumentException("redu: a volume to attach needs its Id (GET /v1/volumes/list)");
        }
        var o = new JsonObject { ["id"] = Id };
        if (MountPath is not null)
        {
            o["mount_path"] = MountPath;
        }
        if (Format is bool f)
        {
            o["format"] = f;
        }
        return o;
    }
}

/// <summary>The body of POST /v1/sandboxes: a create from a <see cref="Template"/> or from a <see cref="Snapshot"/>, exactly one of the two.</summary>
public sealed class CreateSandboxInput
{
    /// <summary>A template's name or id from TemplatesAsync. Required, unless <see cref="Snapshot"/> is set instead.</summary>
    public string Template { get; set; } = "";

    /// <summary>
    /// A snapshot of yours (<see cref="SandboxSnapshot.Id"/>, an available one) instead of a template: the sandbox starts
    /// with its files, memory and running programs, at its size, on the server that keeps it, and is recorded with its
    /// template. 404 snapshot_not_found, 409 snapshot_unavailable, 503 snapshot_server_unavailable. Needs the API
    /// version that adds snapshots.
    /// </summary>
    public string? Snapshot { get; set; }

    /// <summary>
    /// What the sandbox may connect out to (<see cref="EgressPolicy"/>). Null: everything is allowed. Needs the API
    /// version that adds egress rules.
    /// </summary>
    public EgressPolicy? Egress { get; set; }

    /// <summary>1 to 255 printable characters.</summary>
    public string? Name { get; set; }

    /// <summary>
    /// How long it lives before it is deleted by itself, in seconds: 60 up to your account's longest life
    /// (<see cref="SandboxLimits.MaxLifetimeS"/>: 2592000, 30 days, for an account with no card; at most 31536000, 365
    /// days), 3600 when left out; ExtendAsync keeps it longer. 0 (<see cref="SandboxService.NoEnd"/>) asks for a sandbox
    /// with no end, which runs until it is deleted: only where <see cref="SandboxLimits.NoEnd"/> is true (an account
    /// with a card), never with <see cref="Volumes"/>, and never for the free sandbox. The client sends it as given:
    /// redu checks it (403 no_end_needs_card, 403 free_sandbox_options, a 400 validation_error on timeout_s, 503
    /// no_end_unavailable).
    /// </summary>
    public int? TimeoutS { get; set; }

    /// <summary>Up to 64 variables, 32 KiB in all; names are letters, digits and _, not starting with a digit.</summary>
    public IDictionary<string, string>? Env { get; set; }

    /// <summary>Puts it on the account's own network, so that it can have public names and a web terminal.</summary>
    public bool? Public { get; set; }

    /// <summary>
    /// A spend cap for this sandbox in GBP (at least 0.10, at most 1000): when what it has cost reaches it, the sandbox
    /// is deleted, and nothing is charged above it. Needs the API version that adds spend caps.
    /// </summary>
    public decimal? MaxSpend { get; set; }

    /// <summary>
    /// Its vCPUs: 1 to 4. Null: the template's own. A size is for a create from a template only (a sandbox made from a
    /// snapshot has the snapshot's size). 400 size_unsupported when the template cannot be made at that size. Every read
    /// shows the sandbox's size.
    /// </summary>
    public int? Vcpus { get; set; }

    /// <summary>Its memory: one of 1024, 2048, 4096 and 8192 MB (<see cref="SandboxService.SandboxMemoryMb"/>). Null: the template's own.</summary>
    public int? MemoryMb { get; set; }

    /// <summary>Its disk: 1 to 10 GB, at least that much (a template with more keeps its own). Null: the template's own.</summary>
    public int? DiskGb { get; set; }

    /// <summary>
    /// One of your private networks (GET /v1/private_networks): the sandbox reaches your machines there (their own
    /// security groups decide what it may reach), all its traffic leaves through that network, and it is not public (not
    /// with <see cref="Public"/> true). 404 network_not_found, 409 network_unusable (no IPv4 subnet).
    /// </summary>
    public string? NetworkId { get; set; }

    /// <summary>
    /// Up to <see cref="SandboxService.VolumesMax"/> (2) volumes of yours to attach and mount, from a template only. When
    /// the sandbox is deleted or ends they are unmounted and detached and keep their data. An API key needs volume:attach
    /// (or volume:*) beside its sandbox scope. 404 volume_not_found, 409 volume_in_use, volume_not_available,
    /// volumes_unavailable, 400 volume_unsupported, too_many_volumes, 502 volume_attach_failed (no sandbox was made).
    /// Every read shows them (<see cref="Sandbox.Volumes"/>); a sandbox with volumes is not snapshotted, forked or
    /// suspended (409 sandbox_has_volumes).
    /// </summary>
    public IList<VolumeMount>? Volumes { get; set; }

    /// <summary>
    /// Seconds without activity (no command, file transfer or connection) before the sandbox is paused by itself: 0 to
    /// 86400, 0 never pauses it. A paused sandbox is billed for its memory only, and resumes on its next command. Null:
    /// the platform's own. From a template or a snapshot.
    /// </summary>
    public int? IdlePauseS { get; set; }

    /// <summary>
    /// Secrets bound to hosts: up to 16, each an env variable name, a value and the hosts it may be sent to. The sandbox
    /// sees a placeholder in that variable, and the platform puts the real value into requests to those hosts only, so
    /// code in the sandbox never reads it. A value is never shown back, by redu or by this client: it lives in the
    /// sandbox's own memory, and to keep the sandbox through the platform's maintenance (an update or a planned restart)
    /// it is written into the sandbox's saved state on the server it runs on, readable by the platform only, and removed
    /// when the sandbox is brought back. A name may not also be in <see cref="Env"/>. Null or empty: none.
    /// </summary>
    public IList<SecretInput>? Secrets { get; set; }

    /// <summary>
    /// True asks for the account's free sandbox, false for a paid sandbox; null sends nothing, and then an account with
    /// no card gets its free sandbox and any other account a paid one. The free sandbox is 1 vCPU and 1 GB of memory from
    /// a template, never charged, one at a time, with 50 hours a calendar month (UTC) of running and paused time. It is
    /// created through the redu MCP only (403 free_sandbox_mcp_only from this client), takes no Snapshot, other size,
    /// DiskGb, Public, NetworkId, Volumes, MaxSpend or TimeoutS 0 (403 free_sandbox_options), never has no end, and lives
    /// at most 30 days after its create. Once made it is used as any sandbox, and its reads say
    /// <see cref="Sandbox.Free"/>.
    /// </summary>
    public bool? Free { get; set; }

    internal JsonObject ToJson()
    {
        if (!string.IsNullOrEmpty(Snapshot) && (Vcpus is not null || MemoryMb is not null || DiskGb is not null))
        {
            throw new ArgumentException("redu: a sandbox made from a snapshot has the snapshot's size: leave out Vcpus, MemoryMb and DiskGb");
        }
        if (NetworkId is { Length: 0 })
        {
            throw new ArgumentException("redu: NetworkId is a private network's id (GET /v1/private_networks)");
        }
        if (NetworkId is not null && Public == true)
        {
            throw new ArgumentException("redu: give Public or NetworkId, not both");
        }
        if (!string.IsNullOrEmpty(Snapshot) && Volumes is not null)
        {
            throw new ArgumentException("redu: a sandbox made from a snapshot cannot be given volumes at its create: create it from a template");
        }
        JsonArray? secrets = Secrets is { Count: > 0 } ? SecretInput.ListJson(Secrets, "Secrets") : null;
        JsonArray? volumes = null;
        if (Volumes is not null)
        {
            volumes = new JsonArray();
            foreach (VolumeMount? vm in Volumes)
            {
                volumes.Add((vm ?? throw new ArgumentException("redu: a volume to attach cannot be null")).ToJson());
            }
        }
        var o = string.IsNullOrEmpty(Snapshot) ? new JsonObject { ["template"] = Template } : new JsonObject { ["snapshot"] = Snapshot };
        if (!string.IsNullOrEmpty(Name))
        {
            o["name"] = Name;
        }
        if (TimeoutS is int t)
        {
            o["timeout_s"] = t;
        }
        if (Env is { Count: > 0 })
        {
            o["env"] = EnvJson(Env);
        }
        if (Public is bool p)
        {
            o["public"] = p;
        }
        if (MaxSpend is decimal m)
        {
            o["max_spend"] = m;
        }
        if (Egress is not null)
        {
            o["egress"] = Egress.ToJson();
        }
        if (Vcpus is int v)
        {
            o["vcpus"] = v;
        }
        if (MemoryMb is int mem)
        {
            o["memory_mb"] = mem;
        }
        if (DiskGb is int disk)
        {
            o["disk_gb"] = disk;
        }
        if (NetworkId is not null)
        {
            o["network_id"] = NetworkId;
        }
        if (volumes is not null)
        {
            o["volumes"] = volumes;
        }
        if (IdlePauseS is int idle)
        {
            o["idle_pause_s"] = idle;
        }
        if (secrets is not null)
        {
            o["secrets"] = secrets;
        }
        if (Free is bool free)
        {
            o["free"] = free;
        }
        return o;
    }

    internal static JsonObject EnvJson(IEnumerable<KeyValuePair<string, string>> env)
    {
        var e = new JsonObject();
        foreach (KeyValuePair<string, string> kv in env)
        {
            e[kv.Key] = kv.Value;
        }
        return e;
    }
}

/// <summary>The body of POST /v1/sandboxes/{id}/exec: exactly one of <see cref="Argv"/> and <see cref="Command"/>.</summary>
public sealed class ExecInput
{
    /// <summary>A program and its arguments, passed unchanged: 1 to 64 items, the first not empty.</summary>
    public IList<string>? Argv { get; set; }

    /// <summary>A command line, run by /bin/sh -c: up to 16384 characters.</summary>
    public string? Command { get; set; }

    /// <summary>Variables for the command.</summary>
    public IDictionary<string, string>? Env { get; set; }

    /// <summary>The folder it runs in.</summary>
    public string? Cwd { get; set; }

    /// <summary>Sent to its standard input, at most 64 KiB. Empty sends none.</summary>
    public string? Stdin { get; set; }

    /// <summary>1000 to 30000, 30000 when left out. A command never runs longer: start long work in the background.</summary>
    public int? TimeoutMs { get; set; }

    internal JsonObject ToJson() => CommandJson(Argv, Command, Env, Cwd, Stdin, TimeoutMs);

    internal static JsonObject CommandJson(IList<string>? argv, string? command, IDictionary<string, string>? env, string? cwd, string? stdin, int? timeoutMs)
    {
        bool hasArgv = argv is { Count: > 0 };
        bool hasCommand = !string.IsNullOrEmpty(command);
        if (hasArgv == hasCommand)
        {
            throw new ArgumentException("redu: give exactly one of Argv (a program and its arguments) and Command (a shell command line)");
        }
        var o = new JsonObject();
        if (hasArgv)
        {
            var a = new JsonArray();
            foreach (string s in argv!)
            {
                a.Add(s);
            }
            o["argv"] = a;
        }
        else
        {
            o["command"] = command;
        }
        if (env is { Count: > 0 })
        {
            o["env"] = CreateSandboxInput.EnvJson(env);
        }
        if (!string.IsNullOrEmpty(cwd))
        {
            o["cwd"] = cwd;
        }
        if (!string.IsNullOrEmpty(stdin))
        {
            o["stdin"] = stdin;
        }
        if (timeoutMs is int t)
        {
            o["timeout_ms"] = t;
        }
        return o;
    }
}

/// <summary>The body of POST /v1/sandboxes/{id}/commands: a command started in the background. Exactly one of Argv and Command.</summary>
public sealed class CommandInput
{
    /// <summary>A program and its arguments, passed unchanged.</summary>
    public IList<string>? Argv { get; set; }

    /// <summary>A command line, run by /bin/sh -c.</summary>
    public string? Command { get; set; }

    /// <summary>Variables for the command.</summary>
    public IDictionary<string, string>? Env { get; set; }

    /// <summary>The folder it runs in.</summary>
    public string? Cwd { get; set; }

    /// <summary>Sent to its standard input, at most 64 KiB. Empty sends none.</summary>
    public string? Stdin { get; set; }

    /// <summary>Stops it after this long: at most 3600000 (an hour), which is the default when left out.</summary>
    public int? TimeoutMs { get; set; }

    internal JsonObject ToJson() => ExecInput.CommandJson(Argv, Command, Env, Cwd, Stdin, TimeoutMs);
}

/// <summary>The body of POST /v1/sandboxes/{id}/dns.</summary>
public sealed class PublicNameInput
{
    /// <summary>1 to 65535: the port in the sandbox the name forwards plain HTTP (and WebSockets) to.</summary>
    public int Port { get; set; }

    /// <summary>A domain you verified for your account. Null: a name is generated under redu.cloud.</summary>
    public string? Domain { get; set; }

    internal JsonObject ToJson()
    {
        var o = new JsonObject { ["port"] = Port };
        if (!string.IsNullOrEmpty(Domain))
        {
            o["domain"] = Domain;
        }
        return o;
    }
}

/// <summary>How a request that redu has not finished within its wait (about 40 s, a 202) is waited on.</summary>
public class WaitOptions
{
    /// <summary>How long to wait for a 202's request to end. Null: the longest the request can run (<see cref="SandboxService.RequestLimits"/>).</summary>
    public TimeSpan? WaitTimeout { get; set; }
}

/// <summary>The options of CreateAsync, AddPublicNameAsync, TakeSnapshotAsync and ForkAsync.</summary>
public sealed class CreateOptions : WaitOptions
{
    /// <summary>
    /// Sent as Idempotency-Key. redu stores the first 2xx answer (201, or its 202 with the workflow id) under the key and
    /// the credential for 24 hours, so repeating the call with the same key AFTER it answered gets that answer again
    /// instead of a second sandbox (or name, snapshot or copy). A repeat while the first is still waiting for its answer
    /// is not covered. This client never repeats a create, a take or a fork by itself.
    /// </summary>
    public string? IdempotencyKey { get; set; }
}

/// <summary>
/// The body of POST /v1/sandboxes/{id}/fork. Every field is optional: a fork takes its template, size and placement from
/// its original, and is public when the original is.
/// </summary>
public sealed class ForkInput
{
    /// <summary>1 to 255 printable characters.</summary>
    public string? Name { get; set; }

    /// <summary>
    /// How long the copy lives, in seconds: 60 up to your account's longest life (<see cref="SandboxLimits.MaxLifetimeS"/>),
    /// 3600 when left out. Never 0: a fork takes no "no end"; extend the copy with <see cref="SandboxService.NoEnd"/> once
    /// it runs. redu checks it.
    /// </summary>
    public int? TimeoutS { get; set; }

    /// <summary>The environment of the copy's commands: they get only these (the original's is not copied).</summary>
    public IDictionary<string, string>? Env { get; set; }

    /// <summary>The copy's own spend cap in GBP (0.10 to 1000): the original's cap is not copied.</summary>
    public decimal? MaxSpend { get; set; }

    /// <summary>The copy's own idle pause, 0 to 86400 seconds (0 never pauses it). Null: the copy keeps the original's.</summary>
    public int? IdlePauseS { get; set; }

    /// <summary>The body: {} when no field is set, which the route takes as every default.</summary>
    internal JsonObject ToJson()
    {
        var o = new JsonObject();
        if (!string.IsNullOrEmpty(Name))
        {
            o["name"] = Name;
        }
        if (TimeoutS is int t)
        {
            o["timeout_s"] = t;
        }
        if (Env is { Count: > 0 })
        {
            o["env"] = CreateSandboxInput.EnvJson(Env);
        }
        if (MaxSpend is decimal m)
        {
            o["max_spend"] = m;
        }
        if (IdlePauseS is int idle)
        {
            o["idle_pause_s"] = idle;
        }
        return o;
    }
}

/// <summary>
/// The size a running sandbox should have (ResizeAsync): its vCPUs, its memory, or both. A target, not a step, so asking
/// again for the same size is safe.
/// </summary>
public sealed class ResizeInput
{
    /// <summary>1 to 4.</summary>
    public int? Vcpus { get; set; }

    /// <summary>
    /// 1024 to 8192 MB, within the range the sandbox's template allows: memory moves in 2 MB steps, and a shrink stops at
    /// what the sandbox can free.
    /// </summary>
    public int? MemoryMb { get; set; }

    internal JsonObject ToJson()
    {
        if (Vcpus is null && MemoryMb is null)
        {
            throw new ArgumentException("redu: a resize needs Vcpus, MemoryMb or both");
        }
        var o = new JsonObject();
        if (Vcpus is int v)
        {
            o["vcpus"] = v;
        }
        if (MemoryMb is int m)
        {
            o["memory_mb"] = m;
        }
        return o;
    }
}

/// <summary>The options of ReadAuditLogAsync.</summary>
public sealed class AuditLogOptions
{
    /// <summary>Where to start: 0, or the Seq of the last event read (or a page's NextSince).</summary>
    public long Since { get; set; }

    /// <summary>At most this many events per request: 1 to 500. 0: redu's default, 200.</summary>
    public int Limit { get; set; }

    /// <summary>
    /// Only these kinds: each an event kind or a family of kinds ("exec", "exec.request", "file", "file.write",
    /// "egress", "proc", "rule", "vm"), up to 10. Null or empty: every kind. A page read with kinds leaves the other
    /// kinds out, so only each record's own h can be checked (<see cref="AuditChain.VerifyEach"/>).
    /// </summary>
    public IReadOnlyList<string>? Kinds { get; set; }
}

/// <summary>The options of ReadEgressLogAsync.</summary>
public sealed class EgressLogOptions
{
    /// <summary>Where to start: 0, or the Seq of the last event read (or a page's NextSince).</summary>
    public long Since { get; set; }

    /// <summary>At most this many events per request: 1 to 500. 0: redu's default, 200.</summary>
    public int Limit { get; set; }
}

/// <summary>The options of ExtendAsync.</summary>
public sealed class ExtendOptions : WaitOptions
{
    /// <summary>
    /// Sent as Idempotency-Key. Leave it null for a keep-alive: redu replays the first answer to a repeated key for 24
    /// hours, so an extend repeated under one key extends nothing. Extending again without a key is always safe.
    /// </summary>
    public string? IdempotencyKey { get; set; }
}

/// <summary>The options of ExecAsync and StartCommandAsync.</summary>
public sealed class ExecOptions
{
    /// <summary>
    /// The command's Idempotency-Key. Null: a new random key per call. redu binds the key to the first command started
    /// with it in the account for about a day, and answers a repeat from that command without running it again. With
    /// a key of your own, a failure that ran nothing (exec_not_started, sandbox_busy) is thrown to you, since that key
    /// keeps that answer for about a day; with the default key the client tries once more under a new key.
    /// </summary>
    public string? IdempotencyKey { get; set; }

    /// <summary>How many requests one call may send in all (repeats after a lost answer included). 0: 4.</summary>
    public int MaxAttempts { get; set; }
}

/// <summary>The options of GetCommandAsync.</summary>
public sealed class GetCommandOptions
{
    /// <summary>The bytes of stdout already read: the answer holds what follows. Give the last answer's StdoutNext.</summary>
    public long StdoutOffset { get; set; }

    /// <summary>The bytes of stderr already read. Give the last answer's StderrNext.</summary>
    public long StderrOffset { get; set; }

    /// <summary>0 to 20000: how long redu waits for output past the offsets, or the command's end.</summary>
    public int WaitMs { get; set; }
}

/// <summary>The options of FollowCommandAsync and WaitForCommandAsync.</summary>
public sealed class FollowOptions
{
    /// <summary>Where to start reading stdout.</summary>
    public long StdoutOffset { get; set; }

    /// <summary>Where to start reading stderr.</summary>
    public long StderrOffset { get; set; }

    /// <summary>How long each read waits for output: 1 to 20000. 0: 20000.</summary>
    public int WaitMs { get; set; }

    /// <summary>Stops following with wait_timeout while the command runs on. Null: until it ends (or the token ends).</summary>
    public TimeSpan? Timeout { get; set; }
}

/// <summary>The options of ReadFileRangesAsync and ReadLargeFileAsync.</summary>
public sealed class FileReadOptions
{
    /// <summary>Where to start. Default 0.</summary>
    public long Offset { get; set; }

    /// <summary>How many bytes to ask for in each part. 0, or more than 8 MiB: 8 MiB.</summary>
    public long ChunkBytes { get; set; }
}

/// <summary>The options of WriteFileAsync.</summary>
public sealed class WriteFileOptions
{
    /// <summary>Its permission bits, 3 or 4 octal digits ("644", "0755"). Null: the sandbox's own.</summary>
    public string? Mode { get; set; }
}

/// <summary>
/// The body of PUT /v1/sandboxes/{id}/lifecycle (SetLifecycleAsync): at least one field. A field left null stays as it
/// is, and is left out of the body (the schema is strict). redu checks the bounds.
/// </summary>
public sealed class LifecycleInput
{
    /// <summary>
    /// It then lives this many seconds from now, as ExtendAsync does: never less than it already would, 60 up to your
    /// account's longest life (<see cref="SandboxLimits.MaxLifetimeS"/>). Never 0: ExtendAsync with
    /// <see cref="SandboxService.NoEnd"/> takes a sandbox's end away. A sandbox with no end keeps it.
    /// </summary>
    public int? TimeoutS { get; set; }

    /// <summary>
    /// A new spend cap in GBP (0.10 to 1000), above what it has cost so far (409 max_spend_below_spend otherwise). To
    /// remove the cap, set <see cref="RemoveMaxSpend"/> instead. The free sandbox costs nothing and takes neither (403
    /// free_sandbox_options).
    /// </summary>
    public decimal? MaxSpend { get; set; }

    /// <summary>True: its spend cap is removed (sent as "max_spend": null). Not with <see cref="MaxSpend"/>.</summary>
    public bool RemoveMaxSpend { get; set; }

    /// <summary>
    /// A new idle pause: 0 to 86400 seconds without activity before it is paused by itself. 0 never pauses it, and wakes
    /// a sandbox that is asleep for idleness. 409 idle_pause_not_changeable where the platform cannot change it yet.
    /// </summary>
    public int? IdlePauseS { get; set; }

    internal JsonObject ToJson()
    {
        if (MaxSpend is not null && RemoveMaxSpend)
        {
            throw new ArgumentException("redu: give MaxSpend or RemoveMaxSpend, not both");
        }
        if (TimeoutS is null && MaxSpend is null && !RemoveMaxSpend && IdlePauseS is null)
        {
            throw new ArgumentException("redu: a lifecycle change needs TimeoutS, MaxSpend, RemoveMaxSpend or IdlePauseS");
        }
        var o = new JsonObject();
        if (TimeoutS is int t)
        {
            o["timeout_s"] = t;
        }
        if (RemoveMaxSpend)
        {
            o["max_spend"] = null;
        }
        else if (MaxSpend is decimal m)
        {
            o["max_spend"] = m;
        }
        if (IdlePauseS is int idle)
        {
            o["idle_pause_s"] = idle;
        }
        return o;
    }
}

/// <summary>
/// One secret bound to hosts (<see cref="CreateSandboxInput.Secrets"/>, SetSecretsAsync): the env variable it is placed
/// in, its value, and the hosts it may be sent to. ToString and the debugger never show the value, and no error of this
/// client holds it: a secret refused before it is sent is named by its place and name.
/// </summary>
[DebuggerDisplay("SecretInput {Name}")]
public sealed class SecretInput
{
    /// <summary>The env variable it is placed in: capitals, digits and _, not starting with a digit, at most 64.</summary>
    public string Name { get; set; } = "";

    /// <summary>1 to 8192 printable ASCII characters. Never shown by this client.</summary>
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    public string Value { get; set; } = "";

    /// <summary>1 to 16 host names it may be sent to, such as api.anthropic.com: no wildcards, no addresses.</summary>
    public IList<string> Hosts { get; set; } = new List<string>();

    /// <summary>Its name and hosts; the value is hidden.</summary>
    public override string ToString() =>
        $"SecretInput {{ Name = {Name}, Value = {(string.IsNullOrEmpty(Value) ? "" : "(hidden)")}, Hosts = [{string.Join(", ", Hosts ?? Array.Empty<string>())}] }}";

    /// <summary>
    /// A list of secrets as a body takes it: each one's name, value and hosts. The client checks only that each is given;
    /// redu checks the rules (400 validation_error, whose message never holds a value). A refusal here names the secret
    /// by its place and name, never its value.
    /// </summary>
    internal static JsonArray ListJson(IEnumerable<SecretInput?>? secrets, string what)
    {
        if (secrets is null)
        {
            throw new ArgumentNullException(what, "redu: " + what + " is a list of SecretInput (an empty one removes them all)");
        }
        var a = new JsonArray();
        int i = 0;
        foreach (SecretInput? x in secrets)
        {
            string at = what + "[" + i.ToString(CultureInfo.InvariantCulture) + "]";
            if (x is null)
            {
                throw new ArgumentException("redu: " + at + " is null", what);
            }
            string which = string.IsNullOrEmpty(x.Name) ? at : at + " (" + x.Name + ")";
            if (string.IsNullOrEmpty(x.Name))
            {
                throw new ArgumentException("redu: " + which + " needs a Name", what);
            }
            if (x.Value is null)
            {
                throw new ArgumentException("redu: " + which + " needs a Value", what);
            }
            if (x.Hosts is null || x.Hosts.Any(h => h is null))
            {
                throw new ArgumentException("redu: " + which + " needs a list of host names", what);
            }
            a.Add(new JsonObject
            {
                ["name"] = x.Name,
                ["value"] = x.Value,
                ["hosts"] = new JsonArray(x.Hosts.Select(h => (JsonNode?)JsonValue.Create(h)).ToArray()),
            });
            i++;
        }
        return a;
    }
}

/// <summary>
/// The credentials of a private image's registry (<see cref="TemplateBuildInput.RegistryAuth"/>): used for one build,
/// never stored, logged or answered by redu, and never shown by this client.
/// </summary>
[DebuggerDisplay("RegistryAuth {Username}")]
public sealed class RegistryAuth
{
    /// <summary>The registry's username, 1 to 4096 characters.</summary>
    public string Username { get; set; } = "";

    /// <summary>A password, or an access token where the registry takes one: 1 to 4096 characters. Never shown by this client.</summary>
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    public string Password { get; set; } = "";

    /// <summary>The username; the password is hidden.</summary>
    public override string ToString() => $"RegistryAuth {{ Username = {Username}, Password = {(string.IsNullOrEmpty(Password) ? "" : "(hidden)")} }}";
}

/// <summary>
/// The body of POST /v1/sandboxes/templates/builds (BuildTemplateAsync): a private template built from a container
/// image. The schema is strict: a null field is left out, and redu checks the bounds. ToString never shows the registry
/// credentials.
/// </summary>
public sealed class TemplateBuildInput
{
    /// <summary>
    /// The template's name: 1 to 100 letters, digits, '.', '_' and '-', starting with a letter or a digit, once per
    /// account (409 template_name_taken).
    /// </summary>
    public string Name { get; set; } = "";

    /// <summary>
    /// The container image: [registry/]repository[:tag][@sha256:digest], Docker Hub when no registry is named, such as
    /// python:3.12 or ghcr.io/owner/app:1.0. Never credentials in it: they go in <see cref="RegistryAuth"/>.
    /// </summary>
    public string Image { get; set; } = "";

    /// <summary>Its sandboxes' default vCPUs, 1 to 4.</summary>
    public int? Vcpus { get; set; }

    /// <summary>Its sandboxes' default memory: one of <see cref="SandboxService.SandboxMemoryMb"/> (1024 when null).</summary>
    public int? MemoryMb { get; set; }

    /// <summary>Its sandboxes' default disk, 1 to 10 GB; it must hold what the image unpacks to.</summary>
    public int? DiskGb { get; set; }

    /// <summary>For a private image only: its registry's credentials, used for this one build.</summary>
    public RegistryAuth? RegistryAuth { get; set; }

    /// <summary>The fields; the registry's password is hidden.</summary>
    public override string ToString() =>
        $"TemplateBuildInput {{ Name = {Name}, Image = {Image}, Vcpus = {Vcpus}, MemoryMb = {MemoryMb}, DiskGb = {DiskGb}, RegistryAuth = {RegistryAuth} }}";

    internal JsonObject ToJson()
    {
        if (string.IsNullOrEmpty(Name) || string.IsNullOrEmpty(Image))
        {
            throw new ArgumentException("redu: a template build needs a Name and an Image");
        }
        var o = new JsonObject { ["name"] = Name, ["image"] = Image };
        if (Vcpus is int v)
        {
            o["vcpus"] = v;
        }
        if (MemoryMb is int m)
        {
            o["memory_mb"] = m;
        }
        if (DiskGb is int d)
        {
            o["disk_gb"] = d;
        }
        if (RegistryAuth is RegistryAuth ra)
        {
            if (ra.Username is null || ra.Password is null)
            {
                throw new ArgumentException("redu: RegistryAuth needs a Username and a Password");
            }
            o["registry_auth"] = new JsonObject { ["username"] = ra.Username, ["password"] = ra.Password };
        }
        return o;
    }
}

/// <summary>
/// The body of POST /v1/sandboxes/{id}/terminal (OpenTerminalAsync): a terminal over the platform's websocket takes its
/// size and how long it may sit idle; the web terminal ignores them. Every field null sends no body.
/// </summary>
public sealed class TerminalInput
{
    /// <summary>1 to 1000; 80 when null.</summary>
    public int? Cols { get; set; }

    /// <summary>1 to 1000; 24 when null.</summary>
    public int? Rows { get; set; }

    /// <summary>60 to 3600 seconds with no byte either way before it closes; the platform's own when null.</summary>
    public int? IdleTimeoutS { get; set; }

    /// <summary>The body, or null when no field is set (the route takes no body as every default).</summary>
    internal JsonObject? ToJson()
    {
        var o = new JsonObject();
        if (Cols is int c)
        {
            o["cols"] = c;
        }
        if (Rows is int r)
        {
            o["rows"] = r;
        }
        if (IdleTimeoutS is int t)
        {
            o["idle_timeout_s"] = t;
        }
        return o.Count == 0 ? null : o;
    }
}
