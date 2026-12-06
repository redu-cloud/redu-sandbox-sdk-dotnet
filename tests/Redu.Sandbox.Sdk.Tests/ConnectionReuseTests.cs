using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Redu.Sandbox.Tests;

/// <summary>
/// The client's connections and its wait on a 202, against local servers: calls share a kept connection; a create on a
/// kept connection that drops before its answer is not sent again by the handler; a held read of a request is followed
/// by the next one at once.
/// </summary>
public class ConnectionReuseTests
{
    private const string Body = "{\"sandboxes\":{\"enabled\":true}}";

    /// <summary>A keep-alive HTTP/1.1 server: answers 200 with <see cref="Body"/>, or drops a POST unanswered.</summary>
    private sealed class Server : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private int _accepted;
        private int _posts;

        public Server(bool dropPosts = false)
        {
            DropPosts = dropPosts;
            _listener.Start();
            Url = "http://127.0.0.1:" + ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = Task.Run(AcceptAsync);
        }

        public string Url { get; }
        public bool DropPosts { get; }
        public int Accepted => Volatile.Read(ref _accepted);
        public int Posts => Volatile.Read(ref _posts);

        private async Task AcceptAsync()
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
                Interlocked.Increment(ref _accepted);
                _ = Task.Run(() => ServeAsync(c));
            }
        }

        private async Task ServeAsync(TcpClient c)
        {
            using (c)
            {
                NetworkStream s = c.GetStream();
                var buf = new byte[8192];
                var head = new StringBuilder();
                try
                {
                    while (true)
                    {
                        head.Clear();
                        while (!head.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
                        {
                            int n = await s.ReadAsync(buf, _stop.Token);
                            if (n == 0)
                            {
                                return;
                            }
                            head.Append(Encoding.ASCII.GetString(buf, 0, n));
                        }
                        string h = head.ToString();
                        int split = h.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                        int length = 0;
                        foreach (string line in h[..split].Split("\r\n"))
                        {
                            if (line.StartsWith("content-length:", StringComparison.OrdinalIgnoreCase))
                            {
                                length = int.Parse(line["content-length:".Length..].Trim());
                            }
                        }
                        int have = Encoding.ASCII.GetByteCount(h[(split + 4)..]);
                        while (have < length)
                        {
                            int n = await s.ReadAsync(buf.AsMemory(0, Math.Min(buf.Length, length - have)), _stop.Token);
                            if (n == 0)
                            {
                                return;
                            }
                            have += n;
                        }
                        if (h.StartsWith("POST ", StringComparison.Ordinal))
                        {
                            Interlocked.Increment(ref _posts);
                            if (DropPosts)
                            {
                                return; // closed with no answer
                            }
                        }
                        byte[] answer = Encoding.ASCII.GetBytes(
                            "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: " + Body.Length + "\r\n\r\n" + Body);
                        await s.WriteAsync(answer, _stop.Token);
                    }
                }
                catch (Exception)
                {
                    // the test's end, or the client went away
                }
            }
        }

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
        }
    }

    private static ReduClient Client(string url) =>
        new(new ReduClientOptions { ApiKey = new string('a', 64), BaseUrl = url, PollInterval = TimeSpan.FromMilliseconds(1) });

    [Fact]
    public async Task ReadsShareOneConnection()
    {
        using var srv = new Server();
        using ReduClient c = Client(srv.Url);
        Assert.True(await c.SandboxesEnabledAsync());
        Assert.True(await c.SandboxesEnabledAsync());
        Assert.True(await c.SandboxesEnabledAsync());
        Assert.Equal(1, srv.Accepted);
    }

    [Fact]
    public async Task ACreateOnAKeptConnectionThatDropsBeforeTheAnswerIsNotSentAgain()
    {
        // Measured 2 Dec 2026 (.NET 8 SocketsHttpHandler): a create sent on a kept connection that the server closes
        // with no answer is sent once; the handler does not send it again on a new connection. So a create shares the
        // pool with every other request, and needs no connection of its own.
        using var srv = new Server(dropPosts: true);
        using ReduClient c = Client(srv.Url);
        Assert.True(await c.SandboxesEnabledAsync());
        await Assert.ThrowsAnyAsync<Exception>(() => c.Sandboxes.CreateAsync(new CreateSandboxInput { Template = "ubuntu-node" }));
        Assert.Equal(1, srv.Posts);
        Assert.Equal(1, srv.Accepted);
    }

    [Fact]
    public async Task AHeldReadOfARequestIsFollowedAtOnce()
    {
        const string wf = "sandbox-create-1a2b3c4d-5e6f-4a7b-8c9d-0e1f2a3b4c5d";
        var times = new List<(long start, long end)>();
        var listener = new HttpListener();
        int port;
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
        }
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        var serving = Task.Run(async () =>
        {
            for (int i = 0; i < 3; i++)
            {
                HttpListenerContext ctx = await listener.GetContextAsync();
                long start = Stopwatch.GetTimestamp();
                string body;
                if (i == 0)
                {
                    await Task.Delay(1200);
                }
                if (i < 2)
                {
                    ctx.Response.StatusCode = 202;
                    body = "{\"status\":\"pending\",\"workflow_id\":\"" + wf + "\",\"message\":\"Still running.\"}";
                }
                else
                {
                    ctx.Response.StatusCode = 201;
                    body = "{\"id\":\"0f1e2d3c-4b5a-4968-8776-655443322110\",\"name\":null,\"template\":\"ubuntu-node\",\"status\":\"running\","
                        + "\"created_at\":\"2026-12-02T12:00:00.000Z\",\"expires_at\":\"2026-12-02T12:15:00.000Z\"}";
                }
                byte[] bytes = Encoding.UTF8.GetBytes(body);
                ctx.Response.ContentType = "application/json";
                ctx.Response.ContentLength64 = bytes.Length;
                await ctx.Response.OutputStream.WriteAsync(bytes);
                ctx.Response.Close();
                lock (times)
                {
                    times.Add((start, Stopwatch.GetTimestamp()));
                }
            }
        });
        try
        {
            using var c = new ReduClient(new ReduClientOptions
            {
                ApiKey = new string('a', 64), BaseUrl = $"http://127.0.0.1:{port}", PollInterval = TimeSpan.FromSeconds(1),
            });
            RequestState st = await c.Sandboxes.WaitForRequestAsync(wf, TimeSpan.FromSeconds(30));
            Assert.True(st.Done);
            await serving;
            double ms(long a, long b) => (b - a) * 1000.0 / Stopwatch.Frequency;
            // the whole interval (1 s) before the change; a busy machine takes a little of its own
            Assert.True(ms(times[0].end, times[1].start) < 500, "after a held read the next came late");
            Assert.True(ms(times[1].end, times[2].start) > 600, "after a quick read the next came before the rest of the interval");
        }
        finally
        {
            listener.Stop();
        }
    }
}
