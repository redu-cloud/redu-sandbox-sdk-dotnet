using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Redu.Sandbox;

// The shapes /v1/sandboxes answers with, as the redu API defines them. The limits in these comments are the server's;
// it checks them, this client does not repeat the checks. Times are ISO 8601 strings, as redu sends them: a format this
// client did not expect never turns a good answer into an error. Durations and money are floating point (double and
// decimal): redu passes fractions through.

/// <summary>A template a sandbox can be made from, with the size every sandbox made from it gets.</summary>
public sealed record Template
{
    /// <summary>Its id.</summary>
    [JsonPropertyName("id")] public string Id { get; init; } = "";

    /// <summary>Its name, which <see cref="CreateSandboxInput.Template"/> takes as well as the id.</summary>
    [JsonPropertyName("name")] public string Name { get; init; } = "";

    /// <summary>vCPUs of each sandbox made from it.</summary>
    [JsonPropertyName("vcpus")] public int? Vcpus { get; init; }

    /// <summary>Memory of each sandbox made from it, in MB.</summary>
    [JsonPropertyName("memory_mb")] public int? MemoryMb { get; init; }

    /// <summary>Disk of each sandbox made from it, in GB.</summary>
    [JsonPropertyName("disk_gb")] public int? DiskGb { get; init; }

    /// <summary>What a sandbox of this size costs. Null before the API version that adds sandbox billing.</summary>
    [JsonPropertyName("price")] public SandboxPrice? Price { get; init; }
}

/// <summary>What a template's size costs, in GBP.</summary>
public sealed record SandboxPrice
{
    /// <summary>The currency, "GBP".</summary>
    [JsonPropertyName("currency")] public string Currency { get; init; } = "";

    /// <summary>Per vCPU-hour of busy CPU time: an idle CPU costs nothing.</summary>
    [JsonPropertyName("cpu_per_vcpu_hour_busy")] public decimal CpuPerVcpuHourBusy { get; init; }

    /// <summary>Per GB-hour of memory while the sandbox runs or is paused.</summary>
    [JsonPropertyName("memory_per_gb_hour")] public decimal MemoryPerGbHour { get; init; }

    /// <summary>The disk included in the price.</summary>
    [JsonPropertyName("included_disk_gb")] public decimal IncludedDiskGb { get; init; }

    /// <summary>An hour running with its CPU idle: its memory only.</summary>
    [JsonPropertyName("idle_per_hour")] public decimal IdlePerHour { get; init; }

    /// <summary>An hour with every vCPU busy all the time, and its memory.</summary>
    [JsonPropertyName("busy_per_hour")] public decimal BusyPerHour { get; init; }

    /// <summary>
    /// The storage rate, per GB-month: what a paused or suspended sandbox's memory, and a snapshot's size, cost. Null
    /// (as the two below) before the API version that prices storage.
    /// </summary>
    [JsonPropertyName("storage_per_gb_month")] public decimal? StoragePerGbMonth { get; init; }

    /// <summary>An hour paused or suspended: storage only, its memory at the storage rate.</summary>
    [JsonPropertyName("paused_or_suspended_per_hour")] public decimal? PausedOrSuspendedPerHour { get; init; }

    /// <summary>A month (730 hours) paused or suspended: what the hour's rounding hides shows here.</summary>
    [JsonPropertyName("paused_or_suspended_per_month")] public decimal? PausedOrSuspendedPerMonth { get; init; }
}

/// <summary>A public https name of a sandbox: its id (for RemovePublicNameAsync), the name, and the port it reaches.</summary>
public sealed record PublicName
{
    /// <summary>Its id.</summary>
    [JsonPropertyName("id")] public string Id { get; init; } = "";

    /// <summary>The name.</summary>
    [JsonPropertyName("domain")] public string Domain { get; init; } = "";

    /// <summary>The port in the sandbox it forwards to.</summary>
    [JsonPropertyName("port")] public int Port { get; init; }

    /// <summary>Its https URL.</summary>
    [JsonPropertyName("url")] public string Url { get; init; } = "";
}

/// <summary>A sandbox as /v1/sandboxes answers it.</summary>
public record Sandbox
{
    /// <summary>Its id (a UUID).</summary>
    [JsonPropertyName("id")] public string Id { get; init; } = "";

    /// <summary>Its name, or null.</summary>
    [JsonPropertyName("name")] public string? Name { get; init; }

    /// <summary>The template it was made from.</summary>
    [JsonPropertyName("template")] public string Template { get; init; } = "";

    /// <summary>"running" once it can run commands; "paused", "suspended", and other values of the sandbox service.</summary>
    [JsonPropertyName("status")] public string Status { get; init; } = "";

    /// <summary>When it was made.</summary>
    [JsonPropertyName("created_at")] public string? CreatedAt { get; init; }

    /// <summary>
    /// When it is deleted by itself, unless it is extended. Null for a sandbox with no end (<see cref="SandboxService.NoEnd"/>),
    /// which runs until it is deleted: null never means that it has ended.
    /// </summary>
    [JsonPropertyName("expires_at")] public string? ExpiresAt { get; init; }

    /// <summary>Its address inside redu.</summary>
    [JsonPropertyName("ip_address")] public string? IpAddress { get; init; }

    /// <summary>True for a sandbox made with Public: it can have public names and a web terminal.</summary>
    [JsonPropertyName("public")] public bool Public { get; init; }

    /// <summary>The address inside redu its names forward to, once it has a name. Not reachable from the internet.</summary>
    [JsonPropertyName("public_address")] public string? PublicAddress { get; init; }

    /// <summary>Its public names, on a public sandbox.</summary>
    [JsonPropertyName("dns")] public IReadOnlyList<PublicName>? Dns { get; init; }

    /// <summary>What it has cost so far, in GBP. Null before the API version that adds spend caps.</summary>
    [JsonPropertyName("spend")] public decimal? Spend { get; init; }

    /// <summary>Its own spend cap in GBP, when it was made with one.</summary>
    [JsonPropertyName("max_spend")] public decimal? MaxSpend { get; init; }

    /// <summary>
    /// When the usage <see cref="Spend"/> comes from was read, or null before the first read: Spend can trail what
    /// the sandbox has cost.
    /// </summary>
    [JsonPropertyName("spend_updated_at")] public string? SpendUpdatedAt { get; init; }

    /// <summary>
    /// The latest it can live, however often it is extended: its start plus the longest life in force (30 days unless the
    /// platform raised it). Null when there is no latest end (a sandbox with no end, or a platform with no longest life),
    /// and when redu does not say.
    /// </summary>
    [JsonPropertyName("max_expires_at")] public string? MaxExpiresAt { get; init; }

    /// <summary>The snapshot it was created from (<see cref="CreateSandboxInput.Snapshot"/>), or null.</summary>
    [JsonPropertyName("from_snapshot")] public string? FromSnapshot { get; init; }

    /// <summary>The sandbox it is a copy of (ForkAsync), or null.</summary>
    [JsonPropertyName("forked_from")] public string? ForkedFrom { get; init; }

    /// <summary>
    /// True for the account's free sandbox (<see cref="CreateSandboxInput.Free"/>, made through the redu MCP): never
    /// charged, its hours limited each month (<see cref="SandboxLimits.FreeSandbox"/>), at most 30 days after its create,
    /// never with no end, and always at its size. False for every other sandbox.
    /// </summary>
    [JsonPropertyName("free")] public bool Free { get; init; }

    /// <summary>
    /// What it may connect out to: its rules, the default action and when they were set (a sandbox created without
    /// rules allows everything). Null before the API version that adds egress rules.
    /// </summary>
    [JsonPropertyName("egress")] public SandboxEgress? Egress { get; init; }

    /// <summary>
    /// Its vCPUs as it is now: its template's, or what its create asked for; a resize changes it. With MemoryMb and
    /// DiskGb, the size it is billed at. Null when redu does not report it (an API from before sizes).
    /// </summary>
    [JsonPropertyName("vcpus")] public int? Vcpus { get; init; }

    /// <summary>Its memory in MB as it is now; a resize changes it.</summary>
    [JsonPropertyName("memory_mb")] public int? MemoryMb { get; init; }

    /// <summary>Its disk in GB.</summary>
    [JsonPropertyName("disk_gb")] public int? DiskGb { get; init; }

    /// <summary>The private network it was created on (<see cref="CreateSandboxInput.NetworkId"/>), or null.</summary>
    [JsonPropertyName("network_id")] public string? NetworkId { get; init; }

    /// <summary>The volumes attached to it (<see cref="CreateSandboxInput.Volumes"/>); empty when it has none.</summary>
    [JsonPropertyName("volumes")] public IReadOnlyList<SandboxVolume> Volumes { get; init; } = Array.Empty<SandboxVolume>();

    /// <summary>
    /// The sizes a resize of it may ask, or null. redu leaves it out when the sandbox service reported no range (the
    /// general bounds apply: vCPUs 1 to 4, memory 1024 to 8192 MB), and sends it null when the service reports that the
    /// sandbox cannot be resized; both read null here.
    /// </summary>
    [JsonPropertyName("resize_range")]
    [JsonConverter(typeof(SandboxResizeRangeConverter))]
    public SandboxResizeRange? ResizeRange { get; init; }

    /// <summary>
    /// Seconds without activity before it is paused by itself (<see cref="CreateSandboxInput.IdlePauseS"/>; 0 never
    /// pauses it), as the sandbox service reports it. Null when it reports none; GetLifecycleAsync shows it too.
    /// </summary>
    [JsonPropertyName("idle_pause_s")] public int? IdlePauseS { get; init; }

    /// <summary>
    /// Its secrets bound to hosts (<see cref="CreateSandboxInput.Secrets"/>): each one's name and hosts, never a value.
    /// Null when redu says nothing of secrets.
    /// </summary>
    [JsonPropertyName("secrets")] public IReadOnlyList<SecretView>? Secrets { get; init; }
}

/// <summary>A volume attached to a sandbox, as every read of it shows it (<see cref="Sandbox.Volumes"/>).</summary>
public sealed record SandboxVolume
{
    /// <summary>The volume's id.</summary>
    [JsonPropertyName("volume_id")] public string VolumeId { get; init; } = "";

    /// <summary>Where it is mounted in the sandbox; null when the sandbox service does not say.</summary>
    [JsonPropertyName("mount_path")] public string? MountPath { get; init; }

    /// <summary>"attaching", "attached", "detaching" or "error".</summary>
    [JsonPropertyName("status")] public string Status { get; init; } = "";
}

/// <summary>
/// The sizes a resize of one sandbox may ask (<see cref="Sandbox.ResizeRange"/>), as the sandbox service reports them:
/// vCPUs from MinVcpus to MaxVcpus, memory from MinMemoryMb to MaxMemoryMb in steps of MemoryStepMb from MinMemoryMb.
/// Set by the size it was created at, and fixed while it lives.
/// </summary>
public sealed record SandboxResizeRange
{
    /// <summary>The fewest vCPUs.</summary>
    [JsonPropertyName("min_vcpus")] public int MinVcpus { get; init; }

    /// <summary>The most vCPUs.</summary>
    [JsonPropertyName("max_vcpus")] public int MaxVcpus { get; init; }

    /// <summary>The least memory, in MB.</summary>
    [JsonPropertyName("min_memory_mb")] public int MinMemoryMb { get; init; }

    /// <summary>The most memory, in MB.</summary>
    [JsonPropertyName("max_memory_mb")] public int MaxMemoryMb { get; init; }

    /// <summary>The step memory moves in, in MB, from MinMemoryMb.</summary>
    [JsonPropertyName("memory_step_mb")] public int MemoryStepMb { get; init; }

    /// <summary>Whether a resize to <paramref name="vcpus"/> and <paramref name="memoryMb"/> (either null: not asked) is inside this range.</summary>
    public bool Allows(int? vcpus = null, int? memoryMb = null) =>
        (vcpus is null || (vcpus >= MinVcpus && vcpus <= MaxVcpus)) &&
        (memoryMb is null || (memoryMb >= MinMemoryMb && memoryMb <= MaxMemoryMb && (memoryMb - MinMemoryMb) % MemoryStepMb == 0));
}

/// <summary>A resize range as redu sends it: whole, or not at all (a range with a field missing or not a whole number reads null).</summary>
internal sealed class SandboxResizeRangeConverter : JsonConverter<SandboxResizeRange>
{
    public override SandboxResizeRange? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using JsonDocument doc = JsonDocument.ParseValue(ref reader);
        JsonElement e = doc.RootElement;
        if (e.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        int[] v = new int[5];
        string[] keys = { "min_vcpus", "max_vcpus", "min_memory_mb", "max_memory_mb", "memory_step_mb" };
        for (int i = 0; i < keys.Length; i++)
        {
            if (!e.TryGetProperty(keys[i], out JsonElement x) || x.ValueKind != JsonValueKind.Number || !x.TryGetInt32(out v[i]) || v[i] < 1)
            {
                return null;
            }
        }
        return new SandboxResizeRange { MinVcpus = v[0], MaxVcpus = v[1], MinMemoryMb = v[2], MaxMemoryMb = v[3], MemoryStepMb = v[4] };
    }

    public override void Write(Utf8JsonWriter writer, SandboxResizeRange value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        writer.WriteNumber("min_vcpus", value.MinVcpus);
        writer.WriteNumber("max_vcpus", value.MaxVcpus);
        writer.WriteNumber("min_memory_mb", value.MinMemoryMb);
        writer.WriteNumber("max_memory_mb", value.MaxMemoryMb);
        writer.WriteNumber("memory_step_mb", value.MemoryStepMb);
        writer.WriteEndObject();
    }
}

/// <summary>A sandbox's vCPUs and memory: what a resize changes, and the free sandbox's size (<see cref="FreeSandbox.Size"/>).</summary>
public sealed record SandboxSize
{
    /// <summary>Its vCPUs.</summary>
    [JsonPropertyName("vcpus")] public int? Vcpus { get; init; }

    /// <summary>Its memory, in MB.</summary>
    [JsonPropertyName("memory_mb")] public int? MemoryMb { get; init; }
}

/// <summary>What a resize did: the sandbox's size before and after.</summary>
public sealed record SandboxResize
{
    /// <summary>Its size before the resize.</summary>
    [JsonPropertyName("from")] public SandboxSize? From { get; init; }

    /// <summary>Its size after the resize.</summary>
    [JsonPropertyName("to")] public SandboxSize? To { get; init; }
}

/// <summary>
/// The answer of ResizeAsync: the sandbox at its new size, what the resize did, and what an hour of it costs at that
/// size. It is billed at its new size from then on.
/// </summary>
public sealed record ResizedSandbox : Sandbox
{
    /// <summary>Its size before and after.</summary>
    [JsonPropertyName("resize")] public SandboxResize? Resize { get; init; }

    /// <summary>What it costs at its new size.</summary>
    [JsonPropertyName("price")] public SandboxPrice? Price { get; init; }
}

/// <summary>The values of <see cref="EgressRule.Action"/> and <see cref="EgressPolicy.DefaultAction"/>.</summary>
public static class EgressActions
{
    /// <summary>The connection goes through.</summary>
    public const string Allow = "allow";

    /// <summary>The connection is refused.</summary>
    public const string Deny = "deny";
}

/// <summary>
/// One egress rule: an action, and what it matches. A rule written for <see cref="EgressPolicy"/> and a rule read back
/// in <see cref="Sandbox.Egress"/> are this same type, and two rules with the same content are equal, so a sandbox's
/// rules can be given to another sandbox as they are.
/// </summary>
/// <remarks>
/// A rule matches host names or address ranges (not both: write two rules), either of them with ports or not, or ports
/// alone. redu normalizes what it stores (lowercase names, canonical networks) and checks every limit: at most 32
/// rules, 256 host names and 128 address ranges in all, and 32 port entries per rule.
/// </remarks>
public sealed record EgressRule
{
    /// <summary><see cref="EgressActions.Allow"/> or <see cref="EgressActions.Deny"/>.</summary>
    [JsonPropertyName("action")] public string Action { get; init; } = EgressActions.Allow;

    /// <summary>
    /// Exact names ("pypi.org"), or "*.example.com" for every name under it (not example.com itself), matched against
    /// the name a TLS or HTTP connection carries. Null when the rule has none.
    /// </summary>
    [JsonPropertyName("hosts")] public IReadOnlyList<string>? Hosts { get; init; }

    /// <summary>IPv4 networks ("198.51.100.0/24"; a bare address is a /32). Null when the rule has none.</summary>
    [JsonPropertyName("cidrs")] public IReadOnlyList<string>? Cidrs { get; init; }

    /// <summary>TCP ports, each "443" or a range "8000-8999". Null when the rule matches every port.</summary>
    [JsonPropertyName("ports")]
    [JsonConverter(typeof(PortListConverter))]
    public IReadOnlyList<string>? Ports { get; init; }

    /// <summary>A rule that allows connections to these host names.</summary>
    public static EgressRule AllowHosts(params string[] hosts) => new() { Action = EgressActions.Allow, Hosts = hosts.ToArray() };

    /// <summary>A rule that refuses connections to these host names.</summary>
    public static EgressRule DenyHosts(params string[] hosts) => new() { Action = EgressActions.Deny, Hosts = hosts.ToArray() };

    /// <summary>A rule that allows connections to these IPv4 networks or addresses.</summary>
    public static EgressRule AllowCidrs(params string[] cidrs) => new() { Action = EgressActions.Allow, Cidrs = cidrs.ToArray() };

    /// <summary>A rule that refuses connections to these IPv4 networks or addresses.</summary>
    public static EgressRule DenyCidrs(params string[] cidrs) => new() { Action = EgressActions.Deny, Cidrs = cidrs.ToArray() };

    /// <summary>A rule that allows connections to these ports, whatever their destination.</summary>
    public static EgressRule AllowPorts(params int[] ports) => new EgressRule { Action = EgressActions.Allow }.OnPorts(ports);

    /// <summary>A rule that refuses connections to these ports, whatever their destination.</summary>
    public static EgressRule DenyPorts(params int[] ports) => new EgressRule { Action = EgressActions.Deny }.OnPorts(ports);

    /// <summary>This rule, matching only these ports too (added to the ports it has).</summary>
    public EgressRule OnPorts(params int[] ports) =>
        this with { Ports = (Ports ?? Array.Empty<string>()).Concat(ports.Select(p => p.ToString(CultureInfo.InvariantCulture))).ToArray() };

    /// <summary>This rule, matching the ports from <paramref name="from"/> to <paramref name="to"/> too, both included.</summary>
    public EgressRule OnPortRange(int from, int to) =>
        this with { Ports = (Ports ?? Array.Empty<string>()).Append(from.ToString(CultureInfo.InvariantCulture) + "-" + to.ToString(CultureInfo.InvariantCulture)).ToArray() };

    /// <summary>The rule as POST /v1/sandboxes takes it: a port is a number, a range a string. Empty lists are left out.</summary>
    internal JsonObject ToJson()
    {
        var o = new JsonObject { ["action"] = Action };
        if (Hosts is { Count: > 0 })
        {
            o["hosts"] = new JsonArray(Hosts.Select(h => (JsonNode?)JsonValue.Create(h)).ToArray());
        }
        if (Cidrs is { Count: > 0 })
        {
            o["cidrs"] = new JsonArray(Cidrs.Select(c => (JsonNode?)JsonValue.Create(c)).ToArray());
        }
        if (Ports is { Count: > 0 })
        {
            o["ports"] = new JsonArray(Ports.Select(PortListConverter.ToNode).ToArray());
        }
        return o;
    }

    /// <summary>Equal when the action and every list hold the same values in the same order (null and empty alike).</summary>
    public bool Equals(EgressRule? other) =>
        other is not null && Action == other.Action && Same(Hosts, other.Hosts) && Same(Cidrs, other.Cidrs) && Same(Ports, other.Ports);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(Action, Hosts?.Count ?? 0, Cidrs?.Count ?? 0, Ports?.Count ?? 0);

    private static bool Same(IReadOnlyList<string>? a, IReadOnlyList<string>? b) =>
        (a ?? Array.Empty<string>()).SequenceEqual(b ?? Array.Empty<string>());

    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("Action = ").Append(Action)
            .Append(", Hosts = [").Append(string.Join(", ", Hosts ?? Array.Empty<string>()))
            .Append("], Cidrs = [").Append(string.Join(", ", Cidrs ?? Array.Empty<string>()))
            .Append("], Ports = [").Append(string.Join(", ", Ports ?? Array.Empty<string>())).Append(']');
        return true;
    }
}

/// <summary>
/// What a sandbox may connect out to (TCP), set at its create (<see cref="CreateSandboxInput.Egress"/>): its rules,
/// tried in order with the first that matches deciding, and the default action for a connection no rule matches. A
/// create without one allows everything; a fork keeps its original's.
/// </summary>
public record EgressPolicy
{
    /// <summary><see cref="EgressActions.Allow"/> or <see cref="EgressActions.Deny"/>: what happens to a connection no rule matches.</summary>
    [JsonPropertyName("default_action")] public string DefaultAction { get; init; } = EgressActions.Allow;

    /// <summary>The rules, in the order they are tried.</summary>
    [JsonPropertyName("rules")] public IReadOnlyList<EgressRule> Rules { get; init; } = Array.Empty<EgressRule>();

    /// <summary>A policy whose default allows: a connection no rule matches goes through.</summary>
    public static EgressPolicy AllowByDefault(params EgressRule[] rules) => new() { DefaultAction = EgressActions.Allow, Rules = rules.ToArray() };

    /// <summary>A policy whose default denies: only what a rule allows goes through.</summary>
    public static EgressPolicy DenyByDefault(params EgressRule[] rules) => new() { DefaultAction = EgressActions.Deny, Rules = rules.ToArray() };

    /// <summary>Whether everything is allowed: no rule, and the default allows.</summary>
    [JsonIgnore] public bool AllowsAll => DefaultAction == EgressActions.Allow && (Rules is null || Rules.Count == 0);

    /// <summary>The policy as POST /v1/sandboxes takes it: the default action and the rules, nothing else.</summary>
    internal JsonObject ToJson()
    {
        var rules = new JsonArray();
        foreach (EgressRule r in Rules ?? Array.Empty<EgressRule>())
        {
            rules.Add(r.ToJson());
        }
        return new JsonObject { ["default_action"] = DefaultAction, ["rules"] = rules };
    }

    /// <summary>Equal when both are of one type and hold the same default action and the same rules in the same order.</summary>
    public virtual bool Equals(EgressPolicy? other) =>
        other is not null && EqualityContract == other.EqualityContract && DefaultAction == other.DefaultAction &&
        (Rules ?? Array.Empty<EgressRule>()).SequenceEqual(other.Rules ?? Array.Empty<EgressRule>());

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(EqualityContract, DefaultAction, Rules?.Count ?? 0);

    /// <summary>The default action and every rule, so that ToString shows what the policy allows.</summary>
    protected virtual bool PrintMembers(StringBuilder builder)
    {
        builder.Append("DefaultAction = ").Append(DefaultAction)
            .Append(", Rules = [").Append(string.Join(", ", (Rules ?? Array.Empty<EgressRule>()).Select(r => r.ToString()))).Append(']');
        return true;
    }
}

/// <summary>
/// The answer of ChangeEgressAsync: the sandbox's id, its egress rules now (as every read shows them from then on), and
/// how many of its open connections the new rules closed.
/// </summary>
public sealed record EgressChange
{
    /// <summary>The sandbox's id.</summary>
    [JsonPropertyName("id")] public string Id { get; init; } = "";

    /// <summary>Its rules now.</summary>
    [JsonPropertyName("egress")] public SandboxEgress? Egress { get; init; }

    /// <summary>How many of its open connections the new rules closed; null when the sandbox service did not say.</summary>
    [JsonPropertyName("connections_closed")] public int? ConnectionsClosed { get; init; }
}

/// <summary>
/// What a sandbox may connect out to, as every read of it answers. A sandbox created without rules reads as allow, no
/// rules, <see cref="UpdatedAt"/> null. It is an <see cref="EgressPolicy"/>, so it can be given to another create as
/// it is.
/// </summary>
public sealed record SandboxEgress : EgressPolicy
{
    /// <summary>When the rules were set, or null when the sandbox has had none.</summary>
    [JsonPropertyName("updated_at")] public string? UpdatedAt { get; init; }
}

/// <summary>
/// A rule's ports as redu writes them: a number for one port, a string "a-b" for a range. They are read as strings
/// ("443", "8000-8999") and written back as redu takes them.
/// </summary>
internal sealed class PortListConverter : JsonConverter<IReadOnlyList<string>>
{
    public override IReadOnlyList<string> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
        {
            throw new JsonException("ports is an array");
        }
        var list = new List<string>();
        while (reader.Read())
        {
            switch (reader.TokenType)
            {
                case JsonTokenType.EndArray:
                    return list;
                case JsonTokenType.Number when reader.TryGetInt64(out long n):
                    list.Add(n.ToString(CultureInfo.InvariantCulture));
                    break;
                case JsonTokenType.String:
                    list.Add(reader.GetString() ?? "");
                    break;
                default:
                    throw new JsonException("a port is a whole number or a range");
            }
        }
        throw new JsonException("ports ended early");
    }

    public override void Write(Utf8JsonWriter writer, IReadOnlyList<string> value, JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        foreach (string p in value)
        {
            if (long.TryParse(p, NumberStyles.None, CultureInfo.InvariantCulture, out long n))
            {
                writer.WriteNumberValue(n);
            }
            else
            {
                writer.WriteStringValue(p);
            }
        }
        writer.WriteEndArray();
    }

    /// <summary>One port as redu takes it: "443" as 443, a range as its string.</summary>
    internal static JsonNode? ToNode(string p) =>
        long.TryParse(p, NumberStyles.None, CultureInfo.InvariantCulture, out long n) ? JsonValue.Create(n) : JsonValue.Create(p);
}

/// <summary>A field redu writes as a number or a string (a denial's rule: its number, or "default"), read as a string.</summary>
internal sealed class NumberOrStringConverter : JsonConverter<string>
{
    public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.TokenType switch
    {
        JsonTokenType.String => reader.GetString(),
        JsonTokenType.Number when reader.TryGetInt64(out long n) => n.ToString(CultureInfo.InvariantCulture),
        _ => throw new JsonException("a number or a string"),
    };

    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options)
    {
        if (long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out long n))
        {
            writer.WriteNumberValue(n);
        }
        else
        {
            writer.WriteStringValue(value);
        }
    }
}

/// <summary>The values of <see cref="SandboxSnapshot.Status"/>.</summary>
public static class SnapshotStatus
{
    /// <summary>It is still being taken.</summary>
    public const string Creating = "creating";

    /// <summary>It is taken: sandboxes can be created from it.</summary>
    public const string Available = "available";

    /// <summary>It is being deleted.</summary>
    public const string Deleting = "deleting";

    /// <summary>The take failed.</summary>
    public const string Error = "error";
}

/// <summary>
/// A snapshot of a sandbox: its files, memory and running programs at one moment. It is kept until it is deleted, also
/// after its sandbox is gone, on the server the sandbox ran on: it is not a backup. A sandbox created from it
/// (<see cref="CreateSandboxInput.Snapshot"/>) starts as the sandbox was, at its size.
/// </summary>
public sealed record SandboxSnapshot
{
    /// <summary>Its id (a UUID).</summary>
    [JsonPropertyName("id")] public string Id { get; init; } = "";

    /// <summary>The name given at the take, or null.</summary>
    [JsonPropertyName("name")] public string? Name { get; init; }

    /// <summary>The sandbox it was taken of.</summary>
    [JsonPropertyName("sandbox_id")] public string SandboxId { get; init; } = "";

    /// <summary>The sandbox's template: a sandbox created from it is recorded with this one.</summary>
    [JsonPropertyName("template")] public string Template { get; init; } = "";

    /// <summary><see cref="SnapshotStatus.Creating"/>, <see cref="SnapshotStatus.Available"/>, <see cref="SnapshotStatus.Deleting"/> or <see cref="SnapshotStatus.Error"/>.</summary>
    [JsonPropertyName("status")] public string Status { get; init; } = "";

    /// <summary>The vCPUs of a sandbox created from it.</summary>
    [JsonPropertyName("vcpus")] public int? Vcpus { get; init; }

    /// <summary>The memory of a sandbox created from it, in MB.</summary>
    [JsonPropertyName("memory_mb")] public int? MemoryMb { get; init; }

    /// <summary>The disk of a sandbox created from it, in GB.</summary>
    [JsonPropertyName("disk_gb")] public int? DiskGb { get; init; }

    /// <summary>What it holds on its server (its memory, and the blocks of its disk it used), once known.</summary>
    [JsonPropertyName("size_bytes")] public long? SizeBytes { get; init; }

    /// <summary>When it was taken.</summary>
    [JsonPropertyName("created_at")] public string? CreatedAt { get; init; }

    /// <summary>What it costs to keep; null from an API before snapshots were priced.</summary>
    [JsonPropertyName("price")] public SnapshotPrice? Price { get; init; }

    /// <summary>Whether sandboxes can be created from it now.</summary>
    [JsonIgnore] public bool IsAvailable => Status == SnapshotStatus.Available;
}

/// <summary>What a snapshot costs to keep, in GBP, from when it is taken until it is deleted (<see cref="SandboxSnapshot.Price"/>).</summary>
public sealed record SnapshotPrice
{
    /// <summary>The currency, "GBP".</summary>
    [JsonPropertyName("currency")] public string Currency { get; init; } = "";

    /// <summary>The storage rate: per GB-month of its size (a GB is 2^30 bytes, a month 730 hours).</summary>
    [JsonPropertyName("per_gb_month")] public decimal PerGbMonth { get; init; }

    /// <summary>A month of keeping it at its size; null while its size is not known (nothing is charged for it then).</summary>
    [JsonPropertyName("per_month")] public decimal? PerMonth { get; init; }
}

/// <summary>The values of <see cref="EgressEvent.Type"/>.</summary>
public static class EgressEventTypes
{
    /// <summary>The sandbox opened a connection: Host, ClaimedHost, Address, RequestedAddress, Port, Protocol.</summary>
    public const string Connect = "connect";

    /// <summary>A rule, or the default action, refused it: ConnectSeq, Rule.</summary>
    public const string Denied = "denied";

    /// <summary>It closed: ConnectSeq, BytesOut, BytesIn, DurationMs.</summary>
    public const string Closed = "closed";

    /// <summary>It failed: ConnectSeq.</summary>
    public const string Failed = "failed";

    /// <summary>It was refused before any rule saw it: Reason, Counts, and Address and Port when known.</summary>
    public const string Refused = "refused";
}

/// <summary>The values of <see cref="EgressEvent.Reason"/>, and the keys of <see cref="EgressEvent.Counts"/>.</summary>
public static class EgressRefusalReasons
{
    /// <summary>Too many of the sandbox's connections were open at once.</summary>
    public const string TooManyOpen = "too_many_open";

    /// <summary>The sandbox opened connections too fast.</summary>
    public const string TooFast = "too_fast";

    /// <summary>A local address (loopback, link-local, multicast), which a sandbox can never reach.</summary>
    public const string LocalAddress = "local_address";
}

/// <summary>
/// One entry of a sandbox's connection log (GET /v1/sandboxes/{id}/egress/log). Which fields are set depends on
/// <see cref="Type"/> (<see cref="EgressEventTypes"/>); the others are null.
/// </summary>
public sealed record EgressEvent
{
    /// <summary><see cref="Rule"/> when the default action denied the connection.</summary>
    public const string DefaultRule = "default";

    /// <summary>One of <see cref="EgressEventTypes"/>.</summary>
    [JsonPropertyName("type")] public string Type { get; init; } = "";

    /// <summary>The log's own counter: a read from it returns what comes after.</summary>
    [JsonPropertyName("seq")] public long Seq { get; init; }

    /// <summary>When it happened (ISO 8601 with milliseconds), or null.</summary>
    [JsonPropertyName("at")] public string? At { get; init; }

    /// <summary>The name the connection carried (TLS or HTTP), when the sandbox's name lookup knows it.</summary>
    [JsonPropertyName("host")] public string? Host { get; init; }

    /// <summary>A name it carried that the lookup did not know: shown, never matched by a rule.</summary>
    [JsonPropertyName("claimed_host")] public string? ClaimedHost { get; init; }

    /// <summary>The address it connected to.</summary>
    [JsonPropertyName("address")] public string? Address { get; init; }

    /// <summary>The address the sandbox asked for, when the name sent it elsewhere.</summary>
    [JsonPropertyName("requested_address")] public string? RequestedAddress { get; init; }

    /// <summary>The port it connected to.</summary>
    [JsonPropertyName("port")] public int? Port { get; init; }

    /// <summary>"tls", "http" or "tcp".</summary>
    [JsonPropertyName("protocol")] public string? Protocol { get; init; }

    /// <summary>The <see cref="Seq"/> of the connect event this one is about.</summary>
    [JsonPropertyName("connect_seq")] public long? ConnectSeq { get; init; }

    /// <summary>The number of the rule that denied it (as a string, "1" for the first), or <see cref="DefaultRule"/>.</summary>
    [JsonPropertyName("rule")]
    [JsonConverter(typeof(NumberOrStringConverter))]
    public string? Rule { get; init; }

    /// <summary>The bytes the sandbox sent on it.</summary>
    [JsonPropertyName("bytes_out")] public long? BytesOut { get; init; }

    /// <summary>The bytes it received on it.</summary>
    [JsonPropertyName("bytes_in")] public long? BytesIn { get; init; }

    /// <summary>How long it was open, in milliseconds.</summary>
    [JsonPropertyName("duration_ms")] public double? DurationMs { get; init; }

    /// <summary>Why it was refused: one of <see cref="EgressRefusalReasons"/>.</summary>
    [JsonPropertyName("reason")] public string? Reason { get; init; }

    /// <summary>How many connections were refused for each reason (keyed by <see cref="EgressRefusalReasons"/>).</summary>
    [JsonPropertyName("counts")] public IReadOnlyDictionary<string, long>? Counts { get; init; }
}

/// <summary>One page of a sandbox's connection log. Ask again from <see cref="NextSince"/> for what comes after it.</summary>
public sealed record EgressLog
{
    /// <summary>The connection events after the since asked for, oldest first. Can be empty while More is true: the records read were not connections.</summary>
    [JsonPropertyName("events")] public IReadOnlyList<EgressEvent> Events { get; init; } = Array.Empty<EgressEvent>();

    /// <summary>Where the next read starts: the last record read, so nothing is skipped or seen twice.</summary>
    [JsonPropertyName("next_since")] public long NextSince { get; init; }

    /// <summary>Whether the log may go on past <see cref="NextSince"/>.</summary>
    [JsonPropertyName("more")] public bool More { get; init; }
}

/// <summary>
/// The answer of ExtendAsync: the sandbox with its new <see cref="Sandbox.ExpiresAt"/> (null: no end, after an extend
/// with <see cref="SandboxService.NoEnd"/> or for a sandbox that had none).
/// </summary>
public sealed record ExtendedSandbox : Sandbox
{
    /// <summary>When it would have ended before this extend; null when it had no end.</summary>
    [JsonPropertyName("previous_expires_at")] public string? PreviousExpiresAt { get; init; }

    /// <summary>
    /// True when a longest life cut the ask: the platform's (MaxExpiresAt), or the account's own (30 days after its
    /// create for an account with no card, and for the free sandbox).
    /// </summary>
    [JsonPropertyName("capped")] public bool Capped { get; init; }

    /// <summary>False when it already lived longer than asked, or already had no end, so its end did not change.</summary>
    [JsonPropertyName("extended")] public bool Extended { get; init; }
}

/// <summary>
/// The answer of PauseAsync, SuspendAsync and ResumeAsync. "paused": its CPUs stop and it keeps its memory.
/// "suspended": its memory and disk are saved and its memory freed. "running": it runs again.
/// </summary>
public sealed record SandboxStateResult
{
    /// <summary>The sandbox's id.</summary>
    [JsonPropertyName("id")] public string Id { get; init; } = "";

    /// <summary>"pause", "suspend" or "resume".</summary>
    [JsonPropertyName("action")] public string Action { get; init; } = "";

    /// <summary>"running", "paused" or "suspended".</summary>
    [JsonPropertyName("status")] public string Status { get; init; } = "";

    /// <summary>True when it was in that state already: nothing changed.</summary>
    [JsonPropertyName("already")] public bool Already { get; init; }

    /// <summary>"disk" for a resume of a suspended sandbox, else null.</summary>
    [JsonPropertyName("from")] public string? From { get; init; }

    /// <summary>When it is deleted by itself, paused or not; null for a sandbox with no end.</summary>
    [JsonPropertyName("expires_at")] public string? ExpiresAt { get; init; }
}

/// <summary>
/// A part of a file read from a sandbox: <see cref="Data"/> (at most 8 MiB) starting at <see cref="Offset"/>.
/// <see cref="Next"/> is where the next part starts. <see cref="Size"/> is the file's size, or -1 while the sandbox
/// does not know it (a file that is still growing, a /proc file).
/// </summary>
public sealed record FileRange(byte[] Data, long Offset, long Next, long Size);

/// <summary>The answer of WriteFileAsync: the path and how many bytes were written.</summary>
public sealed record WrittenFile
{
    /// <summary>The path written.</summary>
    [JsonPropertyName("path")] public string Path { get; init; } = "";

    /// <summary>How many bytes were written.</summary>
    [JsonPropertyName("bytes")] public long Bytes { get; init; }
}

/// <summary>The values of <see cref="Command.Status"/>.</summary>
public static class CommandStatus
{
    /// <summary>It runs.</summary>
    public const string Running = "running";

    /// <summary>It ended (ExitCode, or Signal when a signal ended it).</summary>
    public const string Exited = "exited";

    /// <summary>Its connection to the sandbox ended without an exit (Error says how).</summary>
    public const string Lost = "lost";
}

/// <summary>The signals StopCommandAsync sends. <see cref="Term"/> is the default.</summary>
public static class Signals
{
    /// <summary>SIGTERM, the default.</summary>
    public const string Term = "TERM";

    /// <summary>SIGKILL.</summary>
    public const string Kill = "KILL";

    /// <summary>SIGINT.</summary>
    public const string Int = "INT";

    /// <summary>SIGHUP.</summary>
    public const string Hup = "HUP";

    /// <summary>SIGQUIT.</summary>
    public const string Quit = "QUIT";

    /// <summary>SIGUSR1.</summary>
    public const string Usr1 = "USR1";

    /// <summary>SIGUSR2.</summary>
    public const string Usr2 = "USR2";

    internal static readonly HashSet<string> All = new(StringComparer.Ordinal) { Term, Kill, Int, Hup, Quit, Usr1, Usr2 };
}

/// <summary>A background command, as /v1/sandboxes/{id}/commands answers it.</summary>
public record Command
{
    /// <summary>Its id.</summary>
    [JsonPropertyName("id")] public string Id { get; init; } = "";

    /// <summary><see cref="CommandStatus.Running"/>, <see cref="CommandStatus.Exited"/> or <see cref="CommandStatus.Lost"/>.</summary>
    [JsonPropertyName("status")] public string Status { get; init; } = "";

    /// <summary>Its command line, as it runs.</summary>
    [JsonPropertyName("cmdline")] public string Cmdline { get; init; } = "";

    /// <summary>Its process id in the sandbox, once known.</summary>
    [JsonPropertyName("pid")] public int? Pid { get; init; }

    /// <summary>Its exit code once it exited, null when a signal ended it.</summary>
    [JsonPropertyName("exit_code")] public int? ExitCode { get; init; }

    /// <summary>The signal that ended it, if one did.</summary>
    [JsonPropertyName("signal")] public int? Signal { get; init; }

    /// <summary>How it was lost, for <see cref="CommandStatus.Lost"/>.</summary>
    [JsonPropertyName("error")] public string? Error { get; init; }

    /// <summary>When it started.</summary>
    [JsonPropertyName("started_at")] public string? StartedAt { get; init; }

    /// <summary>When it ended.</summary>
    [JsonPropertyName("ended_at")] public string? EndedAt { get; init; }

    /// <summary>How long it ran, in milliseconds; it can carry a fraction.</summary>
    [JsonPropertyName("duration_ms")] public double? DurationMs { get; init; }

    /// <summary>How many bytes it has written to stdout so far (the sandbox keeps the last 1 MiB).</summary>
    [JsonPropertyName("stdout_bytes")] public long StdoutBytes { get; init; }

    /// <summary>How many bytes it has written to stderr so far (the sandbox keeps the last 1 MiB).</summary>
    [JsonPropertyName("stderr_bytes")] public long StderrBytes { get; init; }
}

/// <summary>A command started in the background, with the Idempotency-Key it started under and how many requests it took.</summary>
public sealed record StartedCommand : Command
{
    internal StartedCommand(Command command, string idempotencyKey, int attempts) : base(command)
    {
        IdempotencyKey = idempotencyKey;
        Attempts = attempts;
    }

    /// <summary>The Idempotency-Key it started under.</summary>
    public string IdempotencyKey { get; init; }

    /// <summary>How many requests the start took.</summary>
    public int Attempts { get; init; }
}

/// <summary>
/// One read of a background command: its state, and its output past the offsets asked for. Ask again from
/// <see cref="StdoutNext"/> and <see cref="StderrNext"/>.
/// </summary>
public sealed record CommandOutput
{
    /// <summary>The command's state.</summary>
    [JsonPropertyName("command")] public Command Command { get; init; } = new();

    /// <summary>Stdout from the offset (a UTF-8 character is never cut between two answers).</summary>
    [JsonPropertyName("stdout")] public string Stdout { get; init; } = "";

    /// <summary>Stderr from the offset.</summary>
    [JsonPropertyName("stderr")] public string Stderr { get; init; } = "";

    /// <summary>Where this stdout starts.</summary>
    [JsonPropertyName("stdout_offset")] public long StdoutOffset { get; init; }

    /// <summary>Where the next read of stdout starts.</summary>
    [JsonPropertyName("stdout_next")] public long StdoutNext { get; init; }

    /// <summary>Stdout bytes dropped before the offset asked for (the sandbox keeps the last 1 MiB).</summary>
    [JsonPropertyName("stdout_lost")] public long StdoutLost { get; init; }

    /// <summary>More stdout is ready at once.</summary>
    [JsonPropertyName("stdout_more")] public bool StdoutMore { get; init; }

    /// <summary>Where this stderr starts.</summary>
    [JsonPropertyName("stderr_offset")] public long StderrOffset { get; init; }

    /// <summary>Where the next read of stderr starts.</summary>
    [JsonPropertyName("stderr_next")] public long StderrNext { get; init; }

    /// <summary>Stderr bytes dropped before the offset asked for.</summary>
    [JsonPropertyName("stderr_lost")] public long StderrLost { get; init; }

    /// <summary>More stderr is ready at once.</summary>
    [JsonPropertyName("stderr_more")] public bool StderrMore { get; init; }
}

/// <summary>WaitForCommandAsync's answer: the command once it ended, and all of its output read while following it.</summary>
public sealed record CommandEnd(Command Command, string Stdout, string Stderr, long StdoutLost, long StderrLost);

/// <summary>One command's end, as ExecAsync answers it. Stdout and Stderr are cut at 64 KiB each.</summary>
public record ExecResult
{
    /// <summary>The exit code, null when a signal ended the command.</summary>
    [JsonPropertyName("exit_code")] public int? ExitCode { get; init; }

    /// <summary>The signal that ended it, if one did.</summary>
    [JsonPropertyName("signal")] public int? Signal { get; init; }

    /// <summary>Its stdout.</summary>
    [JsonPropertyName("stdout")] public string Stdout { get; init; } = "";

    /// <summary>Its stderr.</summary>
    [JsonPropertyName("stderr")] public string Stderr { get; init; } = "";

    /// <summary>Stdout was cut at 64 KiB.</summary>
    [JsonPropertyName("stdout_truncated")] public bool StdoutTruncated { get; init; }

    /// <summary>Stderr was cut at 64 KiB.</summary>
    [JsonPropertyName("stderr_truncated")] public bool StderrTruncated { get; init; }

    /// <summary>In milliseconds; it can carry a fraction (the API passes the engine's figure through).</summary>
    [JsonPropertyName("duration_ms")] public double? DurationMs { get; init; }

    /// <summary>True when the command resumed the sandbox from suspend before it ran.</summary>
    [JsonPropertyName("resumed")] public bool Resumed { get; init; }
}

/// <summary>A command's result, with the key it ran under and how many requests it took.</summary>
public sealed record ExecOutcome : ExecResult
{
    internal ExecOutcome(ExecResult result, string idempotencyKey, int attempts) : base(result)
    {
        IdempotencyKey = idempotencyKey;
        Attempts = attempts;
    }

    /// <summary>The Idempotency-Key it ran under.</summary>
    public string IdempotencyKey { get; init; }

    /// <summary>How many requests it took.</summary>
    public int Attempts { get; init; }
}

/// <summary>
/// The 202 of a request with no answer within redu's wait (about 40 s). Its <see cref="WorkflowId"/> is read with
/// GetRequestAsync or WaitForRequestAsync. Its ToString never shows the password.
/// </summary>
[DebuggerDisplay("PendingRequest {WorkflowId}")]
public sealed record PendingRequest
{
    /// <summary>"pending".</summary>
    [JsonPropertyName("status")] public string Status { get; init; } = "";

    /// <summary>The request's workflow id.</summary>
    [JsonPropertyName("workflow_id")] public string WorkflowId { get; init; } = "";

    /// <summary>redu's sentence.</summary>
    [JsonPropertyName("message")] public string Message { get; init; } = "";

    /// <summary>
    /// "web" on a web terminal's open (StartOpenTerminalAsync), whose 202 carries Username and Password; null otherwise. A
    /// terminal's open over the platform's websocket answers a plain 202 (no password): its WorkflowId is not read at
    /// /v1/sandboxes/requests, and the terminal is opened again instead.
    /// </summary>
    [JsonPropertyName("kind")] public string? Kind { get; init; }

    /// <summary>Set only on a web terminal's open (StartOpenTerminalAsync): the basic-auth user name.</summary>
    [JsonPropertyName("username")] public string? Username { get; init; }

    /// <summary>Set only on a terminal's open: the password, answered once, here, and never again.</summary>
    [JsonPropertyName("password")]
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    public string? Password { get; init; }

    /// <summary>Set only on a terminal's open: redu's sentence about the terminal.</summary>
    [JsonPropertyName("note")] public string? Note { get; init; }

    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("Status = ").Append(Status)
            .Append(", WorkflowId = ").Append(WorkflowId)
            .Append(", Message = ").Append(Message)
            .Append(", Kind = ").Append(Kind)
            .Append(", Username = ").Append(Username)
            .Append(", Password = ").Append(Password is null ? "" : "(hidden)")
            .Append(", Note = ").Append(Note);
        return true;
    }
}

/// <summary>
/// A sandbox's web terminal: a root shell in the browser at <see cref="Url"/>, behind HTTP basic auth with
/// <see cref="Username"/> and <see cref="Password"/>, for a sandbox made with Public where the platform offers no
/// terminal over its websocket (<see cref="TerminalKinds.Web"/>). Anyone with the URL and the password has the shell.
/// Its ToString never shows the password.
/// </summary>
[DebuggerDisplay("Terminal {Url}")]
public sealed record Terminal : IOpenedTerminal
{
    /// <summary><see cref="TerminalKinds.Web"/>.</summary>
    [JsonIgnore] public string Kind => TerminalKinds.Web;

    /// <summary>The id of the terminal's public name (port 7681). CloseTerminalAsync removes it.</summary>
    [JsonPropertyName("dns_id")] public string DnsId { get; init; } = "";

    /// <summary>The name.</summary>
    [JsonPropertyName("domain")] public string Domain { get; init; } = "";

    /// <summary>7681.</summary>
    [JsonPropertyName("port")] public int Port { get; init; }

    /// <summary>Where to open it.</summary>
    [JsonPropertyName("url")] public string Url { get; init; } = "";

    /// <summary>The basic-auth user name.</summary>
    [JsonPropertyName("username")] public string Username { get; init; } = "";

    /// <summary>
    /// Answered once, by the open, and not kept anywhere. To get a new one, open the terminal again: the old one stops
    /// working, the URL stays. Empty on a terminal read back from GetRequestAsync.
    /// </summary>
    [JsonPropertyName("password")]
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    public string Password { get; init; } = "";

    /// <summary>redu's sentence about the terminal.</summary>
    [JsonPropertyName("note")] public string? Note { get; init; }

    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("Kind = ").Append(Kind)
            .Append(", DnsId = ").Append(DnsId)
            .Append(", Domain = ").Append(Domain)
            .Append(", Port = ").Append(Port)
            .Append(", Url = ").Append(Url)
            .Append(", Username = ").Append(Username)
            .Append(", Password = ").Append(Password.Length == 0 ? "" : "(hidden)")
            .Append(", Note = ").Append(Note);
        return true;
    }
}

/// <summary>The values of <see cref="TerminalClosed.Terminal"/>: what the close found.</summary>
public static class TerminalStates
{
    /// <summary>A terminal was running and is stopped.</summary>
    public const string Stopped = "stopped";

    /// <summary>No terminal was running, so none was stopped.</summary>
    public const string None = "none";

    /// <summary>
    /// The terminal could not be stopped (the sandbox is paused or not running, or the stop failed). Its public name
    /// is removed, but it may run again with its old password when the sandbox runs.
    /// </summary>
    public const string NotStopped = "not_stopped";
}

/// <summary>What DELETE /v1/sandboxes/{id}/terminal found.</summary>
public sealed record TerminalClosed
{
    /// <summary>The sandbox's id.</summary>
    [JsonPropertyName("id")] public string Id { get; init; } = "";

    /// <summary><see cref="TerminalStates.Stopped"/>, <see cref="TerminalStates.None"/> or <see cref="TerminalStates.NotStopped"/>.</summary>
    [JsonPropertyName("terminal")] public string Terminal { get; init; } = "";

    /// <summary>True only when a running terminal was stopped.</summary>
    [JsonPropertyName("stopped")] public bool Stopped { get; init; }

    /// <summary>The public name removed, or null when it had none.</summary>
    [JsonPropertyName("dns_id")] public string? DnsId { get; init; }

    /// <summary>redu's sentence.</summary>
    [JsonPropertyName("note")] public string? Note { get; init; }

    /// <summary>redu's hint, when the terminal was not stopped.</summary>
    [JsonPropertyName("hint")] public string? Hint { get; init; }

    /// <summary>
    /// What the close did to the terminals opened over the platform's websocket: <see cref="PlatformTerminalStates.Ended"/>
    /// (it ended them; <see cref="PlatformTerminalsEnded"/> says how many, and a token handed out before no longer opens
    /// one) or <see cref="PlatformTerminalStates.NotClosed"/> (it could not: they end when their connection closes, after
    /// their idle timeout, or when the sandbox is deleted). Null from an API from before them.
    /// </summary>
    [JsonPropertyName("platform_terminals")] public string? PlatformTerminals { get; init; }

    /// <summary>How many terminals over the platform's websocket the close ended, on <see cref="PlatformTerminalStates.Ended"/>.</summary>
    [JsonPropertyName("platform_terminals_ended")] public int? PlatformTerminalsEnded { get; init; }

    /// <summary>redu's sentence about the terminals over the platform's websocket.</summary>
    [JsonPropertyName("platform_terminals_note")] public string? PlatformTerminalsNote { get; init; }
}

/// <summary>The values of <see cref="TerminalClosed.PlatformTerminals"/>.</summary>
public static class PlatformTerminalStates
{
    /// <summary>The close ended the terminals opened over the platform's websocket.</summary>
    public const string Ended = "ended";

    /// <summary>The close could not end them.</summary>
    public const string NotClosed = "not_closed";
}

/// <summary>What a request that answered 202 is, read from its workflow id.</summary>
public enum RequestKind
{
    /// <summary>An id of a shape this client does not know.</summary>
    Unknown,

    /// <summary>A create. A finished one sets <see cref="RequestState.Sandbox"/>.</summary>
    Create,

    /// <summary>A delete.</summary>
    Delete,

    /// <summary>A public name's add. A finished one sets <see cref="RequestState.Name"/>.</summary>
    AddPublicName,

    /// <summary>A public name's removal.</summary>
    RemovePublicName,

    /// <summary>
    /// A terminal's open or its close: they share one workflow id per sandbox. A finished one sets
    /// <see cref="RequestState.Terminal"/> (an open) or <see cref="RequestState.TerminalClosed"/> (a close).
    /// </summary>
    Terminal,

    /// <summary>An extend. A finished one sets <see cref="RequestState.Extended"/>.</summary>
    Extend,

    /// <summary>A pause, a suspend or a resume: one workflow id per sandbox. A finished one sets <see cref="RequestState.State"/>.</summary>
    StateChange,

    /// <summary>A fork. A finished one sets <see cref="RequestState.Sandbox"/>: the new copy.</summary>
    Fork,

    /// <summary>A snapshot's take: one workflow id per sandbox. A finished one sets <see cref="RequestState.Snapshot"/>.</summary>
    TakeSnapshot,

    /// <summary>A snapshot's delete.</summary>
    DeleteSnapshot,

    /// <summary>A resize: one workflow id per sandbox ("sandbox-resize-&lt;id&gt;"). A finished one sets <see cref="RequestState.Resized"/>.</summary>
    Resize,

    /// <summary>
    /// A change of a sandbox's egress rules: one workflow id per sandbox ("sandbox-egress-rules-&lt;id&gt;"). A finished
    /// one sets <see cref="RequestState.Egress"/>.
    /// </summary>
    ChangeEgress,

    /// <summary>
    /// A change of a sandbox's lifecycle: one at a time per sandbox ("sandbox-lifecycle-&lt;id&gt;"). A finished one sets
    /// <see cref="RequestState.Lifecycle"/>.
    /// </summary>
    Lifecycle,

    /// <summary>
    /// A change of a sandbox's secrets: one at a time per sandbox ("sandbox-secrets-&lt;id&gt;"). A finished one sets
    /// <see cref="RequestState.Secrets"/>.
    /// </summary>
    Secrets,

    /// <summary>
    /// A change of a sandbox's SSH keys ("sandbox-ssh-keys-&lt;id&gt;"), or a removal of every key
    /// ("sandbox-ssh-revoke-&lt;id&gt;"). A finished one sets <see cref="RequestState.Ssh"/>.
    /// </summary>
    SshKeys,

    /// <summary>
    /// A template build's start ("sandbox-template-build-&lt;uuid&gt;"). A finished one sets <see cref="RequestState.Build"/>:
    /// the build once redu accepted it (it then goes on by itself).
    /// </summary>
    TemplateBuild,

    /// <summary>A template's delete ("sandbox-template-delete-&lt;template id&gt;-&lt;uuid&gt;").</summary>
    DeleteTemplate,
}

/// <summary>
/// One read of a request that answered 202: still running (<see cref="Done"/> false), or how it ended. A request that
/// ended in a failure is thrown as the <see cref="ReduException"/> it ended with, not returned as a state.
/// </summary>
public sealed record RequestState
{
    /// <summary>Whether it has ended.</summary>
    public bool Done { get; init; }

    /// <summary>What it is.</summary>
    public RequestKind Kind { get; init; }

    /// <summary>Its workflow id.</summary>
    public string WorkflowId { get; init; } = "";

    /// <summary>redu's sentence while it is still running.</summary>
    public string? Message { get; init; }

    /// <summary>Set when a create or a fork is done (for a fork: the new copy).</summary>
    public Sandbox? Sandbox { get; init; }

    /// <summary>Set when a snapshot's take is done.</summary>
    public SandboxSnapshot? Snapshot { get; init; }

    /// <summary>Set when a public name's add is done.</summary>
    public PublicName? Name { get; init; }

    /// <summary>Set when a terminal's open is done. It carries no password: that was answered once, with the open's 202.</summary>
    public Terminal? Terminal { get; init; }

    /// <summary>Set when a terminal's close is done.</summary>
    public TerminalClosed? TerminalClosed { get; init; }

    /// <summary>Set when an extend is done.</summary>
    public ExtendedSandbox? Extended { get; init; }

    /// <summary>Set when a pause, a suspend or a resume is done.</summary>
    public SandboxStateResult? State { get; init; }

    /// <summary>Set when a resize is done: the sandbox at its new size.</summary>
    public ResizedSandbox? Resized { get; init; }

    /// <summary>Set when a change of egress rules is done: the rules now.</summary>
    public EgressChange? Egress { get; init; }

    /// <summary>Set when a lifecycle change is done: the lifecycle after it, and what it changed.</summary>
    public LifecycleChanged? Lifecycle { get; init; }

    /// <summary>Set when a change of secrets is done: the secrets now (names and hosts).</summary>
    public SandboxSecrets? Secrets { get; init; }

    /// <summary>Set when a change of SSH keys is done: the sandbox's SSH now.</summary>
    public SandboxSsh? Ssh { get; init; }

    /// <summary>Set when a template build's start is done: the build, once redu accepted it.</summary>
    public TemplateBuild? Build { get; init; }
}

/// <summary>The outcome of a Start... call: the finished value, or the 202's <see cref="PendingRequest"/>. Exactly one is set.</summary>
/// <typeparam name="T">What the request answers once it is done.</typeparam>
public sealed record Started<T> where T : class
{
    internal Started(T? value, PendingRequest? pending)
    {
        Value = value;
        Pending = pending;
    }

    /// <summary>The finished value, when redu answered at once.</summary>
    public T? Value { get; }

    /// <summary>The 202's request, when redu had not finished within its wait.</summary>
    public PendingRequest? Pending { get; }

    /// <summary>True when <see cref="Value"/> is set.</summary>
    public bool IsDone => Value is not null;
}
