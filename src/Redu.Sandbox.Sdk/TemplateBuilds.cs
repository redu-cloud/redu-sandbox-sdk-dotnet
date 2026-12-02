using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Redu.Sandbox;

// Private templates built from container images (POST, GET and DELETE /v1/sandboxes/templates/builds, DELETE
// /v1/sandboxes/templates/{template_id}). They need the API version of 27 Nov 2026; an
// API from before answers them 404 not_found.

public sealed partial class SandboxService
{
    /// <summary>
    /// Sends POST /v1/sandboxes/templates/builds: a private template of your account built from a container image. It
    /// returns the build (<see cref="TemplateBuildStatus.Queued"/>) once redu has accepted it; it then goes on by itself
    /// (pulling, unpacking, building, uploading, registering) to <see cref="TemplateBuildStatus.Done"/>, with its
    /// TemplateId, or <see cref="TemplateBuildStatus.Failed"/>, with its Error: GetTemplateBuildAsync reads it with its log.
    /// A 202 is waited on through GET /v1/sandboxes/requests/sandbox-template-build-&lt;uuid&gt;; StartBuildTemplateAsync
    /// does not wait. Once it is done, a create with Template = build.TemplateId makes sandboxes from it.
    /// </summary>
    /// <remarks>
    /// A built template is billed as stored data, as a snapshot is, from when its build is done until DeleteTemplateAsync
    /// deletes it; the build itself costs nothing. The registry credentials are sent once, for this build, and never shown
    /// by this client. One build runs at a time per account (409 template_build_in_progress), so a repeat never starts
    /// two; the client never repeats it by itself, and sends no Idempotency-Key. 409 template_name_taken,
    /// template_limit_reached, template_builds_unavailable; 429 template_build_rate_limited (never sent again by the
    /// client: it is not redu's rate limit); 400 template_build_refused; 402 spend_cap_reached.
    /// </remarks>
    public async Task<TemplateBuild> BuildTemplateAsync(TemplateBuildInput input, WaitOptions? options = null, CancellationToken cancellationToken = default)
    {
        Started<TemplateBuild> s = await StartBuildTemplateAsync(input, cancellationToken).ConfigureAwait(false);
        if (s.Value is not null)
        {
            return s.Value;
        }
        RequestState st = await WaitForRequestAsync(s.Pending!.WorkflowId, options?.WaitTimeout, cancellationToken).ConfigureAwait(false);
        return st.Build ?? throw EndedWithout(201, s.Pending.WorkflowId, "redu ended the template build's start without the build.");
    }

    /// <summary>
    /// Sends POST /v1/sandboxes/templates/builds and does not wait: the build (201), or the 202's PendingRequest (its
    /// WorkflowId is "sandbox-template-build-&lt;uuid&gt;").
    /// </summary>
    public async Task<Started<TemplateBuild>> StartBuildTemplateAsync(TemplateBuildInput input, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        const string path = "/v1/sandboxes/templates/builds";
        Answer a = await _t.RequestAsync("POST", path, input.ToJson(), null, cancellationToken).ConfigureAwait(false);
        if (a.Status == 201 && Json.ObjectOf(a.Body) is JsonElement m && DecodeBuild(m) is TemplateBuild b)
        {
            return new Started<TemplateBuild>(b, null);
        }
        if (PendingOf(a) is PendingRequest p)
        {
            return new Started<TemplateBuild>(null, p);
        }
        throw Transport.Unexpected(a, "POST", path, "the template build");
    }

    /// <summary>Reads GET /v1/sandboxes/templates/builds: your template builds, newest first, as redu last recorded them.</summary>
    public async Task<IReadOnlyList<TemplateBuild>> ListTemplateBuildsAsync(CancellationToken cancellationToken = default)
    {
        const string path = "/v1/sandboxes/templates/builds";
        Answer a = await ReadAsync(path, "the template builds", cancellationToken).ConfigureAwait(false);
        if (a.Status == 200 && Json.ObjectOf(a.Body) is JsonElement m && Json.TryField(m, "builds", out JsonElement arr) &&
            arr.ValueKind == JsonValueKind.Array)
        {
            var list = new List<TemplateBuild>();
            foreach (JsonElement e in arr.EnumerateArray())
            {
                if (e.ValueKind != JsonValueKind.Object || DecodeBuild(e) is not TemplateBuild b)
                {
                    throw Transport.Unexpected(a, "GET", path, "the template builds");
                }
                list.Add(b);
            }
            return list;
        }
        throw Transport.Unexpected(a, "GET", path, "the template builds");
    }

    /// <summary>
    /// Reads GET /v1/sandboxes/templates/builds/{build_id}: one build as it is now, with its Log. 404
    /// template_build_not_found.
    /// </summary>
    public async Task<TemplateBuild> GetTemplateBuildAsync(string buildId, CancellationToken cancellationToken = default)
    {
        string path = "/v1/sandboxes/templates/builds/" + Seg(buildId, nameof(buildId));
        Answer a = await ReadAsync(path, "the template build", cancellationToken).ConfigureAwait(false);
        if (a.Status == 200 && Json.ObjectOf(a.Body) is JsonElement m && DecodeBuild(m) is TemplateBuild b)
        {
            return b;
        }
        throw Transport.Unexpected(a, "GET", path, "the template build");
    }

    /// <summary>
    /// Sends DELETE /v1/sandboxes/templates/builds/{build_id} once: a build still running is cancelled
    /// (<see cref="TemplateBuildCancelStatus.Cancelling"/>: it stops at its next step, cleans up and then reads failed;
    /// cancel it again to forget it), one that is registering its template can no longer be stopped
    /// (<see cref="TemplateBuildCancelStatus.Finishing"/>), and one that ended is forgotten
    /// (<see cref="TemplateBuildCancelStatus.Forgotten"/>: no longer listed; the template it made stays, billed until
    /// DeleteTemplateAsync deletes it). <see cref="TemplateBuildCancelStatus.Pending"/>: redu had no answer within its wait;
    /// cancel it again in a moment (ListTemplateBuildsAsync shows the build until it is forgotten). 404
    /// template_build_not_found.
    /// </summary>
    public async Task<TemplateBuildCancel> CancelTemplateBuildAsync(string buildId, CancellationToken cancellationToken = default)
    {
        string path = "/v1/sandboxes/templates/builds/" + Seg(buildId, nameof(buildId));
        // No body: the route refuses any field.
        Answer a = await _t.RequestAsync("DELETE", path, null, null, cancellationToken).ConfigureAwait(false);
        if (a.Status == 204)
        {
            return new TemplateBuildCancel { Id = buildId, Status = TemplateBuildCancelStatus.Forgotten };
        }
        if (PendingOf(a) is PendingRequest p)
        {
            return new TemplateBuildCancel { Id = buildId, Status = TemplateBuildCancelStatus.Pending, Message = p.Message, WorkflowId = p.WorkflowId };
        }
        if (a.Status == 202 && Json.ObjectOf(a.Body) is JsonElement m && Json.TryString(m, "status", out string status) &&
            status is TemplateBuildCancelStatus.Cancelling or TemplateBuildCancelStatus.Finishing)
        {
            return new TemplateBuildCancel
            {
                Id = Json.HasString(m, "id") ? m.GetProperty("id").GetString()! : buildId,
                Status = status,
                Message = Json.TryString(m, "message", out string msg) ? msg : null,
                Hint = Json.TryString(m, "hint", out string hint) ? hint : null,
            };
        }
        throw Transport.Unexpected(a, "DELETE", path, "the template build's cancel");
    }

    /// <summary>
    /// Sends DELETE /v1/sandboxes/templates/{template_id}: one of your built templates deleted (a build's TemplateId),
    /// and its storage charge ended. Sandboxes made from it keep running. It returns once it is gone (204); a 202 is
    /// waited on through GET /v1/sandboxes/requests/sandbox-template-delete-&lt;template id&gt;-&lt;uuid&gt;;
    /// StartDeleteTemplateAsync does not wait. 404 template_not_found for a template your account did not build; 409
    /// template_in_use while snapshots need it (the error's Details name them, in "snapshots": delete those first).
    /// </summary>
    public async Task DeleteTemplateAsync(string templateId, WaitOptions? options = null, CancellationToken cancellationToken = default)
    {
        PendingRequest? p = await StartDeleteTemplateAsync(templateId, cancellationToken).ConfigureAwait(false);
        if (p is not null)
        {
            await WaitForRequestAsync(p.WorkflowId, options?.WaitTimeout, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Sends DELETE /v1/sandboxes/templates/{template_id} and does not wait: null once it is gone (204), or the 202's PendingRequest.</summary>
    public Task<PendingRequest?> StartDeleteTemplateAsync(string templateId, CancellationToken cancellationToken = default)
    {
        string path = "/v1/sandboxes/templates/" + Seg(templateId, nameof(templateId));
        // No body: the route refuses any field.
        return NoContentAsync("DELETE", path, "the template's delete", cancellationToken);
    }
}
