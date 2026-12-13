using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using TL;

namespace CloudDriveLauncher.Services;

/// <summary>
/// Telegram as a drive, clean-room implementation for Cloud Drive Launcher.
///
/// How it works:
///  - Signs in as the user with WTelegramClient (MTProto), using the
///    user's own api_id/api_hash from my.telegram.org. No app key is
///    bundled and no third-party server is involved.
///  - Files live as documents in a private channel in the user's own
///    account ("CloudDriveLauncher Drive"). Files over ~1.9 GB are
///    split into parts. A JSON index maps drive paths to messages;
///    the index is kept locally and backed up into the channel.
///  - A tiny WebDAV server on 127.0.0.1 (random port, bearer token)
///    exposes the index; rclone + WinFsp mount it as a drive letter,
///    exactly like the other clouds.
///  - Optional AES-256-CTR encryption with a user password: files are
///    encrypted before upload under random names.
///
/// Honest limits: Telegram is a messenger, not a storage service.
/// Heavy use can hit flood limits or account restrictions, so this is
/// for copies, never the only copy of anything important.
/// </summary>
public sealed class TelegramDriveService : IDisposable
{
    private const string ChannelTitle = "CloudDriveLauncher Drive";
    private const string IndexCaption = "CloudDriveLauncher index v1 - do not delete";
    private const long PartSize = 1_900_000_000L;

    private readonly DriveProfile _profile;
    private WTelegram.Client? _client;
    private InputPeerChannel? _channel;
    private long _channelId;
    private long _channelAccessHash;
    private HttpListener? _listener;
    private CancellationTokenSource? _serverCts;
    private readonly SemaphoreSlim _indexLock = new(1, 1);
    private Timer? _indexBackupTimer;

    public event Action<string>? Output;
    public string AccountName { get; private set; } = "";
    public bool IsConnected => _client?.User != null;
    public int Port { get; private set; }
    public string Token { get; private set; } = "";
    public long TotalBytes => Index.Entries.Values.Where(e => !e.IsFolder).Sum(e => e.Size);
    public int FileCount => Index.Entries.Values.Count(e => !e.IsFolder);

    private sealed class Part
    {
        public int MessageId { get; set; }
        public long DocumentId { get; set; }
        public long AccessHash { get; set; }
        public string FileReference { get; set; } = "";
        public int DcId { get; set; }
        public long Size { get; set; }
    }

    private sealed class Entry
    {
        public bool IsFolder { get; set; }
        public long Size { get; set; }
        public DateTime ModifiedUtc { get; set; } = DateTime.UtcNow;
        public List<Part> Parts { get; set; } = new();
        public bool Encrypted { get; set; }
        public string Iv { get; set; } = "";
    }

    private sealed class IndexData
    {
        public long ChannelId { get; set; }
        public long ChannelAccessHash { get; set; }
        public int IndexMessageId { get; set; }
        public Dictionary<string, Entry> Entries { get; set; } = new();
    }

    private IndexData Index { get; set; } = new();

    private string IndexPath => Path.Combine(SettingsStore.AppDataDir,
        $"telegram-index-{_profile.Id}.json");

    private string SessionPath => Path.Combine(SettingsStore.AppDataDir,
        $"telegram-{_profile.Id}.session");

    private string PartsCacheDir => Path.Combine(_profile.CachePath, "telegram-parts");

    public TelegramDriveService(DriveProfile profile)
    {
        _profile = profile;
        LoadLocalIndex();
    }

    private void Log(string message) => Output?.Invoke(message);

    // ------------------------------------------------------------- sign-in

    /// <summary>
    /// Signs in. <paramref name="prompt"/> is asked for "phone",
    /// "verification_code", "password" (2FA) or "name" as needed and
    /// returns what the user typed (null cancels).
    /// </summary>
    public async Task<bool> ConnectAsync(Func<string, Task<string?>> prompt)
    {
        if (!int.TryParse(_profile.TelegramApiId.Trim(), out var apiId) ||
            string.IsNullOrWhiteSpace(_profile.GetTelegramApiHash()))
            throw new InvalidOperationException(
                "Enter your Telegram api_id and api_hash first (from my.telegram.org).");

        Directory.CreateDirectory(SettingsStore.AppDataDir);
        _client?.Dispose();
        _client = new WTelegram.Client(what => what switch
        {
            "api_id" => apiId.ToString(),
            "api_hash" => _profile.GetTelegramApiHash(),
            "session_pathname" => SessionPath,
            "device_model" => "CloudDriveLauncher",
            "system_version" => "Windows",
            "app_version" => "4.0.0",
            _ => null,
        });
        WTelegram.Helpers.Log = (_, _) => { };

        var phone = _profile.TelegramPhone.Trim();
        if (string.IsNullOrWhiteSpace(phone))
        {
            phone = (await prompt("phone"))?.Trim() ?? "";
            if (string.IsNullOrWhiteSpace(phone)) return false;
            _profile.TelegramPhone = phone;
        }

        var needed = await _client.Login(phone);
        while (needed != null)
        {
            var answer = await prompt(needed);
            if (string.IsNullOrWhiteSpace(answer)) return false;
            needed = await _client.Login(answer.Trim());
        }

        var user = _client.User;
        if (user == null) return false;
        AccountName = string.IsNullOrEmpty(user.username)
            ? $"{user.first_name} {user.last_name}".Trim()
            : $"@{user.username}";
        Log($"Telegram signed in as {AccountName}.");
        await EnsureChannelAsync();
        return true;
    }

    public bool HasSavedSession() => File.Exists(SessionPath);

    private async Task EnsureChannelAsync()
    {
        if (_client == null) throw new InvalidOperationException("Not signed in.");

        if (Index.ChannelId != 0)
        {
            _channelId = Index.ChannelId;
            _channelAccessHash = Index.ChannelAccessHash;
            _channel = new InputPeerChannel(_channelId, _channelAccessHash);
            return;
        }

        var chats = await _client.Messages_GetAllChats();
        foreach (var chat in chats.chats.Values)
        {
            if (chat is Channel channel && channel.title == ChannelTitle)
            {
                _channelId = channel.id;
                _channelAccessHash = channel.access_hash;
                _channel = new InputPeerChannel(_channelId, _channelAccessHash);
                Index.ChannelId = _channelId;
                Index.ChannelAccessHash = _channelAccessHash;
                SaveLocalIndex();
                Log("Found your private CloudDriveLauncher Drive channel.");
                await TryRestoreIndexAsync();
                return;
            }
        }

        var updates = await _client.Channels_CreateChannel(
            ChannelTitle,
            "Private storage channel for Cloud Drive Launcher. Files here are your drive contents - do not delete messages.",
            broadcast: true);
        if (updates is Updates u)
        {
            foreach (var chat in u.chats.Values)
            {
                if (chat is Channel created)
                {
                    _channelId = created.id;
                    _channelAccessHash = created.access_hash;
                    break;
                }
            }
        }
        if (_channelId == 0)
            throw new InvalidOperationException("Telegram did not return the new channel.");
        _channel = new InputPeerChannel(_channelId, _channelAccessHash);
        Index.ChannelId = _channelId;
        Index.ChannelAccessHash = _channelAccessHash;
        SaveLocalIndex();
        Log("Created private channel 'CloudDriveLauncher Drive' in your account.");
    }

    // ------------------------------------------------------------- index

    private void LoadLocalIndex()
    {
        try
        {
            if (File.Exists(IndexPath))
                Index = JsonSerializer.Deserialize<IndexData>(File.ReadAllText(IndexPath))
                        ?? new IndexData();
        }
        catch
        {
            Index = new IndexData();
        }
        Index.Entries.TryAdd("/", new Entry { IsFolder = true });
    }

    private void SaveLocalIndex()
    {
        Directory.CreateDirectory(SettingsStore.AppDataDir);
        File.WriteAllText(IndexPath, JsonSerializer.Serialize(Index));
    }

    private void ScheduleIndexBackup()
    {
        SaveLocalIndex();
        _indexBackupTimer?.Dispose();
        _indexBackupTimer = new Timer(async _ =>
        {
            try { await BackupIndexAsync(); }
            catch (Exception ex) { Log("Index backup failed: " + ex.Message); }
        }, null, TimeSpan.FromSeconds(20), Timeout.InfiniteTimeSpan);
    }

    private async Task BackupIndexAsync()
    {
        if (_client == null || _channel == null) return;
        var json = JsonSerializer.Serialize(Index);
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
        var uploaded = await _client.UploadFileAsync(stream, "clouddrivelaucher-index.json");
        var message = await _client.SendMediaAsync(
            _channel, IndexCaption, uploaded, "application/json");
        var old = Index.IndexMessageId;
        Index.IndexMessageId = message.id;
        SaveLocalIndex();
        if (old != 0 && old != message.id)
        {
            try
            {
                await _client.Channels_DeleteMessages(
                    new InputChannel(_channelId, _channelAccessHash), new[] { old });
            }
            catch { /* an extra old index message is harmless */ }
        }
    }

    private async Task TryRestoreIndexAsync()
    {
        if (_client == null || _channel == null || Index.Entries.Count > 1) return;
        try
        {
            var history = await _client.Messages_GetHistory(_channel, 0, default, 0, 50, 0, 0, 0);
            foreach (var msg in history.Messages.OfType<Message>())
            {
                if (msg.message != IndexCaption) continue;
                if (msg.media is not MessageMediaDocument { document: Document doc }) continue;
                using var stream = new MemoryStream();
                await _client.DownloadFileAsync(doc, stream);
                var restored = JsonSerializer.Deserialize<IndexData>(
                    Encoding.UTF8.GetString(stream.ToArray()));
                if (restored != null && restored.Entries.Count > 0)
                {
                    Index = restored;
                    Index.ChannelId = _channelId;
                    Index.ChannelAccessHash = _channelAccessHash;
                    Index.IndexMessageId = msg.id;
                    SaveLocalIndex();
                    Log($"Drive index restored from Telegram ({FileCount} files).");
                }
                return;
            }
        }
        catch (Exception ex)
        {
            Log("Could not restore the index from Telegram: " + ex.Message);
        }
    }

    // ------------------------------------------------------------- file ops

    private static string Normalize(string path)
    {
        path = Uri.UnescapeDataString(path).Replace('\\', '/');
        if (!path.StartsWith('/')) path = "/" + path;
        while (path.Length > 1 && path.EndsWith('/')) path = path[..^1];
        return path;
    }

    private static string ParentOf(string path)
    {
        var i = path.LastIndexOf('/');
        return i <= 0 ? "/" : path[..i];
    }

    private void EnsureParents(string path)
    {
        var parent = ParentOf(path);
        var chain = new List<string>();
        while (parent != "/")
        {
            chain.Add(parent);
            parent = ParentOf(parent);
        }
        foreach (var folder in chain)
            Index.Entries.TryAdd(folder, new Entry { IsFolder = true });
    }

    private byte[]? EncryptionKey()
    {
        var password = _profile.GetTelegramEncryptionPassword();
        if (string.IsNullOrEmpty(password)) return null;
        return SHA256.HashData(Encoding.UTF8.GetBytes(
            "CloudDriveLauncher-Telegram-" + password));
    }

    /// <summary>AES-256-CTR transform (encrypt and decrypt are the same).</summary>
    private static async Task TransformCtrAsync(
        Stream input, Stream output, byte[] key, byte[] iv)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.None;
        using var encryptor = aes.CreateEncryptor();
        var counter = (byte[])iv.Clone();
        var keystream = new byte[16];
        var buffer = new byte[1024 * 1024];
        int read;
        while ((read = await input.ReadAsync(buffer)) > 0)
        {
            var offset = 0;
            while (offset < read)
            {
                encryptor.TransformBlock(counter, 0, 16, keystream, 0);
                for (var i = 15; i >= 0; i--)
                {
                    counter[i]++;
                    if (counter[i] != 0) break;
                }
                var block = Math.Min(16, read - offset);
                for (var i = 0; i < block; i++)
                    buffer[offset + i] ^= keystream[i];
                offset += block;
            }
            await output.WriteAsync(buffer.AsMemory(0, read));
        }
    }

    private async Task UploadFileAsync(string path, Stream content, long length)
    {
        if (_client == null || _channel == null)
            throw new InvalidOperationException("Telegram is not connected.");

        Directory.CreateDirectory(PartsCacheDir);
        var tempPath = Path.Combine(PartsCacheDir, Guid.NewGuid().ToString("N") + ".upload");
        var key = EncryptionKey();
        var iv = key == null ? Array.Empty<byte>() : RandomNumberGenerator.GetBytes(16);
        try
        {
            await using (var temp = File.Create(tempPath))
            {
                if (key != null)
                    await TransformCtrAsync(content, temp, key, iv);
                else
                    await content.CopyToAsync(temp);
            }

            var total = new FileInfo(tempPath).Length;
            var parts = new List<Part>();
            var partCount = Math.Max(1, (int)Math.Ceiling(total / (double)PartSize));
            for (var i = 0; i < partCount; i++)
            {
                var partLength = Math.Min(PartSize, total - i * PartSize);
                var name = key != null
                    ? Guid.NewGuid().ToString("N") + ".bin"
                    : Path.GetFileName(path) + (partCount > 1 ? $".part{i + 1}" : "");
                await using var partStream = new FileStream(tempPath, FileMode.Open,
                    FileAccess.Read, FileShare.Read);
                partStream.Seek(i * PartSize, SeekOrigin.Begin);
                using var limited = new LimitedStream(partStream, partLength);
                var uploaded = await _client.UploadFileAsync(limited, name);
                var message = await _client.SendMediaAsync(
                    _channel, $"CDL:{path}" + (partCount > 1 ? $" [{i + 1}/{partCount}]" : ""),
                    uploaded, "application/octet-stream");
                if (message.media is not MessageMediaDocument { document: Document doc })
                    throw new InvalidOperationException("Telegram did not store the file.");
                parts.Add(new Part
                {
                    MessageId = message.id,
                    DocumentId = doc.id,
                    AccessHash = doc.access_hash,
                    FileReference = Convert.ToBase64String(doc.file_reference ?? Array.Empty<byte>()),
                    DcId = doc.dc_id,
                    Size = partLength,
                });
                Log($"Uploaded {path} part {i + 1}/{partCount}.");
            }

            await _indexLock.WaitAsync();
            try
            {
                EnsureParents(path);
                var oldParts = Index.Entries.TryGetValue(path, out var old)
                    ? old.Parts : new List<Part>();
                Index.Entries[path] = new Entry
                {
                    Size = length,
                    ModifiedUtc = DateTime.UtcNow,
                    Parts = parts,
                    Encrypted = key != null,
                    Iv = key == null ? "" : Convert.ToBase64String(iv),
                };
                ScheduleIndexBackup();
                if (oldParts.Count > 0)
                    await DeleteMessagesAsync(oldParts.Select(p => p.MessageId));
            }
            finally { _indexLock.Release(); }
        }
        finally
        {
            try { File.Delete(tempPath); } catch { /* cache cleanup later */ }
        }
    }

    private async Task<string> DownloadPartToCacheAsync(Part part)
    {
        Directory.CreateDirectory(PartsCacheDir);
        var cachePath = Path.Combine(PartsCacheDir, part.DocumentId + ".part");
        if (File.Exists(cachePath) && new FileInfo(cachePath).Length == part.Size)
            return cachePath;
        if (_client == null) throw new InvalidOperationException("Telegram is not connected.");

        var doc = new Document
        {
            id = part.DocumentId,
            access_hash = part.AccessHash,
            file_reference = Convert.FromBase64String(part.FileReference),
            dc_id = part.DcId,
            size = part.Size,
            mime_type = "application/octet-stream",
            attributes = Array.Empty<DocumentAttribute>(),
        };
        var tempPath = cachePath + ".tmp";
        await using (var file = File.Create(tempPath))
            await _client.DownloadFileAsync(doc, file);
        File.Move(tempPath, cachePath, overwrite: true);
        return cachePath;
    }

    private async Task DeleteMessagesAsync(IEnumerable<int> messageIds)
    {
        if (_client == null) return;
        var ids = messageIds.Where(id => id != 0).ToArray();
        if (ids.Length == 0) return;
        try
        {
            await _client.Channels_DeleteMessages(
                new InputChannel(_channelId, _channelAccessHash), ids);
        }
        catch (Exception ex)
        {
            Log("Could not delete old Telegram messages: " + ex.Message);
        }
    }

    // ------------------------------------------------------------- WebDAV

    public void StartServer()
    {
        if (_listener != null) return;
        Token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        for (var attempt = 0; attempt < 20; attempt++)
        {
            Port = RandomNumberGenerator.GetInt32(20000, 60000);
            _listener = new HttpListener();
            _listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
            try
            {
                _listener.Start();
                break;
            }
            catch
            {
                _listener.Close();
                _listener = null;
            }
        }
        if (_listener == null)
            throw new InvalidOperationException("Could not start the local Telegram drive server.");

        _serverCts = new CancellationTokenSource();
        _ = Task.Run(() => ServeLoopAsync(_serverCts.Token));
        Log($"Telegram drive server listening on 127.0.0.1:{Port}.");
    }

    public void StopServer()
    {
        _serverCts?.Cancel();
        try { _listener?.Stop(); } catch { /* already stopped */ }
        _listener = null;
    }

    private async Task ServeLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener != null)
        {
            HttpListenerContext context;
            try { context = await _listener.GetContextAsync(); }
            catch { break; }
            _ = Task.Run(async () =>
            {
                try { await HandleAsync(context); }
                catch (Exception ex)
                {
                    Log("Telegram drive error: " + ex.Message);
                    try
                    {
                        context.Response.StatusCode = 500;
                        context.Response.Close();
                    }
                    catch { /* client already gone */ }
                }
            }, ct);
        }
    }

    private async Task HandleAsync(HttpListenerContext context)
    {
        var request = context.Request;
        var response = context.Response;

        var auth = request.Headers["Authorization"] ?? "";
        if (auth != "Bearer " + Token)
        {
            response.StatusCode = 401;
            response.Close();
            return;
        }

        var path = Normalize(request.Url?.AbsolutePath ?? "/");
        switch (request.HttpMethod.ToUpperInvariant())
        {
            case "OPTIONS":
                response.Headers["DAV"] = "1, 2";
                response.Headers["Allow"] =
                    "OPTIONS, PROPFIND, GET, HEAD, PUT, DELETE, MKCOL, MOVE";
                response.StatusCode = 200;
                response.Close();
                break;
            case "PROPFIND":
                await PropfindAsync(context, path);
                break;
            case "GET":
            case "HEAD":
                await GetAsync(context, path, headOnly: request.HttpMethod == "HEAD");
                break;
            case "PUT":
                await PutAsync(context, path);
                break;
            case "DELETE":
                await DeleteAsync(context, path);
                break;
            case "MKCOL":
                await _indexLock.WaitAsync();
                try
                {
                    EnsureParents(path);
                    Index.Entries[path] = new Entry { IsFolder = true };
                    ScheduleIndexBackup();
                }
                finally { _indexLock.Release(); }
                response.StatusCode = 201;
                response.Close();
                break;
            case "MOVE":
                await MoveAsync(context, path);
                break;
            default:
                response.StatusCode = 405;
                response.Close();
                break;
        }
    }

    private async Task PropfindAsync(HttpListenerContext context, string path)
    {
        var depth = context.Request.Headers["Depth"] ?? "1";
        if (!Index.Entries.TryGetValue(path, out var entry))
        {
            context.Response.StatusCode = 404;
            context.Response.Close();
            return;
        }

        XNamespace dav = "DAV:";
        var items = new List<(string Path, Entry Entry)> { (path, entry) };
        if (entry.IsFolder && depth != "0")
        {
            foreach (var (childPath, child) in Index.Entries)
            {
                if (childPath != path && ParentOf(childPath) == path)
                    items.Add((childPath, child));
            }
        }

        var doc = new XDocument(new XElement(dav + "multistatus",
            items.Select(item => new XElement(dav + "response",
                new XElement(dav + "href",
                    string.Join("/", (item.Path + (item.Entry.IsFolder && item.Path != "/" ? "/" : "")).Split('/').Select(Uri.EscapeDataString))),
                new XElement(dav + "propstat",
                    new XElement(dav + "prop",
                        new XElement(dav + "displayname",
                            item.Path == "/" ? "" : Path.GetFileName(item.Path)),
                        item.Entry.IsFolder
                            ? new XElement(dav + "resourcetype",
                                new XElement(dav + "collection"))
                            : new XElement(dav + "resourcetype"),
                        item.Entry.IsFolder
                            ? null
                            : new XElement(dav + "getcontentlength", item.Entry.Size),
                        new XElement(dav + "getlastmodified",
                            item.Entry.ModifiedUtc.ToString("R"))),
                    new XElement(dav + "status", "HTTP/1.1 200 OK"))))));

        var bytes = Encoding.UTF8.GetBytes(
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>" + doc);
        context.Response.StatusCode = 207;
        context.Response.ContentType = "application/xml; charset=utf-8";
        context.Response.ContentLength64 = bytes.Length;
        await context.Response.OutputStream.WriteAsync(bytes);
        context.Response.Close();
    }

    private async Task GetAsync(HttpListenerContext context, string path, bool headOnly)
    {
        if (!Index.Entries.TryGetValue(path, out var entry) || entry.IsFolder)
        {
            context.Response.StatusCode = 404;
            context.Response.Close();
            return;
        }

        long start = 0;
        var end = entry.Size - 1;
        var range = context.Request.Headers["Range"];
        var partial = false;
        if (!string.IsNullOrEmpty(range) && range.StartsWith("bytes="))
        {
            var pieces = range[6..].Split('-');
            if (long.TryParse(pieces[0], out var s)) start = s;
            if (pieces.Length > 1 && long.TryParse(pieces[1], out var e)) end = e;
            end = Math.Min(end, entry.Size - 1);
            partial = true;
        }

        var response = context.Response;
        response.StatusCode = partial ? 206 : 200;
        response.ContentType = "application/octet-stream";
        response.Headers["Accept-Ranges"] = "bytes";
        if (partial)
            response.Headers["Content-Range"] = $"bytes {start}-{end}/{entry.Size}";
        response.ContentLength64 = Math.Max(0, end - start + 1);
        if (headOnly || entry.Size == 0)
        {
            response.Close();
            return;
        }

        // Materialise the file (decrypting if needed) in the parts cache,
        // then serve the requested range from disk.
        var plainPath = await MaterialiseAsync(path, entry);
        await using var file = new FileStream(plainPath, FileMode.Open,
            FileAccess.Read, FileShare.Read);
        file.Seek(start, SeekOrigin.Begin);
        var remaining = end - start + 1;
        var buffer = new byte[1024 * 1024];
        while (remaining > 0)
        {
            var read = await file.ReadAsync(
                buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)));
            if (read == 0) break;
            await response.OutputStream.WriteAsync(buffer.AsMemory(0, read));
            remaining -= read;
        }
        response.Close();
    }

    private async Task<string> MaterialiseAsync(string path, Entry entry)
    {
        Directory.CreateDirectory(PartsCacheDir);
        var plainPath = Path.Combine(PartsCacheDir,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path))) + ".plain");
        if (File.Exists(plainPath) && new FileInfo(plainPath).Length == entry.Size &&
            File.GetLastWriteTimeUtc(plainPath) >= entry.ModifiedUtc)
            return plainPath;

        var tempPath = plainPath + ".tmp";
        await using (var output = File.Create(tempPath))
        {
            foreach (var part in entry.Parts)
            {
                var partPath = await DownloadPartToCacheAsync(part);
                await using var partFile = File.OpenRead(partPath);
                await partFile.CopyToAsync(output);
            }
        }

        if (entry.Encrypted)
        {
            var key = EncryptionKey()
                ?? throw new InvalidOperationException(
                    "This file is encrypted. Enter the encryption password in the app.");
            var decryptedPath = tempPath + ".dec";
            await using (var input = File.OpenRead(tempPath))
            await using (var output = File.Create(decryptedPath))
                await TransformCtrAsync(input, output, key,
                    Convert.FromBase64String(entry.Iv));
            File.Delete(tempPath);
            File.Move(decryptedPath, plainPath, overwrite: true);
        }
        else
        {
            File.Move(tempPath, plainPath, overwrite: true);
        }
        File.SetLastWriteTimeUtc(plainPath, DateTime.UtcNow);
        return plainPath;
    }

    private async Task PutAsync(HttpListenerContext context, string path)
    {
        var length = context.Request.ContentLength64;
        if (length < 0)
        {
            // Chunked upload: spool first so the size is known.
            Directory.CreateDirectory(PartsCacheDir);
            var spool = Path.Combine(PartsCacheDir, Guid.NewGuid().ToString("N") + ".spool");
            try
            {
                await using (var file = File.Create(spool))
                    await context.Request.InputStream.CopyToAsync(file);
                await using var read = File.OpenRead(spool);
                await UploadFileAsync(path, read, read.Length);
            }
            finally
            {
                try { File.Delete(spool); } catch { /* cache cleanup later */ }
            }
        }
        else
        {
            await UploadFileAsync(path, context.Request.InputStream, length);
        }
        context.Response.StatusCode = 201;
        context.Response.Close();
    }

    private async Task DeleteAsync(HttpListenerContext context, string path)
    {
        List<int> messageIds;
        await _indexLock.WaitAsync();
        try
        {
            messageIds = Index.Entries
                .Where(kv => kv.Key == path ||
                             kv.Key.StartsWith(path + "/", StringComparison.Ordinal))
                .SelectMany(kv => kv.Value.Parts.Select(p => p.MessageId))
                .ToList();
            foreach (var key in Index.Entries.Keys
                         .Where(k => k == path ||
                                     k.StartsWith(path + "/", StringComparison.Ordinal))
                         .ToList())
                Index.Entries.Remove(key);
            if (path != "/") ScheduleIndexBackup();
        }
        finally { _indexLock.Release(); }

        await DeleteMessagesAsync(messageIds);
        context.Response.StatusCode = 204;
        context.Response.Close();
    }

    private async Task MoveAsync(HttpListenerContext context, string path)
    {
        var destination = context.Request.Headers["Destination"] ?? "";
        if (Uri.TryCreate(destination, UriKind.Absolute, out var uri))
            destination = uri.AbsolutePath;
        var target = Normalize(destination);

        await _indexLock.WaitAsync();
        try
        {
            var moving = Index.Entries
                .Where(kv => kv.Key == path ||
                             kv.Key.StartsWith(path + "/", StringComparison.Ordinal))
                .ToList();
            foreach (var (oldPath, entry) in moving)
                Index.Entries.Remove(oldPath);
            EnsureParents(target);
            foreach (var (oldPath, entry) in moving)
                Index.Entries[target + oldPath[path.Length..]] = entry;
            ScheduleIndexBackup();
        }
        finally { _indexLock.Release(); }

        context.Response.StatusCode = 201;
        context.Response.Close();
    }

    /// <summary>Read-only view over the first N bytes of a stream.</summary>
    private sealed class LimitedStream : Stream
    {
        private readonly Stream _inner;
        private long _remaining;

        public LimitedStream(Stream inner, long length)
        {
            _inner = inner;
            _remaining = length;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _remaining;
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_remaining <= 0) return 0;
            var read = _inner.Read(buffer, offset,
                (int)Math.Min(count, _remaining));
            _remaining -= read;
            return read;
        }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_remaining <= 0) return 0;
            var read = await _inner.ReadAsync(
                buffer[..(int)Math.Min(buffer.Length, _remaining)], cancellationToken);
            _remaining -= read;
            return read;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
    }

    public void Dispose()
    {
        StopServer();
        _indexBackupTimer?.Dispose();
        _client?.Dispose();
        _indexLock.Dispose();
    }
}
