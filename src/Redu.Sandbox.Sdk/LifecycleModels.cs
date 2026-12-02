using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Redu.Sandbox;

// A sandbox's lifecycle (GET and PUT /v1/sandboxes/{id}/lifecycle), the account's sandbox limits (GET
// /v1/sandboxes/limits) and the sandboxes that ended (GET /v1/sandboxes?state=ended), as the API of 27 Nov 2026
// answers them,
// with what the API of 1 Dec 2026 adds: a sandbox with no end (expires_at and max_expires_at null), the account's own
// longest life and its free sandbox in the limits, and
// the end reason "lost".

/// <summary>An API key's monthly sandbox spend cap, and what its sandboxes and snapshots have cost this month, in GBP.</summary>
public sealed record KeySpendCap
{
    /// <summary>The key's monthly cap.</summary>
    [JsonPropertyName("cap")] public decimal Cap { get; init; }

    /// <summary>What the key's sandboxes and snapshots have cost this month.</summary>
    [JsonPropertyName("spent")] public decimal Spent { get; init; }
}

/// <summary>
/// What puts a sandbox to sleep and what ends it, in one place (GetLifecycleAsync): its idle pause, its end, and its
/// spend against its cap.
/// </summary>
public record SandboxLifecycle
{
    /// <summary>The sandbox's id.</summary>
    [JsonPropertyName("id")] public string Id { get; init; } = "";

    /// <summary>Its status, as a read of it shows it.</summary>
    [JsonPropertyName("status")] public string Status { get; init; } = "";

    /// <summary>
    /// Seconds without activity (no command, file transfer or connection) before it is paused by itself, or null when
    /// none was set. 0 never pauses it.
    /// </summary>
    [JsonPropertyName("idle_pause_s")] public int? IdlePauseS { get; init; }

    /// <summary>Whether SetLifecycleAsync can change its idle pause on this platform now.</summary>
    [JsonPropertyName("idle_pause_changeable")] public bool IdlePauseChangeable { get; init; }

    /// <summary>When it was made.</summary>
    [JsonPropertyName("created_at")] public string? CreatedAt { get; init; }

    /// <summary>When it is deleted by itself, unless it is extended; null for a sandbox with no end.</summary>
    [JsonPropertyName("expires_at")] public string? ExpiresAt { get; init; }

    /// <summary>
    /// The latest it can live, however often it is extended: its start plus the longest life in force. Null when there
    /// is no latest end (a sandbox with no end, or a platform with no longest life).
    /// </summary>
    [JsonPropertyName("max_expires_at")] public string? MaxExpiresAt { get; init; }

    /// <summary>What it has cost so far, in GBP.</summary>
    [JsonPropertyName("spend")] public decimal Spend { get; init; }

    /// <summary>Its own spend cap in GBP, or null when it has none.</summary>
    [JsonPropertyName("max_spend")] public decimal? MaxSpend { get; init; }

    /// <summary>When the usage <see cref="Spend"/> comes from was read, or null before the first read.</summary>
    [JsonPropertyName("spend_updated_at")] public string? SpendUpdatedAt { get; init; }

    /// <summary>The monthly cap of the API key that made it, when it has one.</summary>
    [JsonPropertyName("key_spend_cap")] public KeySpendCap? KeySpendCap { get; init; }
}

/// <summary>
/// The answer of SetLifecycleAsync: the lifecycle after the change, and <see cref="Changed"/>, what the change did.
/// </summary>
public sealed record LifecycleChanged : SandboxLifecycle
{
    /// <summary>What the change did, each part only when it changed it.</summary>
    [JsonPropertyName("changed")] public LifecycleChanges Changed { get; init; } = new();

    /// <summary>
    /// True: the change was made, but the read of the sandbox just after it failed, so this view is redu's record of it
    /// (GetLifecycleAsync again for the live one).
    /// </summary>
    [JsonPropertyName("as_recorded")] public bool AsRecorded { get; init; }
}

/// <summary>A change of a sandbox's idle pause.</summary>
public sealed record IdlePauseChange
{
    /// <summary>The idle pause before, or null when none was set.</summary>
    [JsonPropertyName("from")] public int? From { get; init; }

    /// <summary>The idle pause now (0 never pauses it).</summary>
    [JsonPropertyName("to")] public int To { get; init; }
}

/// <summary>A change of a sandbox's spend cap, in GBP.</summary>
public sealed record MaxSpendChange
{
    /// <summary>The cap before, or null when it had none.</summary>
    [JsonPropertyName("from")] public decimal? From { get; init; }

    /// <summary>The cap now, or null when it was removed.</summary>
    [JsonPropertyName("to")] public decimal? To { get; init; }
}

/// <summary>A change of a sandbox's end, by the extend's own rule.</summary>
public sealed record ExpiresAtChange
{
    /// <summary>When it would have ended before the change; null when it has no end.</summary>
    [JsonPropertyName("from")] public string? From { get; init; }

    /// <summary>When it ends now; null when it has no end (a sandbox with no end keeps it).</summary>
    [JsonPropertyName("to")] public string? To { get; init; }

    /// <summary>
    /// True when a longest life cut the ask: the platform's, or the account's own (30 days after its create for an
    /// account with no card, and for the free sandbox).
    /// </summary>
    [JsonPropertyName("capped")] public bool Capped { get; init; }

    /// <summary>False when it already lived longer than asked, or has no end, so its end did not move.</summary>
    [JsonPropertyName("extended")] public bool Extended { get; init; }
}

/// <summary>
/// What a lifecycle change did (<see cref="LifecycleChanged.Changed"/>), each part only when it changed it (null
/// otherwise). A change that failed after its idle pause or its cap was applied says so in the error:
/// <see cref="AppliedOf"/> reads it.
/// </summary>
public sealed record LifecycleChanges
{
    /// <summary>Its idle pause, from and to.</summary>
    [JsonPropertyName("idle_pause_s")] public IdlePauseChange? IdlePauseS { get; init; }

    /// <summary>Its spend cap, from and to.</summary>
    [JsonPropertyName("max_spend")] public MaxSpendChange? MaxSpend { get; init; }

    /// <summary>Its end, from and to.</summary>
    [JsonPropertyName("expires_at")] public ExpiresAtChange? ExpiresAt { get; init; }

    /// <summary>
    /// What a lifecycle change that failed had applied before a later step failed (the error's "applied" field: its idle
    /// pause, its cap, or both), or null when the error says nothing was.
    /// </summary>
    public static LifecycleChanges? AppliedOf(ReduException? e)
    {
        if (e?.Details is not JsonElement d || d.ValueKind != JsonValueKind.Object ||
            !d.TryGetProperty("applied", out JsonElement a) || a.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        LifecycleChanges? c = Json.Decode<LifecycleChanges>(a);
        return c is null || (c.IdlePauseS is null && c.MaxSpend is null) ? null : c;
    }
}

/// <summary>Sandboxes, vCPUs, memory and disk: what the account's limits count.</summary>
public sealed record SandboxResourceCounts
{
    /// <summary>Sandboxes.</summary>
    [JsonPropertyName("sandboxes")] public int Sandboxes { get; init; }

    /// <summary>vCPUs.</summary>
    [JsonPropertyName("vcpus")] public int Vcpus { get; init; }

    /// <summary>Memory, in MB.</summary>
    [JsonPropertyName("memory_mb")] public int MemoryMb { get; init; }

    /// <summary>Disk, in GB.</summary>
    [JsonPropertyName("disk_gb")] public int DiskGb { get; init; }
}

/// <summary>The sandboxes that count against the limits, by their state: Starting is a sandbox being made.</summary>
public sealed record SandboxStatusCounts
{
    /// <summary>Being made.</summary>
    [JsonPropertyName("starting")] public int Starting { get; init; }

    /// <summary>Running.</summary>
    [JsonPropertyName("running")] public int Running { get; init; }

    /// <summary>Paused.</summary>
    [JsonPropertyName("paused")] public int Paused { get; init; }

    /// <summary>Suspended.</summary>
    [JsonPropertyName("suspended")] public int Suspended { get; init; }
}

/// <summary>How many snapshots the account may hold, and holds.</summary>
public sealed record SnapshotCounts
{
    /// <summary>The most it may hold.</summary>
    [JsonPropertyName("limit")] public int Limit { get; init; }

    /// <summary>How many it holds.</summary>
    [JsonPropertyName("used")] public int Used { get; init; }
}

/// <summary>GET /v1/sandboxes/limits: the account's sandbox limits, what counts against them now, and what is left.</summary>
public sealed record SandboxLimits
{
    /// <summary>The limits.</summary>
    [JsonPropertyName("limits")] public SandboxResourceCounts Limits { get; init; } = new();

    /// <summary>What counts against them now.</summary>
    [JsonPropertyName("used")] public SandboxResourceCounts Used { get; init; } = new();

    /// <summary>The limits less what is used, never below 0.</summary>
    [JsonPropertyName("available")] public SandboxResourceCounts Available { get; init; } = new();

    /// <summary>The counted sandboxes by their state.</summary>
    [JsonPropertyName("by_status")] public SandboxStatusCounts ByStatus { get; init; } = new();

    /// <summary>The snapshots the account may hold, and holds.</summary>
    [JsonPropertyName("snapshots")] public SnapshotCounts Snapshots { get; init; } = new();

    /// <summary>What counts against the limits, in redu's words.</summary>
    [JsonPropertyName("counted")] public string Counted { get; init; } = "";

    /// <summary>How to have them raised, in redu's words.</summary>
    [JsonPropertyName("raise")] public string Raise { get; init; } = "";

    /// <summary>
    /// The largest timeout_s above 0 your account may give, in seconds, and while <see cref="NoEnd"/> is false also the
    /// longest a sandbox of yours lives after its start, extends included: 2592000 (30 days) for an account with no card,
    /// at most 31536000 (365 days). Null when redu does not answer it (an API from before 1 Dec 2026).
    /// </summary>
    [JsonPropertyName("max_lifetime_s")] public int? MaxLifetimeS { get; init; }

    /// <summary>
    /// True when your account may ask for a sandbox with no end (timeout_s 0, <see cref="SandboxService.NoEnd"/>): the
    /// platform offers it and the account has a card. A create or an extend with it still meets the account's billing
    /// checks, as any create does. Null when redu does not answer it.
    /// </summary>
    [JsonPropertyName("no_end")] public bool? NoEnd { get; init; }

    /// <summary>
    /// Your account's free sandbox: whether it can have it now, and its hours this calendar month. Null when redu does not
    /// answer it (an API from before 1 Dec 2026, or a free sandbox that could not be read).
    /// </summary>
    [JsonPropertyName("free_sandbox")] public FreeSandbox? FreeSandbox { get; init; }
}

/// <summary>
/// The account's free sandbox, as GET /v1/sandboxes/limits shows it (<see cref="SandboxLimits.FreeSandbox"/>): 1 vCPU and
/// 1 GB of memory from a template, never charged, one at a time, with 50 hours a calendar month (UTC) of running and paused
/// time. It is created through the redu MCP only. Each field is null when redu does not say it.
/// </summary>
public sealed record FreeSandbox
{
    /// <summary>Whether your account can have its free sandbox now; when false, <see cref="Reason"/> says why.</summary>
    [JsonPropertyName("available")] public bool? Available { get; init; }

    /// <summary>Why your account cannot have it now (a code, redu's message and its hint), or null.</summary>
    [JsonPropertyName("reason")] public FreeSandboxReason? Reason { get; init; }

    /// <summary>Its size: 1 vCPU and 1024 MB of memory.</summary>
    [JsonPropertyName("size")] public SandboxSize? Size { get; init; }

    /// <summary>Its hours each calendar month (UTC): 50.</summary>
    [JsonPropertyName("hours_per_month")] public double? HoursPerMonth { get; init; }

    /// <summary>The hours counted this month: running and paused time counts, suspended time does not.</summary>
    [JsonPropertyName("hours_used")] public double? HoursUsed { get; init; }

    /// <summary>The hours left this month.</summary>
    [JsonPropertyName("hours_left")] public double? HoursLeft { get; init; }

    /// <summary>The calendar month counted, as YYYY-MM (UTC).</summary>
    [JsonPropertyName("month")] public string? Month { get; init; }

    /// <summary>When the hours count again: the 1st of the next month (UTC).</summary>
    [JsonPropertyName("resets_at")] public string? ResetsAt { get; init; }

    /// <summary>The live free sandbox's id, or null when there is none.</summary>
    [JsonPropertyName("sandbox_id")] public string? SandboxId { get; init; }

    /// <summary>What counts toward its hours, in redu's words.</summary>
    [JsonPropertyName("counted")] public string? Counted { get; init; }

    /// <summary>What happens when the month's hours are used, in redu's words.</summary>
    [JsonPropertyName("at_limit")] public string? AtLimit { get; init; }

    /// <summary>
    /// The longest it lives after its create, extends included, in seconds: 2592000 (30 days). It never has no end,
    /// whatever <see cref="SandboxLimits.NoEnd"/> says of your other sandboxes.
    /// </summary>
    [JsonPropertyName("max_lifetime_s")] public int? MaxLifetimeS { get; init; }
}

/// <summary>Why an account cannot have its free sandbox now (<see cref="FreeSandbox.Reason"/>), in redu's words.</summary>
public sealed record FreeSandboxReason
{
    /// <summary>redu's code, as an error of the free sandbox's create would carry it (trial_exhausted, ...).</summary>
    [JsonPropertyName("code")] public string? Code { get; init; }

    /// <summary>redu's message.</summary>
    [JsonPropertyName("message")] public string? Message { get; init; }

    /// <summary>redu's hint, or null.</summary>
    [JsonPropertyName("hint")] public string? Hint { get; init; }
}

/// <summary>The values of <see cref="EndedSandbox.EndReason"/> (null when redu recorded no reason).</summary>
public static class EndReasons
{
    /// <summary>It was deleted.</summary>
    public const string Deleted = "deleted";

    /// <summary>It reached its end (ExpiresAt).</summary>
    public const string Expired = "expired";

    /// <summary>It reached its own spend cap.</summary>
    public const string MaxSpend = "max_spend";

    /// <summary>The API key that made it reached its monthly spend cap.</summary>
    public const string KeySpendCap = "key_spend_cap";

    /// <summary>
    /// A sandbox with no end that a hardware failure ended: a sandbox lives on one server with its memory and disk, and
    /// when that server fails the platform deletes it.
    /// </summary>
    public const string Lost = "lost";
}

/// <summary>A sandbox that ended in the last 7 days, from redu's own record (GetEndedAsync, ListEndedAsync).</summary>
public sealed record EndedSandbox
{
    /// <summary>Its id.</summary>
    [JsonPropertyName("id")] public string Id { get; init; } = "";

    /// <summary>Its name, or null.</summary>
    [JsonPropertyName("name")] public string? Name { get; init; }

    /// <summary>The template it was made from.</summary>
    [JsonPropertyName("template")] public string Template { get; init; } = "";

    /// <summary>"ended".</summary>
    [JsonPropertyName("status")] public string Status { get; init; } = "";

    /// <summary>Its vCPUs, or null when redu did not record them.</summary>
    [JsonPropertyName("vcpus")] public int? Vcpus { get; init; }

    /// <summary>Its memory in MB, or null.</summary>
    [JsonPropertyName("memory_mb")] public int? MemoryMb { get; init; }

    /// <summary>Its disk in GB, or null.</summary>
    [JsonPropertyName("disk_gb")] public int? DiskGb { get; init; }

    /// <summary>When it was made.</summary>
    [JsonPropertyName("created_at")] public string? CreatedAt { get; init; }

    /// <summary>When it ended.</summary>
    [JsonPropertyName("ended_at")] public string? EndedAt { get; init; }

    /// <summary>Why it ended: one of <see cref="EndReasons"/>, another value of redu's, or null when no reason was recorded.</summary>
    [JsonPropertyName("end_reason")] public string? EndReason { get; init; }

    /// <summary>What it cost in all, in GBP.</summary>
    [JsonPropertyName("spend")] public decimal Spend { get; init; }

    /// <summary>Its spend cap in GBP, or null when it had none.</summary>
    [JsonPropertyName("max_spend")] public decimal? MaxSpend { get; init; }

    /// <summary>Until when it can be read here: 7 days after it ended.</summary>
    [JsonPropertyName("readable_until")] public string? ReadableUntil { get; init; }

    /// <summary>The snapshot it was created from, or null.</summary>
    [JsonPropertyName("from_snapshot")] public string? FromSnapshot { get; init; }

    /// <summary>The sandbox it was a copy of, or null.</summary>
    [JsonPropertyName("forked_from")] public string? ForkedFrom { get; init; }

    /// <summary>The private network it was on, or null.</summary>
    [JsonPropertyName("network_id")] public string? NetworkId { get; init; }
}

/// <summary>One page of ended sandboxes, newest end first. <see cref="NextCursor"/> asks for the next page; null on the last one.</summary>
public sealed record EndedSandboxPage
{
    /// <summary>The sandboxes of this page.</summary>
    [JsonPropertyName("sandboxes")] public IReadOnlyList<EndedSandbox> Sandboxes { get; init; } = Array.Empty<EndedSandbox>();

    /// <summary>The cursor of the next page, or null when this is the last.</summary>
    [JsonPropertyName("next_cursor")] public string? NextCursor { get; init; }
}
