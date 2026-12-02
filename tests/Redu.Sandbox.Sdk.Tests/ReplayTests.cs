using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Redu.Sandbox.Tests;

/// <summary>
/// A server that answers the first request on a connection and keeps it open, then reads the second request on that
/// same connection and closes it without an answer: redu took the request, and the answer was lost. A request that
/// redu must not get twice (a create makes a sandbox each time) must reach it once, whatever the HTTP stack does.
/// </summary>
internal sealed class DroppingServer : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private int _connections;

    public ConcurrentQueue<string> Requests { get; } = new();

    private readonly bool _stall;

    /// <param name="stall">every answer stalls after its headers and part of its body, instead</param>
    public DroppingServer(bool stall = false)
    {
        _stall = stall;
        _listener.Start();
        _ = Task.Run(AcceptLoop);
    }

    public string Url => "http://127.0.0.1:" + ((IPEndPoint)_listener.LocalEndpoint).Port;

    private async Task AcceptLoop()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient c;
            try
            {
                c = await _listener.AcceptTcpClientAsync(_stop.Token);
            }
            catch (Exception)
            {
                return;
            }
            int n = Interlocked.Increment(ref _connections);
            _ = Task.Run(() => Serve(c, n));
        }
    }

    private static async Task<string?> ReadRequest(Stream s)
    {
        var head = new StringBuilder();
        var one = new byte[1];
        while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
        {
            int r = await s.ReadAsync(one);
            if (r == 0)
            {
                return null;
            }
            head.Append((char)one[0]);
        }
        string h = head.ToString();
        int len = 0;
        foreach (string line in h.Split("\r\n"))
        {
            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
            {
                len = int.Parse(line.Substring(15).Trim());
            }
        }
        var body = new byte[len];
        int got = 0;
        while (got < len)
        {
            int r = await s.ReadAsync(body.AsMemory(got));
            if (r == 0)
            {
                return null;
            }
            got += r;
        }
        return h.Split("\r\n")[0];
    }

    private static Task Answer(Stream s, int status, string json)
    {
        byte[] b = Encoding.UTF8.GetBytes(json);
        string head = $"HTTP/1.1 {status} X\r\nContent-Type: application/json\r\nContent-Length: {b.Length}\r\nConnection: keep-alive\r\n\r\n";
        byte[] all = new byte[head.Length + b.Length];
        Encoding.ASCII.GetBytes(head).CopyTo(all, 0);
        b.CopyTo(all, head.Length);
        return s.WriteAsync(all).AsTask();
    }

    private async Task Serve(TcpClient c, int connection)
    {
        using (c)
        {
            Stream s = c.GetStream();
            int onThis = 0;
            while (true)
            {
                string? line = await ReadRequest(s);
                if (line is null)
                {
                    return;
                }
                Requests.Enqueue(line);
                onThis++;
                if (_stall)
                {
                    // Headers at once, then part of the body, then nothing.
                    byte[] part = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: 100\r\n\r\n{\"sandboxes\":");
                    await s.WriteAsync(part);
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(60), _stop.Token);
                    }
                    catch (OperationCanceledException)
                    {
                    }
                    return;
                }
                if (connection == 1 && onThis == 2)
                {
                    // Taken, never answered: the connection breaks.
                    c.Client.Shutdown(SocketShutdown.Both);
                    c.Client.Close();
                    return;
                }
                if (line.StartsWith("POST /v1/sandboxes ", StringComparison.Ordinal))
                {
                    await Answer(s, 201, "{\"id\":\"sb-" + Requests.Count + "\",\"template\":\"base\",\"status\":\"running\"}");
                }
                else
                {
                    await Answer(s, 200, "{\"sandboxes\":[]}");
                }
            }
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
    }
}

public class ReplayTests
{
    private static ReduClient ClientOf(DroppingServer s) => new(new ReduClientOptions
    {
        ApiKey = FakeRedu.Key,
        BaseUrl = s.Url,
        PollInterval = TimeSpan.FromMilliseconds(5),
        RequestTimeout = TimeSpan.FromSeconds(10),
        GetEnvironmentVariable = _ => null,
    });

    private static int Count(DroppingServer s, string prefix)
    {
        int n = 0;
        foreach (string r in s.Requests)
        {
            if (r.StartsWith(prefix, StringComparison.Ordinal))
            {
                n++;
            }
        }
        return n;
    }

    [Fact]
    public async Task ACreateWhoseAnswerIsLostOnAReusedConnectionIsSentOnce()
    {
        using var server = new DroppingServer();
        using ReduClient c = ClientOf(server);
        await c.Sandboxes.ListAsync();
        // The create goes out on the kept-alive connection of the list, which breaks after redu took it.
        ReduException e = await Assert.ThrowsAsync<ReduException>(() => c.Sandboxes.CreateAsync(new CreateSandboxInput { Template = "base" }));
        Assert.Equal(ReduErrorCodes.NetworkError, e.Code);
        Assert.Equal(1, Count(server, "POST /v1/sandboxes "));
    }

    [Fact]
    public async Task AnAnswerWhoseBodyStallsIsCutAtTheRequestTimeout()
    {
        using var server = new DroppingServer(stall: true);
        using var c = new ReduClient(new ReduClientOptions
        {
            ApiKey = FakeRedu.Key,
            BaseUrl = server.Url,
            PollInterval = TimeSpan.FromMilliseconds(5),
            RequestTimeout = TimeSpan.FromMilliseconds(500),
            GetEnvironmentVariable = _ => null,
        });
        Task<IReadOnlyList<Sandbox>> list = c.Sandboxes.ListAsync();
        Task first = await Task.WhenAny(list, Task.Delay(TimeSpan.FromSeconds(20)));
        Assert.Same(list, first);
        ReduException e = await Assert.ThrowsAsync<ReduException>(() => list);
        Assert.Equal(ReduErrorCodes.NetworkError, e.Code);
        // a read with no answer is read three times in all
        Assert.Equal(3, Count(server, "GET /v1/sandboxes "));
    }

    [Fact]
    public async Task AKeyedCreateWhoseAnswerIsLostOnAReusedConnectionIsSentOnce()
    {
        using var server = new DroppingServer();
        using ReduClient c = ClientOf(server);
        await c.Sandboxes.ListAsync();
        await Assert.ThrowsAsync<ReduException>(() =>
            c.Sandboxes.CreateAsync(new CreateSandboxInput { Template = "base" }, new CreateOptions { IdempotencyKey = "k-1" }));
        Assert.Equal(1, Count(server, "POST /v1/sandboxes "));
    }

    /// <summary>
    /// A snapshot's take and a fork make something each time redu gets them, like a create. SocketsHttpHandler sends a
    /// request that has NO content again by itself when its kept-alive connection closes before any answer: on 20 Nov
    /// 2026 a take without a name and a fork with every default, then sent with no body, each ended unexpected_answer,
    /// the 200 of a second connection to a copy the handler had sent again. So both always carry a JSON body, {} at the
    /// least, and a request with content is not sent again. With a name or ForkInput and a key, or with neither, one
    /// whose answer is lost on a reused connection reaches redu once, and the call ends network_error.
    /// </summary>
    [Theory]
    [InlineData("take", false)]
    [InlineData("take", true)]
    [InlineData("fork", false)]
    [InlineData("fork", true)]
    public async Task ATakeOrAForkWhoseAnswerIsLostOnAReusedConnectionIsSentOnce(string what, bool withBodyAndKey)
    {
        const string id = "11111111-2222-4333-8444-555555555555";
        using var server = new DroppingServer();
        using ReduClient c = ClientOf(server);
        await c.Sandboxes.ListAsync();
        CreateOptions? keyed = withBodyAndKey ? new CreateOptions { IdempotencyKey = "k-2" } : null;
        Func<Task> call = what == "take"
            ? () => c.Sandboxes.TakeSnapshotAsync(id, withBodyAndKey ? "before" : null, keyed)
            : () => c.Sandboxes.ForkAsync(id, withBodyAndKey ? new ForkInput { Name = "copy" } : null, keyed);
        ReduException e = await Assert.ThrowsAsync<ReduException>(call);
        Assert.Equal(1, Count(server, "POST /v1/sandboxes/" + id + (what == "take" ? "/snapshots " : "/fork ")));
        Assert.Equal(ReduErrorCodes.NetworkError, e.Code);
    }
}
