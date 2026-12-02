using System.Text.Json.Serialization;

namespace Redu.Sandbox;

// Templates built from container images (POST, GET and DELETE /v1/sandboxes/templates/builds, DELETE
// /v1/sandboxes/templates/{template_id}), as the API of 27 Nov 2026 answers them.

/// <summary>The values of <see cref="TemplateBuild.Status"/>: under way (Queued to Registering), or ended (Done or Failed).</summary>
public static class TemplateBuildStatus
{
    /// <summary>Accepted, waiting to start.</summary>
    public const string Queued = "queued";

    /// <summary>Pulling the image.</summary>
    public const string Pulling = "pulling";

    /// <summary>Unpacking its layers.</summary>
    public const string Unpacking = "unpacking";

    /// <summary>Building the template's disk.</summary>
    public const string Building = "building";

    /// <summary>Uploading it.</summary>
    public const string Uploading = "uploading";

    /// <summary>Registering the template: a cancel no longer stops it.</summary>
    public const string Registering = "registering";

    /// <summary>Done: <see cref="TemplateBuild.TemplateId"/> is the template it made.</summary>
    public const string Done = "done";

    /// <summary>Failed (or cancelled): <see cref="TemplateBuild.Error"/> says why.</summary>
    public const string Failed = "failed";
}

/// <summary>
/// A build of a private template from a container image (BuildTemplateAsync, GetTemplateBuildAsync). Once it is
/// <see cref="TemplateBuildStatus.Done"/>, a create takes <see cref="TemplateId"/> (or its name) as its Template.
/// </summary>
public sealed record TemplateBuild
{
    /// <summary>The build's id.</summary>
    [JsonPropertyName("id")] public string Id { get; init; } = "";

    /// <summary>The template's name.</summary>
    [JsonPropertyName("name")] public string Name { get; init; } = "";

    /// <summary>The container image it is built from.</summary>
    [JsonPropertyName("image")] public string Image { get; init; } = "";

    /// <summary>One of <see cref="TemplateBuildStatus"/>, or another value of redu's.</summary>
    [JsonPropertyName("status")] public string Status { get; init; } = "";

    /// <summary>The template it made, once it is done: create a sandbox with it as the Template.</summary>
    [JsonPropertyName("template_id")] public string? TemplateId { get; init; }

    /// <summary>The image's digest, once it is pulled.</summary>
    [JsonPropertyName("digest")] public string? Digest { get; init; }

    /// <summary>Why it failed, when it did.</summary>
    [JsonPropertyName("error")] public string? Error { get; init; }

    /// <summary>The size of the template it made: what it is billed for while it is kept.</summary>
    [JsonPropertyName("size_bytes")] public long? SizeBytes { get; init; }

    /// <summary>Its sandboxes' default vCPUs.</summary>
    [JsonPropertyName("vcpus")] public int? Vcpus { get; init; }

    /// <summary>Its sandboxes' default memory, in MB.</summary>
    [JsonPropertyName("memory_mb")] public int? MemoryMb { get; init; }

    /// <summary>Its sandboxes' default disk, in GB.</summary>
    [JsonPropertyName("disk_gb")] public int? DiskGb { get; init; }

    /// <summary>True once a cancel was asked for.</summary>
    [JsonPropertyName("cancel_requested")] public bool CancelRequested { get; init; }

    /// <summary>When it was accepted.</summary>
    [JsonPropertyName("created_at")] public string? CreatedAt { get; init; }

    /// <summary>When it started.</summary>
    [JsonPropertyName("started_at")] public string? StartedAt { get; init; }

    /// <summary>When it ended.</summary>
    [JsonPropertyName("finished_at")] public string? FinishedAt { get; init; }

    /// <summary>What a month of keeping its template costs: a built template is billed as a snapshot is, until it is deleted.</summary>
    [JsonPropertyName("price")] public SnapshotPrice? Price { get; init; }

    /// <summary>Its log: on GetTemplateBuildAsync only, null elsewhere.</summary>
    [JsonPropertyName("log")] public string? Log { get; init; }

    /// <summary>Whether it has ended: done or failed.</summary>
    [JsonIgnore] public bool HasEnded => Status is TemplateBuildStatus.Done or TemplateBuildStatus.Failed;
}

/// <summary>The values of <see cref="TemplateBuildCancel.Status"/>.</summary>
public static class TemplateBuildCancelStatus
{
    /// <summary>A build that had ended is no longer listed; the template it made stays, billed until it is deleted.</summary>
    public const string Forgotten = "forgotten";

    /// <summary>A running build stops at its next step, cleans up, and then reads failed. Cancel it again to forget it.</summary>
    public const string Cancelling = "cancelling";

    /// <summary>Too late to stop: it is registering its template, and will be done in a moment.</summary>
    public const string Finishing = "finishing";

    /// <summary>redu had no answer within its wait: cancel it again in a moment.</summary>
    public const string Pending = "pending";
}

/// <summary>What CancelTemplateBuildAsync did.</summary>
public sealed record TemplateBuildCancel
{
    /// <summary>The build's id.</summary>
    public string Id { get; init; } = "";

    /// <summary>One of <see cref="TemplateBuildCancelStatus"/>.</summary>
    public string Status { get; init; } = "";

    /// <summary>redu's sentence, when it sent one.</summary>
    public string? Message { get; init; }

    /// <summary>redu's hint, on <see cref="TemplateBuildCancelStatus.Finishing"/>.</summary>
    public string? Hint { get; init; }

    /// <summary>On <see cref="TemplateBuildCancelStatus.Pending"/>: the request's id. It is not read at /v1/sandboxes/requests: cancel again instead.</summary>
    public string? WorkflowId { get; init; }
}
