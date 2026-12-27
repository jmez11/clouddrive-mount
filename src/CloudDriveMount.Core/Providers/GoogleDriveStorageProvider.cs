using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CloudDriveMount.Core.Models;
using CloudDriveMount.Core.Services;

namespace CloudDriveMount.Core.Providers;

/// <summary>Transfer tuning. The defaults follow Google's resumable upload and backoff guidance.</summary>
public sealed record GoogleDriveTransferOptions
{
    /// <summary>Must be a multiple of 256 KiB. Chunks are streamed from disk, so size does not cost memory.</summary>
    public int UploadChunkBytes { get; init; } = 32 * 1024 * 1024;
    public TimeSpan? StallTimeout { get; init; }
    public TimeSpan InitialBackoff { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan MaxBackoff { get; init; } = TimeSpan.FromSeconds(32);
    /// <summary>Consecutive failures without a single newly confirmed byte before a transfer is given up.</summary>
    public int MaxFailuresWithoutProgress { get; init; } = 8;
}

public sealed class GoogleDriveStorageProvider : ICloudStorageProvider
{
    private const int MaxUploadSessionRestarts = 3;
    private const int MaxRangeReadFailures = 4;
    private const string FolderMimeType = "application/vnd.google-apps.folder";
    private const string ShortcutMimeType = "application/vnd.google-apps.shortcut";
    private const string GoogleAppsPrefix = "application/vnd.google-apps.";
    private const string FilesEndpoint = "https://www.googleapis.com/drive/v3/files";
    private const string UploadEndpoint = "https://www.googleapis.com/upload/drive/v3/files";
    private const string AboutEndpoint = "https://www.googleapis.com/drive/v3/about?fields=storageQuota";
    private const string TokenEndpoint = "https://oauth2.googleapis.com/token";
    private const string ChangesStartPageTokenEndpoint = "https://www.googleapis.com/drive/v3/changes/startPageToken?supportsAllDrives=true";
    private const string ChangesEndpoint = "https://www.googleapis.com/drive/v3/changes";

    public event Action<string>? RemotePathInvalidated;

    private readonly DriveConfig _config;
    private readonly HttpClient _http;
    // Same connection pool, but without a limit on total duration: transfers use a no-progress timeout instead.
    private readonly HttpClient _transferHttp;
    private readonly GoogleDriveTransferOptions _transfer;
    private readonly TimeSpan _stallTimeout;
    private readonly ConcurrentDictionary<string, string> _pathToIdCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte[]> _webShortcutContentCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _providerCts = new();
    private string _accessToken = string.Empty;
    private DateTime _tokenExpiryUtc = DateTime.MinValue;
    private string? _changesPageToken;
    private Task? _changesPollingTask;

    public GoogleDriveStorageProvider(DriveConfig config, HttpMessageHandler? customHandler = null, GoogleDriveTransferOptions? transferOptions = null)
    {
        _config = config;
        _transfer = transferOptions ?? new GoogleDriveTransferOptions();
        _stallTimeout = _transfer.StallTimeout ?? TransferWatchdog.StallTimeoutFor(config.TimeoutSeconds);
        var handler = customHandler ?? new SocketsHttpHandler();
        _http = new HttpClient(handler);
        _transferHttp = new HttpClient(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        _http.Timeout = TimeSpan.FromSeconds(Math.Clamp(config.TimeoutSeconds, 15, 600));
        _accessToken = CredentialProtector.Unprotect(config.EncryptedGoogleAccessToken);
    }

    public bool UploadsAppearOnlyWhenComplete => true;

    /// <summary>408, 429, 5xx, and the 403 variants that Google uses for rate limiting.</summary>
    private static async Task<bool> IsRetryableStatusAsync(HttpResponseMessage resp, CancellationToken cancellationToken)
    {
        int code = (int)resp.StatusCode;
        if (code is 408 or 429 or 500 or 502 or 503 or 504)
            return true;
        if (resp.StatusCode != HttpStatusCode.Forbidden)
            return false;
        await resp.Content.LoadIntoBufferAsync().WaitAsync(cancellationToken);
        var body = await resp.Content.ReadAsStringAsync(cancellationToken);
        return body.Contains("rateLimitExceeded", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsTransientNetworkError(Exception ex) =>
        ex is HttpRequestException { StatusCode: null } or IOException or TimeoutException or OperationCanceledException;

    private Task BackoffAsync(int failures, TimeSpan? retryAfter, CancellationToken cancellationToken)
    {
        // min(2^n + random ms, maximum_backoff), as documented for the Drive API
        double baseMs = _transfer.InitialBackoff.TotalMilliseconds;
        double delayMs = Math.Min(baseMs * Math.Pow(2, failures - 1) + Random.Shared.NextDouble() * baseMs, _transfer.MaxBackoff.TotalMilliseconds);
        if (retryAfter is { } ra)
            delayMs = Math.Max(delayMs, Math.Min(ra.TotalMilliseconds, 60_000));
        return Task.Delay(TimeSpan.FromMilliseconds(delayMs), cancellationToken);
    }

    private void DiscardAccessToken()
    {
        _tokenExpiryUtc = DateTime.MinValue;
        _accessToken = string.Empty;
    }

    private async Task<HttpResponseMessage> SendWithRetryAsync(
        Func<HttpRequestMessage> requestFactory,
        CancellationToken cancellationToken)
    {
        const int maxRetries = 4;
        int delayMs = 500;
        bool refreshedAfter401 = false;

        for (int attempt = 1; ; attempt++)
        {
            await EnsureAuthenticatedAsync(cancellationToken);
            using var request = requestFactory();
            var resp = await _http.SendAsync(request, cancellationToken);

            if (resp.StatusCode == HttpStatusCode.Unauthorized && !refreshedAfter401)
            {
                refreshedAfter401 = true;
                DiscardAccessToken();
                resp.Dispose();
                continue;
            }

            if (attempt >= maxRetries || !await IsRetryableStatusAsync(resp, cancellationToken))
            {
                return resp;
            }

            resp.Dispose();
            var jitter = Random.Shared.Next(50, 200);
            await Task.Delay(delayMs + jitter, cancellationToken);
            delayMs = Math.Min(delayMs * 2, 4000);
        }
    }

    public static string SanitizeFileNameForWindows(string name)
    {
        if (string.IsNullOrEmpty(name)) return "_";
        var sb = new StringBuilder(name.Length);
        foreach (char c in name)
        {
            if (c < 32 || c == '<' || c == '>' || c == ':' || c == '"' || c == '/' || c == '\\' || c == '|' || c == '?' || c == '*')
            {
                sb.Append('_');
            }
            else
            {
                sb.Append(c);
            }
        }
        var result = sb.ToString().TrimEnd(' ', '.');
        return string.IsNullOrEmpty(result) ? "_" : result;
    }

    private string RootFolderId => _config.GoogleScope switch
    {
        GoogleDriveScope.Folder when !string.IsNullOrWhiteSpace(_config.GoogleFolderId) => _config.GoogleFolderId.Trim(),
        _ => "root"
    };

    public static async Task<(string AccessToken, string RefreshToken)> AuthorizeInteractiveAsync(
        string? clientId = null,
        string? clientSecret = null,
        CancellationToken cancellationToken = default)
    {
        var (defaultId, defaultSecret) = GoogleDriveClientConfig.GetCredentials();
        var resolvedClientId = !string.IsNullOrWhiteSpace(clientId) ? clientId.Trim() : defaultId;
        var resolvedClientSecret = !string.IsNullOrWhiteSpace(clientSecret) ? clientSecret.Trim() : defaultSecret;

        if (string.IsNullOrWhiteSpace(resolvedClientId))
            throw new InvalidOperationException("Google OAuth Client credentials are not configured in this build. Please configure the GOOGLE_DRIVE_JSON build secret.");

        var port = CloudflaredTunnelManager.AllocateEphemeralPort();
        var redirectUri = $"http://127.0.0.1:{port}/callback/";

        var verifierBytes = RandomNumberGenerator.GetBytes(32);
        var codeVerifier = Base64UrlEncode(verifierBytes);
        var challengeBytes = SHA256.HashData(Encoding.ASCII.GetBytes(codeVerifier));
        var codeChallenge = Base64UrlEncode(challengeBytes);

        var scope = Uri.EscapeDataString("https://www.googleapis.com/auth/drive");
        var authUrl =
            $"https://accounts.google.com/o/oauth2/v2/auth?response_type=code" +
            $"&client_id={Uri.EscapeDataString(resolvedClientId)}" +
            $"&redirect_uri={Uri.EscapeDataString(redirectUri)}" +
            $"&scope={scope}&access_type=offline&prompt=consent" +
            $"&code_challenge={codeChallenge}&code_challenge_method=S256";

        using var listener = new HttpListener();
        listener.Prefixes.Add(redirectUri);
        listener.Start();

        Process.Start(new ProcessStartInfo
        {
            FileName = authUrl,
            UseShellExecute = true
        });

        var contextTask = listener.GetContextAsync();
        var completed = await Task.WhenAny(contextTask, Task.Delay(TimeSpan.FromMinutes(3), cancellationToken));
        if (completed != contextTask)
            throw new TimeoutException("Timed out waiting for Google OAuth sign-in in browser.");

        var ctx = await contextTask;
        var code = ctx.Request.QueryString["code"];
        var html = "<html><body style='font-family:Segoe UI;background:#1e1e1e;color:#fff;padding:40px;text-align:center;'>" +
                   "<h2>Google Drive Connected</h2><p>You can close this browser tab and return to CloudDrive Mount.</p></body></html>";
        var buffer = Encoding.UTF8.GetBytes(html);
        ctx.Response.ContentLength64 = buffer.Length;
        await ctx.Response.OutputStream.WriteAsync(buffer, cancellationToken);
        ctx.Response.Close();
        listener.Stop();

        if (string.IsNullOrWhiteSpace(code))
            throw new InvalidOperationException("Google OAuth did not return an authorization code.");

        using var http = new HttpClient();
        var form = new Dictionary<string, string>
        {
            ["code"] = code,
            ["client_id"] = resolvedClientId,
            ["redirect_uri"] = redirectUri,
            ["grant_type"] = "authorization_code",
            ["code_verifier"] = codeVerifier
        };
        if (!string.IsNullOrWhiteSpace(resolvedClientSecret))
            form["client_secret"] = resolvedClientSecret;

        using var resp = await http.PostAsync(TokenEndpoint, new FormUrlEncodedContent(form), cancellationToken);
        var json = await resp.Content.ReadAsStringAsync(cancellationToken);
        resp.EnsureSuccessStatusCode();

        using var doc = JsonDocument.Parse(json);
        var access = doc.RootElement.TryGetProperty("access_token", out var at) ? at.GetString() ?? "" : "";
        var refresh = doc.RootElement.TryGetProperty("refresh_token", out var rt) ? rt.GetString() ?? "" : "";
        return (access, refresh);
    }

    private static string Base64UrlEncode(byte[] bytes)
    {
        return Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    public static byte[] BuildInternetShortcutBytes(string url)
    {
        var content = $"[InternetShortcut]\r\nURL={url}\r\n";
        return Encoding.UTF8.GetBytes(content);
    }

    public static string BuildFallbackGoogleAppsUrl(string fileId, string? mimeType)
    {
        return mimeType?.ToLowerInvariant() switch
        {
            "application/vnd.google-apps.document" => $"https://docs.google.com/document/d/{fileId}/edit",
            "application/vnd.google-apps.spreadsheet" => $"https://docs.google.com/spreadsheets/d/{fileId}/edit",
            "application/vnd.google-apps.presentation" => $"https://docs.google.com/presentation/d/{fileId}/edit",
            "application/vnd.google-apps.drawing" => $"https://docs.google.com/drawings/d/{fileId}/edit",
            "application/vnd.google-apps.form" => $"https://docs.google.com/forms/d/{fileId}/edit",
            _ => $"https://drive.google.com/open?id={fileId}"
        };
    }

    private async Task EnsureAuthenticatedAsync(CancellationToken cancellationToken)
    {
        if (!string.IsNullOrEmpty(_accessToken) && DateTime.UtcNow < _tokenExpiryUtc)
        {
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _accessToken);
            return;
        }

        var refreshToken = CredentialProtector.Unprotect(_config.EncryptedGoogleRefreshToken);
        var (defaultClientId, defaultClientSecret) = GoogleDriveClientConfig.GetCredentials();
        var clientId = !string.IsNullOrWhiteSpace(_config.GoogleClientId) ? _config.GoogleClientId.Trim() : defaultClientId;
        var clientSecret = !string.IsNullOrWhiteSpace(_config.EncryptedGoogleClientSecret)
            ? CredentialProtector.Unprotect(_config.EncryptedGoogleClientSecret).Trim()
            : defaultClientSecret;

        if (!string.IsNullOrWhiteSpace(refreshToken) && !string.IsNullOrWhiteSpace(clientId))
        {
            var form = new Dictionary<string, string>
            {
                ["client_id"] = clientId,
                ["refresh_token"] = refreshToken.Trim(),
                ["grant_type"] = "refresh_token"
            };
            if (!string.IsNullOrWhiteSpace(clientSecret))
                form["client_secret"] = clientSecret;

            using var resp = await _http.PostAsync(TokenEndpoint, new FormUrlEncodedContent(form), cancellationToken);
            if (resp.IsSuccessStatusCode)
            {
                var json = await resp.Content.ReadAsStringAsync(cancellationToken);
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("access_token", out var at))
                {
                    _accessToken = at.GetString() ?? string.Empty;
                    var expiresIn = doc.RootElement.TryGetProperty("expires_in", out var exp) ? exp.GetInt32() : 3500;
                    _tokenExpiryUtc = DateTime.UtcNow.AddSeconds(expiresIn - 60);
                    _config.EncryptedGoogleAccessToken = CredentialProtector.Protect(_accessToken);
                }
            }
            else
            {
                var errorBody = await resp.Content.ReadAsStringAsync(cancellationToken);
                _accessToken = string.Empty;
                _config.EncryptedGoogleAccessToken = string.Empty;
                if (errorBody.Contains("invalid_grant") || errorBody.Contains("expired") || errorBody.Contains("revoked"))
                {
                    throw new InvalidOperationException("Google Drive authorization has expired or was revoked. Please edit the drive and click 'Sign in with Google' to re-authenticate.");
                }
                throw new InvalidOperationException($"Google Drive token refresh failed ({resp.StatusCode}): {errorBody}");
            }
        }

        if (string.IsNullOrWhiteSpace(_accessToken))
            throw new InvalidOperationException("Google Drive requires an Access Token or OAuth Refresh Token. Please edit the drive and click 'Sign in with Google' to re-authenticate.");

        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _accessToken);
        if (_tokenExpiryUtc == DateTime.MinValue)
            _tokenExpiryUtc = DateTime.UtcNow.AddMinutes(45);
    }

    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        _pathToIdCache["/"] = RootFolderId;

        // Verify active Google Drive session before allowing WinFsp to mount
        using var resp = await SendWithRetryAsync(() => new HttpRequestMessage(HttpMethod.Get, AboutEndpoint), cancellationToken);
        if (resp.StatusCode == HttpStatusCode.Unauthorized || resp.StatusCode == HttpStatusCode.Forbidden)
        {
            _accessToken = string.Empty;
            _config.EncryptedGoogleAccessToken = string.Empty;
            throw new InvalidOperationException("Google Drive authorization has expired (401 Unauthorized). Please edit the drive and click 'Sign in with Google' to re-authenticate.");
        }
        resp.EnsureSuccessStatusCode();

        await InitChangesTrackingAsync(cancellationToken);
    }

    public async Task<CloudVolumeQuota> GetQuotaAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await EnsureAuthenticatedAsync(cancellationToken);
            using var resp = await SendWithRetryAsync(() => new HttpRequestMessage(HttpMethod.Get, AboutEndpoint), cancellationToken);
            if (!resp.IsSuccessStatusCode)
                return CloudVolumeQuota.DefaultUnbounded;

            var json = await resp.Content.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("storageQuota", out var sq))
            {
                ulong limit = sq.TryGetProperty("limit", out var l) && ulong.TryParse(l.GetString(), out var lv)
                    ? lv
                    : CloudVolumeQuota.DefaultUnbounded.TotalBytes;
                ulong usage = sq.TryGetProperty("usage", out var u) && ulong.TryParse(u.GetString(), out var uv)
                    ? uv
                    : 0UL;
                ulong free = limit > usage ? limit - usage : 0UL;
                return new CloudVolumeQuota(limit, free);
            }
        }
        catch
        {
            // Fallback to default unbounded quota
        }

        return CloudVolumeQuota.DefaultUnbounded;
    }

    public async Task<CloudItemInfo?> GetItemAsync(string virtualPath, CancellationToken cancellationToken = default)
    {
        var norm = VirtualPathHelper.NormalizeVirtualPath(virtualPath);
        if (norm == "/")
            return new CloudItemInfo("", "/", true, 0, DateTime.UtcNow, DateTime.UtcNow, DateTime.UtcNow, RootFolderId);

        var parentPath = VirtualPathHelper.GetParentPath(norm);
        var name = VirtualPathHelper.GetFileName(norm);
        var children = await ListDirectoryAsync(parentPath, cancellationToken);
        var matches = children.Where(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count == 0) return null;
        if (matches.Count == 1) return matches[0];
        return matches.OrderByDescending(c => c.Size).ThenByDescending(c => c.LastWriteTimeUtc).First();
    }

    private async Task<string?> ResolveFolderIdAsync(string virtualPath, CancellationToken cancellationToken)
    {
        var norm = VirtualPathHelper.NormalizeVirtualPath(virtualPath);
        if (norm == "/")
            return RootFolderId;

        if (_pathToIdCache.TryGetValue(norm, out var cachedId))
            return cachedId;

        var item = await GetItemAsync(norm, cancellationToken);
        if (item?.NativeId != null)
        {
            _pathToIdCache[norm] = item.NativeId;
            return item.NativeId;
        }

        return null;
    }

    public async Task<IReadOnlyList<CloudItemInfo>> ListDirectoryAsync(string virtualDirectoryPath, CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var normDir = VirtualPathHelper.NormalizeVirtualPath(virtualDirectoryPath);

        string query;
        if (normDir == "/" && _config.GoogleScope == GoogleDriveScope.SharedWithMe)
        {
            query = "sharedWithMe = true and trashed = false";
        }
        else
        {
            var folderId = await ResolveFolderIdAsync(normDir, cancellationToken);
            if (string.IsNullOrEmpty(folderId))
                return Array.Empty<CloudItemInfo>();
            query = $"'{EscapeQueryLiteral(folderId)}' in parents and trashed = false";
        }

        var rawList = new List<(string RawName, CloudItemInfo Item)>();
        string? pageToken = null;

        do
        {
            var url = $"{FilesEndpoint}?q={Uri.EscapeDataString(query)}" +
                      "&fields=nextPageToken,files(id,name,mimeType,size,createdTime,modifiedTime,webViewLink,shortcutDetails)&pageSize=1000";
            if (!string.IsNullOrEmpty(pageToken))
            {
                url += $"&pageToken={Uri.EscapeDataString(pageToken)}";
            }

            using var resp = await SendWithRetryAsync(() => new HttpRequestMessage(HttpMethod.Get, url), cancellationToken);
            resp.EnsureSuccessStatusCode();
            var json = await resp.Content.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(json);

            if (doc.RootElement.TryGetProperty("files", out var filesElem))
            {
                foreach (var f in filesElem.EnumerateArray())
                {
                    var id = f.GetProperty("id").GetString() ?? string.Empty;
                    var rawName = f.GetProperty("name").GetString() ?? string.Empty;
                    if (string.IsNullOrEmpty(rawName))
                        continue;

                    var mime = f.TryGetProperty("mimeType", out var mt) ? mt.GetString() ?? string.Empty : string.Empty;

                    // Handle Drive folder shortcuts by resolving to target folder ID
                    if (string.Equals(mime, ShortcutMimeType, StringComparison.OrdinalIgnoreCase) &&
                        f.TryGetProperty("shortcutDetails", out var sd) &&
                        sd.TryGetProperty("targetMimeType", out var tmt) &&
                        string.Equals(tmt.GetString(), FolderMimeType, StringComparison.OrdinalIgnoreCase) &&
                        sd.TryGetProperty("targetId", out var tid) &&
                        !string.IsNullOrWhiteSpace(tid.GetString()))
                    {
                        id = tid.GetString()!;
                        mime = FolderMimeType;
                    }

                    var isDir = string.Equals(mime, FolderMimeType, StringComparison.OrdinalIgnoreCase);
                    bool isGoogleWebDoc = !isDir && mime.StartsWith(GoogleAppsPrefix, StringComparison.OrdinalIgnoreCase);

                    ulong size = 0;
                    if (isGoogleWebDoc)
                    {
                        if (!rawName.EndsWith(".url", StringComparison.OrdinalIgnoreCase))
                            rawName += ".url";

                        var webLink = f.TryGetProperty("webViewLink", out var wvl) && !string.IsNullOrWhiteSpace(wvl.GetString())
                            ? wvl.GetString()!
                            : BuildFallbackGoogleAppsUrl(id, mime);

                        var shortcutBytes = BuildInternetShortcutBytes(webLink);
                        size = (ulong)shortcutBytes.Length;
                    }
                    else if (!isDir && f.TryGetProperty("size", out var sz) && ulong.TryParse(sz.GetString(), out var parsedSize))
                    {
                        size = parsedSize;
                    }

                    var created = f.TryGetProperty("createdTime", out var ct) && DateTime.TryParse(ct.GetString(), out var cv)
                        ? cv.ToUniversalTime()
                        : DateTime.UtcNow;
                    var modified = f.TryGetProperty("modifiedTime", out var mtime) && DateTime.TryParse(mtime.GetString(), out var mv)
                        ? mv.ToUniversalTime()
                        : created;

                    var sanitizedName = SanitizeFileNameForWindows(rawName);
                    var childVirt = normDir == "/" ? $"/{sanitizedName}" : $"{normDir}/{sanitizedName}";
                    var item = new CloudItemInfo(sanitizedName, childVirt, isDir, size, created, modified, modified, id);

                    if (isGoogleWebDoc)
                    {
                        var webLink = f.TryGetProperty("webViewLink", out var wvl) && !string.IsNullOrWhiteSpace(wvl.GetString())
                            ? wvl.GetString()!
                            : BuildFallbackGoogleAppsUrl(id, mime);
                        _webShortcutContentCache[childVirt] = BuildInternetShortcutBytes(webLink);
                    }

                    rawList.Add((rawName, item));
                }
            }

            pageToken = doc.RootElement.TryGetProperty("nextPageToken", out var pt) ? pt.GetString() : null;
        } while (!string.IsNullOrEmpty(pageToken));

        // Deduplicate identical file names in Google Drive (prioritizing non-zero size, larger size, then newest)
        var dedupedByRaw = new List<(string RawName, CloudItemInfo Item)>();
        foreach (var group in rawList.GroupBy(r => r.RawName, StringComparer.OrdinalIgnoreCase))
        {
            var best = group.OrderByDescending(r => r.Item.Size).ThenByDescending(r => r.Item.LastWriteTimeUtc).First();
            dedupedByRaw.Add((group.Key, best.Item));
        }

        // Disambiguate if two different raw files ended up with the same sanitized name
        var deduplicated = new List<CloudItemInfo>();
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (rawName, item) in dedupedByRaw)
        {
            var baseName = item.Name;
            var finalName = baseName;
            int counter = 2;
            var ext = Path.GetExtension(baseName);
            var nameWithoutExt = Path.GetFileNameWithoutExtension(baseName);

            while (seenNames.Contains(finalName))
            {
                finalName = string.IsNullOrEmpty(ext)
                    ? $"{nameWithoutExt} ({counter++})"
                    : $"{nameWithoutExt} ({counter++}){ext}";
            }

            seenNames.Add(finalName);
            var finalPath = normDir == "/" ? $"/{finalName}" : $"{normDir}/{finalName}";
            var finalItem = (finalName == item.Name && finalPath == item.FullPath)
                ? item
                : new CloudItemInfo(finalName, finalPath, item.IsDirectory, item.Size, item.CreationTimeUtc, item.LastAccessTimeUtc, item.LastWriteTimeUtc, item.NativeId);

            deduplicated.Add(finalItem);
            if (!string.IsNullOrEmpty(finalItem.NativeId))
                _pathToIdCache[finalItem.FullPath] = finalItem.NativeId;
        }

        return deduplicated;
    }

    public async Task DownloadFileAsync(string virtualPath, Stream destination, CancellationToken cancellationToken = default)
    {
        var norm = VirtualPathHelper.NormalizeVirtualPath(virtualPath);

        // If this is a Google Docs/Sheets/Slides/Link (.url), serve the [InternetShortcut] content directly
        if (_webShortcutContentCache.TryGetValue(norm, out var shortcutBytes))
        {
            await destination.WriteAsync(shortcutBytes, cancellationToken);
            return;
        }

        await EnsureAuthenticatedAsync(cancellationToken);

        string? fileId;
        if (!_pathToIdCache.TryGetValue(norm, out fileId))
        {
            var item = await GetItemAsync(norm, cancellationToken)
                ?? throw new FileNotFoundException($"Google Drive file not found: {norm}");
            fileId = item.NativeId;
            if (fileId != null)
                _pathToIdCache[norm] = fileId;
        }

        // Check again in case GetItemAsync populated _webShortcutContentCache via ListDirectoryAsync
        if (_webShortcutContentCache.TryGetValue(norm, out shortcutBytes))
        {
            await destination.WriteAsync(shortcutBytes, cancellationToken);
            return;
        }

        if (string.IsNullOrEmpty(fileId))
            throw new FileNotFoundException($"Google Drive file ID not found for: {norm}");

        var url = $"{FilesEndpoint}/{Uri.EscapeDataString(fileId)}?alt=media&supportsAllDrives=true&acknowledgeAbuse=true";
        await DownloadWithResumeAsync(url, 0, null, destination.WriteAsync, _transfer.MaxFailuresWithoutProgress, cancellationToken);
    }

    /// <summary>
    /// Downloads a file or a byte range. A stalled or dropped connection continues at the first missing byte.
    /// Returns the number of bytes delivered.
    /// </summary>
    private async Task<long> DownloadWithResumeAsync(
        string url,
        long start,
        long? count,
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> sink,
        int maxFailures,
        CancellationToken cancellationToken)
    {
        long received = 0;
        long? expected = null;
        int failures = 0;
        bool sinkFailed = false;

        while (count == null || received < count)
        {
            TimeSpan? retryAfter = null;
            Exception error;
            try
            {
                await EnsureAuthenticatedAsync(cancellationToken);
                using var watchdog = new TransferWatchdog(_stallTimeout, cancellationToken);
                long from = start + received;
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _accessToken);
                if (count != null || from > 0)
                    req.Headers.Range = new RangeHeaderValue(from, count != null ? start + count - 1 : null);

                using var resp = await watchdog.RunAsync(ct => _transferHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct));

                if (resp.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && received >= (expected ?? 0))
                    return received;

                if (resp.StatusCode == HttpStatusCode.Unauthorized && failures == 0)
                {
                    DiscardAccessToken();
                    error = new HttpRequestException("Google Drive rejected the access token.", null, resp.StatusCode);
                }
                else if (await watchdog.RunAsync(ct => IsRetryableStatusAsync(resp, ct)))
                {
                    retryAfter = resp.Headers.RetryAfter?.Delta;
                    error = new HttpRequestException($"Google Drive answered HTTP {(int)resp.StatusCode}.", null, resp.StatusCode);
                }
                else
                {
                    resp.EnsureSuccessStatusCode();

                    // A server that ignores the Range header sends the file from its first byte
                    long skip = resp.StatusCode == HttpStatusCode.PartialContent ? 0 : from;
                    if (resp.Content.Headers.ContentLength is { } bodyLength)
                        expected ??= received + Math.Max(0, bodyLength - skip);

                    await watchdog.RunAsync(async ct =>
                    {
                        using var body = await resp.Content.ReadAsStreamAsync(ct);
                        var buffer = new byte[128 * 1024];
                        int read;
                        while ((count == null || received < count) && (read = await body.ReadAsync(buffer, ct)) > 0)
                        {
                            watchdog.Touch();
                            int dropped = (int)Math.Min(skip, read);
                            skip -= dropped;
                            int usable = read - dropped;
                            if (count != null)
                                usable = (int)Math.Min(usable, count.Value - received);
                            if (usable == 0)
                                continue;

                            sinkFailed = true;
                            await sink(buffer.AsMemory(dropped, usable), cancellationToken);
                            sinkFailed = false;
                            received += usable;
                            failures = 0;
                        }
                        return true;
                    });

                    if (expected == null || received >= expected)
                        return received;
                    error = new IOException($"The download ended early after {received} of {expected} bytes.");
                }
            }
            catch (Exception ex) when (!sinkFailed && !cancellationToken.IsCancellationRequested && IsTransientNetworkError(ex))
            {
                error = ex;
            }

            if (++failures >= maxFailures)
                throw new IOException($"Google Drive download failed: {error.Message}", error);
            await BackoffAsync(failures, retryAfter, cancellationToken);
        }

        return received;
    }

    public async Task<int> ReadFileRangeAsync(
        string virtualPath,
        byte[] buffer,
        int bufferOffset,
        long fileOffset,
        int count,
        CancellationToken cancellationToken = default)
    {
        var norm = VirtualPathHelper.NormalizeVirtualPath(virtualPath);

        // If this is a Google Docs/Sheets/Slides/Link (.url), serve from the shortcut bytes
        if (_webShortcutContentCache.TryGetValue(norm, out var shortcutBytes))
        {
            if (fileOffset >= shortcutBytes.Length) return 0;
            int available = Math.Min(count, shortcutBytes.Length - (int)fileOffset);
            Array.Copy(shortcutBytes, (int)fileOffset, buffer, bufferOffset, available);
            return available;
        }

        await EnsureAuthenticatedAsync(cancellationToken);

        string? fileId;
        if (!_pathToIdCache.TryGetValue(norm, out fileId))
        {
            var item = await GetItemAsync(norm, cancellationToken)
                ?? throw new FileNotFoundException($"Google Drive file not found: {norm}");
            fileId = item.NativeId;
            if (fileId != null)
                _pathToIdCache[norm] = fileId;
        }

        if (_webShortcutContentCache.TryGetValue(norm, out shortcutBytes))
        {
            if (fileOffset >= shortcutBytes.Length) return 0;
            int available = Math.Min(count, shortcutBytes.Length - (int)fileOffset);
            Array.Copy(shortcutBytes, (int)fileOffset, buffer, bufferOffset, available);
            return available;
        }

        if (string.IsNullOrEmpty(fileId))
            throw new FileNotFoundException($"Google Drive file ID not found for: {norm}");

        var url = $"{FilesEndpoint}/{Uri.EscapeDataString(fileId)}?alt=media&supportsAllDrives=true&acknowledgeAbuse=true";
        int filled = 0;
        await DownloadWithResumeAsync(url, fileOffset, count, (data, _) =>
        {
            data.CopyTo(buffer.AsMemory(bufferOffset + filled, count - filled));
            filled += data.Length;
            return ValueTask.CompletedTask;
        }, MaxRangeReadFailures, cancellationToken);
        return filled;
    }

    public async Task UploadFileAsync(string virtualPath, Stream source, CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var norm = VirtualPathHelper.NormalizeVirtualPath(virtualPath);
        var existing = await GetItemAsync(norm, cancellationToken);

        if (existing?.NativeId != null)
        {
            // Google keeps serving the previous content until the whole upload has arrived.
            await UploadResumableAsync(
                HttpMethod.Patch,
                $"{UploadEndpoint}/{Uri.EscapeDataString(existing.NativeId)}?uploadType=resumable&supportsAllDrives=true&fields=id,size",
                "{}",
                source,
                cancellationToken);
            return;
        }

        var parentPath = VirtualPathHelper.GetParentPath(norm);
        var parentId = await ResolveFolderIdAsync(parentPath, cancellationToken)
            ?? throw new DirectoryNotFoundException($"Google Drive folder not found: {parentPath}");
        var metaJson = JsonSerializer.Serialize(new
        {
            name = VirtualPathHelper.GetFileName(norm),
            parents = new[] { parentId }
        });

        // The file is created by the completed upload, so a failure never leaves a 0-byte file behind.
        var fileId = await UploadResumableAsync(
            HttpMethod.Post,
            $"{UploadEndpoint}?uploadType=resumable&supportsAllDrives=true&fields=id,size",
            metaJson,
            source,
            cancellationToken);
        if (!string.IsNullOrEmpty(fileId))
            _pathToIdCache[norm] = fileId;
    }

    private async Task<string?> UploadResumableAsync(
        HttpMethod method, string url, string metadataJson, Stream source, CancellationToken cancellationToken)
    {
        for (int restart = 0; ; restart++)
        {
            var session = await StartUploadSessionAsync(method, url, metadataJson, source.Length, cancellationToken);
            var (completed, fileId, rejection) = await SendToUploadSessionAsync(session, source, cancellationToken);
            if (completed)
                return fileId;
            if (restart >= MaxUploadSessionRestarts)
                throw new IOException($"Google Drive rejected the upload: {rejection}");
            await BackoffAsync(restart + 1, null, cancellationToken);
        }
    }

    private async Task<Uri> StartUploadSessionAsync(
        HttpMethod method, string url, string metadataJson, long length, CancellationToken cancellationToken)
    {
        for (int failures = 1; ; failures++)
        {
            try
            {
                using var resp = await SendWithRetryAsync(() =>
                {
                    var req = new HttpRequestMessage(method, url)
                    {
                        Content = new StringContent(metadataJson, Encoding.UTF8, "application/json")
                    };
                    req.Headers.TryAddWithoutValidation("X-Upload-Content-Type", "application/octet-stream");
                    req.Headers.TryAddWithoutValidation("X-Upload-Content-Length", length.ToString());
                    return req;
                }, cancellationToken);
                resp.EnsureSuccessStatusCode();
                return resp.Headers.Location
                    ?? throw new InvalidOperationException("Google Drive did not return an upload session.");
            }
            catch (Exception ex) when (failures < _transfer.MaxFailuresWithoutProgress &&
                                       !cancellationToken.IsCancellationRequested && IsTransientNetworkError(ex))
            {
                await BackoffAsync(failures, null, cancellationToken);
            }
        }
    }

    /// <summary>
    /// Sends the file in chunks. After any interruption it asks Google which bytes were stored and continues there.
    /// Completed is false when the session is no longer valid and the upload has to start over.
    /// </summary>
    private async Task<(bool Completed, string? FileId, string? Rejection)> SendToUploadSessionAsync(
        Uri session, Stream source, CancellationToken cancellationToken)
    {
        long length = source.Length;
        long offset = 0;
        int failures = 0;
        bool askForStatus = false;

        while (true)
        {
            TimeSpan? retryAfter = null;
            Exception error;
            try
            {
                await EnsureAuthenticatedAsync(cancellationToken);
                using var watchdog = new TransferWatchdog(_stallTimeout, cancellationToken);
                using var req = new HttpRequestMessage(HttpMethod.Put, session);
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _accessToken);

                long count = Math.Min(_transfer.UploadChunkBytes, length - offset);
                if (askForStatus)
                {
                    req.Content = new ByteArrayContent(Array.Empty<byte>());
                    req.Content.Headers.ContentRange = new ContentRangeHeaderValue(length);
                }
                else
                {
                    req.Content = new WatchedStreamContent(source, offset, count, watchdog);
                    if (length > 0)
                        req.Content.Headers.ContentRange = new ContentRangeHeaderValue(offset, offset + count - 1, length);
                }

                using var resp = await watchdog.RunAsync(ct => _transferHttp.SendAsync(req, ct));

                if (resp.StatusCode is HttpStatusCode.OK or HttpStatusCode.Created)
                {
                    var fileId = ReadUploadedFileId(await resp.Content.ReadAsStringAsync(cancellationToken), length);
                    if (!string.IsNullOrEmpty(fileId))
                        return (true, fileId, null);

                    // Without the file's details this is not Google's confirmation, for example a proxy page
                    askForStatus = true;
                    error = new IOException("Google Drive did not confirm the finished upload.");
                }
                else if ((int)resp.StatusCode == 308)
                {
                    // No Range header means that nothing has been stored yet
                    long confirmed = ParseConfirmedOffset(resp);
                    if (confirmed > length)
                        return (false, null, "the confirmed size is larger than the file");

                    bool advanced = confirmed > offset;
                    bool answeredStatus = askForStatus && confirmed == offset;
                    offset = confirmed;
                    askForStatus = offset >= length;
                    if (advanced)
                        failures = 0;
                    if (!askForStatus && (advanced || answeredStatus))
                        continue;
                    error = new IOException("Google Drive did not confirm any new data.");
                }
                else if (resp.StatusCode == HttpStatusCode.Unauthorized)
                {
                    DiscardAccessToken();
                    askForStatus = true;
                    error = new IOException("Google Drive rejected the access token.");
                }
                else if (await IsRetryableStatusAsync(resp, cancellationToken))
                {
                    retryAfter = resp.Headers.RetryAfter?.Delta;
                    askForStatus = true;
                    error = new IOException($"Google Drive answered HTTP {(int)resp.StatusCode}.");
                }
                else
                {
                    // Any other status ends the session; Google asks clients to request a new one
                    return (false, null, $"HTTP {(int)resp.StatusCode}");
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested && IsTransientNetworkError(ex))
            {
                askForStatus = true;
                error = ex;
            }

            if (++failures >= _transfer.MaxFailuresWithoutProgress)
                throw new IOException($"Google Drive upload stopped at {offset} of {length} bytes: {error.Message}", error);
            await BackoffAsync(failures, retryAfter, cancellationToken);
        }
    }

    private static long ParseConfirmedOffset(HttpResponseMessage resp)
    {
        if (!resp.Headers.TryGetValues("Range", out var values))
            return 0;
        var range = values.FirstOrDefault() ?? string.Empty;
        return long.TryParse(range[(range.LastIndexOf('-') + 1)..], out var last) ? last + 1 : 0;
    }

    private static string? ReadUploadedFileId(string json, long expectedLength)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch (JsonException) { return null; }
        using var _ = doc;
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            return null;
        if (doc.RootElement.TryGetProperty("size", out var sizeElem) &&
            long.TryParse(sizeElem.GetString(), out var storedLength) &&
            storedLength != expectedLength)
        {
            throw new InvalidDataException($"Google Drive stored {storedLength} of {expectedLength} bytes.");
        }
        return doc.RootElement.TryGetProperty("id", out var idElem) ? idElem.GetString() : null;
    }

    public async Task CreateDirectoryAsync(string virtualDirectoryPath, CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var norm = VirtualPathHelper.NormalizeVirtualPath(virtualDirectoryPath);
        var existing = await GetItemAsync(norm, cancellationToken);
        if (existing != null)
            return;

        var parentPath = VirtualPathHelper.GetParentPath(norm);
        var parentId = await ResolveFolderIdAsync(parentPath, cancellationToken) ?? RootFolderId;
        var name = VirtualPathHelper.GetFileName(norm);

        var metaObj = new
        {
            name,
            mimeType = FolderMimeType,
            parents = new[] { parentId }
        };
        var metaJson = JsonSerializer.Serialize(metaObj);
        using var resp = await _http.PostAsync(
            $"{FilesEndpoint}?fields=id",
            new StringContent(metaJson, Encoding.UTF8, "application/json"),
            cancellationToken);
        resp.EnsureSuccessStatusCode();

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(cancellationToken));
        if (doc.RootElement.TryGetProperty("id", out var idElem))
            _pathToIdCache[norm] = idElem.GetString()!;
    }

    public async Task DeleteFileAsync(string virtualPath, CancellationToken cancellationToken = default)
    {
        await DeleteByVirtualPathAsync(virtualPath, cancellationToken);
    }

    public async Task DeleteDirectoryAsync(string virtualDirectoryPath, CancellationToken cancellationToken = default)
    {
        await DeleteByVirtualPathAsync(virtualDirectoryPath, cancellationToken);
    }

    private async Task DeleteByVirtualPathAsync(string virtualPath, CancellationToken cancellationToken)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var norm = VirtualPathHelper.NormalizeVirtualPath(virtualPath);
        var item = await GetItemAsync(norm, cancellationToken);
        if (item?.NativeId == null)
            return;

        using var resp = await _http.DeleteAsync($"{FilesEndpoint}/{Uri.EscapeDataString(item.NativeId)}", cancellationToken);
        if (resp.StatusCode != HttpStatusCode.NotFound)
            resp.EnsureSuccessStatusCode();
        _pathToIdCache.TryRemove(norm, out _);
        _webShortcutContentCache.TryRemove(norm, out _);
    }

    public async Task RenameAsync(string oldVirtualPath, string newVirtualPath, bool overwrite, CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync(cancellationToken);
        var normOld = VirtualPathHelper.NormalizeVirtualPath(oldVirtualPath);
        var normNew = VirtualPathHelper.NormalizeVirtualPath(newVirtualPath);

        var sourceItem = await GetItemAsync(normOld, cancellationToken)
            ?? throw new FileNotFoundException($"Google Drive item not found: {normOld}");

        if (overwrite)
        {
            var destExisting = await GetItemAsync(normNew, cancellationToken);
            if (destExisting != null)
                await DeleteByVirtualPathAsync(normNew, cancellationToken);
        }

        var oldParent = VirtualPathHelper.GetParentPath(normOld);
        var newParent = VirtualPathHelper.GetParentPath(normNew);
        var newName = VirtualPathHelper.GetFileName(normNew);

        // If renaming a synthetic Google Docs .url shortcut, strip the .url suffix on Google Drive
        if (_webShortcutContentCache.ContainsKey(normOld) && newName.EndsWith(".url", StringComparison.OrdinalIgnoreCase))
        {
            newName = newName[..^4];
        }

        var queryParams = new List<string>();
        if (!string.Equals(oldParent, newParent, StringComparison.OrdinalIgnoreCase))
        {
            var oldParentId = await ResolveFolderIdAsync(oldParent, cancellationToken) ?? RootFolderId;
            var newParentId = await ResolveFolderIdAsync(newParent, cancellationToken) ?? RootFolderId;
            queryParams.Add($"addParents={Uri.EscapeDataString(newParentId)}");
            queryParams.Add($"removeParents={Uri.EscapeDataString(oldParentId)}");
        }

        var querySuffix = queryParams.Count > 0 ? "?" + string.Join("&", queryParams) : string.Empty;
        var patchUrl = $"{FilesEndpoint}/{Uri.EscapeDataString(sourceItem.NativeId!)}{querySuffix}";
        var body = JsonSerializer.Serialize(new { name = newName });

        using var req = new HttpRequestMessage(HttpMethod.Patch, patchUrl)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        using var resp = await _http.SendAsync(req, cancellationToken);
        resp.EnsureSuccessStatusCode();

        _pathToIdCache.TryRemove(normOld, out _);
        _pathToIdCache[normNew] = sourceItem.NativeId!;
        if (_webShortcutContentCache.TryRemove(normOld, out var shortcutBytes))
            _webShortcutContentCache[normNew] = shortcutBytes;
    }

    private async Task InitChangesTrackingAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var resp = await SendWithRetryAsync(() => new HttpRequestMessage(HttpMethod.Get, ChangesStartPageTokenEndpoint), cancellationToken);
            if (resp.IsSuccessStatusCode)
            {
                var json = await resp.Content.ReadAsStringAsync(cancellationToken);
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("startPageToken", out var tokenElem))
                {
                    _changesPageToken = tokenElem.GetString();
                }
            }
        }
        catch
        {
            // Changes tracking falls back gracefully to SWR if startPageToken query fails
        }

        if (!string.IsNullOrEmpty(_changesPageToken) && _changesPollingTask == null)
        {
            _changesPollingTask = Task.Run(ChangesPollingLoopAsync);
        }
    }

    private async Task ChangesPollingLoopAsync()
    {
        var ct = _providerCts.Token;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested || string.IsNullOrEmpty(_changesPageToken))
                    break;

                await PollChangesAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                // Silently ignore transient network or polling errors, retry next tick
            }
        }
    }

    public async Task PollChangesAsync(CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(_changesPageToken))
            return;

        string? currentToken = _changesPageToken;
        while (!string.IsNullOrEmpty(currentToken) && !cancellationToken.IsCancellationRequested)
        {
            var url = $"{ChangesEndpoint}?pageToken={Uri.EscapeDataString(currentToken)}&supportsAllDrives=true&includeItemsFromAllDrives=true&pageSize=1000&fields=nextPageToken,newStartPageToken,changes(fileId,removed,file(id,name,mimeType,parents,trashed))";

            using var resp = await SendWithRetryAsync(() => new HttpRequestMessage(HttpMethod.Get, url), cancellationToken);
            if (!resp.IsSuccessStatusCode)
                break;

            var json = await resp.Content.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(json);

            if (doc.RootElement.TryGetProperty("changes", out var changesElem))
            {
                foreach (var ch in changesElem.EnumerateArray())
                {
                    var fileId = ch.TryGetProperty("fileId", out var fid) ? fid.GetString() : null;
                    if (string.IsNullOrEmpty(fileId))
                        continue;

                    var parents = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    if (ch.TryGetProperty("file", out var fileElem) &&
                        fileElem.TryGetProperty("parents", out var parentsElem))
                    {
                        foreach (var p in parentsElem.EnumerateArray())
                        {
                            var ps = p.GetString();
                            if (!string.IsNullOrEmpty(ps))
                                parents.Add(ps);
                        }
                    }

                    // Find any cached virtual paths matching this file ID or its parents
                    var matchingPaths = _pathToIdCache
                        .Where(kvp => string.Equals(kvp.Value, fileId, StringComparison.OrdinalIgnoreCase) || parents.Contains(kvp.Value))
                        .Select(kvp => kvp.Key)
                        .ToList();

                    foreach (var path in matchingPaths)
                    {
                        _pathToIdCache.TryRemove(path, out _);
                        RemotePathInvalidated?.Invoke(path);
                    }
                }
            }

            if (doc.RootElement.TryGetProperty("newStartPageToken", out var newStartElem) &&
                !string.IsNullOrWhiteSpace(newStartElem.GetString()))
            {
                _changesPageToken = newStartElem.GetString();
                break;
            }

            currentToken = doc.RootElement.TryGetProperty("nextPageToken", out var nextElem)
                ? nextElem.GetString()
                : null;
            if (!string.IsNullOrEmpty(currentToken))
            {
                _changesPageToken = currentToken;
            }
        }
    }

    private static string EscapeQueryLiteral(string value) => value.Replace("\\", "\\\\").Replace("'", "\\'");

    public void Dispose()
    {
        try
        {
            _providerCts.Cancel();
            _providerCts.Dispose();
        }
        catch { }
        _transferHttp.Dispose();
        _http.Dispose();
    }
}
