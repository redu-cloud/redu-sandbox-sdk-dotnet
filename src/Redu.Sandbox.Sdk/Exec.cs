using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Redu.Sandbox;

public sealed partial class SandboxService
{
    /// <summary>How many requests one ExecAsync or StartCommandAsync sends at most when <see cref="ExecOptions.MaxAttempts"/> is 0.</summary>
    public const int DefaultExecAttempts = 4;

    /// <summary>Codes of a command's run that say it ran nothing and that stay its key's answer.</summary>
    private static readonly HashSet<string> RanNothingKeyBound = new(StringComparer.Ordinal) { "exec_not_started", "sandbox_busy" };

    /// <summary>Codes that only a command's own run answers with, never the route before it.</summary>
    private static readonly HashSet<string> RunOutcomeRanNothing = new(StringComparer.Ordinal) { "exec_not_started", "sandbox_busy", "sandbox_not_running" };

    /// <summary>A random Idempotency-Key: "sdk-" and a version 4 UUID.</summary>
    internal static string NewKey()
    {
        Span<byte> b = stackalloc byte[16];
        RandomNumberGenerator.Fill(b);
        b[6] = (byte)((b[6] & 0x0f) | 0x40);
        b[8] = (byte)((b[8] & 0x3f) | 0x80);
        string h = Convert.ToHexString(b).ToLowerInvariant();
        return "sdk-" + h[..8] + "-" + h[8..12] + "-" + h[12..16] + "-" + h[16..20] + "-" + h[20..32];
    }

    /// <summary>
    /// Sends POST /v1/sandboxes/{id}/exec: one command, answered with its exit code and output once it has ended (at
    /// most 30 s: start longer work in the background with StartCommandAsync).
    /// </summary>
    /// <remarks>
    /// A command is not safe to run twice, so every call carries an Idempotency-Key (yours, or a new random one), and
    /// the answers decide what happens next:
    /// <list type="bullet">
    /// <item>202 (no result after about 40 s), a lost connection, a proxy's error page, or a 2xx whose body is not JSON:
    /// sent again with the SAME key, which never runs the command twice and answers from its first run;</item>
    /// <item>502 exec_outcome_unknown: sent once more with the same key; a second one is how the run ended (Ran.Unknown);</item>
    /// <item>502 exec_result_lost: thrown, Ran.Yes: check its effects before running it again;</item>
    /// <item>503 exec_not_started and 429 sandbox_busy: nothing ran, and the key keeps that answer for about a day, so
    /// the client tries once more under a NEW key when the key is its own, and otherwise throws (Ran.No);</item>
    /// <item>409 idempotency_key_reused, and any other refusal: thrown, Ran.No, or Ran.Unknown when an earlier request
    /// of this call may have started it.</item>
    /// </list>
    /// Every <see cref="ReduException"/> of ExecAsync carries <see cref="ReduException.Ran"/> and
    /// <see cref="ReduException.IdempotencyKey"/>. To repeat a command yourself after Ran.Unknown, call ExecAsync again
    /// with the same input and <c>new ExecOptions { IdempotencyKey = e.IdempotencyKey }</c>.
    /// </remarks>
    public async Task<ExecOutcome> ExecAsync(string id, ExecInput input, ExecOptions? options = null, CancellationToken cancellationToken = default)
    {
        string path = "/v1/sandboxes/" + Seg(id, nameof(id)) + "/exec";
        if (input is null)
        {
            throw new ArgumentNullException(nameof(input));
        }
        JsonObject body = input.ToJson();
        (string key, int attempts, ExecResult r) = await KeyedAsync(path, body, options, "ExecAsync", "the command", a =>
        {
            if (a.Status != 200 || Json.ObjectOf(a.Body) is not JsonElement m || !Json.Has(m, "exit_code"))
            {
                return null;
            }
            return Json.Decode<ExecResult>(m);
        }, cancellationToken).ConfigureAwait(false);
        return new ExecOutcome(r, key, attempts);
    }

    /// <summary>
    /// The loop every command start follows (ExecAsync, StartCommandAsync): each request carries an Idempotency-Key, and
    /// the answers' own rules decide what happens next. accept reads a successful answer, or returns null when it was
    /// not one. It returns the key the command ran under and how many requests it took.
    /// </summary>
    private async Task<(string Key, int Attempts, T Result)> KeyedAsync<T>(string path, JsonObject body, ExecOptions? options,
        string method, string what, Func<Answer, T?> accept, CancellationToken ct) where T : class
    {
        options ??= new ExecOptions();
        bool ownKey = !string.IsNullOrEmpty(options.IdempotencyKey);
        string key = ownKey ? options.IdempotencyKey! : NewKey();
        int maxAttempts = options.MaxAttempts > 0 ? options.MaxAttempts : DefaultExecAttempts;
        TimeSpan poll = _t.PollInterval;
        // An earlier request under this key may have started the command (its answer was lost, or was a 202).
        bool mayHaveStarted = false;
        bool outcomeUnknownSeen = false;
        bool renewed = false;
        ReduException? last = null;

        ReduException Fail(ReduException e, Ran ran)
        {
            ReduException c = e.Clone();
            c.Ran = ran;
            c.IdempotencyKey = key;
            return c;
        }

        // The error of a call whose token ended: a request in flight may have reached redu.
        ReduException Canceled(Exception? cause, bool inFlight) =>
            Fail(Transport.CanceledError(cause, "POST", path), inFlight || mayHaveStarted ? Ran.Unknown : Ran.No);

        async Task Pause()
        {
            try
            {
                await Transport.SleepAsync(poll, "POST", path, ct).ConfigureAwait(false);
            }
            catch (ReduException e) when (e.Code == ReduErrorCodes.Canceled)
            {
                throw Canceled(e.InnerException, false);
            }
        }

        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            Answer a;
            try
            {
                a = await _t.RequestAsync("POST", path, body, new Dictionary<string, string> { ["Idempotency-Key"] = key }, ct).ConfigureAwait(false);
            }
            catch (ReduException e)
            {
                if (e.Code == ReduErrorCodes.Canceled)
                {
                    throw Canceled(e.InnerException, true);
                }
                // A 2xx whose body is not JSON got through, so the command may have run: the same as a lost answer,
                // never Ran.No.
                bool gotThrough = e.Status >= 200 && e.Status < 300;
                if (IsNoAnswer(e) || gotThrough)
                {
                    mayHaveStarted = true;
                    last = Fail(e, Ran.Unknown);
                    if (attempt < maxAttempts)
                    {
                        await Pause().ConfigureAwait(false);
                    }
                    continue;
                }
                if (e.Code == "exec_outcome_unknown")
                {
                    // A run can end this way, and the route can also lose sight of a run that goes on: one repeat with
                    // the key tells the two apart.
                    last = Fail(e, Ran.Unknown);
                    if (outcomeUnknownSeen)
                    {
                        throw last;
                    }
                    outcomeUnknownSeen = true;
                    mayHaveStarted = true;
                    continue;
                }
                if (e.Code == "exec_result_lost")
                {
                    throw Fail(e, Ran.Yes);
                }
                if (RanNothingKeyBound.Contains(e.Code))
                {
                    // The key's own run ran nothing, and keeps this answer about a day.
                    if (!ownKey && !renewed && attempt < maxAttempts)
                    {
                        last = Fail(e, Ran.No);
                        renewed = true;
                        key = NewKey();
                        mayHaveStarted = false;
                        outcomeUnknownSeen = false;
                        await Pause().ConfigureAwait(false);
                        continue;
                    }
                    throw Fail(e, Ran.No);
                }
                // A refusal. After a request whose answer was lost, only a run's own outcome says nothing ran; a refusal
                // from before the run (404 once the sandbox is deleted, a gate) says nothing about that run.
                if (mayHaveStarted && !RunOutcomeRanNothing.Contains(e.Code))
                {
                    throw Fail(e, Ran.Unknown);
                }
                throw Fail(e, Ran.No);
            }
            if (accept(a) is T result)
            {
                return (key, attempt, result);
            }
            if (PendingOf(a) is PendingRequest p)
            {
                // Sent within 30 s of its request or never, and one already sent may still start later: asking again
                // with the key answers from that run once it has a result.
                mayHaveStarted = true;
                last = new ReduException(202, ReduErrorCodes.StillPending, p.Message ?? "No result yet.")
                {
                    Method = "POST",
                    Path = path,
                    WorkflowId = p.WorkflowId,
                    Ran = Ran.Unknown,
                    IdempotencyKey = key,
                    Hint = $"Call {method} again with exactly the same command and IdempotencyKey \"{key}\": that never runs it twice. Check its effects before running it under a new key.",
                };
                continue;
            }
            throw Fail(Transport.Unexpected(a, "POST", path, what), Ran.Unknown);
        }
        throw last!;
    }
}
