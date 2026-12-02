using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Redu.Sandbox;

// Background commands: /v1/sandboxes/{id}/commands. They need the redu API version that adds them; an API from before
// answers 404 not_found.

public sealed partial class SandboxService
{
    /// <summary>The longest wait GetCommandAsync takes: 20 s.</summary>
    public const int CommandWaitMaxMs = 20000;

    /// <summary>The command of an answer {command: {...}}, or null.</summary>
    private static Command? CommandOf(Answer a)
    {
        if (Json.ObjectOf(a.Body) is not JsonElement m || !Json.TryField(m, "command", out JsonElement c) ||
            !Json.HasString(c, "id") || !Json.HasString(c, "status"))
        {
            return null;
        }
        return Json.Decode<Command>(c);
    }

    private static string CommandPath(string id, string commandId) =>
        "/v1/sandboxes/" + Seg(id, nameof(id)) + "/commands/" + Seg(commandId, nameof(commandId));

    /// <summary>
    /// Sends POST /v1/sandboxes/{id}/commands: a command started in the background (at most an hour, TimeoutMs),
    /// returned at once with its state. Read its output with GetCommandAsync, FollowCommandAsync or WaitForCommandAsync;
    /// end it with StopCommandAsync. At most 16 run at once per sandbox (429 sandbox_busy).
    /// </summary>
    /// <remarks>
    /// It is sent within 30 s of its request or never, as with ExecAsync, and follows ExecAsync's rules for a lost answer
    /// and its Idempotency-Key: the same key never starts it twice. Every <see cref="ReduException"/> carries Ran and
    /// IdempotencyKey.
    /// </remarks>
    public async Task<StartedCommand> StartCommandAsync(string id, CommandInput input, ExecOptions? options = null, CancellationToken cancellationToken = default)
    {
        string path = "/v1/sandboxes/" + Seg(id, nameof(id)) + "/commands";
        if (input is null)
        {
            throw new ArgumentNullException(nameof(input));
        }
        (string key, int attempts, Command c) = await KeyedAsync(path, input.ToJson(), options, "StartCommandAsync", "the command's start",
            a => a.Status >= 200 && a.Status < 300 ? CommandOf(a) : null, cancellationToken).ConfigureAwait(false);
        return new StartedCommand(c, key, attempts);
    }

    /// <summary>Reads GET /v1/sandboxes/{id}/commands: the running background commands and the last 32 that ended.</summary>
    public async Task<IReadOnlyList<Command>> ListCommandsAsync(string id, CancellationToken cancellationToken = default)
    {
        string path = "/v1/sandboxes/" + Seg(id, nameof(id)) + "/commands";
        Answer a = await ReadAsync(path, "the commands", cancellationToken).ConfigureAwait(false);
        if (a.Status == 200 && Json.ObjectOf(a.Body) is JsonElement m && Json.TryField(m, "commands", out JsonElement arr) &&
            arr.ValueKind == JsonValueKind.Array && Json.Decode<List<Command>>(arr) is List<Command> list)
        {
            return list;
        }
        throw Transport.Unexpected(a, "GET", path, "the commands");
    }

    /// <summary>
    /// Reads GET /v1/sandboxes/{id}/commands/{command_id}: the command and its output past the offsets. With WaitMs (up
    /// to 20000) redu waits for output past the offsets, or the command's end. Ask again from StdoutNext and StderrNext.
    /// 404 command_not_found once it is forgotten (the last 32 ended ones are kept). A read that gets no answer, or 429
    /// sandbox_busy, is read again, up to three times in all (a read changes nothing).
    /// </summary>
    public async Task<CommandOutput> GetCommandAsync(string id, string commandId, GetCommandOptions? options = null, CancellationToken cancellationToken = default)
    {
        string path = CommandPath(id, commandId);
        long so = options?.StdoutOffset ?? 0, se = options?.StderrOffset ?? 0;
        int wait = options?.WaitMs ?? 0;
        if (so < 0 || se < 0 || wait < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "redu: offsets and WaitMs cannot be negative");
        }
        var q = new List<string>();
        if (so > 0)
        {
            q.Add("stdout_offset=" + so.ToString(CultureInfo.InvariantCulture));
        }
        if (se > 0)
        {
            q.Add("stderr_offset=" + se.ToString(CultureInfo.InvariantCulture));
        }
        if (wait > 0)
        {
            q.Add("wait_ms=" + wait.ToString(CultureInfo.InvariantCulture));
        }
        if (q.Count > 0)
        {
            path += "?" + string.Join("&", q);
        }
        Answer a = await ReadAsync(path, "the command", cancellationToken).ConfigureAwait(false);
        if (a.Status == 200 && CommandOf(a) is not null && Json.ObjectOf(a.Body) is JsonElement m && Json.Decode<CommandOutput>(m) is CommandOutput o)
        {
            return o;
        }
        throw Transport.Unexpected(a, "GET", path, "the command");
    }

    /// <summary>
    /// Sends DELETE /v1/sandboxes/{id}/commands/{command_id}: signal (<see cref="Signals.Term"/> by default) sent to the
    /// command and what it started, answered with its state. Its end then shows in GetCommandAsync. A command that has
    /// ended is answered as it is.
    /// </summary>
    public async Task<Command> StopCommandAsync(string id, string commandId, string signal = Signals.Term, CancellationToken cancellationToken = default)
    {
        string path = CommandPath(id, commandId);
        if (string.IsNullOrEmpty(signal))
        {
            signal = Signals.Term;
        }
        if (!Signals.All.Contains(signal))
        {
            throw new ArgumentException($"redu: signal must be one of TERM, KILL, INT, HUP, QUIT, USR1, USR2, got \"{signal}\"", nameof(signal));
        }
        path += "?signal=" + signal;
        Answer a = await _t.RequestAsync("DELETE", path, null, null, cancellationToken).ConfigureAwait(false);
        if (a.Status >= 200 && a.Status < 300 && CommandOf(a) is Command c)
        {
            return c;
        }
        throw Transport.Unexpected(a, "DELETE", path, "the command's stop");
    }

    /// <summary>
    /// Reads a background command's output as it comes: GetCommandAsync again and again from where the last answer
    /// ended, each waiting up to WaitMs for more, until the command has ended and all its output is read. It yields each
    /// answer that carries output, and the last one, whose Command is the command as it ended. Timeout stops following
    /// with wait_timeout (its Details hold the offsets to follow on from) while the command runs on.
    /// </summary>
    public IAsyncEnumerable<CommandOutput> FollowCommandAsync(string id, string commandId, FollowOptions? options = null, CancellationToken cancellationToken = default)
    {
        CommandPath(id, commandId);
        long so = options?.StdoutOffset ?? 0, se = options?.StderrOffset ?? 0;
        int waitMs = options?.WaitMs ?? 0;
        TimeSpan? timeout = options?.Timeout;
        if (so < 0 || se < 0 || waitMs < 0 || timeout < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "redu: FollowOptions cannot be negative");
        }
        if (waitMs == 0 || waitMs > CommandWaitMaxMs)
        {
            waitMs = CommandWaitMaxMs;
        }
        if (timeout == TimeSpan.Zero)
        {
            timeout = null;
        }
        return FollowCore(id, commandId, so, se, waitMs, timeout, cancellationToken);
    }

    private async IAsyncEnumerable<CommandOutput> FollowCore(string id, string commandId, long so, long se, int waitMs, TimeSpan? timeout,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            // Never wait past the follow's own end: a read waits at most the time that is left of it.
            int wait = waitMs;
            if (timeout is TimeSpan limit)
            {
                TimeSpan left = limit - clock.Elapsed;
                if (left <= TimeSpan.Zero)
                {
                    wait = 0;
                }
                else
                {
                    int ms = (int)Math.Ceiling(left.TotalMilliseconds);
                    if (ms < wait)
                    {
                        wait = ms;
                    }
                }
            }
            CommandOutput o = await GetCommandAsync(id, commandId, new GetCommandOptions { StdoutOffset = so, StderrOffset = se, WaitMs = wait }, ct).ConfigureAwait(false);
            bool running = o.Command.Status == CommandStatus.Running;
            bool ready = o.StdoutMore || o.StderrMore;
            if (o.Stdout.Length > 0 || o.Stderr.Length > 0 || o.StdoutLost > 0 || o.StderrLost > 0 || !running)
            {
                yield return o;
            }
            if (o.StdoutNext > so)
            {
                so = o.StdoutNext;
            }
            if (o.StderrNext > se)
            {
                se = o.StderrNext;
            }
            if (!running && !ready)
            {
                yield break;
            }
            if (!ready && timeout is TimeSpan t && clock.Elapsed >= t)
            {
                string path = CommandPath(id, commandId);
                JsonElement details = JsonSerializer.SerializeToElement(new Dictionary<string, long> { ["stdout_offset"] = so, ["stderr_offset"] = se });
                throw new ReduException(200, ReduErrorCodes.WaitTimeout, $"The command was still running after {Transport.Format(t)} of following it.")
                {
                    Method = "GET",
                    Path = path,
                    Details = details,
                    Hint = $"It runs on. Follow it again from StdoutOffset {so} and StderrOffset {se}, or stop it with StopCommandAsync.",
                };
            }
        }
    }

    /// <summary>
    /// Follows a command (FollowCommandAsync) to its end, with its output joined. The sandbox keeps the last 1 MiB of
    /// each stream, so output written faster than it is read can be lost: StdoutLost and StderrLost count it.
    /// </summary>
    public async Task<CommandEnd> WaitForCommandAsync(string id, string commandId, FollowOptions? options = null, CancellationToken cancellationToken = default)
    {
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        long stdoutLost = 0, stderrLost = 0;
        Command? last = null;
        await foreach (CommandOutput o in FollowCommandAsync(id, commandId, options, cancellationToken).ConfigureAwait(false))
        {
            stdout.Append(o.Stdout);
            stderr.Append(o.Stderr);
            stdoutLost += o.StdoutLost;
            stderrLost += o.StderrLost;
            last = o.Command;
        }
        return new CommandEnd(last!, stdout.ToString(), stderr.ToString(), stdoutLost, stderrLost);
    }
}
