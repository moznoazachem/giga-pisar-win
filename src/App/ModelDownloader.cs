// Download of a recognition model: a tar.gz from GitHub Releases, unpacked into
// %LOCALAPPDATA%\GigaPisar\model and verified file by file against known SHA-256
// hashes. On first run, and again when a person picks another model in Settings;
// the files of the model already there stay for the way back.

using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;

namespace GigaPisar.App;

public enum DownloadFailure { Network, NoSpace, Corrupt }

public sealed class ModelDownloadException(DownloadFailure kind, string message, Exception? inner = null) : Exception(message, inner)
{
    public DownloadFailure Kind { get; } = kind;
}

public static class ModelDownloader
{
    private const long MaxArchiveBytes = 2L << 30;          // sanity cap: the real archive is ~200 MB
    private const long RequiredFreeBytes = 1L << 30;        // archive + unpacked copy + headroom
    private const int ReadBufferBytes = 1 << 16;
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(60);

    public sealed record Progress(long Received, long Total, string Stage);

    public static async Task DownloadAsync(Core.SpeechModel model, string targetDir, IProgress<Progress> progress, CancellationToken ct)
    {
        // The archive lives on the same volume as the models: moving unpacked files across
        // drives would fail, and the free-space check has to look at the chosen disk (#14).
        var target = Path.GetFullPath(targetDir);
        var archiveDir = Path.GetDirectoryName(target) ?? Settings.ModelsRoot;
        Directory.CreateDirectory(archiveDir);
        var archive = Path.Combine(archiveDir, "model.tar.gz.part");
        var temp = target + ".tmp";

        try
        {
            var free = ModelStorage.AvailableFreeBytes(target);
            if (free < RequiredFreeBytes)
                throw new ModelDownloadException(DownloadFailure.NoSpace, $"only {free >> 20} MB free");

            await FetchAsync(model.Url, archive, progress, ct);

            progress.Report(new Progress(0, 0, "unpack"));
            await Task.Run(() => Unpack(model, archive, temp, ct), ct);

            // File by file: the other model stays where it is. The config goes last, so a move cut
            // short never looks like a whole model.
            Directory.CreateDirectory(targetDir);
            foreach (var name in model.Sha256.Keys.Append(model.Config))
                File.Move(Path.Combine(temp, name), Path.Combine(targetDir, name), overwrite: true);
            progress.Report(new Progress(1, 1, "done"));
        }
        catch (ModelDownloadException) { throw; }
        catch (OperationCanceledException) { throw; }
        catch (IOException e) when (e.HResult == unchecked((int)0x80070070))   // ERROR_DISK_FULL
        {
            throw new ModelDownloadException(DownloadFailure.NoSpace, e.Message, e);
        }
        catch (InvalidDataException e)
        {
            throw new ModelDownloadException(DownloadFailure.Corrupt, e.Message, e);
        }
        catch (Exception e)
        {
            throw new ModelDownloadException(DownloadFailure.Network, e.Message, e);
        }
        finally
        {
            try { if (File.Exists(archive)) File.Delete(archive); } catch { }
            try { if (Directory.Exists(temp)) Directory.Delete(temp, true); } catch { }
        }
    }

    private static async Task FetchAsync(string url, string archive, IProgress<Progress> progress, CancellationToken ct)
    {
        using var handler = new SocketsHttpHandler { DefaultProxyCredentials = CredentialCache.DefaultCredentials };
        using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("GigaPisar/" + PisarApp.Version + " (Windows)");

        // No overall deadline (slow links are fine), but a stalled connection gives up after IdleTimeout.
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        idle.CancelAfter(IdleTimeout);

        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, idle.Token);
        response.EnsureSuccessStatusCode();
        long total = response.Content.Headers.ContentLength ?? -1;
        if (total > MaxArchiveBytes) throw new ModelDownloadException(DownloadFailure.Corrupt, $"archive too large: {total}");

        await using var net = await response.Content.ReadAsStreamAsync(idle.Token);
        await using var file = File.Create(archive);
        var buffer = new byte[ReadBufferBytes];
        long received = 0;
        int n;
        var lastReport = DateTime.MinValue;
        while ((n = await net.ReadAsync(buffer, idle.Token)) > 0)
        {
            idle.CancelAfter(IdleTimeout);
            await file.WriteAsync(buffer.AsMemory(0, n), ct);
            received += n;
            if (received > MaxArchiveBytes) throw new ModelDownloadException(DownloadFailure.Corrupt, "archive too large");
            if ((DateTime.UtcNow - lastReport).TotalMilliseconds > 100)
            {
                progress.Report(new Progress(received, total, "download"));
                lastReport = DateTime.UtcNow;
            }
        }
        if (total > 0 && received != total)
            throw new ModelDownloadException(DownloadFailure.Network, $"incomplete download: {received} of {total}");
        progress.Report(new Progress(received, total, "download"));
    }

    private static void Unpack(Core.SpeechModel model, string archive, string temp, CancellationToken ct)
    {
        if (Directory.Exists(temp)) Directory.Delete(temp, true);
        Directory.CreateDirectory(temp);

        using (var fs = File.OpenRead(archive))
        using (var gz = new GZipStream(fs, CompressionMode.Decompress))
        using (var tar = new TarReader(gz))
        {
            while (tar.GetNextEntry() is { } entry)
            {
                ct.ThrowIfCancellationRequested();
                if (entry.EntryType != TarEntryType.RegularFile && entry.EntryType != TarEntryType.V7RegularFile) continue;
                var name = Path.GetFileName(entry.Name);
                if (name.Length == 0 || name.StartsWith("._")) continue;   // AppleDouble junk
                if (entry.Length > MaxArchiveBytes) throw new InvalidDataException($"entry too large: {name}");
                entry.ExtractToFile(Path.Combine(temp, name), overwrite: true);
            }
        }

        foreach (var (name, expected) in model.Sha256)
        {
            var path = Path.Combine(temp, name);
            if (!File.Exists(path)) throw new InvalidDataException($"missing {name}");
            using var stream = File.OpenRead(path);
            var actual = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
            if (actual != expected) throw new InvalidDataException($"checksum mismatch for {name}");
        }
        if (!File.Exists(Path.Combine(temp, model.Config)))
            throw new InvalidDataException("missing model config");
    }
}
