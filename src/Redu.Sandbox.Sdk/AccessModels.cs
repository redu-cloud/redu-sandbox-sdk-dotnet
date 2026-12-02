using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Serialization;

namespace Redu.Sandbox;

// Secrets bound to hosts (PUT and DELETE /v1/sandboxes/{id}/secrets), SSH (/v1/sandboxes/{id}/ssh) and the sessions
// through the platform's websocket (a terminal, an SSH connection), as the API of 27 Nov 2026 answers them
//. A session's token
// opens it: no ToString of these types shows a token, and the answers that carry one are never copied into an error.

/// <summary>A secret as redu shows it: its name and the hosts it may be sent to, never its value.</summary>
public sealed record SecretView
{
    /// <summary>The env variable it is placed in.</summary>
    [JsonPropertyName("name")] public string Name { get; init; } = "";

    /// <summary>The host names it may be sent to.</summary>
    [JsonPropertyName("hosts")] public IReadOnlyList<string> Hosts { get; init; } = Array.Empty<string>();

    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("Name = ").Append(Name).Append(", Hosts = [").Append(string.Join(", ", Hosts ?? Array.Empty<string>())).Append(']');
        return true;
    }
}

/// <summary>The answer of SetSecretsAsync and RemoveSecretsAsync: the secrets the sandbox has now, names and hosts only.</summary>
public sealed record SandboxSecrets
{
    /// <summary>The sandbox's id.</summary>
    [JsonPropertyName("id")] public string Id { get; init; } = "";

    /// <summary>Its secrets now; empty when it has none.</summary>
    [JsonPropertyName("secrets")] public IReadOnlyList<SecretView> Secrets { get; init; } = Array.Empty<SecretView>();

    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("Id = ").Append(Id).Append(", Secrets = [").Append(string.Join(", ", Secrets ?? Array.Empty<SecretView>())).Append(']');
        return true;
    }
}

/// <summary>The values of <see cref="SandboxSsh.Server"/>.</summary>
public static class SshServerStates
{
    /// <summary>The sandbox's SSH server runs: it has at least one key.</summary>
    public const string Running = "running";

    /// <summary>It is stopped: no key was added, or every key was removed.</summary>
    public const string Stopped = "stopped";
}

/// <summary>One authorized key of a sandbox (public data).</summary>
public sealed record SshKey
{
    /// <summary>Its type, such as ssh-ed25519.</summary>
    [JsonPropertyName("type")] public string Type { get; init; } = "";

    /// <summary>Its SHA256 fingerprint, as ssh-keygen -lf prints it: RemoveSshKeyAsync takes it.</summary>
    [JsonPropertyName("fingerprint")] public string Fingerprint { get; init; } = "";

    /// <summary>Its comment.</summary>
    [JsonPropertyName("comment")] public string Comment { get; init; } = "";
}

/// <summary>One host key of a sandbox's SSH server.</summary>
public sealed record SshHostKey
{
    /// <summary>Its type.</summary>
    [JsonPropertyName("type")] public string Type { get; init; } = "";

    /// <summary>Its SHA256 fingerprint.</summary>
    [JsonPropertyName("fingerprint")] public string Fingerprint { get; init; } = "";

    /// <summary>The key itself, as a known_hosts line holds it.</summary>
    [JsonPropertyName("key")] public string Key { get; init; } = "";
}

/// <summary>How to connect to a sandbox over SSH through the platform.</summary>
public sealed record SshConnect
{
    /// <summary>"root".</summary>
    [JsonPropertyName("user")] public string User { get; init; } = "";

    /// <summary>The name its host keys are pinned under in known_hosts: the sandbox's id.</summary>
    [JsonPropertyName("host_key_alias")] public string HostKeyAlias { get; init; } = "";

    /// <summary>The ssh command, with <see cref="SshConfig"/> in ~/.ssh/config.</summary>
    [JsonPropertyName("ssh")] public string Ssh { get; init; } = "";

    /// <summary>An ssh_config block whose ProxyCommand opens a new session for each connection.</summary>
    [JsonPropertyName("ssh_config")] public string SshConfig { get; init; } = "";

    /// <summary>redu's sentence about how to connect.</summary>
    [JsonPropertyName("note")] public string? Note { get; init; }
}

/// <summary>
/// A sandbox's SSH (GetSshAsync, and every change of its keys): whether its SSH server runs, its authorized keys, its
/// host keys with the known_hosts lines that pin them, and how to connect.
/// </summary>
public sealed record SandboxSsh
{
    /// <summary>The sandbox's id.</summary>
    [JsonPropertyName("id")] public string Id { get; init; } = "";

    /// <summary><see cref="SshServerStates.Running"/> or <see cref="SshServerStates.Stopped"/>.</summary>
    [JsonPropertyName("server")] public string Server { get; init; } = "";

    /// <summary>Its authorized keys.</summary>
    [JsonPropertyName("keys")] public IReadOnlyList<SshKey> Keys { get; init; } = Array.Empty<SshKey>();

    /// <summary>Its SSH server's host keys.</summary>
    [JsonPropertyName("host_keys")] public IReadOnlyList<SshHostKey> HostKeys { get; init; } = Array.Empty<SshHostKey>();

    /// <summary>The known_hosts lines that pin its host keys, naming the sandbox's id.</summary>
    [JsonPropertyName("known_hosts")] public IReadOnlyList<string> KnownHosts { get; init; } = Array.Empty<string>();

    /// <summary>How to connect.</summary>
    [JsonPropertyName("connect")] public SshConnect? Connect { get; init; }
}

/// <summary>The values of <see cref="IOpenedTerminal.Kind"/>.</summary>
public static class TerminalKinds
{
    /// <summary>A terminal over the platform's websocket: a <see cref="TerminalSession"/>.</summary>
    public const string Websocket = "websocket";

    /// <summary>The web terminal of a public sandbox: a <see cref="Terminal"/>.</summary>
    public const string Web = "web";
}

/// <summary>
/// What OpenTerminalAsync answers: a <see cref="TerminalSession"/> over the platform's websocket (where the platform
/// offers terminals that way: any live sandbox, private ones included), or the <see cref="Terminal"/>, the web terminal
/// of a sandbox made with Public (elsewhere). Tell them apart with <see cref="Kind"/> or a type pattern
/// (<c>t is TerminalSession s</c>).
/// </summary>
public interface IOpenedTerminal
{
    /// <summary><see cref="TerminalKinds.Websocket"/> or <see cref="TerminalKinds.Web"/>.</summary>
    string Kind { get; }

    /// <summary>Where to open it: a websocket URL, or the web terminal's https URL.</summary>
    string Url { get; }

    /// <summary>redu's sentence about it.</summary>
    string? Note { get; }

    /// <summary>This terminal as a websocket session, or null when it is the web terminal.</summary>
    TerminalSession? AsSession() => this as TerminalSession;

    /// <summary>This terminal as the web terminal, or null when it is a websocket session.</summary>
    Terminal? AsWeb() => this as Terminal;
}

/// <summary>
/// A session through the platform's websocket: open <see cref="Url"/> within 60 seconds, once, with a websocket client
/// of your own, offering <see cref="Subprotocols"/> (or with <see cref="Token"/> as a bearer token). The token is
/// answered once: ToString never shows it, nor the subprotocols that carry it.
/// </summary>
public abstract record StreamSession
{
    /// <summary>The sandbox's id.</summary>
    [JsonPropertyName("id")] public string Id { get; init; } = "";

    /// <summary><see cref="TerminalKinds.Websocket"/>.</summary>
    [JsonIgnore] public string Kind => TerminalKinds.Websocket;

    /// <summary>The session's own id.</summary>
    [JsonPropertyName("session_id")] public string SessionId { get; init; } = "";

    /// <summary>The websocket URL to open.</summary>
    [JsonPropertyName("url")] public string Url { get; init; } = "";

    /// <summary>The one-time token: good for 60 seconds and one session, answered once and kept nowhere.</summary>
    [JsonPropertyName("token")]
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    public string Token { get; init; } = "";

    /// <summary>The websocket protocol of the session.</summary>
    [JsonPropertyName("protocol")] public string Protocol { get; init; } = "";

    /// <summary>The websocket subprotocols to offer: the protocol, and one that carries the token.</summary>
    [JsonPropertyName("subprotocols")]
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    public IReadOnlyList<string> Subprotocols { get; init; } = Array.Empty<string>();

    /// <summary>Until when the token opens the session.</summary>
    [JsonPropertyName("expires_at")] public string? ExpiresAt { get; init; }

    /// <summary>Seconds with no byte either way before the session closes.</summary>
    [JsonPropertyName("idle_timeout_s")] public int IdleTimeoutS { get; init; }

    /// <summary>redu's sentence about it.</summary>
    [JsonPropertyName("note")] public string? Note { get; init; }

    /// <summary>Every field but the token and the subprotocols that carry it.</summary>
    protected virtual bool PrintMembers(StringBuilder builder)
    {
        builder.Append("Id = ").Append(Id)
            .Append(", Kind = ").Append(Kind)
            .Append(", SessionId = ").Append(SessionId)
            .Append(", Url = ").Append(Url)
            .Append(", Token = ").Append(Token.Length == 0 ? "" : "(hidden)")
            .Append(", Protocol = ").Append(Protocol)
            .Append(", ExpiresAt = ").Append(ExpiresAt)
            .Append(", IdleTimeoutS = ").Append(IdleTimeoutS)
            .Append(", Note = ").Append(Note);
        return true;
    }
}

/// <summary>
/// A root shell in a sandbox over the platform's websocket (OpenTerminalAsync): any live sandbox, private ones included.
/// Binary messages are the terminal's input and output. ToString never shows the token.
/// </summary>
[DebuggerDisplay("TerminalSession {Url}")]
public sealed record TerminalSession : StreamSession, IOpenedTerminal
{
}

/// <summary>
/// ONE SSH connection to a sandbox through the platform's websocket (OpenSshAsync): open <see cref="StreamSession.Url"/>
/// within 60 seconds, once, or run <see cref="Ssh"/>, a ready command for this one connection (it needs websocat). The
/// sandbox's SSH server still asks for one of its keys. ToString never shows the token, nor the command that carries it.
/// </summary>
[DebuggerDisplay("SshSession {Url}")]
public sealed record SshSession : StreamSession
{
    /// <summary>"root".</summary>
    [JsonPropertyName("user")] public string User { get; init; } = "";

    /// <summary>The name the sandbox's host keys are pinned under: its id.</summary>
    [JsonPropertyName("host_key_alias")] public string HostKeyAlias { get; init; } = "";

    /// <summary>The known_hosts lines that pin the sandbox's host keys.</summary>
    [JsonPropertyName("known_hosts")] public IReadOnlyList<string> KnownHosts { get; init; } = Array.Empty<string>();

    /// <summary>A ready ssh command for this one connection, within 60 seconds. It holds the token.</summary>
    [JsonPropertyName("ssh")]
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    public string Ssh { get; init; } = "";

    /// <summary>Every field but the token, the subprotocols and the command that carry it.</summary>
    protected override bool PrintMembers(StringBuilder builder)
    {
        base.PrintMembers(builder);
        builder.Append(", User = ").Append(User)
            .Append(", HostKeyAlias = ").Append(HostKeyAlias)
            .Append(", KnownHosts = [").Append(string.Join(", ", KnownHosts ?? Array.Empty<string>())).Append(']')
            .Append(", Ssh = ").Append(Ssh.Length == 0 ? "" : "(hidden)");
        return true;
    }
}
