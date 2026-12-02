using System;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Redu.Sandbox;

// SSH into a sandbox through the platform: its keys (GET /v1/sandboxes/{id}/ssh, POST and DELETE
// /v1/sandboxes/{id}/ssh/keys) and one connection at a time (POST /v1/sandboxes/{id}/ssh), any live sandbox, private ones
// included. A connection's token is answered once and opens one session: no error of this client holds it. They need the
// API version of 27 Nov 2026 and a platform that offers them (409 ssh_unavailable
// elsewhere); an API from before answers 404 not_found.

public sealed partial class SandboxService
{
    /// <summary>
    /// Reads GET /v1/sandboxes/{id}/ssh: whether the sandbox's SSH server runs, its authorized keys (type, fingerprint,
    /// comment), its host keys with the known_hosts lines that pin them, and how to connect (an ssh_config block and the
    /// ssh command). A read: a 202 or a lost answer is read again. 409 ssh_unavailable.
    /// </summary>
    public async Task<SandboxSsh> GetSshAsync(string id, CancellationToken cancellationToken = default)
    {
        string path = "/v1/sandboxes/" + Seg(id, nameof(id)) + "/ssh";
        Answer a = await ReadAsync(path, "the sandbox's SSH", cancellationToken).ConfigureAwait(false);
        return DecodeSsh(a) ?? throw Transport.Unexpected(a, "GET", path, "the sandbox's SSH");
    }

    /// <summary>
    /// Sends POST /v1/sandboxes/{id}/ssh/keys: one public key (one line of a .pub file) added, and the sandbox's SSH server
    /// started with it (keys only, root). It returns the sandbox's SSH; a key already there is answered as it is. A 202 is
    /// waited on through GET /v1/sandboxes/requests/sandbox-ssh-keys-&lt;id&gt;; StartAddSshKeyAsync does not wait.
    /// </summary>
    /// <remarks>
    /// An API key needs sandbox:ssh (a key with it is root in the sandbox). The client never sends it twice by itself.
    /// 409 ssh_keys_busy (the error's WorkflowId is the change under way), ssh_unavailable, ssh_unsupported (its template
    /// has no SSH server), ssh_keys_revoked; 400 ssh_key_refused (redu never echoes the line); 403
    /// denied_by_sandbox_rules; 502 ssh_failed, ssh_outcome_unknown (GetSshAsync, then add it again).
    /// </remarks>
    public async Task<SandboxSsh> AddSshKeyAsync(string id, string key, WaitOptions? options = null, CancellationToken cancellationToken = default)
    {
        Started<SandboxSsh> s = await StartAddSshKeyAsync(id, key, cancellationToken).ConfigureAwait(false);
        return await WaitSshAsync(s, options, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Sends POST /v1/sandboxes/{id}/ssh/keys and does not wait: the sandbox's SSH (200), or the 202's PendingRequest.</summary>
    public Task<Started<SandboxSsh>> StartAddSshKeyAsync(string id, string key, CancellationToken cancellationToken = default)
    {
        string path = "/v1/sandboxes/" + Seg(id, nameof(id)) + "/ssh/keys";
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new ArgumentException("redu: key is one public key: the one line of a .pub file", nameof(key));
        }
        return ChangeSshAsync("POST", path, id, new JsonObject { ["key"] = key }, cancellationToken);
    }

    /// <summary>
    /// Sends DELETE /v1/sandboxes/{id}/ssh/keys?fingerprint=: one key removed by its SHA256 fingerprint (as GetSshAsync
    /// lists it, or ssh-keygen -lf prints it; its + and / are sent escaped). A key already gone is answered as it is. It
    /// always works, whatever the account's billing state. Answered and waited on as AddSshKeyAsync;
    /// StartRemoveSshKeyAsync does not wait.
    /// </summary>
    public async Task<SandboxSsh> RemoveSshKeyAsync(string id, string fingerprint, WaitOptions? options = null, CancellationToken cancellationToken = default)
    {
        Started<SandboxSsh> s = await StartRemoveSshKeyAsync(id, fingerprint, cancellationToken).ConfigureAwait(false);
        return await WaitSshAsync(s, options, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Sends DELETE /v1/sandboxes/{id}/ssh/keys?fingerprint= and does not wait: the sandbox's SSH (200), or the 202's PendingRequest.</summary>
    public Task<Started<SandboxSsh>> StartRemoveSshKeyAsync(string id, string fingerprint, CancellationToken cancellationToken = default)
    {
        string path = "/v1/sandboxes/" + Seg(id, nameof(id)) + "/ssh/keys?fingerprint=" + Seg(fingerprint, nameof(fingerprint));
        // No body: the route takes none.
        return ChangeSshAsync("DELETE", path, id, null, cancellationToken);
    }

    /// <summary>
    /// Sends DELETE /v1/sandboxes/{id}/ssh/keys?all=true: every key removed and the SSH server stopped, which also ends the
    /// SSH sessions open through the platform. It never waits behind another change of the keys. A 202 is waited on
    /// through GET /v1/sandboxes/requests/sandbox-ssh-revoke-&lt;id&gt;; StartRemoveAllSshKeysAsync does not wait.
    /// </summary>
    public async Task<SandboxSsh> RemoveAllSshKeysAsync(string id, WaitOptions? options = null, CancellationToken cancellationToken = default)
    {
        Started<SandboxSsh> s = await StartRemoveAllSshKeysAsync(id, cancellationToken).ConfigureAwait(false);
        return await WaitSshAsync(s, options, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Sends DELETE /v1/sandboxes/{id}/ssh/keys?all=true and does not wait: the sandbox's SSH (200), or the 202's PendingRequest.</summary>
    public Task<Started<SandboxSsh>> StartRemoveAllSshKeysAsync(string id, CancellationToken cancellationToken = default)
    {
        string path = "/v1/sandboxes/" + Seg(id, nameof(id)) + "/ssh/keys?all=true";
        return ChangeSshAsync("DELETE", path, id, null, cancellationToken);
    }

    private async Task<SandboxSsh> WaitSshAsync(Started<SandboxSsh> s, WaitOptions? options, CancellationToken ct)
    {
        if (s.Value is not null)
        {
            return s.Value;
        }
        RequestState st = await WaitForRequestAsync(s.Pending!.WorkflowId, options?.WaitTimeout, ct).ConfigureAwait(false);
        return st.Ssh ?? throw EndedWithout(200, s.Pending.WorkflowId, "redu ended the change of SSH keys without the sandbox's SSH.");
    }

    private async Task<Started<SandboxSsh>> ChangeSshAsync(string method, string path, string id, JsonObject? body, CancellationToken ct)
    {
        Answer a;
        try
        {
            a = await _t.RequestAsync(method, path, body, null, ct).ConfigureAwait(false);
        }
        catch (ReduException e) when (e.Code == SandboxErrorCodes.SshKeysBusy)
        {
            // one change of a sandbox's SSH keys at a time, under one workflow id
            ReduException c = e.Clone();
            c.WorkflowId = "sandbox-ssh-keys-" + id;
            throw c;
        }
        if (DecodeSsh(a) is SandboxSsh r)
        {
            return new Started<SandboxSsh>(r, null);
        }
        if (PendingOf(a) is PendingRequest p)
        {
            return new Started<SandboxSsh>(null, p);
        }
        throw Transport.Unexpected(a, method, path, "the change of SSH keys");
    }

    /// <summary>
    /// Sends POST /v1/sandboxes/{id}/ssh: ONE SSH connection to the sandbox through the platform, any live sandbox of
    /// yours, private ones included: a websocket URL and a one-time token (60 seconds, once), the known_hosts lines to
    /// pin, and a ready ssh command for that one connection (it needs websocat). The sandbox's SSH server still asks for
    /// one of its keys (AddSshKeyAsync). <paramref name="idleTimeoutS"/>: 60 to 3600 seconds with no byte either way
    /// before it closes (null: the platform's own).
    /// </summary>
    /// <remarks>
    /// When redu answers 202 (a suspended sandbox is woken first), it keeps no token for later, so the client asks again
    /// after the poll interval, up to <see cref="SessionOpenAttempts"/> requests in all, then throws still_pending (status
    /// 202, with the last request's WorkflowId); StartOpenSshAsync hands the 202 back instead. A lost answer is never sent
    /// again. An API key needs sandbox:ssh_connect. No error of this client ever holds the token. 409 ssh_unavailable,
    /// sandbox_not_running; 403 denied_by_sandbox_rules.
    /// </remarks>
    public async Task<SshSession> OpenSshAsync(string id, int? idleTimeoutS = null, CancellationToken cancellationToken = default)
    {
        string path = "/v1/sandboxes/" + Seg(id, nameof(id)) + "/ssh";
        string? workflowId = null;
        for (int attempt = 1; attempt <= SessionOpenAttempts; attempt++)
        {
            if (attempt > 1)
            {
                await SleepBeforeAsync(path, workflowId, cancellationToken).ConfigureAwait(false);
            }
            Started<SshSession> s = await StartOpenSshAsync(id, idleTimeoutS, cancellationToken).ConfigureAwait(false);
            if (s.Value is not null)
            {
                return s.Value;
            }
            workflowId = s.Pending!.WorkflowId;
        }
        throw SessionStillPending(path, workflowId, "SSH connection");
    }

    /// <summary>
    /// Sends POST /v1/sandboxes/{id}/ssh once and does not wait: the connection (201), or the 202's PendingRequest, whose
    /// WorkflowId is not read at /v1/sandboxes/requests: open it again instead.
    /// </summary>
    public async Task<Started<SshSession>> StartOpenSshAsync(string id, int? idleTimeoutS = null, CancellationToken cancellationToken = default)
    {
        string path = "/v1/sandboxes/" + Seg(id, nameof(id)) + "/ssh";
        // strict, and no body is fine. No Idempotency-Key: redu never stores this route's answer.
        JsonObject? body = idleTimeoutS is int t ? new JsonObject { ["idle_timeout_s"] = t } : null;
        Answer a = await _t.RequestAsync("POST", path, body, null, cancellationToken).ConfigureAwait(false);
        if (DecodeSession<SshSession>(a) is SshSession session)
        {
            return new Started<SshSession>(session, null);
        }
        if (PendingOf(a) is PendingRequest p)
        {
            return new Started<SshSession>(null, p);
        }
        // Never Transport.Unexpected: a 201 carries the session's token.
        throw Transport.NoSecret(a, "POST", path, "the SSH connection's open");
    }

    /// <summary>A session through the platform's websocket: its 201 carries kind "websocket", a URL and a one-time token.</summary>
    internal static T? DecodeSession<T>(Answer a) where T : StreamSession =>
        a.Status == 201 && Json.ObjectOf(a.Body) is JsonElement m && Json.TryString(m, "kind", out string kind) &&
        kind == TerminalKinds.Websocket && Json.HasString(m, "url") && Json.HasString(m, "token")
            ? Json.Decode<T>(m)
            : null;

    /// <summary>Waits the poll interval before a session is asked for again; a cancel keeps the last request's WorkflowId.</summary>
    private async Task SleepBeforeAsync(string path, string? workflowId, CancellationToken ct)
    {
        try
        {
            await Transport.SleepAsync(_t.PollInterval, "POST", path, ct).ConfigureAwait(false);
        }
        catch (ReduException e) when (workflowId is not null)
        {
            e.WorkflowId = workflowId;
            throw;
        }
    }

    /// <summary>A session through the platform that was still not ready after <see cref="SessionOpenAttempts"/> requests.</summary>
    private static ReduException SessionStillPending(string path, string? workflowId, string what) =>
        new(202, ReduErrorCodes.StillPending, $"redu had no {what} ready after {SessionOpenAttempts} tries.")
        {
            Method = "POST",
            Path = path,
            WorkflowId = workflowId,
            Hint = "A suspended sandbox is woken first, which can take a minute or two: open it again in a moment.",
        };
}
