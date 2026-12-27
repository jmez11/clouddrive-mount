using System.Collections.Concurrent;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CloudDriveMount.Core.FileSystem;
using CloudDriveMount.Core.Models;
using CloudDriveMount.Core.Providers;
using CloudDriveMount.Core.Services;
using Fsp;
using Xunit;

namespace CloudDriveMount.Tests;

/// <summary>
/// A local HTTP server that behaves like the Google Drive upload and download endpoints, with faults on request.
/// It uses real sockets, so timeouts and interrupted bodies behave as they do in production.
/// </summary>
internal sealed class FakeGoogleDrive : IDisposable
{
    public sealed class StoredFile
    {
        public required string Id;
        public required string Name;
        public byte[] Data = Array.Empty<byte>();
        public DateTime ModifiedUtc = DateTime.UtcNow;
    }

    private sealed class Session
    {
        public string? FileId;
        public string Name = "";
        public MemoryStream Received = new();
        public long Total;
    }

    private readonly HttpListener _listener = new();
    private readonly ConcurrentDictionary<string, Session> _sessions = new();
    private int _nextId;

    public ConcurrentDictionary<string, StoredFile> Files { get; } = new();
    public ConcurrentQueue<string> UploadRanges { get; } = new();
    public ConcurrentQueue<string?> DownloadRanges { get; } = new();
    public int SessionsStarted;

    /// <summary>Called before a chunk is handled. Return true when the hook has dealt with the request itself.</summary>
    public Func<HttpListenerContext, int, Task<bool>>? OnChunk;
    public Func<HttpListenerContext, int, byte[], Task<bool>>? OnDownload;
    public int UploadBytesPerSecond;
    private int _chunks;
    private int _downloads;

    public FakeGoogleDrive()
    {
        for (int attempt = 0; ; attempt++)
        {
            Port = CloudflaredTunnelManager.AllocateEphemeralPort();
            _listener.Prefixes.Clear();
            _listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
            try { _listener.Start(); break; }
            catch (HttpListenerException) when (attempt < 5) { }
        }
        _ = Task.Run(AcceptLoopAsync);
    }

    public int Port { get; }

    public GoogleDriveStorageProvider CreateProvider(int timeoutSeconds = 100, GoogleDriveTransferOptions? options = null) => new(
        new DriveConfig
        {
            Protocol = StorageProtocol.GoogleDrive,
            TimeoutSeconds = timeoutSeconds,
            EncryptedGoogleAccessToken = CredentialProtector.Protect("fake_token")
        },
        new RedirectHandler(Port),
        options ?? FastRetries);

    public static GoogleDriveTransferOptions FastRetries => new()
    {
        UploadChunkBytes = 256 * 1024,
        InitialBackoff = TimeSpan.FromMilliseconds(5),
        MaxBackoff = TimeSpan.FromMilliseconds(20)
    };

    public StoredFile Seed(string name, byte[] data)
    {
        var file = new StoredFile { Id = $"id{Interlocked.Increment(ref _nextId)}", Name = name, Data = data };
        Files[file.Id] = file;
        return file;
    }

    public static async Task RespondAsync(HttpListenerContext ctx, int status, string body = "{}")
    {
        ctx.Response.StatusCode = status;
        var bytes = Encoding.UTF8.GetBytes(body);
        ctx.Response.ContentLength64 = bytes.Length;
        await ctx.Response.OutputStream.WriteAsync(bytes);
        ctx.Response.Close();
    }

    private async Task AcceptLoopAsync()
    {
        while (_listener.IsListening)
        {
            HttpListenerContext ctx;
            try { ctx = await _listener.GetContextAsync(); }
            catch { return; }
            _ = Task.Run(async () =>
            {
                try { await HandleAsync(ctx); }
                catch { try { ctx.Response.Abort(); } catch { } }
            });
        }
    }

    private async Task HandleAsync(HttpListenerContext ctx)
    {
        var req = ctx.Request;
        var path = req.Url!.AbsolutePath;

        if (path.StartsWith("/upload/"))
        {
            if (req.QueryString["upload_id"] is { } sessionId)
            {
                await HandleSessionAsync(ctx, sessionId);
                return;
            }

            using var reader = new StreamReader(req.InputStream);
            using var meta = JsonDocument.Parse(await reader.ReadToEndAsync());
            var session = new Session { Total = long.Parse(req.Headers["X-Upload-Content-Length"]!) };
            if (req.HttpMethod == "PATCH")
                session.FileId = path[(path.LastIndexOf('/') + 1)..];
            else
                session.Name = meta.RootElement.GetProperty("name").GetString()!;
            var newSession = $"s{Interlocked.Increment(ref SessionsStarted)}";
            _sessions[newSession] = session;
            ctx.Response.Headers["Location"] = $"https://www.googleapis.com/upload/drive/v3/files?uploadType=resumable&upload_id={newSession}";
            await RespondAsync(ctx, 200, "");
            return;
        }

        if (req.QueryString["alt"] == "media")
        {
            var data = Files[path[(path.LastIndexOf('/') + 1)..]].Data;
            DownloadRanges.Enqueue(req.Headers["Range"]);
            if (OnDownload != null && await OnDownload(ctx, Interlocked.Increment(ref _downloads), data))
                return;
            await SendRangeAsync(ctx, data);
            return;
        }

        if (req.HttpMethod == "DELETE")
        {
            Files.TryRemove(path[(path.LastIndexOf('/') + 1)..], out _);
            await RespondAsync(ctx, 200);
            return;
        }

        await RespondAsync(ctx, 200, JsonSerializer.Serialize(new
        {
            files = Files.Values.Select(f => new
            {
                id = f.Id,
                name = f.Name,
                mimeType = "application/octet-stream",
                size = f.Data.Length.ToString(),
                createdTime = f.ModifiedUtc.ToString("O"),
                modifiedTime = f.ModifiedUtc.ToString("O")
            })
        }));
    }

    public static async Task SendRangeAsync(HttpListenerContext ctx, byte[] data)
    {
        int from = 0, to = data.Length - 1;
        if (ctx.Request.Headers["Range"] is { } range)
        {
            var parts = range["bytes=".Length..].Split('-');
            from = int.Parse(parts[0]);
            if (parts[1] != "") to = Math.Min(to, int.Parse(parts[1]));
            ctx.Response.StatusCode = 206;
        }
        ctx.Response.ContentLength64 = to - from + 1;
        await ctx.Response.OutputStream.WriteAsync(data.AsMemory(from, to - from + 1));
        ctx.Response.Close();
    }

    private async Task HandleSessionAsync(HttpListenerContext ctx, string sessionId)
    {
        var range = ctx.Request.Headers["Content-Range"] ?? "";
        UploadRanges.Enqueue(range);
        bool isStatusQuery = range.StartsWith("bytes */");

        if (!isStatusQuery && OnChunk != null && await OnChunk(ctx, Interlocked.Increment(ref _chunks)))
            return;
        if (!_sessions.TryGetValue(sessionId, out var session))
        {
            await RespondAsync(ctx, 404);
            return;
        }

        if (!isStatusQuery)
        {
            long start = range == "" ? 0 : long.Parse(range["bytes ".Length..range.IndexOf('-')]);
            if (start != session.Received.Length)
            {
                await RespondAsync(ctx, 400);
                return;
            }
            await StoreBodyAsync(ctx, sessionId, long.MaxValue);
        }

        if (session.Received.Length < session.Total)
        {
            if (session.Received.Length > 0)
                ctx.Response.Headers["Range"] = $"bytes=0-{session.Received.Length - 1}";
            await RespondAsync(ctx, 308, "");
            return;
        }

        var file = session.FileId != null ? Files[session.FileId] : Seed(session.Name, Array.Empty<byte>());
        session.FileId = file.Id;
        file.Data = session.Received.ToArray();
        file.ModifiedUtc = DateTime.UtcNow;
        await RespondAsync(ctx, 200, JsonSerializer.Serialize(new { id = file.Id, size = file.Data.Length.ToString() }));
    }

    public void ForgetSessions() => _sessions.Clear();

    public async Task StoreBodyAsync(HttpListenerContext ctx, string sessionId, long limit)
    {
        var session = _sessions[sessionId];
        var buffer = new byte[64 * 1024];
        var clock = System.Diagnostics.Stopwatch.StartNew();
        long total = 0;
        int read;
        while (total < limit && (read = await ctx.Request.InputStream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, limit - total)))) > 0)
        {
            session.Received.Write(buffer, 0, read);
            total += read;
            if (UploadBytesPerSecond > 0)
            {
                var ahead = TimeSpan.FromSeconds((double)total / UploadBytesPerSecond) - clock.Elapsed;
                if (ahead > TimeSpan.FromMilliseconds(20))
                    await Task.Delay(ahead);
            }
        }
    }

    public void Dispose()
    {
        try { _listener.Abort(); } catch { }
    }

    public sealed class RedirectHandler : DelegatingHandler
    {
        private readonly int _port;
        public RedirectHandler(int port) : base(new SocketsHttpHandler()) => _port = port;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.RequestUri = new UriBuilder(request.RequestUri!) { Scheme = "http", Host = "127.0.0.1", Port = _port }.Uri;
            return base.SendAsync(request, cancellationToken);
        }
    }
}

public class GoogleDriveTransferTests
{
    private const int Kib256 = 256 * 1024;

    [Fact]
    public async Task Upload_SendsChunksAndCreatesTheFileOnlyWithItsContent()
    {
        using var server = new FakeGoogleDrive();
        using var provider = server.CreateProvider();
        var data = RandomNumberGenerator.GetBytes(3 * Kib256 + 1234);
        server.OnChunk = (_, _) =>
        {
            Assert.Empty(server.Files);
            return Task.FromResult(false);
        };

        await provider.UploadFileAsync("/new.bin", new MemoryStream(data));

        Assert.Equal(data, Assert.Single(server.Files.Values).Data);
        Assert.Equal(4, server.UploadRanges.Count);
        Assert.Equal($"bytes 0-{Kib256 - 1}/{data.Length}", server.UploadRanges.First());
    }

    [Fact]
    public async Task Upload_EmptyFileIsCreated()
    {
        using var server = new FakeGoogleDrive();
        using var provider = server.CreateProvider();
        await provider.UploadFileAsync("/empty.txt", new MemoryStream());
        Assert.Empty(Assert.Single(server.Files.Values).Data);
    }

    [Theory]
    [InlineData(500)]
    [InlineData(503)]
    [InlineData(429)]
    public async Task Upload_RetriesServerErrorsFromTheConfirmedOffset(int status)
    {
        using var server = new FakeGoogleDrive();
        using var provider = server.CreateProvider();
        var data = RandomNumberGenerator.GetBytes(4 * Kib256);
        server.OnChunk = async (ctx, n) =>
        {
            if (n is not (2 or 3)) return false;
            await ctx.Request.InputStream.CopyToAsync(Stream.Null);
            await FakeGoogleDrive.RespondAsync(ctx, status);
            return true;
        };

        await provider.UploadFileAsync("/a.bin", new MemoryStream(data));

        Assert.Equal(data, Assert.Single(server.Files.Values).Data);
        Assert.Equal(1, server.SessionsStarted);
        Assert.Contains($"bytes */{data.Length}", server.UploadRanges);
    }

    [Fact]
    public async Task Upload_ConnectionDropsMidChunk_ContinuesAfterTheStoredBytes()
    {
        using var server = new FakeGoogleDrive();
        using var provider = server.CreateProvider();
        var data = RandomNumberGenerator.GetBytes(4 * Kib256);
        server.OnChunk = async (ctx, n) =>
        {
            if (n != 2) return false;
            await server.StoreBodyAsync(ctx, "s1", 100_000);
            ctx.Response.Abort();
            return true;
        };

        await provider.UploadFileAsync("/a.bin", new MemoryStream(data));

        Assert.Equal(data, Assert.Single(server.Files.Values).Data);
        Assert.Contains(server.UploadRanges, r => r.StartsWith($"bytes {Kib256 + 100_000}-"));
    }

    [Fact]
    public async Task Upload_StalledServer_TimesOutAndResumes()
    {
        using var server = new FakeGoogleDrive();
        using var provider = server.CreateProvider(options: FakeGoogleDrive.FastRetries with { StallTimeout = TimeSpan.FromSeconds(1) });
        var data = RandomNumberGenerator.GetBytes(3 * Kib256);
        server.OnChunk = async (_, n) =>
        {
            if (n != 2) return false;
            await Task.Delay(TimeSpan.FromSeconds(10));
            return true;
        };

        await provider.UploadFileAsync("/a.bin", new MemoryStream(data)).WaitAsync(TimeSpan.FromSeconds(8));
        Assert.Equal(data, Assert.Single(server.Files.Values).Data);
    }

    [Fact]
    public async Task Upload_ExpiredSession_StartsOver()
    {
        using var server = new FakeGoogleDrive();
        using var provider = server.CreateProvider();
        var data = RandomNumberGenerator.GetBytes(3 * Kib256);
        server.OnChunk = (_, n) =>
        {
            if (n == 2) server.ForgetSessions();
            return Task.FromResult(false);
        };

        await provider.UploadFileAsync("/a.bin", new MemoryStream(data));

        Assert.Equal(data, Assert.Single(server.Files.Values).Data);
        Assert.Equal(2, server.SessionsStarted);
    }

    [Fact]
    public async Task Upload_PermanentFailure_ThrowsAndKeepsTheOldContent()
    {
        using var server = new FakeGoogleDrive();
        using var provider = server.CreateProvider();
        var old = server.Seed("a.bin", new byte[] { 1, 2, 3 });
        server.OnChunk = async (ctx, n) =>
        {
            if (n == 1) return false;
            await ctx.Request.InputStream.CopyToAsync(Stream.Null);
            await FakeGoogleDrive.RespondAsync(ctx, 503);
            return true;
        };

        await Assert.ThrowsAsync<IOException>(() => provider.UploadFileAsync("/a.bin", new MemoryStream(new byte[3 * Kib256])));

        Assert.Same(old, Assert.Single(server.Files.Values));
        Assert.Equal(new byte[] { 1, 2, 3 }, old.Data);
    }

    [Fact]
    public async Task Upload_ReplacesExistingFileInPlace()
    {
        using var server = new FakeGoogleDrive();
        using var provider = server.CreateProvider();
        var old = server.Seed("a.bin", new byte[] { 1, 2, 3 });
        var data = RandomNumberGenerator.GetBytes(Kib256 + 5);
        await provider.UploadFileAsync("/a.bin", new MemoryStream(data));
        Assert.Same(old, Assert.Single(server.Files.Values));
        Assert.Equal(data, old.Data);
    }

    [Fact]
    public async Task Download_DroppedAndStalledConnections_ContinueAtTheMissingByte()
    {
        using var server = new FakeGoogleDrive();
        using var provider = server.CreateProvider(options: FakeGoogleDrive.FastRetries with { StallTimeout = TimeSpan.FromSeconds(1) });
        var data = RandomNumberGenerator.GetBytes(2_000_000);
        server.Seed("a.bin", data);
        server.OnDownload = async (ctx, n, bytes) =>
        {
            if (n > 2) return false;
            int from = n == 1 ? 0 : int.Parse(ctx.Request.Headers["Range"]!["bytes=".Length..].TrimEnd('-'));
            if (n == 2) ctx.Response.StatusCode = 206;
            ctx.Response.ContentLength64 = bytes.Length - from;
            await ctx.Response.OutputStream.WriteAsync(bytes.AsMemory(from, 500_000));
            await ctx.Response.OutputStream.FlushAsync();
            await Task.Delay(n == 1 ? 300 : 5000);
            ctx.Response.Abort();
            return true;
        };

        using var target = new MemoryStream();
        await provider.DownloadFileAsync("/a.bin", target).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(data, target.ToArray());
        Assert.Equal(3, server.DownloadRanges.Count);
    }

    [Fact]
    public async Task ReadFileRange_ReturnsTheRequestedBytesAfterAServerError()
    {
        using var server = new FakeGoogleDrive();
        using var provider = server.CreateProvider();
        var data = RandomNumberGenerator.GetBytes(100_000);
        server.Seed("a.bin", data);
        server.OnDownload = async (ctx, n, _) =>
        {
            if (n > 1) return false;
            await FakeGoogleDrive.RespondAsync(ctx, 502);
            return true;
        };

        var buffer = new byte[1010];
        Assert.Equal(1000, await provider.ReadFileRangeAsync("/a.bin", buffer, 10, 50_000, 1000));
        Assert.Equal(data[50_000..51_000], buffer[10..]);
    }
}

public class SlowGoogleDriveUploadTests
{
    [Fact]
    public async Task Upload_LongerThanTimeoutSeconds_SucceedsWhileBytesMove()
    {
        const int timeoutSeconds = 15; // the smallest value the provider accepts
        using var server = new FakeGoogleDrive { UploadBytesPerSecond = 1_900_000 };
        // Default options: one 32 MiB request alone takes longer than the timeout
        using var provider = server.CreateProvider(timeoutSeconds, new GoogleDriveTransferOptions());
        var data = RandomNumberGenerator.GetBytes(33 * 1024 * 1024);

        var clock = System.Diagnostics.Stopwatch.StartNew();
        await provider.UploadFileAsync("/slow.bin", new MemoryStream(data));

        Assert.True(clock.Elapsed.TotalSeconds > timeoutSeconds, $"The upload took only {clock.Elapsed}.");
        Assert.True(data.AsSpan().SequenceEqual(Assert.Single(server.Files.Values).Data));
        Assert.Equal(2, server.UploadRanges.Count);
    }
}

public class SlowWebDavUploadTests
{
    [Fact]
    public async Task Upload_LongerThanTimeoutSeconds_SucceedsWhileBytesMove()
    {
        const int timeoutSeconds = 10; // the smallest value the provider accepts
        long received = 0;
        var handler = new SlowHandler(async (request, ct) =>
        {
            using var body = await request.Content!.ReadAsStreamAsync(ct);
            var buffer = new byte[100_000];
            int read;
            while ((read = await body.ReadAsync(buffer, ct)) > 0)
            {
                received += read;
                await Task.Delay(120, ct);
            }
            return new HttpResponseMessage(HttpStatusCode.Created);
        });
        using var provider = new WebDavStorageProvider(
            new DriveConfig { Protocol = StorageProtocol.WebDav, Host = "dav.example.com", Anonymous = true, TimeoutSeconds = timeoutSeconds }, handler);

        var clock = System.Diagnostics.Stopwatch.StartNew();
        await provider.UploadFileAsync("/slow.bin", new MemoryStream(new byte[10_000_000]));

        Assert.True(clock.Elapsed.TotalSeconds > timeoutSeconds, $"The upload took only {clock.Elapsed}.");
        Assert.Equal(10_000_000, received);
    }

    private sealed class SlowHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _respond;
        public SlowHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) => _respond = respond;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => _respond(request, cancellationToken);
    }
}

public sealed class FailedUploadTests : IDisposable
{
    private readonly string _pendingDir = Path.Combine(Path.GetTempPath(), $"cdm_pending_{Guid.NewGuid():N}");
    private readonly FakeGoogleDrive _server = new();
    private readonly GoogleDriveStorageProvider _provider;
    private readonly ConcurrentQueue<UploadNotice> _notices = new();

    public FailedUploadTests() => _provider = _server.CreateProvider();

    public void Dispose()
    {
        _provider.Dispose();
        _server.Dispose();
        try { Directory.Delete(_pendingDir, recursive: true); } catch { }
    }

    private CloudDriveFileSystem Mount(TimeSpan retryDelay)
    {
        var fs = new CloudDriveFileSystem(
            new DriveConfig { Protocol = StorageProtocol.GoogleDrive, Label = "Test" }, _provider,
            pendingUploadsDirectory: _pendingDir, uploadRetryDelay: retryDelay);
        fs.UploadStatusChanged += _notices.Enqueue;
        return fs;
    }

    private void RejectChunks() => _server.OnChunk = async (ctx, _) =>
    {
        await ctx.Request.InputStream.CopyToAsync(Stream.Null);
        await FakeGoogleDrive.RespondAsync(ctx, 503);
        return true;
    };

    private static void Write(CloudDriveFileSystem fs, object desc, byte[] data)
    {
        var ptr = Marshal.AllocHGlobal(data.Length);
        try
        {
            Marshal.Copy(data, 0, ptr, data.Length);
            Assert.Equal(FileSystemBase.STATUS_SUCCESS, fs.Write(null!, desc, ptr, 0, (uint)data.Length, false, false, out _, out _));
        }
        finally { Marshal.FreeHGlobal(ptr); }
    }

    private static object Create(CloudDriveFileSystem fs, string name)
    {
        Assert.Equal(FileSystemBase.STATUS_SUCCESS, fs.Create(name, 0, 0, 0, null!, 0, out _, out var desc, out _, out _));
        return desc;
    }

    private static object Open(CloudDriveFileSystem fs, string name, out ulong size)
    {
        Assert.Equal(FileSystemBase.STATUS_SUCCESS, fs.Open(name, 0, 0, out _, out var desc, out var info, out _));
        size = info.FileSize;
        return desc;
    }

    private static byte[] ReadAll(CloudDriveFileSystem fs, string name)
    {
        var desc = Open(fs, name, out var size);
        var ptr = Marshal.AllocHGlobal((int)size + 1);
        try
        {
            Assert.Equal(FileSystemBase.STATUS_SUCCESS, fs.Read(null!, desc, ptr, 0, (uint)size, out var read));
            var data = new byte[read];
            Marshal.Copy(ptr, data, 0, (int)read);
            return data;
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
            fs.Close(null!, desc);
        }
    }

    private static void CloseFile(CloudDriveFileSystem fs, object desc, string name)
    {
        fs.Cleanup(null!, desc, name, 0);
        fs.Close(null!, desc);
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        for (int i = 0; i < 200 && !condition(); i++)
            await Task.Delay(50);
        Assert.True(condition());
    }

    [Fact]
    public void Flush_ReportsTheErrorToTheWriter()
    {
        using var fs = Mount(TimeSpan.FromMinutes(5));
        RejectChunks();
        var desc = Create(fs, "\\a.bin");
        Write(fs, desc, new byte[1000]);
        var error = Assert.ThrowsAny<Exception>(() => { fs.Flush(null!, desc, out _); });
        Assert.True(fs.ExceptionHandler(error) < 0);
        CloseFile(fs, desc, "\\a.bin");
    }

    [Fact]
    public async Task FailedClose_KeepsData_LeavesNoEmptyRemoteFile_AndRetries()
    {
        using var fs = Mount(TimeSpan.FromMilliseconds(700));
        RejectChunks();
        var data = RandomNumberGenerator.GetBytes(300_000);
        var desc = Create(fs, "\\a.bin");
        Write(fs, desc, data);
        CloseFile(fs, desc, "\\a.bin");

        Assert.False(Assert.Single(_notices).Succeeded);
        Assert.Empty(_server.Files);
        Assert.Equal(data, ReadAll(fs, "\\a.bin"));

        _server.OnChunk = null;
        await WaitForAsync(() => _notices.Any(n => n.Succeeded));
        Assert.Equal(data, Assert.Single(_server.Files.Values).Data);
        Assert.Empty(Directory.GetFiles(_pendingDir));
        Assert.Equal(data, ReadAll(fs, "\\a.bin"));
    }

    [Fact]
    public async Task FailedOverwrite_KeepsRemoteContent_AndIsUploadedAfterRemount()
    {
        var old = _server.Seed("a.bin", new byte[] { 1, 2, 3 });
        var data = RandomNumberGenerator.GetBytes(300_000);
        using (var fs = Mount(TimeSpan.FromMinutes(5)))
        {
            RejectChunks();
            var desc = Open(fs, "\\a.bin", out _);
            Assert.Equal(FileSystemBase.STATUS_SUCCESS, fs.Overwrite(null!, desc, 0, false, 0, out _));
            Write(fs, desc, data);
            CloseFile(fs, desc, "\\a.bin");
        }
        Assert.Equal(new byte[] { 1, 2, 3 }, old.Data);

        _server.OnChunk = null;
        using var remounted = Mount(TimeSpan.FromMilliseconds(100));
        await WaitForAsync(() => _notices.Any(n => n.Succeeded));
        Assert.Equal(data, old.Data);
        Assert.Single(_server.Files);
    }

    [Fact]
    public async Task Retry_DoesNotOverwriteANewerRemoteVersion()
    {
        var remote = _server.Seed("a.bin", new byte[] { 1 });
        using var fs = Mount(TimeSpan.FromMilliseconds(700));
        RejectChunks();
        var desc = Open(fs, "\\a.bin", out _);
        fs.Overwrite(null!, desc, 0, false, 0, out _);
        Write(fs, desc, new byte[] { 7, 7 });
        CloseFile(fs, desc, "\\a.bin");

        remote.Data = new byte[] { 9, 9, 9 };
        remote.ModifiedUtc = DateTime.UtcNow.AddHours(1);
        _server.OnChunk = null;
        await WaitForAsync(() => _notices.Any(n => n.Succeeded));

        Assert.Equal(new byte[] { 9, 9, 9 }, remote.Data);
        Assert.Equal(new byte[] { 7, 7 }, Assert.Single(_server.Files.Values, f => f.Name == "a (local copy).bin").Data);
    }

    [Fact]
    public void NewFile_IsVisibleWhileOpen_AndAnEmptyOneIsCreatedOnClose()
    {
        using var fs = Mount(TimeSpan.FromMinutes(5));
        var desc = Create(fs, "\\empty.txt");
        Assert.Empty(_server.Files);

        fs.Open("\\", 0, 0, out _, out var root, out _, out _);
        object context = null!;
        Assert.True(fs.ReadDirectoryEntry(null!, root, null!, null!, ref context, out var name, out _));
        Assert.Equal("empty.txt", name);

        fs.Close(null!, desc); // Windows may skip Cleanup when nothing was written
        Assert.Equal("empty.txt", Assert.Single(_server.Files.Values).Name);
        Assert.Empty(_notices);
    }

    [Fact]
    public void FailedUpload_CanBeDeletedAndRenamed()
    {
        using var fs = Mount(TimeSpan.FromMinutes(5));
        RejectChunks();
        var desc = Create(fs, "\\a.bin");
        Write(fs, desc, new byte[] { 5, 6 });
        CloseFile(fs, desc, "\\a.bin");

        var handle = Open(fs, "\\a.bin", out _);
        Assert.Equal(FileSystemBase.STATUS_SUCCESS, fs.Rename(null!, handle, "\\a.bin", "\\b.bin", false));
        fs.Close(null!, handle);
        Assert.Equal(new byte[] { 5, 6 }, ReadAll(fs, "\\b.bin"));

        handle = Open(fs, "\\b.bin", out _);
        fs.Cleanup(null!, handle, "\\b.bin", FileSystemBase.CleanupDelete);
        fs.Close(null!, handle);
        Assert.Empty(Directory.GetFiles(_pendingDir));
        Assert.Equal(FileSystemBase.STATUS_OBJECT_NAME_NOT_FOUND, fs.Open("\\b.bin", 0, 0, out _, out _, out _, out _));
    }
}
