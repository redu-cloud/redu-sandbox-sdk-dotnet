using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Redu.Sandbox;

// Secrets bound to hosts (PUT and DELETE /v1/sandboxes/{id}/secrets; at create, CreateSandboxInput.Secrets). The sandbox
// sees a placeholder in each secret's env variable, and the platform puts the real value into requests to its hosts
// only. A value goes out in the request that sets it and is never shown back: redu never answers one, and no answer or
// error of this client holds one. Where it is kept:
// in the sandbox's own memory, and to keep the sandbox through the platform's maintenance, in the sandbox's saved state on
// the server it runs on, readable by the platform only, removed when the sandbox is brought back. They need the API
// version of 27 Nov 2026; an API from before answers these routes 404 not_found and
// refuses Secrets at create with 400 validation_error.

public sealed partial class SandboxService
{
    /// <summary>
    /// Sends PUT /v1/sandboxes/{id}/secrets: the sandbox's secrets bound to hosts replaced by these, values included, so a
    /// change sends the whole list each time (an empty list removes them). It returns the secrets it has now, names and
    /// hosts only: a value is never shown back. A value lives in the sandbox's own memory, and to keep the sandbox through
    /// the platform's maintenance (an update or a planned restart) it is written into the sandbox's saved state on the
    /// server it runs on, readable by the platform only, and removed when the sandbox is brought back. A 202 is waited on
    /// through GET /v1/sandboxes/requests/sandbox-secrets-&lt;id&gt;; StartSetSecretsAsync does not wait.
    /// </summary>
    /// <remarks>
    /// Sending the same list again is safe; the client never sends it twice by itself, and sends no Idempotency-Key. A
    /// secret refused before anything is sent (an ArgumentException) is named by its place and name, never its value. One
    /// change at a time: 409 secrets_change_busy (the error's WorkflowId is the change under way). 409
    /// secrets_unavailable, secrets_unsupported, secrets_need_egress_filtering, sandbox_not_running; 400 secrets_refused;
    /// 502 secrets_failed, secrets_outcome_unknown (send the same list again).
    /// </remarks>
    public async Task<SandboxSecrets> SetSecretsAsync(string id, IEnumerable<SecretInput> secrets, WaitOptions? options = null, CancellationToken cancellationToken = default)
    {
        Started<SandboxSecrets> s = await StartSetSecretsAsync(id, secrets, cancellationToken).ConfigureAwait(false);
        return await WaitSecretsAsync(s, options, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Sends PUT /v1/sandboxes/{id}/secrets and does not wait: the secrets now (200), or the 202's PendingRequest.</summary>
    public Task<Started<SandboxSecrets>> StartSetSecretsAsync(string id, IEnumerable<SecretInput> secrets, CancellationToken cancellationToken = default)
    {
        string path = "/v1/sandboxes/" + Seg(id, nameof(id)) + "/secrets";
        var body = new JsonObject { ["secrets"] = SecretInput.ListJson(secrets, nameof(secrets)) };
        return ChangeSecretsAsync("PUT", path, id, body, cancellationToken);
    }

    /// <summary>
    /// Sends DELETE /v1/sandboxes/{id}/secrets: every secret of the sandbox removed. It always works, whatever the
    /// account's billing state. Answered and waited on as SetSecretsAsync; StartRemoveSecretsAsync does not wait.
    /// </summary>
    public async Task<SandboxSecrets> RemoveSecretsAsync(string id, WaitOptions? options = null, CancellationToken cancellationToken = default)
    {
        Started<SandboxSecrets> s = await StartRemoveSecretsAsync(id, cancellationToken).ConfigureAwait(false);
        return await WaitSecretsAsync(s, options, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Sends DELETE /v1/sandboxes/{id}/secrets and does not wait: the secrets now (200), or the 202's PendingRequest.</summary>
    public Task<Started<SandboxSecrets>> StartRemoveSecretsAsync(string id, CancellationToken cancellationToken = default)
    {
        string path = "/v1/sandboxes/" + Seg(id, nameof(id)) + "/secrets";
        // No body: the route takes none.
        return ChangeSecretsAsync("DELETE", path, id, null, cancellationToken);
    }

    private async Task<SandboxSecrets> WaitSecretsAsync(Started<SandboxSecrets> s, WaitOptions? options, CancellationToken ct)
    {
        if (s.Value is not null)
        {
            return s.Value;
        }
        RequestState st = await WaitForRequestAsync(s.Pending!.WorkflowId, options?.WaitTimeout, ct).ConfigureAwait(false);
        return st.Secrets ?? throw EndedWithout(200, s.Pending.WorkflowId, "redu ended the change of secrets without the secrets.");
    }

    private async Task<Started<SandboxSecrets>> ChangeSecretsAsync(string method, string path, string id, JsonObject? body, CancellationToken ct)
    {
        Answer a;
        try
        {
            a = await _t.RequestAsync(method, path, body, null, ct).ConfigureAwait(false);
        }
        catch (ReduException e) when (e.Code == SandboxErrorCodes.SecretsChangeBusy)
        {
            // one change of a sandbox's secrets at a time, under one workflow id
            ReduException c = e.Clone();
            c.WorkflowId = "sandbox-secrets-" + id;
            throw c;
        }
        if (DecodeSecrets(a) is SandboxSecrets r)
        {
            return new Started<SandboxSecrets>(r, null);
        }
        if (PendingOf(a) is PendingRequest p)
        {
            return new Started<SandboxSecrets>(null, p);
        }
        // Never Transport.Unexpected: an answer this client does not recognise could echo what the request carried.
        throw Transport.NoSecret(a, method, path, "the change of secrets");
    }
}
