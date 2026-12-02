using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Redu.Sandbox;

// A root shell in a sandbox (POST and DELETE /v1/sandboxes/{id}/terminal). Where the platform offers terminals over its
// websocket (the API version of 27 Nov 2026, 27 Nov 2026), any live sandbox gets one, private ones
// included: a TerminalSession with a URL and a one-time token. Elsewhere a public sandbox gets the web terminal: a root
// shell in the browser, behind HTTP basic auth, at a public name of the sandbox's port 7681, whose password is made by
// redu for each open and answered ONCE (opened again, it restarts with a new password and keeps its URL). The answers of
// these routes carry the password or the token, so this client never copies their body into an error's Details.

public sealed partial class SandboxService
{
    /// <summary>The web terminal's port in the sandbox, the port its public name forwards to.</summary>
    public const int TerminalPort = 7681;

    /// <summary>
    /// Sends POST /v1/sandboxes/{id}/terminal: a root shell in the sandbox. <paramref name="input"/> (null for redu's
    /// defaults) sets the size and the idle timeout of a terminal over the platform's websocket; the web terminal ignores
    /// it. It returns a <see cref="TerminalSession"/> (<see cref="TerminalKinds.Websocket"/>) or a <see cref="Terminal"/>
    /// (<see cref="TerminalKinds.Web"/>).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Where the platform offers terminals over its websocket, any live sandbox gets one, private ones included: a
    /// TerminalSession with a URL and a one-time token, good for 60 seconds and one session; connect with a websocket
    /// client of your own. When redu answers 202 (a suspended sandbox is woken first), it keeps no token for later and
    /// says to open it again, so the client does, after the poll interval, up to <see cref="SessionOpenAttempts"/>
    /// requests in all, then throws still_pending (status 202, with the last request's WorkflowId). 409
    /// sandbox_not_running.
    /// </para>
    /// <para>
    /// Elsewhere, a sandbox made with Public gets the web terminal: a Terminal with its Url, Username and Password once it
    /// serves (201). When redu answers 202, the request is waited on and the password from the 202 is kept in the
    /// Terminal returned. 409 sandbox_not_public for a sandbox made without Public, 409 terminal_busy while it is being
    /// opened or closed. If the wait fails (wait_timeout), the password the 202 carried is lost with it, and the terminal
    /// may still open with it: use StartOpenTerminalAsync to keep the password across a long wait, or open it again.
    /// </para>
    /// <para>No error of this client ever holds a token or a password.</para>
    /// </remarks>
    public async Task<IOpenedTerminal> OpenTerminalAsync(string id, TerminalInput? input = null, WaitOptions? options = null, CancellationToken cancellationToken = default)
    {
        string path = "/v1/sandboxes/" + Seg(id, nameof(id)) + "/terminal";
        string? workflowId = null;
        for (int attempt = 1; attempt <= SessionOpenAttempts; attempt++)
        {
            if (attempt > 1)
            {
                await SleepBeforeAsync(path, workflowId, cancellationToken).ConfigureAwait(false);
            }
            Started<IOpenedTerminal> s = await StartOpenTerminalAsync(id, input, cancellationToken).ConfigureAwait(false);
            if (s.Value is not null)
            {
                return s.Value;
            }
            PendingRequest p = s.Pending!;
            if (p.Kind == TerminalKinds.Web || p.Password is not null)
            {
                // the web terminal: its password now, its URL at the request's end
                RequestState st = await WaitForRequestAsync(p.WorkflowId, options?.WaitTimeout, cancellationToken).ConfigureAwait(false);
                if (st.Terminal is null)
                {
                    throw EndedWithout(200, p.WorkflowId, "redu ended the terminal's open without a terminal.");
                }
                return st.Terminal with
                {
                    Password = p.Password ?? "",
                    Username = string.IsNullOrEmpty(st.Terminal.Username) ? p.Username ?? "" : st.Terminal.Username,
                    Note = string.IsNullOrEmpty(st.Terminal.Note) ? p.Note : st.Terminal.Note,
                };
            }
            // a terminal over the websocket that was not ready within redu's wait: its token is not kept, open it again
            workflowId = p.WorkflowId;
        }
        throw SessionStillPending(path, workflowId, "terminal");
    }

    /// <summary>
    /// Sends POST /v1/sandboxes/{id}/terminal once and does not wait: the terminal (201), or the 202's PendingRequest. A
    /// web terminal's 202 (Kind "web") carries the Username and the Password (answered only there) while the URL is read
    /// with GetRequestAsync or WaitForRequestAsync. A websocket terminal's 202 carries neither: its WorkflowId is not read
    /// at /v1/sandboxes/requests, and the terminal is opened again instead. A lost answer is never sent again by this
    /// client: a second open makes a new password or token, which only that second answer carries.
    /// </summary>
    public async Task<Started<IOpenedTerminal>> StartOpenTerminalAsync(string id, TerminalInput? input = null, CancellationToken cancellationToken = default)
    {
        string path = "/v1/sandboxes/" + Seg(id, nameof(id)) + "/terminal";
        // strict, and no body is fine (the web terminal takes none of its fields). No
        // Idempotency-Key: redu never stores this route's answer.
        Answer a = await _t.RequestAsync("POST", path, input?.ToJson(), null, cancellationToken).ConfigureAwait(false);
        if (DecodeSession<TerminalSession>(a) is TerminalSession session)
        {
            return new Started<IOpenedTerminal>(session, null);
        }
        // the web terminal: kind "web", or no kind at all from an API from before the websocket terminal
        if (Json.ObjectOf(a.Body) is JsonElement m && (!Json.Has(m, "kind") || (Json.TryString(m, "kind", out string kind) && kind == TerminalKinds.Web)) &&
            DecodeWith<Terminal>(a, 201, "url") is Terminal t)
        {
            return new Started<IOpenedTerminal>(t, null);
        }
        if (PendingOf(a) is PendingRequest p)
        {
            return new Started<IOpenedTerminal>(null, p);
        }
        // Never Transport.Unexpected: this route's 201 and 202 carry a password or a token.
        throw Transport.NoSecret(a, "POST", path, "the terminal's open");
    }

    /// <summary>
    /// Sends DELETE /v1/sandboxes/{id}/terminal: the web terminal stopped and its public name removed, answered with what
    /// the stop found (<see cref="TerminalClosed.Terminal"/> is stopped, none or not_stopped). It also ends the terminals
    /// opened over the platform's websocket where it can (<see cref="TerminalClosed.PlatformTerminals"/>). A 202 is waited
    /// on. A sandbox with no terminal is closed all the same.
    /// </summary>
    public async Task<TerminalClosed> CloseTerminalAsync(string id, WaitOptions? options = null, CancellationToken cancellationToken = default)
    {
        Started<TerminalClosed> s = await StartCloseTerminalAsync(id, cancellationToken).ConfigureAwait(false);
        if (s.Value is not null)
        {
            return s.Value;
        }
        RequestState st = await WaitForRequestAsync(s.Pending!.WorkflowId, options?.WaitTimeout, cancellationToken).ConfigureAwait(false);
        return st.TerminalClosed ?? throw EndedWithout(201, s.Pending.WorkflowId, "redu ended the terminal's close without saying what it found.");
    }

    /// <summary>Sends DELETE /v1/sandboxes/{id}/terminal and does not wait: what the close found (200), or the 202's PendingRequest.</summary>
    public async Task<Started<TerminalClosed>> StartCloseTerminalAsync(string id, CancellationToken cancellationToken = default)
    {
        string path = "/v1/sandboxes/" + Seg(id, nameof(id)) + "/terminal";
        Answer a = await _t.RequestAsync("DELETE", path, null, null, cancellationToken).ConfigureAwait(false);
        if (DecodeWith<TerminalClosed>(a, 200, "terminal") is TerminalClosed c)
        {
            return new Started<TerminalClosed>(c, null);
        }
        if (PendingOf(a) is PendingRequest p)
        {
            return new Started<TerminalClosed>(null, p);
        }
        throw Transport.Unexpected(a, "DELETE", path, "the terminal's close");
    }
}
