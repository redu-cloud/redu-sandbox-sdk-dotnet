# redu sandbox SDK for .NET: reference

The short version is the [README](../README.md).

A .NET client for the redu.cloud API. Version 0.1 covers sandboxes: isolated machines started from a template, for
running commands, reading and writing files, running work in the background, taking snapshots and forks, limiting
what they connect out to, building templates from container images, giving them secrets bound to hosts, and reaching
them over SSH or a terminal. It has the features and semantics of the Go, TypeScript and Python clients
(redu-sandbox-sdk-go, redu-sandbox-sdk-ts, redu-sandbox-sdk-python) and of redu-sandbox-sdk-java.

- .NET 8, `HttpClient` and `System.Text.Json` only: no other dependency.
- Every call is `async` and takes a `CancellationToken`.
- Package `Redu.Sandbox.Sdk`, namespace `Redu.Sandbox`.
- License: Apache-2.0 (see "License").
- Repository: https://github.com/redu-cloud/redu-sandbox-sdk-dotnet
- Homepage: https://redu.cloud
- Documentation: https://docs.redu.cloud/Services/sandboxes

An account that sandboxes are not open to gets `403 sandboxes_not_available` on every sandbox route;
`SandboxesEnabledAsync` tells whether they are open to yours (see "Credentials").

## Install

```sh
dotnet add package Redu.Sandbox.Sdk
```

or, in a project file, `<PackageReference Include="Redu.Sandbox.Sdk" Version="0.1.1" />`. Everything is in the
`Redu.Sandbox` namespace.

## Quick start

```csharp
using var client = new ReduClient(Environment.GetEnvironmentVariable("REDU_API_KEY")!);
Sandbox sb = await client.Sandboxes.CreateAsync(new CreateSandboxInput { Template = "ubuntu-node", TimeoutS = 600 });
try
{
    ExecOutcome run = await client.Sandboxes.ExecAsync(sb.Id, new ExecInput { Command = "node -v" });
    Console.WriteLine($"{run.ExitCode} {run.Stdout}");
}
finally
{
    await client.Sandboxes.DeleteAsync(sb.Id);
}
```

Make one `ReduClient` and reuse it for every call: it keeps its connections to the API between calls, and a client
made per call opens a new connection (a TCP and TLS handshake) each time.

## Credentials

| Option | Sent as | Notes |
|---|---|---|
| `ApiKey` | `Authorization: Bearer <key>` | The key needs `sandbox:*`, or the route's own `sandbox:<action>`. A full-access `*` key does not include sandboxes: `403 insufficient_scope`. |
| `Token`, `TokenSource` | `Authorization: Bearer <token>` | A signed-in session's access token. A source hands a fresh token to each request. |

Give one of them. With none, the client reads `REDU_API_KEY` from the environment. The base URL defaults to
`REDU_API_BASE`, else `https://console.redu.cloud`.

```csharp
var client = new ReduClient(new ReduClientOptions
{
    TokenSource = async cancellationToken => await FreshTokenAsync(cancellationToken), // your sign-in's current access token
});
```

`SandboxesEnabledAsync` tells whether sandboxes are on for the caller's account (from `GET /v1/capabilities`):

```csharp
bool on = await client.SandboxesEnabledAsync();
```

## Sandboxes

All of these are on `client.Sandboxes`, and each takes an optional `CancellationToken` last.

| Method | Route | Answer |
|---|---|---|
| `TemplatesAsync()` | `GET /v1/sandboxes/templates` | `IReadOnlyList<Template>` (name, vcpus, memory_mb, disk_gb, price) |
| `ListAsync()` | `GET /v1/sandboxes` | your live sandboxes |
| `GetAsync(id)` | `GET /v1/sandboxes/{id}` | one sandbox |
| `CreateAsync(input, options)` | `POST /v1/sandboxes` | the sandbox once it is running |
| `ExecAsync(id, input, options)` | `POST /v1/sandboxes/{id}/exec` | exit code, stdout, stderr |
| `DeleteAsync(id, options)` | `DELETE /v1/sandboxes/{id}` | returns once it is gone |
| `AddPublicNameAsync(id, input, options)` | `POST /v1/sandboxes/{id}/dns` | `PublicName` (Id, Domain, Port, Url) once it serves |
| `RemovePublicNameAsync(id, dnsId, options)` | `DELETE /v1/sandboxes/{id}/dns/{dns_id}` | returns once it no longer serves |
| `OpenTerminalAsync(id, input, options)` | `POST /v1/sandboxes/{id}/terminal` | an `IOpenedTerminal`: a `TerminalSession` over the platform's websocket (Url, Token), or the web terminal, a `Terminal` (Url, Username, Password) |
| `CloseTerminalAsync(id, options)` | `DELETE /v1/sandboxes/{id}/terminal` | `TerminalClosed`: whether a terminal was stopped, and `PlatformTerminals` |
| `GetLifecycleAsync(id)` | `GET /v1/sandboxes/{id}/lifecycle` | `SandboxLifecycle`: its idle pause, its end and its spend in one view |
| `SetLifecycleAsync(id, input, options)` | `PUT /v1/sandboxes/{id}/lifecycle` | `LifecycleChanged`: the lifecycle after the change, and `Changed` |
| `LimitsAsync()` | `GET /v1/sandboxes/limits` | `SandboxLimits`: the account's limits, what is used and what is left, how long its sandboxes may live, and its free sandbox |
| `ListEndedAsync(limit, cursor)` | `GET /v1/sandboxes?state=ended` | one `EndedSandboxPage` of the sandboxes that ended in the last 7 days, and `NextCursor` |
| `GetEndedAsync(id)` | `GET /v1/sandboxes/{id}?state=ended` | one `EndedSandbox` |
| `BuildTemplateAsync(input, options)` | `POST /v1/sandboxes/templates/builds` | the `TemplateBuild`, once accepted (`queued`) |
| `ListTemplateBuildsAsync()` | `GET /v1/sandboxes/templates/builds` | your builds, newest first |
| `GetTemplateBuildAsync(buildId)` | `GET /v1/sandboxes/templates/builds/{build_id}` | one build, with its `Log` |
| `CancelTemplateBuildAsync(buildId)` | `DELETE /v1/sandboxes/templates/builds/{build_id}` | `TemplateBuildCancel`: `cancelling`, `finishing`, `forgotten` or `pending` |
| `DeleteTemplateAsync(templateId, options)` | `DELETE /v1/sandboxes/templates/{template_id}` | returns once it is gone |
| `SetSecretsAsync(id, secrets, options)`, `RemoveSecretsAsync(id, options)` | `PUT`, `DELETE /v1/sandboxes/{id}/secrets` | `SandboxSecrets`: names and hosts, never a value |
| `GetSshAsync(id)` | `GET /v1/sandboxes/{id}/ssh` | `SandboxSsh`: its SSH server, keys, host keys and how to connect |
| `AddSshKeyAsync(id, key, options)`, `RemoveSshKeyAsync(id, fingerprint, options)`, `RemoveAllSshKeysAsync(id, options)` | `POST`, `DELETE /v1/sandboxes/{id}/ssh/keys` | the sandbox's `SandboxSsh` after the change |
| `OpenSshAsync(id, idleTimeoutS)` | `POST /v1/sandboxes/{id}/ssh` | one connection: an `SshSession` (Url, Token, KnownHosts, Ssh) |
| `ExtendAsync(id, timeoutS, options)` | `POST /v1/sandboxes/{id}/extend` | `ExtendedSandbox`: the sandbox with its new `ExpiresAt` (null: no end) |
| `PauseAsync`, `ResumeAsync`, `SuspendAsync(id, options)` | `POST /v1/sandboxes/{id}/pause`, `/resume`, `/suspend` | `SandboxStateResult` (Status, Already, From, ExpiresAt) |
| `ReadFileAsync(id, path)` | `GET /v1/sandboxes/{id}/files?path=` | the bytes of a file of at most 8 MiB |
| `ReadFileRangeAsync(id, path, offset, length)` | the same, with a `Range` | one `FileRange` (Data, Offset, Next, Size) |
| `ReadFileRangesAsync(id, path, options)`, `ReadLargeFileAsync(id, path, stream, options)` | the same, part after part | an `IAsyncEnumerable<FileRange>`, or the whole file to a `Stream` |
| `WriteFileAsync(id, path, data, options)` | `PUT /v1/sandboxes/{id}/files?path=` | `WrittenFile` (Path, Bytes) |
| `StartCommandAsync(id, input, options)` | `POST /v1/sandboxes/{id}/commands` | `StartedCommand`, running in the background |
| `ListCommandsAsync(id)` | `GET /v1/sandboxes/{id}/commands` | the running ones and the last 32 that ended |
| `GetCommandAsync(id, commandId, options)` | `GET /v1/sandboxes/{id}/commands/{command_id}` | `CommandOutput`: the command and its output past the offsets |
| `FollowCommandAsync(id, commandId, options)`, `WaitForCommandAsync(...)` | the same, until it ends | an `IAsyncEnumerable<CommandOutput>`, or `CommandEnd` with all of it |
| `StopCommandAsync(id, commandId, signal)` | `DELETE /v1/sandboxes/{id}/commands/{command_id}` | the `Command`, signalled |
| `TakeSnapshotAsync(id, name, options)` | `POST /v1/sandboxes/{id}/snapshots` | the `SandboxSnapshot` once it is taken |
| `ListSnapshotsAsync()` | `GET /v1/sandboxes/snapshots` | your snapshots, oldest first |
| `GetSnapshotAsync(snapshotId)` | `GET /v1/sandboxes/snapshots/{snapshot_id}` | one `SandboxSnapshot` |
| `DeleteSnapshotAsync(snapshotId, options)` | `DELETE /v1/sandboxes/snapshots/{snapshot_id}` | returns once it is gone |
| `ForkAsync(id, input, options)` | `POST /v1/sandboxes/{id}/fork` | the new `Sandbox`, a running copy |
| `ChangeEgressAsync(id, policy, options)` | `PUT /v1/sandboxes/{id}/egress` | `EgressChange`: its rules now, and how many connections they closed |
| `GetEgressLogAsync(id, since, limit)` | `GET /v1/sandboxes/{id}/egress/log` | one `EgressLog` page: Events, NextSince, More |
| `ReadEgressLogAsync(id, options)` | the same, page after page | an `IAsyncEnumerable<EgressEvent>` |
| `GetAuditLogAsync(id, since, limit, kinds)` | `GET /v1/sandboxes/{id}/audit` | one `AuditLog` page: Events, NextSince, More |
| `ReadAuditLogAsync(id, options)` | the same, page after page | an `IAsyncEnumerable<AuditEvent>` |
| `ResizeAsync(id, input, options)` | `POST /v1/sandboxes/{id}/resize` | `ResizedSandbox`: the sandbox at its new size, `Resize` (From, To), `Price` |
| `GetRequestAsync(workflowId)` | `GET /v1/sandboxes/requests/{workflow_id}` | one read of a request that answered 202 |
| `WaitForRequestAsync(workflowId, timeout)` | the same, until it ends | how it ended |

Every method that can answer 202 has a `Start...Async` form that does not wait and returns a `Started<T>` (the value,
or the 202's `PendingRequest`): `StartCreateAsync`, `StartAddPublicNameAsync`, `StartOpenTerminalAsync`,
`StartCloseTerminalAsync`, `StartExtendAsync`, `StartPauseAsync`, `StartResumeAsync`, `StartSuspendAsync`,
`StartTakeSnapshotAsync`, `StartForkAsync`, `StartResizeAsync`, `StartChangeEgressAsync`, `StartSetLifecycleAsync`,
`StartBuildTemplateAsync`, `StartSetSecretsAsync`, `StartRemoveSecretsAsync`, `StartAddSshKeyAsync`,
`StartRemoveSshKeyAsync`, `StartRemoveAllSshKeysAsync`, `StartOpenSshAsync`; `StartDeleteAsync`,
`StartRemovePublicNameAsync`, `StartDeleteSnapshotAsync` and `StartDeleteTemplateAsync` return the `PendingRequest`, or
null once it is done.

Extend, pause, suspend, resume, files and background commands need the redu API version that adds them (the API of
20 Nov 2026). An API from before answers them `404 not_found`. Snapshots, forks, egress rules and the connection log
need the version after it (also 20 Nov 2026): an API from before answers their routes `404 not_found`, and refuses
`Snapshot` and `Egress` in a create with `400 validation_error`. A create's size and private network, the resize and the
audit log need the version after that (20 Nov 2026, later): an API from before answers them `404 not_found` and refuses
`Vcpus`, `MemoryMb`, `DiskGb`, `NetworkId` and `Volumes` in a create. The storage prices (a template's
`StoragePerGbMonth` and `PausedOrSuspended...`, a snapshot's `Price`) need the version of the evening of 20 Nov 2026,
and `ChangeEgressAsync` and `ResizeRange` the version of 21 Nov 2026: an API from before answers `ChangeEgressAsync`
`404 not_found`, and the fields it does not send are null. A sandbox's lifecycle, the limits, ended sandboxes, templates
built from images, secrets, SSH and the terminal over the platform's websocket need the API version of 27 Nov 2026: an
API from before answers their routes `404 not_found`, and refuses `IdlePauseS` or `Secrets` in a create with
`400 validation_error`. A sandbox with no end (`TimeoutS` 0, `SandboxService.NoEnd`), the free sandbox (`Free`) and the
limits' `MaxLifetimeS`, `NoEnd` and `FreeSandbox` need the API version of 1 Dec 2026: an API from before refuses
`timeout_s` 0 and `free` with `400 validation_error`, and its limits leave the three null.

### Create

```csharp
Sandbox sb = await client.Sandboxes.CreateAsync(new CreateSandboxInput
{
    Template = "ubuntu-node",                                       // a name or id from TemplatesAsync
    Name = "build-42",                                              // optional
    TimeoutS = 3600,                                                // seconds, see "Lifetime and no end"; default 3600
    Env = new Dictionary<string, string> { ["NODE_ENV"] = "test" }, // optional
    Public = true,                                                  // optional: public names and a web terminal
    MaxSpend = 2.00m,                                               // optional, GBP: see "Spend cap"
});
```

A null value leaves its field out. `Snapshot` (a snapshot's id, see "Snapshots") takes the place of `Template`: give
exactly one of the two. `Egress` sets what the sandbox may connect out to (see "Egress rules"), `IdlePauseS` how long it
may sit idle before it is paused by itself (see "Lifecycle"), `Secrets` the secrets it may use but never read (see
"Secrets"), and `Free` whether it is the account's free sandbox (see "The free sandbox"). redu answers 201 once
the sandbox is running. When it is still being made after about 40 seconds, redu answers 202 with a `workflow_id`, and
`CreateAsync` waits for it through `GET /v1/sandboxes/requests/{workflow_id}`, reading it every 5 seconds (for at most
`WaitTimeout`, by default the longest the request can run, `SandboxService.RequestLimits`). `StartCreateAsync` hands
the 202 back instead:

```csharp
Started<Sandbox> started = await client.Sandboxes.StartCreateAsync(new CreateSandboxInput { Template = "ubuntu-node" });
Sandbox? sb = started.Value;
if (started.Pending is not null)
{
    RequestState state = await client.Sandboxes.WaitForRequestAsync(started.Pending.WorkflowId);
    sb = state.Sandbox;
}
```

The client never sends a create twice by itself: a create whose answer was lost may still be running, and a second one
makes a second sandbox (`ListAsync` shows the first one once it is ready). `CreateOptions.IdempotencyKey` lets you
repeat a create safely once the first one has answered: redu stores that answer for the key for 24 hours.

```csharp
Sandbox big = await client.Sandboxes.CreateAsync(new CreateSandboxInput { Template = "ubuntu-node", Vcpus = 2, MemoryMb = 2048, DiskGb = 8 });
Console.WriteLine($"{big.Vcpus} vCPUs, {big.MemoryMb} MB"); // 2 vCPUs, 2048 MB
```

A create from a template takes a size: `Vcpus` 1 to 4, `MemoryMb` one of 1024, 2048, 4096 and 8192
(`SandboxService.SandboxMemoryMb`), and `DiskGb`
1 to 10 (at least that much disk: a template with more keeps its own). Each one left null is the template's own
(`TemplatesAsync` lists them), and a sandbox made from a snapshot has the snapshot's size (the client refuses a size
with `Snapshot`). `400 size_unsupported` when the template cannot be made at that size. It is billed at the same price
for its size. `NetworkId` puts the sandbox on one of your private networks (`GET /v1/private_networks`): it reaches your
machines there (their own security groups decide what it may reach), all its traffic leaves through that network (one
with no router to the internet gives it no internet), and it is not public, so not with `Public = true`.
`404 network_not_found`, `409 network_unusable` (no IPv4 subnet). Every read shows `Vcpus`, `MemoryMb`, `DiskGb` and
`NetworkId`. The client checks only the types; redu checks the bounds (`400 validation_error`).

```csharp
Sandbox work = await client.Sandboxes.CreateAsync(new CreateSandboxInput
{
    Template = "ubuntu-node",
    Volumes = new List<VolumeMount> { new() { Id = "6a0e3c43-0d7e-4b8e-9b1f-2a6f5f1b9c01", MountPath = "/work" } }, // GET /v1/volumes/list
});
Console.WriteLine($"{work.Volumes[0].MountPath} {work.Volumes[0].Status}"); // /work attached
await client.Sandboxes.DeleteAsync(work.Id); // the volume is unmounted and detached, and keeps its data
```

`Volumes` attaches and mounts up to two volumes of yours (`SandboxService.VolumesMax`), from a template only (the client
refuses them with `Snapshot`): each a `VolumeMount` (`Id`; `MountPath`, by default `/mnt/volumes/<id>`; and `Format`).
`Format` (true when null) formats a volume on which no filesystem, partition table or other signature is found, so a
blank one, and one written raw, loses its data; one with a signature is mounted as it is (`Format = false`: a volume
with none fails the create instead). When the sandbox is deleted or ends, its volumes are unmounted and detached and
keep their data; a volume is never deleted with its sandbox, and it is billed as any volume. An API key needs
`volume:attach` (or `volume:*`) beside its sandbox scope. Every read shows them as `Volumes` (each a `SandboxVolume`:
`VolumeId`, `MountPath`, `Status`). A sandbox with volumes is not snapshotted, forked or suspended
(`409 sandbox_has_volumes`: pause it instead). `404 volume_not_found`, `409 volume_in_use`, `volume_not_available`,
`volumes_unavailable`, `400 volume_unsupported`, `too_many_volumes`, `502 volume_attach_failed` (no sandbox was made,
and the volumes stay available).

### Lifetime and no end

```csharp
SandboxLimits limits = await client.Sandboxes.LimitsAsync();
var input = new CreateSandboxInput { Template = "ubuntu-node" };
if (limits.NoEnd == true)
{
    input.TimeoutS = SandboxService.NoEnd; // no end: it runs until it is deleted
}
else if (limits.MaxLifetimeS is int longest)
{
    input.TimeoutS = longest;              // the longest this account may give
}
Sandbox kept = await client.Sandboxes.CreateAsync(input);
Console.WriteLine(kept.ExpiresAt ?? "no end");
await client.Sandboxes.DeleteAsync(kept.Id);
```

A sandbox is deleted by itself at its `ExpiresAt`, `TimeoutS` seconds after its create (3600 when left null), unless it
is extended (see "Extend"). A `TimeoutS` is 60 up to your account's longest life, `SandboxLimits.MaxLifetimeS` (2592000,
30 days, for an account with no card; at most 31536000, 365 days). redu checks it, not this client: it refuses a
lifetime the account may not have (`400 validation_error` on `timeout_s`). While `SandboxLimits.NoEnd` is false, a
sandbox lives at most `MaxLifetimeS` after its create, extends included.

`SandboxService.NoEnd` (0), at a create or an extend (`ExtendAsync(id, SandboxService.NoEnd)`), asks for a sandbox with
no end: it runs until you delete it, or until its `MaxSpend`, its API key's monthly cap or a suspended account ends it,
and it is billed by use as any sandbox (`IdlePauseS` still puts it to sleep). Every read shows its `ExpiresAt` and
`MaxExpiresAt` as null, which never means it has ended. It is for an account with a card, where `SandboxLimits.NoEnd`
is true (the create's other billing checks still apply), never for a sandbox with volumes, and never for the free
sandbox. A fork and a lifecycle change never take 0: extend the sandbox for that (the copy, once it runs). A sandbox
with no end keeps it, so a later extend changes nothing.

| Code | What it means |
|---|---|
| `403 no_end_needs_card` | the account has no card: give `TimeoutS` in seconds, or add a payment method |
| `403 free_sandbox_options` | the free sandbox never has no end (see "The free sandbox") |
| `503 no_end_unavailable` | no end cannot be given right now: nothing was made or changed (an existing sandbox keeps the end it had). Try again in a few minutes, or give `TimeoutS` in seconds and extend it later |
| `400 validation_error` | on `timeout_s`, with the reason: no end is not offered, the sandbox has volumes, or the ask is above your longest life |

The first and the third are `SandboxErrorCodes.NoEndNeedsCard` and `SandboxErrorCodes.NoEndUnavailable`. The client
sends `TimeoutS` as you give it and leaves these checks to redu, and a `503 no_end_unavailable` is redu's answer about
the request, so the client never reads it again as a lost one.

The platform's maintenance (an update or a planned restart of the server a sandbox runs on) pauses a sandbox with no end
for a few minutes and brings it back as it was; open connections, terminals and SSH sessions are cut. A sandbox lives
on one server with its memory and disk, so a hardware failure there can still end it: the platform then deletes it, and
it ends as `lost` (`EndReasons.Lost`, see "Limits and ended sandboxes").

### The free sandbox

```csharp
FreeSandbox? free = (await client.Sandboxes.LimitsAsync()).FreeSandbox; // null: redu does not say
if (free is not null)
{
    Console.WriteLine($"{free.Available} {free.HoursUsed} of {free.HoursPerMonth} hours used, {free.HoursLeft} left until {free.ResetsAt}");
}
```

An account with the free tier has one free sandbox: 1 vCPU and 1 GB of memory from a template, never charged, one at a
time, with 50 hours a calendar month (UTC) of running and paused time (suspended time does not count). An account with
no card has it during its 7-day trial; an account with a card has it every month, beside its paid sandboxes. When the
month's hours are used it is deleted, and a new one can be made from the 1st of the next month. `Free = true` asks for
it and `Free = false` for a paid sandbox; left null, nothing is sent, and an account with no card gets its free sandbox
while any other gets a paid one. It takes no `Snapshot`, other `Vcpus` or `MemoryMb`, `DiskGb`, `Public`, `NetworkId`,
`Volumes` or `MaxSpend`, and it never has no end: it lives at most 30 days after its create, extends included
(`FreeSandbox.MaxLifetimeS`; a longer `TimeoutS` is a `400 validation_error` on `timeout_s`). It is created through the
redu MCP only, so from this client such a create is refused `403 free_sandbox_mcp_only`; once made it is used here as
any sandbox, and every read shows `Free` true. It keeps its size, and it costs nothing, so a lifecycle change takes no
`MaxSpend` for it either. `SandboxLimits.FreeSandbox` says whether your account can have it now (`Available`, and
`Reason` when not), its hours used and left this month, and when they reset (`ResetsAt`).

| Code | What it means |
|---|---|
| `403 free_sandbox_mcp_only` | it is created through the redu MCP only |
| `403 free_sandbox_options` | the create asked for something it does not take; or `SandboxService.NoEnd` at an extend, or a `MaxSpend` in a lifecycle change |
| `403 free_sandbox_exists` | the account has its free sandbox already: use it, or delete it to make another |
| `409 free_sandbox_creating` | the account's free sandbox is being created |
| `402 free_sandbox_hours_used` | its hours for this month are used: a new one can be made from the 1st (UTC) |
| `403 free_sandbox_size` | a resize of it: it keeps its size |
| `403 free_sandbox_unavailable` | the account has no free sandbox: its setup is not complete |

These are constants in `SandboxErrorCodes`: `FreeSandboxMcpOnly`, `FreeSandboxOptions`, `FreeSandboxExists`,
`FreeSandboxCreating`, `FreeSandboxHoursUsed`, `FreeSandboxSize` and `FreeSandboxUnavailable`.

### Spend cap (`MaxSpend`)

`MaxSpend` is a cap in GBP for one sandbox (at least 0.10, at most 1000; a smaller one is refused with
`400 validation_error`). When what the sandbox has cost reaches it, the sandbox is deleted, and nothing is charged above
it. The sandbox can keep running past its cap for up to one usage interval of the sandbox service plus a minute before
it is deleted; that run is not charged. A sandbox made with one shows `Spend` (so far), `MaxSpend` and `SpendUpdatedAt`
(when the usage `Spend` comes from was read; null before the first read), so `Spend` can trail what the sandbox has
cost. Each template has a `Price`. Money is `decimal` and durations are `double`: redu answers fractions.

### Exec

```csharp
ExecOutcome run = await client.Sandboxes.ExecAsync(sb.Id, new ExecInput
{
    Argv = new[] { "node", "-e", "console.log(1 + 1)" }, // or Command = "echo hi" (run by /bin/sh -c)
    Env = new Dictionary<string, string> { ["A"] = "1" },
    Cwd = "/root",
    Stdin = "...",
    TimeoutMs = 30000, // 1000 to 30000
});
if (run.ExitCode is int code) // null when a signal ended it (run.Signal)
{
    Console.WriteLine($"{code} {run.Stdout} {run.Stderr} {run.StdoutTruncated} {run.StderrTruncated}");
}
Console.WriteLine($"{run.DurationMs} {run.IdempotencyKey} {run.Attempts}");
```

A command runs for at most 30 seconds: start longer work in the background (see "Background commands"). Stdout and
stderr are cut at 64 KiB each.

A command is not safe to run twice, so every call carries an `Idempotency-Key` (yours, or a new random one), and the
answers decide what happens next:

| Answer | Did it run? | What the client does |
|---|---|---|
| 200 | yes | returns the result |
| 202 (no result after about 40 s) | may have | sends it again with the **same** key, which never runs it twice and answers from the first run |
| no answer (lost connection, timeout, a proxy's error page) | may have | the same: sends it again with the same key |
| a 2xx whose body is not JSON (`unexpected_answer`) | may have: the request got through | the same; on the last attempt it throws with `Ran.Unknown` |
| 502 `exec_outcome_unknown` | may have | sends it once more with the same key; a second one is final (`Ran.Unknown`) |
| 502 `exec_result_lost` | yes | throws (`Ran.Yes`): check its effects before running it again |
| 503 `exec_not_started`, 429 `sandbox_busy` | no | the key keeps this answer for about a day, so with its own key the client tries once more under a new key; with your key it throws (`Ran.No`) |
| 409 `idempotency_key_reused` | no | throws: the same key was used for another command |
| any other error | no, or unknown after an earlier lost answer | throws |
| the token is canceled | unknown while a request was in flight | throws `canceled` |

At most `ExecOptions.MaxAttempts` requests (default 4) are sent per call. Every exec error carries `Ran` and
`IdempotencyKey`, so you know whether running it again is safe and under which key it was tried. To repeat a command
yourself after `Ran.Unknown`, call `ExecAsync` again with the same input and that key:

```csharp
try
{
    await client.Sandboxes.ExecAsync(sb.Id, new ExecInput { Command = "echo hi" });
}
catch (ReduException e) when (e.Ran == Ran.Unknown)
{
    await client.Sandboxes.ExecAsync(sb.Id, new ExecInput { Command = "echo hi" },
        new ExecOptions { IdempotencyKey = e.IdempotencyKey });
}
```

### Public names

A sandbox made with `Public = true` can have one public https name per port. The program must listen on
`0.0.0.0:<port>` and keep running after the command that starts it.

```csharp
await client.Sandboxes.ExecAsync(sb.Id, new ExecInput
{
    Command = "nohup node -e \"require('http').createServer((q, s) => s.end('ok')).listen(8000, '0.0.0.0')\" > /tmp/http.log 2>&1 &",
});
PublicName name = await client.Sandboxes.AddPublicNameAsync(sb.Id, new PublicNameInput { Port = 8000 });
Console.WriteLine(name.Url); // https://...redu.cloud
await client.Sandboxes.RemovePublicNameAsync(sb.Id, name.Id);
```

Without `Domain` a name is generated under redu.cloud; a domain of your own must be verified for your account first.

### Terminal

`OpenTerminalAsync` gives a root shell in the sandbox. Where the platform offers terminals over its websocket, any live
sandbox gets one, private ones included; elsewhere a sandbox made with `Public = true` gets the web terminal: a root
shell in the browser, at a public name of port 7681, behind a username and a password.

```csharp
IOpenedTerminal opened = await client.Sandboxes.OpenTerminalAsync(sb.Id, new TerminalInput { Cols = 120, Rows = 40 });
if (opened is TerminalSession session)
{
    Console.WriteLine($"{session.Url} {session.Subprotocols.Count}"); // open within 60 seconds, once, with a websocket client of your own
}
else if (opened is Terminal web)
{
    Console.WriteLine($"{web.Url} {web.Username} {web.Password}"); // the web terminal: the password is answered only now
}
TerminalClosed closed = await client.Sandboxes.CloseTerminalAsync(sb.Id);
Console.WriteLine($"{closed.Terminal} {closed.PlatformTerminals}"); // stopped, none or not_stopped; ended or not_closed
```

`IOpenedTerminal.Kind` is `websocket` or `web` (`TerminalKinds`), and `AsSession()` and `AsWeb()` give either one. A
websocket terminal (a `TerminalSession`) carries a one-time `Token`, good for 60 seconds and one session: open `Url`
offering `Subprotocols` (or with the token as a bearer token); binary messages are the terminal's input and output.
`TerminalInput` sets its `Cols` and `Rows` (1 to 1000) and `IdleTimeoutS` (60 to 3600 seconds with no byte either way);
the web terminal ignores them. When redu answers 202 (a suspended sandbox is woken first) it keeps no token for later,
so the client opens it again after the poll interval, up to 3 requests in all (`SandboxService.SessionOpenAttempts`,
then `still_pending` with status 202); `StartOpenTerminalAsync` hands the 202 back instead. `CloseTerminalAsync` ends
these too where the platform can (`PlatformTerminals` is `ended`, with `PlatformTerminalsEnded`), and says `not_closed`
where it cannot (they end when their connection closes, after their idle timeout, or when the sandbox is deleted).

Anyone with the web terminal's URL and password has the shell. redu answers the password once and keeps it nowhere:
opening the terminal again restarts it with a new password and keeps the URL. The password and the token never show in
`ToString()` of a `Terminal`, a `TerminalSession` or a `PendingRequest`, in the debugger's view of them, or in an error.
When the web terminal's open answers 202, the password comes with the 202 (whose `Kind` is `web`) and the URL with the
request's end; `OpenTerminalAsync` puts them together. If its wait ends early (`wait_timeout`), that password is lost
with it; `StartOpenTerminalAsync` hands the 202 (with the password) back instead. `CloseTerminalAsync` says what it found: `stopped`, `none` (no terminal was running), or `not_stopped`
(the sandbox is paused or not running: its name is removed, but the terminal may run again with its old password, so
close it again once the sandbox runs, or delete the sandbox). One open or close runs at a time per sandbox:
`409 terminal_busy`.

### Extend

```csharp
ExtendedSandbox x = await client.Sandboxes.ExtendAsync(sb.Id, 7200); // seconds from now, or SandboxService.NoEnd
Console.WriteLine($"{x.ExpiresAt} {x.PreviousExpiresAt} {x.Extended} {x.Capped} {x.MaxExpiresAt}");
```

The sandbox then ends `timeoutS` seconds from now, never sooner than it already would (`Extended` is false then), and,
where a longest life holds, at most that long after it was created (`Capped` is true when that cut the ask): the
platform's (`MaxExpiresAt`, null where it has none), and 30 days for an account with no card and for the free sandbox.
`SandboxService.NoEnd` takes its end away (see "Lifetime and no end"): `ExpiresAt` and `MaxExpiresAt` are then null.
Calling it again is safe, so it works as a keep-alive; leave `ExtendOptions.IdempotencyKey` null for that, since a
repeated key replays the first answer and extends nothing. A sandbox costs while it lives. `409 sandbox_deleting`,
`402 max_spend_reached` or `spend_cap_reached`, and `404 sandbox_not_found` once it has ended.

### Pause, suspend, resume

```csharp
await client.Sandboxes.PauseAsync(sb.Id);   // CPUs stop, memory kept: no CPU charge
await client.Sandboxes.SuspendAsync(sb.Id); // memory saved and freed: no memory charge
SandboxStateResult r = await client.Sandboxes.ResumeAsync(sb.Id);
Console.WriteLine($"{r.Status} {r.From}"); // running disk
```

Each returns a `SandboxStateResult`: `Status`, `Already` (it was in that state), `From` (`"disk"` after a suspend) and
`ExpiresAt`. A paused sandbox refuses commands (`409 sandbox_not_running`); a suspended one is resumed by its next
command (`ExecOutcome.Resumed`). Both are still deleted at `ExpiresAt` (unless it has no end) and still count against
your limits. A 202 is waited on. Codes: `409 sandbox_suspended` (a suspended sandbox cannot be paused), `409 sandbox_cannot_suspend` (a
command or file transfer runs in it, or it was just created: try again in a minute, or pause it),
`409 sandbox_resume_unavailable` (no room right now: it stays suspended with its memory and files),
`409 sandbox_state_busy` (another change of it is under way). No `Idempotency-Key` is ever sent with these: redu's
replay cache keys on the credential and the key, whatever the route, so a reused key would replay a pause's answer for
a resume.

A paused or suspended sandbox is billed for storage only: its memory at the storage rate. Each template's `Price` shows
it: `PausedOrSuspendedPerHour`, `PausedOrSuspendedPerMonth` (730 hours) and `StoragePerGbMonth`.

### Files

```csharp
await client.Sandboxes.WriteFileAsync(sb.Id, "/root/app/main.py", Encoding.UTF8.GetBytes("print('hi')\n"),
    new WriteFileOptions { Mode = "644" });
byte[] data = await client.Sandboxes.ReadFileAsync(sb.Id, "/root/app/main.py"); // at most 8 MiB
Console.WriteLine(Encoding.UTF8.GetString(data));
using var copy = new MemoryStream(); // any Stream: a FileStream, a hash
await client.Sandboxes.ReadLargeFileAsync(sb.Id, "/root/app/main.py", copy);
await foreach (FileRange part in client.Sandboxes.ReadFileRangesAsync(sb.Id, "/root/app/main.py"))
{
    Console.WriteLine($"{part.Offset} {part.Data.Length} {part.Size}"); // Size is -1 while the sandbox does not know it
}
```

Paths are absolute (at most 4096 characters). `ReadFileAsync` throws `413 file_too_large` for a file over 8 MiB (its
message says the size): read it with `ReadLargeFileAsync`, or part by part with `ReadFileRangesAsync` or
`ReadFileRangeAsync(id, path, offset, length)` (length 0: to the end), which follows the `Content-Range` of each answer.
`416 range_not_satisfiable` past the end, `404 file_not_found` when the sandbox has no such file. `WriteFileAsync` sends
at most `SandboxService.FileWriteMaxBytes` (12517376 bytes, 12 MiB less 64 KiB; a larger file is refused before
anything is sent), replaces a file that is there, and creates missing parent folders. Neither is sent again by the
client on a lost answer.

### Background commands

```csharp
StartedCommand cmd = await client.Sandboxes.StartCommandAsync(sb.Id, new CommandInput { Command = "npm run build", Cwd = "/root/app" });
await foreach (CommandOutput output in client.Sandboxes.FollowCommandAsync(sb.Id, cmd.Id))
{
    Console.Write(output.Stdout);
}
CommandEnd end = await client.Sandboxes.WaitForCommandAsync(sb.Id, cmd.Id); // or all of it at the end
Console.WriteLine($"{end.Command.ExitCode} {end.Stdout} {end.StdoutLost}");
await client.Sandboxes.StopCommandAsync(sb.Id, cmd.Id, Signals.Kill); // TERM by default
```

A background command runs for up to an hour (`TimeoutMs`, default and most 3600000), at most 16 at once per sandbox
(`429 sandbox_busy`). `StartCommandAsync` follows Exec's rules for a lost answer and its `Idempotency-Key` (the table
above): the same key never starts it twice, and its errors carry `Ran` and `IdempotencyKey`. `GetCommandAsync` reads
the output past `StdoutOffset` and `StderrOffset`, waiting up to `WaitMs` (20000 at most) for more; ask again from
`StdoutNext` and `StderrNext`. A read refused with `429 sandbox_busy` or with no answer is read again, up to three tries.
`FollowCommandAsync` reads again and again until the command has ended and all its output is read; the last output it
yields carries the command as it ended. `FollowOptions.Timeout` stops following with `wait_timeout` (its `Details` hold
the offsets to follow on from; the command runs on), and no read waits longer than the time left of it. The sandbox
keeps the last 1 MiB of each stream: what was written faster than it was read is counted in `StdoutLost` and
`StderrLost`. `404 command_not_found` once it is forgotten (the last 32 ended ones are kept).

### Snapshots

```csharp
SandboxSnapshot snap = await client.Sandboxes.TakeSnapshotAsync(sb.Id, "before-upgrade"); // its files, memory and running programs
Sandbox again = await client.Sandboxes.CreateAsync(new CreateSandboxInput { Snapshot = snap.Id, Name = "from-snapshot" });
IReadOnlyList<SandboxSnapshot> all = await client.Sandboxes.ListSnapshotsAsync(); // oldest first, each with its Status
await client.Sandboxes.DeleteSnapshotAsync(snap.Id); // sandboxes made from it keep running
```

A snapshot is taken of a running or paused sandbox, which pauses for about a second while it is written. It costs
storage by its size from when it is taken until it is deleted: its `Price` (a `SnapshotPrice`) has `PerGbMonth`, the
storage rate, and `PerMonth`, a month of it at its size. It is kept
until you delete it, also after the sandbox is gone, on the server the sandbox runs on: it is not a backup. A sandbox
created from it (`Snapshot` in place of `Template`) starts as the sandbox was at that moment, at its size, and its
`FromSnapshot` names the snapshot. One take runs at a time per sandbox, and your account holds a limited number of
snapshots. A 202 is waited on, as a create's.

The client never sends a take twice by itself. How a take can end (the codes are constants in `SandboxErrorCodes`):

| Answer | Was it taken? | What to do |
|---|---|---|
| 201 | yes | the `SandboxSnapshot` |
| 503 `snapshot_not_taken` | no, nothing was kept | take it again |
| 503 `snapshot_outcome_unknown` | it may have been | list the snapshots, and wait a few minutes before taking another: if it was taken, it counts against your limit, possibly without being listed |
| no answer (`network_error`), `canceled`, `wait_timeout` | it may have been, or may still be | list the snapshots before taking another (for `wait_timeout`, read the request later) |
| 409 `sandbox_busy_for_snapshot`, `snapshot_not_possible`, `snapshot_limit_reached`, `snapshot_in_progress` | no | take it between commands, resume a suspended sandbox first, delete a snapshot, or wait for the take under way |

```csharp
try
{
    await client.Sandboxes.TakeSnapshotAsync(sb.Id);
}
catch (ReduException e) when (e.Code == SandboxErrorCodes.SnapshotOutcomeUnknown)
{
    IReadOnlyList<SandboxSnapshot> maybe = await client.Sandboxes.ListSnapshotsAsync(); // it may exist: look first
    Console.WriteLine($"{maybe.Count} {e.Hint}");
}
```

A create from a snapshot answers `404 snapshot_not_found`, `409 snapshot_unavailable` (still being taken, being deleted,
or failed) or `503 snapshot_server_unavailable` (the server that keeps it cannot start a sandbox from it right now:
nothing was made). A delete answers `409 snapshot_deleting` while the snapshot is still being taken or another delete
holds it.

### Resize

```csharp
ResizedSandbox r = await client.Sandboxes.ResizeAsync(big.Id, new ResizeInput { Vcpus = 4, MemoryMb = 4096 });
Console.WriteLine($"{r.Resize!.From!.Vcpus} to {r.Resize.To!.Vcpus} vCPUs, GBP {r.Price!.BusyPerHour} an hour busy");
```

`ResizeAsync` changes a running sandbox's vCPUs (1 to 4) and memory (1024 to 8192 MB, within its template's range:
memory moves in 2 MB steps, and a shrink stops at what the sandbox can free) live: nothing restarts, and its files and
programs stay. Set either or both. It answers a `ResizedSandbox`: the sandbox at its new size, `Resize` (`From` and
`To`, each a `SandboxSize`) and `Price` at that size, which it is billed at from then on. The size is a target, not a
step, so asking again for the same size is safe. A 202 is waited on through
`GET /v1/sandboxes/requests/sandbox-resize-<id>`; `StartResizeAsync` hands it back. `409 resize_not_available`
(`SandboxErrorCodes.ResizeNotAvailable`): the template cannot be resized, nothing changed, and a new sandbox at the size
you need is the way. `409 resize_busy` carries the resize under way as its `WorkflowId`. `400 resize_out_of_range`,
`409 resize_refused` (try again in a minute), `429 resize_limit_reached`, `502 resize_failed` (nothing changed),
`resize_incomplete` and `resize_outcome_unknown` (`GetAsync` shows the size it has, which is what it is billed at).

```csharp
SandboxResizeRange? range = (await client.Sandboxes.GetAsync(big.Id)).ResizeRange; // null: see below
if (range is not null)
{
    Console.WriteLine($"{range.MinVcpus} to {range.MaxVcpus} vCPUs, up to {range.MaxMemoryMb} MB");
    Console.WriteLine(range.Allows(vcpus: 2, memoryMb: 2048) ? "inside" : "outside"); // inside
}
```

Every read shows the sandbox's own `ResizeRange` when the sandbox service reports it (a `SandboxResizeRange`: vCPUs
`MinVcpus` to `MaxVcpus`, memory `MinMemoryMb` to `MaxMemoryMb` in steps of `MemoryStepMb`), set by the size it was
created at and fixed while it lives. It is null when redu leaves it out (the service reported no range: the general
bounds apply) and when redu sends it null (the service reports that the sandbox cannot be resized).
`Allows(vcpus, memoryMb)` (either null: not asked) says whether a resize to that size is inside it; redu answers one
outside it `400 resize_out_of_range`.

### Fork

```csharp
Sandbox copy = await client.Sandboxes.ForkAsync(sb.Id, new ForkInput { Name = "try-2", TimeoutS = 600 });
Console.WriteLine($"{copy.Id} {copy.ForkedFrom}"); // a new sandbox, running; ForkedFrom is sb.Id
```

A fork is a new sandbox: a running copy of a running or paused one as it is now (its files, memory and running
programs), at its template and size, public when it is (with no public names yet, and its web terminal stopped), and
with its egress rules. The original goes on, pausing a moment while its memory is copied. Programs keep running in the
copy, so whatever they do outside now happens twice, and connections open at the moment of the copy are cut in the copy.
Its commands get only the `Env` given here, and its `MaxSpend` is its own: the original's cap is not copied. It is
billed as any sandbox and counts against your limits. Its `TimeoutS` is finite (60 up to `SandboxLimits.MaxLifetimeS`,
3600 when left null): extend the copy with `SandboxService.NoEnd` for no end. A null `ForkInput` sends `{}`: every
default. Like a create, a
fork is never sent twice by the client (`CreateOptions.IdempotencyKey` repeats one safely once it has answered), and a
202 is waited on: do not fork again meanwhile, or there will be two copies. `409 fork_not_now` (a command or a file
transfer runs in it: fork it between commands), `409 fork_unsupported`, `409 sandbox_not_running`, `503 fork_no_room` (a
copy starts on the same server as its original, which is full: try again in a few minutes).

### Egress rules

```csharp
EgressPolicy egress = EgressPolicy.DenyByDefault( // a connection no rule matches is refused
    EgressRule.AllowHosts("pypi.org", "*.pythonhosted.org").OnPorts(443),
    EgressRule.AllowCidrs("198.51.100.0/24").OnPortRange(5432, 5433));
Sandbox locked = await client.Sandboxes.CreateAsync(new CreateSandboxInput { Template = "ubuntu-node", Egress = egress });
Console.WriteLine($"{locked.Egress!.DefaultAction} {locked.Egress.Rules.Count}"); // deny 2
```

Egress rules limit the TCP connections a sandbox may open. They are set at its create and tried in order: the first that
matches decides, and the default action decides the rest. A create without them allows everything
(`Egress.AllowsAll`). A host rule matches the name a TLS or HTTP connection carries: an exact name, or `*.example.com`
for every name under it (not example.com itself). A cidr rule matches IPv4 networks (a bare address is a /32). Ports are
numbers or ranges. A rule gives hosts or cidrs, not both. At most 32 rules, 256 host names and 128 address ranges in
all, and 32 ports per rule: redu checks them and answers `400 validation_error` with the reason. Loopback, link-local and
multicast addresses are never reachable. Every read of the sandbox shows its rules (`Sandbox.Egress`, a `SandboxEgress`
with `UpdatedAt`), and a fork keeps them. A `SandboxEgress` is an `EgressPolicy`, so `Egress = locked.Egress` gives
another sandbox the same ones, and two policies are equal when they hold the same rules in the same order.

```csharp
EgressChange change = await client.Sandboxes.ChangeEgressAsync(locked.Id, EgressPolicy.DenyByDefault(
    EgressRule.AllowHosts("pypi.org", "*.pythonhosted.org", "registry.npmjs.org").OnPorts(443)));
Console.WriteLine($"{change.Egress!.Rules[0].Hosts!.Count} hosts, {change.ConnectionsClosed} connections closed");
```

`ChangeEgressAsync` replaces a running or paused sandbox's rules, live: nothing restarts, and the open connections the
new rules refuse are closed. It takes what a create's `Egress` takes, with the same rules and limits;
`EgressPolicy.AllowByDefault()` with no rules removes every rule. It returns an `EgressChange`: `Egress`, the rules now
(every read shows them from then on), and `ConnectionsClosed`. A 202 is waited on through
`GET /v1/sandboxes/requests/sandbox-egress-rules-<id>`; `StartChangeEgressAsync` hands it back. One change of a
sandbox's rules runs at a time: `409 egress_change_busy` carries the one under way as its `WorkflowId`. Sending the
same rules again is safe, but the client never sends a change twice by itself: after
`502 egress_change_outcome_unknown` (it may have been made; `GetAsync` shows the rules last confirmed) send the same
rules again yourself. `409 egress_change_unavailable` (`SandboxErrorCodes.EgressChangeUnavailable`): this platform
cannot change a running sandbox's rules yet, nothing changed, and it keeps the rules it was created with, so create a
sandbox with the rules you need. `409 egress_change_unsupported` (it started before its rules could be changed while it
runs), `egress_not_filtered`, `sandbox_suspended` (resume it first), `sandbox_changing` (a resize, a suspend or a
resume of it runs: try again in a moment), `sandbox_ending`, `sandbox_not_running`; `400 egress_rules_refused`.

### Connection log

```csharp
EgressLog page = await client.Sandboxes.GetEgressLogAsync(sb.Id, since: 0, limit: 100); // one page
long last = 0;
await foreach (EgressEvent e in client.Sandboxes.ReadEgressLogAsync(sb.Id))
{
    Console.WriteLine($"{e.Type} {e.Host} {e.Port}");
    last = e.Seq;
}
await foreach (EgressEvent e in client.Sandboxes.ReadEgressLogAsync(sb.Id, new EgressLogOptions { Since = last }))
{
    Console.WriteLine(e.Type); // only what came after
}
```

Each event has a `Type` (`EgressEventTypes`): `connect` (Host, Address, Port, Protocol), `denied` (`Rule`: the number
of the rule that denied it, or `default`), `closed` (BytesOut, BytesIn, DurationMs), `failed`, or `refused` before any
rule (`Reason`: `too_many_open`, `too_fast` or `local_address`, with `Counts`), and a `Seq` and `At`.
`GetEgressLogAsync` reads one page after `since` (0, or a page's `NextSince`), at most `limit` events (1 to 500; 0 for
redu's 200). `ReadEgressLogAsync` reads page after page while redu says more may follow: a page can come back empty with
`More` true (the records it read were a command's, not connections), and it reads on. It stops at a page that says no
more, or at a `NextSince` that does not move, so it never asks for the same page twice and never yields an event twice.
To read on later, start again from the `Seq` of the last event it yielded. A read that answers 202, gets no answer, or
is busy is read again, up to three times in all.

### Audit log

```csharp
var chain = new AuditChain();
await foreach (AuditEvent e in client.Sandboxes.ReadAuditLogAsync(big.Id))
{
    chain.Add(e); // AuditChainException where the chain breaks
}
Console.WriteLine($"{chain.Checked} records checked, {chain.WithheldCount} withheld, up to {chain.Seq}");
```

The sandbox's own event log, oldest first: each command sent to it through the API (`exec.request`, `exec.result`,
`exec.kill`), each file read or write through the API (`file.read`, `file.write`), its outbound connections
(`egress.connect`, `egress.close`, ...), the programs started and ended inside it as it reports them (`proc.exec`,
`proc.exit`), the rule decisions that refuse something (`rule.deny`), and the machine's own life (`sandbox.claim`,
`vm.paused`, `vm.resumed`, ...); never a command's env, its output or a file's content. Each `AuditEvent` is a record
exactly as the sandbox service wrote it: `Seq`, `TNs` and `MonoNs` (nanoseconds), `SandboxId`, `Source`, `Kind`,
`Trust`, `Data`, `Prev` and `H`, with `Record` (the whole record, every number as written) and `Text` (its own JSON
text). Trust `host` is written by the host from what it saw; `guest` is reported from inside the sandbox, which a
program with root there can stop or forge. A record redu cannot answer whole comes `Withheld` in its place
(`platform_detail`, `too_large` or `not_json`), with its `Seq`, `At`, `Kind`, `Source`, `Trust`, `Prev`, `H` and
`Bytes`. The answer is read by the client's own JSON reader, so a record keeps its exact text.

`AuditChain` checks the hash chain exactly as redu describes it: `seq` counts 1, 2, 3 without gaps, `prev` is the `h`
of the record before (64 zeros for seq 1), and `h` is the SHA-256 of the record without its `h`, written as Python's
`json.dumps(record, sort_keys=True, separators=(",", ":"))` writes it. `Add` throws `AuditChainException` (with `Seq`
and `Reason`: `Seq`, `Prev`, `Hash` or `Unreadable`) at the first break; a withheld record's own `h` cannot be checked,
the order across it can. `AuditChain.Verify(events)` checks a list, `new AuditChain(seq, h)` goes on from a record
checked before, and `AuditChain.Digest(text)` is the `h` of one record's text. Read from since 0 to check from the first
record. `kinds` (`AuditLogOptions.Kinds`: event kinds or families of kinds such as `exec`, `file.write` or `vm`, up to
10) leaves the other kinds out, so a page read with them is checked record by record with `AuditChain.VerifyEach`. The
chain has no key or signature: it shows a record changed or removed in the middle, not a log cut at its end or replaced
as a whole.

`GetAuditLogAsync` reads one page (`limit` 1 to 500; 0 for redu's 200); `ReadAuditLogAsync` reads on as
`ReadEgressLogAsync` does, and never asks the same page twice. At most 2 reads of your account's logs run at once:
`429 too_many_log_reads` is asked again after its Retry-After, as a 202 is. `502 event_log_unreadable`: the log cannot
be read past that since. The log is read only while the sandbox exists.

### Lifecycle

What puts a sandbox to sleep and what ends it, in one place: its idle pause, its end, and its spend against its cap.

```csharp
SandboxLifecycle l = await client.Sandboxes.GetLifecycleAsync(sb.Id);
Console.WriteLine($"{l.IdlePauseS} {l.ExpiresAt} {l.MaxExpiresAt} {l.Spend} {l.MaxSpend}");
LifecycleChanged after = await client.Sandboxes.SetLifecycleAsync(sb.Id, new LifecycleInput { IdlePauseS = 300, MaxSpend = 5m, TimeoutS = 7200 });
Console.WriteLine($"{after.Changed.IdlePauseS?.To} {after.Changed.MaxSpend?.To} {after.Changed.ExpiresAt?.Extended}");
```

`IdlePauseS` (0 to 86400 seconds; 0 never pauses it) also goes in a create or a fork (a fork without it keeps its
original's): the sandbox is paused after that long without activity, billed for its memory only, and resumes on its
next command. In `SetLifecycleAsync` a field left null stays as it is: `TimeoutS` works as `ExtendAsync` does, but
never gives no end (0 is refused: `ExtendAsync` with `SandboxService.NoEnd` does that), `MaxSpend` must be above what
it has cost so far (`409 max_spend_below_spend`), and `RemoveMaxSpend = true` removes the cap (it sends
`max_spend: null`; the free sandbox costs nothing, so it takes neither: `403 free_sandbox_options`). `GetLifecycleAsync`
shows `ExpiresAt` and `MaxExpiresAt` null for a sandbox with no end. `Changed` says what the change did (`IdlePauseS`,
`MaxSpend`, `ExpiresAt`, each with `From` and `To`). A 202 is waited on through
`GET /v1/sandboxes/requests/sandbox-lifecycle-<id>`; `StartSetLifecycleAsync`
hands it back. One change of a sandbox's lifecycle runs at a time: `409 lifecycle_busy` carries the one under way as
its `WorkflowId`. Sending the same change again is safe, but the client never sends it twice by itself. A change that
failed after its idle pause or its cap was applied says so in the error (`LifecycleChanges.AppliedOf(e)`).
`409 idle_pause_not_changeable` where the platform cannot change a living sandbox's idle pause yet,
`502 idle_pause_outcome_unknown` (send the same change again), `503 usage_not_current`.

### Limits and ended sandboxes

```csharp
SandboxLimits limits = await client.Sandboxes.LimitsAsync();
Console.WriteLine($"{limits.Available.Vcpus} vCPUs left, {limits.Used.Sandboxes} sandboxes, {limits.Snapshots.Used} of {limits.Snapshots.Limit} snapshots");
EndedSandboxPage page = await client.Sandboxes.ListEndedAsync(limit: 20);
while (true)
{
    foreach (EndedSandbox s in page.Sandboxes)
    {
        Console.WriteLine($"{s.Id} {s.EndedAt} {s.EndReason} {s.Spend}");
    }
    if (page.NextCursor is null)
    {
        break;
    }
    page = await client.Sandboxes.ListEndedAsync(limit: 20, cursor: page.NextCursor);
}
```

`LimitsAsync` answers the account's `Limits` (sandboxes, vCPUs, memory, disk), what is `Used` and `Available` now, the
counted sandboxes `ByStatus`, its `Snapshots` and redu's sentences on what counts and how to have them raised.
`MaxLifetimeS` and `NoEnd` say how long your sandboxes may live (see "Lifetime and no end"), and `FreeSandbox` shows
your free sandbox (see "The free sandbox"); each of the three is null when redu does not answer it (an API from before
1 Dec 2026, or a free sandbox that could not be read). A `FreeSandbox` has `Available` (when false, `Reason` says why: a
`FreeSandboxReason` with `Code`, `Message` and `Hint`), `Size`, `HoursPerMonth`, `HoursUsed`, `HoursLeft`, `Month`,
`ResetsAt`, `SandboxId` (the live one, or null), `Counted`, `AtLimit` and `MaxLifetimeS` (its own longest life, 30
days), each null when redu does not say it.

Ended sandboxes are the ones that ended in the last 7 days, newest end first, from redu's own record: `EndReason` is
`deleted`, `expired`, `max_spend`, `key_spend_cap`, `lost` (a sandbox with no end that a hardware failure ended; the
platform deleted it) (`EndReasons`) or null, with what each cost in all. `limit` is 1 to 100
(`SandboxService.EndedPageMaxLimit`; 0 for redu's 50). `GetEndedAsync(id)` reads one (`404 sandbox_not_found`
otherwise, a live one included). Both are reads: a 202 or a lost answer is read again.

### Templates from container images

```csharp
TemplateBuild build = await client.Sandboxes.BuildTemplateAsync(new TemplateBuildInput { Name = "my-python", Image = "python:3.12", MemoryMb = 2048 });
while (!build.HasEnded) // done or failed
{
    await Task.Delay(TimeSpan.FromSeconds(15));
    build = await client.Sandboxes.GetTemplateBuildAsync(build.Id); // with its Log
}
if (build.TemplateId is not null)
{
    Sandbox mine = await client.Sandboxes.CreateAsync(new CreateSandboxInput { Template = build.TemplateId });
    Console.WriteLine($"{mine.Id} {mine.Template}"); // my-python
    await client.Sandboxes.DeleteAsync(mine.Id);
    await client.Sandboxes.DeleteTemplateAsync(build.TemplateId); // its storage charge ends
}
```

A build is accepted (`queued`) and then goes on by itself, through pulling, unpacking, building, uploading and
registering (`TemplateBuildStatus`), to `done` (with its `TemplateId`) or `failed` (with its `Error`). `Image` is
`[registry/]repository[:tag][@sha256:digest]`, Docker Hub when no registry is named. One build runs at a time per account
(`409 template_build_in_progress`), so the client never sends one twice and sends no `Idempotency-Key`; a 202 is waited
on through `GET /v1/sandboxes/requests/sandbox-template-build-<uuid>`. `RegistryAuth` (`Username`, `Password`) is for a
private image: it is used for that one build, kept nowhere, and never shown by this client (`ToString()` hides it). A
built template is billed as stored data, as a snapshot is (its `Price`), from when its build is done until
`DeleteTemplateAsync` deletes it (`409 template_in_use` while snapshots need it: the error's `Details` name them in
`snapshots`). `CancelTemplateBuildAsync` cancels a running build (`cancelling`, or `finishing` once it is registering,
too late to stop), forgets one that ended (`forgotten`), or says `pending` (cancel it again in a moment).
`409 template_name_taken`, `template_limit_reached`, `template_builds_unavailable`; `429 template_build_rate_limited`
(not redu's rate limit: never sent again by the client); `400 template_build_refused`.

### Secrets

```csharp
Sandbox withKey = await client.Sandboxes.CreateAsync(new CreateSandboxInput
{
    Template = "ubuntu-node",
    Secrets = new List<SecretInput>
    {
        new() { Name = "OPENAI_API_KEY", Value = openAiKey, Hosts = new[] { "api.openai.com" } },
    },
});
Console.WriteLine($"{withKey.Secrets![0].Name} {withKey.Secrets[0].Hosts[0]}"); // names and hosts, never a value
await client.Sandboxes.SetSecretsAsync(withKey.Id, new List<SecretInput>()); // replaces them all, values included; empty removes them
await client.Sandboxes.RemoveSecretsAsync(withKey.Id);
```

A secret is bound to hosts: the sandbox sees a placeholder in its env variable, and the platform puts the real value
into requests to those hosts only, so code in the sandbox never reads it. Up to 16, each `Name` an env variable in
capitals (not also in `Env`), its `Value` 1 to 8192 printable ASCII characters, and 1 to 16 `Hosts` (no wildcards, no
addresses). Answers name each secret and its hosts (`Sandbox.Secrets`, `SandboxSecrets`), never its value, and this
client never shows one: `SecretInput.ToString()` hides it, and a secret refused before it is sent is named by its place
and name. A value is never shown back: it lives in the sandbox's own memory, and to keep the sandbox through the
platform's maintenance (an update or a planned restart) it is written into the sandbox's saved state on the server it
runs on, readable by the platform only, and removed when the sandbox is brought back. `SetSecretsAsync` replaces them
all, values included, so send the whole list each time. One change at a time: `409 secrets_change_busy` carries the
one under way as its `WorkflowId`; a 202 is waited on through `GET /v1/sandboxes/requests/sandbox-secrets-<id>`.
`409 secrets_unavailable`, `secrets_unsupported`, `secrets_need_egress_filtering`; `400 secrets_refused`;
`502 secrets_failed`, `secrets_outcome_unknown` (send the same list again).

### SSH

```csharp
SandboxSsh ssh = await client.Sandboxes.AddSshKeyAsync(sb.Id, publicKey); // the one line of your .pub file
Console.WriteLine(ssh.Connect!.SshConfig);                      // for ~/.ssh/config
Console.WriteLine(string.Join("\n", ssh.KnownHosts));           // for ~/.ssh/known_hosts
SshSession once = await client.Sandboxes.OpenSshAsync(sb.Id);
Console.WriteLine(once.Ssh); // a ready ssh command for one connection, within 60 seconds
await client.Sandboxes.RemoveSshKeyAsync(sb.Id, ssh.Keys[0].Fingerprint);
await client.Sandboxes.RemoveAllSshKeysAsync(sb.Id); // and the SSH server stops
```

SSH reaches any live sandbox of yours through the platform, private ones included, when its template has an SSH server
(`409 ssh_unsupported` otherwise; `409 ssh_unavailable` where the platform has no SSH). `GetSshAsync` shows its server
(`running` or `stopped`), its keys (type, fingerprint, comment), its host keys and how to connect. Adding or removing a
key needs an API key with `sandbox:ssh` (a key with it is root in the sandbox); `OpenSshAsync` needs
`sandbox:ssh_connect`. A change of keys answers the sandbox's SSH; a 202 is waited on through
`GET /v1/sandboxes/requests/sandbox-ssh-keys-<id>` (`sandbox-ssh-revoke-<id>` for every key), and `409 ssh_keys_busy`
carries the change under way as its `WorkflowId`. `OpenSshAsync` answers ONE connection: a one-time token (60 seconds,
once), the `KnownHosts` lines to pin, and `Ssh`, a ready command for that connection (it needs websocat; it holds the
token, so `ToString()` hides it); `idleTimeoutS` is 60 to 3600. It is opened again on a 202, as a websocket terminal is.
`RemoveAllSshKeysAsync` also stops the SSH server and ends the SSH sessions open through the platform.

## Errors

Every refusal or failure of a call is a `ReduException`; a wrong argument is an `ArgumentException` before anything is
sent.

```csharp
try
{
    await client.Sandboxes.GetAsync(id);
}
catch (ReduException e) when (e.Code == "sandbox_not_found")
{
    Console.WriteLine($"{e.Status} {e.Message} {e.Hint}"); // 404, and redu's own sentences
}
```

| Property | Meaning |
|---|---|
| `Status` | the HTTP status, or 0 when no answer came back |
| `Code` | redu's stable code (`quota_exceeded`, `sandbox_not_public`, ...; those of snapshots, forks, a create's size, network and volumes, a resize, the logs, a change of egress rules, a lifecycle change, template builds, secrets, SSH, a sandbox with no end and the free sandbox are constants in `SandboxErrorCodes`), or one of the client's own (`ReduErrorCodes`): `network_error`, `canceled`, `wait_timeout`, `still_pending`, `unexpected_answer` |
| `Message`, `Hint` | redu's sentences, unchanged |
| `Details` | the rest of redu's error, as a `JsonElement` (a validation error's issues, a scope error's `required_scope`, a lifecycle change's `applied`, a template's `snapshots`); never a password, a token, a secret's value or registry credentials |
| `RetryAfter` | from Retry-After |
| `WorkflowId` | when the error is how a request that answered 202 ended, or a wait for it; on `resize_busy`, `egress_change_busy`, `lifecycle_busy`, `secrets_change_busy` and `ssh_keys_busy` the change under way; on a session's `still_pending` the last request's |
| `Ran`, `IdempotencyKey` | on `ExecAsync` and `StartCommandAsync` errors (see the table above) |
| `Method`, `Path` | the request's |

A canceled `CancellationToken` ends a call with the code `canceled`, its `InnerException` the
`OperationCanceledException`: one exception type for every way a call can end early, and for an exec it still says
whether the command may have run. A `429 rate_limited` is sent again by the client after its Retry-After (up to
`MaxRateLimitRetries`, default 2): redu's rate limits answer before any route runs, so nothing was done. A break in an
audit log's chain is not an answer of redu's: `AuditChainException` is an exception of its own (see "Audit log").

## Options

```csharp
using var client = new ReduClient(new ReduClientOptions
{
    ApiKey = Environment.GetEnvironmentVariable("REDU_API_KEY"),
    BaseUrl = "https://console.redu.cloud",
    HttpClient = new HttpClient { Timeout = Timeout.InfiniteTimeSpan }, // yours is not disposed by the client
    RequestTimeout = TimeSpan.FromSeconds(120), // one HTTP request; redu holds a sandbox request up to about 40 s
    PollInterval = TimeSpan.FromSeconds(5),     // between reads of a request that answered 202
    MaxRateLimitRetries = 2,
    UserAgent = "my-agent/1.0",
});
```

`ReduClient` is safe for concurrent use; make one and keep it. An `HttpClient` you give it keeps its own `Timeout`
(100 s unless you change it), which also cuts requests.

Keep `RequestTimeout` (and your `HttpClient`'s `Timeout`) well above redu's own waits: about 40 s before a route answers
202, and up to 10 s for a read of a request that answered 202 (`GET /v1/sandboxes/requests/{workflow_id}` waits for the
request to end before it answers 202 again). The client never sends a create, a take or a fork twice by itself, and
`ReplayTests.cs` checks that the HTTP stack does not either when an answer is lost on a kept-alive connection. That
holds because each carries a body: SocketsHttpHandler sends a request with no content again by itself in that case, so
a take without a name and a fork with every default send `{}`.

## Development

With the .NET 8 SDK installed, `dotnet test` and `dotnet pack src/Redu.Sandbox.Sdk -c Release -o artifacts` work as
they are. Without it, `dotnet.sh` runs `dotnet` in the pinned image `mcr.microsoft.com/dotnet/sdk:8.0.410`, as your
user, with the NuGet cache kept on the host (`REDU_NUGET_CACHE`, default `~/.cache/redu-sandbox-sdk-dotnet/nuget`).

```sh
./dotnet.sh test
./dotnet.sh pack src/Redu.Sandbox.Sdk -c Release -o artifacts
```

The tests run against `tests/Redu.Sandbox.Sdk.Tests/FakeRedu.cs`, a local Kestrel server that answers as the redu API's
sandbox routes do (a port of redu-sandbox-sdk-go's fake). When those routes change, change the fake with them.
`ReadmeTests.cs` checks that every C# block of this reference and of the README is in `ReadmeExamples.cs`, which the tests compile and run
against the fake. `NoDashesTests.cs` fails on any em dash or en dash in the repo, and `PublishReadyTests.cs` checks the
`LICENSE`, the package's metadata, the README's install and license lines, and its wording.
`tests/Redu.Sandbox.Sdk.Tests/fixtures/audit-chain.json` holds a real audit log as the sandbox service wrote it, and
JSON texts with the hash Python's `json` module gives them, which the chain check must match.
`.github/workflows/test.yml` runs the whole suite with the .NET 8 SDK on every push and pull request.

## Releasing

`src/Redu.Sandbox.Sdk/Redu.Sandbox.Sdk.csproj` carries the NuGet metadata: `PackageId` `Redu.Sandbox.Sdk`, its version
(0.1.1, which `ReduClient.Version` repeats), the license expression `Apache-2.0`, the authors, the project and
repository URLs, and this README as the package readme. To release a version, set it in the project file and in
`ReduClient.Version`, run the tests, build the package, and push the `.nupkg` (its `.snupkg` goes with it) with an API
key of the package's owner on nuget.org:

```sh
./dotnet.sh pack src/Redu.Sandbox.Sdk -c Release -o artifacts
dotnet nuget push artifacts/Redu.Sandbox.Sdk.0.1.1.nupkg --api-key <key> --source https://api.nuget.org/v3/index.json
```

## License

Apache License 2.0 (`Apache-2.0`): see the [LICENSE](../LICENSE) file. Copyright 2026 REDU CLOUD LTD.
