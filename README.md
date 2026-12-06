# redu sandbox SDK for .NET

Start isolated sandboxes on [redu.cloud](https://redu.cloud) and run commands in them: files, background commands,
pause and resume, snapshots and forks. .NET 8. `HttpClient` and `System.Text.Json` only: no other dependency. Every
call is `async` and takes a `CancellationToken`.

```sh
dotnet add package Redu.Sandbox.Sdk
```

or, in a project file, `<PackageReference Include="Redu.Sandbox.Sdk" Version="0.1.1" />`. Everything is in the
`Redu.Sandbox` namespace.

## Quick start

```csharp
using var client = new ReduClient(); // reads REDU_API_KEY
Sandbox sb = await client.Sandboxes.CreateAsync(new CreateSandboxInput { Template = "ubuntu-node" });
try
{
    ExecOutcome run = await client.Sandboxes.ExecAsync(sb.Id, new ExecInput { Command = "echo hello" });
    Console.WriteLine($"{run.ExitCode} {run.Stdout}");

    await client.Sandboxes.WriteFileAsync(sb.Id, "/tmp/note.txt", Encoding.UTF8.GetBytes("hi"));
    Console.WriteLine(Encoding.UTF8.GetString(await client.Sandboxes.ReadFileAsync(sb.Id, "/tmp/note.txt")));
}
finally
{
    await client.Sandboxes.DeleteAsync(sb.Id);
}
```

## API key

Create a key in the redu console with the scope `sandbox:*` (or just the `sandbox:<action>` scopes you need) and set
`REDU_API_KEY`, or pass `new ReduClient(apiKey)`. A full-access `*` key does not include sandboxes. An account that
sandboxes are not open to gets `403 sandboxes_not_available`.

## What it covers

| Area | Methods |
|---|---|
| Sandboxes | `CreateAsync`, `GetAsync`, `ListAsync`, `DeleteAsync`, `TemplatesAsync`, `LimitsAsync`, `ExtendAsync`, `ResizeAsync` |
| Commands | `ExecAsync` (waits for the result), `StartCommandAsync`, `FollowCommandAsync`, `WaitForCommandAsync`, `StopCommandAsync` |
| Files | `WriteFileAsync`, `ReadFileAsync`, `ReadFileRangeAsync`, `ReadLargeFileAsync` |
| Pause and resume | `PauseAsync`, `ResumeAsync`, `SuspendAsync`, `SetLifecycleAsync` (pause by itself when idle) |
| Snapshots and forks | `TakeSnapshotAsync`, `ListSnapshotsAsync`, `DeleteSnapshotAsync`, `ForkAsync` |
| Network | `ChangeEgressAsync`, `AddPublicNameAsync`, `RemovePublicNameAsync`, `GetEgressLogAsync` |
| Access | `SetSecretsAsync`, `OpenTerminalAsync`, `OpenSshAsync`, `AddSshKeyAsync` |
| Audit and templates | `GetAuditLogAsync`, `ReadAuditLogAsync`, `BuildTemplateAsync`, `DeleteTemplateAsync` |

These are methods of `client.Sandboxes`. `CreateSandboxInput` also takes a size (`Vcpus`, `MemoryMb`, `DiskGb`), one of
your private networks (`NetworkId`), egress rules, secrets bound to hosts, a spend cap (`MaxSpend`) and a lifetime
(`TimeoutS`).

## Errors

Every refusal is a `ReduException` with `Status`, `Code` (redu's stable code, such as `sandbox_not_found`), `Message`
and `Hint`. A command's error also says whether it `Ran`: `Ran.No` is safe to send again; after `Ran.Yes` or
`Ran.Unknown`, check its effects first. A `429` is sent again by itself after its Retry-After.

## Options

```csharp
using var client = new ReduClient(new ReduClientOptions
{
    ApiKey = Environment.GetEnvironmentVariable("REDU_API_KEY"),
    BaseUrl = "https://console.redu.cloud", // default: REDU_API_BASE, else this
    RequestTimeout = TimeSpan.FromSeconds(120),
    MaxRateLimitRetries = 2,
});
```

Make one `ReduClient` and reuse it: it keeps its connections to the API between calls, and a client made per call
opens a new connection each time.

## More

- [Reference](https://github.com/redu-cloud/redu-sandbox-sdk-dotnet/blob/main/docs/reference.md): every method, option and error code, with examples
- [Sandboxes on redu](https://docs.redu.cloud/Services/sandboxes)

License: Apache-2.0. Copyright 2026 REDU CLOUD LTD.
