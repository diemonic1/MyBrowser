using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace MyBrowser;

/// <summary>A version of the program published in GitHub releases. <paramref name="Sha256"/>: hex, null if GitHub did not give it.</summary>
public sealed record AppRelease(Version Version, string Notes, DateTime? PublishedUtc, string PageUrl, string PackageUrl, long PackageSize, string? Sha256);

/// <summary>The downloaded package is broken or is not a newer version of the program.</summary>
public sealed class BadPackageException(string message) : Exception(message);

/// <summary>
/// Updating from GitHub releases (docs/RELEASE.md): finding the newest release of the Windows version, downloading it and replacing the program files.
/// The releases of each client are told apart by the tag: <c>windows-v2.0.196</c> here, <c>android-v1.0.152</c> in the Android version.
/// No interface here: windows and settings are in <c>Updater.cs</c>.
/// </summary>
public static class AppUpdates
{
    public const string TagPrefix = "windows-v";
    public const string ReleasesPage = "https://github.com/diemonic1/MyBrowser/releases";
    private const string ReleasesApi = "https://api.github.com/repos/diemonic1/MyBrowser/releases?per_page=50";

    /// <summary>Everything of the program except the exe (Layout.targets).</summary>
    private const string FilesFolder = "app";
    /// <summary>The working folder next to the exe: on the same disk, so replacing files is only renaming.</summary>
    private const string WorkFolderName = ".mybrowser-update";

    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(30);

    private static HttpClient NewClient(TimeSpan timeout)
    {
        var client = new HttpClient { Timeout = timeout };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("MyBrowser"); // GitHub refuses requests without it
        return client;
    }

    /// <summary>The newest published release of this client; null if there is none.</summary>
    public static async Task<AppRelease?> LatestAsync()
    {
        using var client = NewClient(TimeSpan.FromSeconds(15));
        using var request = new HttpRequestMessage(HttpMethod.Get, ReleasesApi);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var answer = await client.SendAsync(request).ConfigureAwait(false);
        answer.EnsureSuccessStatusCode();
        return Newest(await answer.Content.ReadAsStringAsync().ConfigureAwait(false));
    }

    /// <summary>
    /// The newest release of this client in an answer of the GitHub API. Drafts, pre-releases, releases without an archive and other clients' tags are skipped.
    /// </summary>
    internal static AppRelease? Newest(string json)
    {
        using var document = JsonDocument.Parse(json);
        AppRelease? newest = null;
        foreach (var r in document.RootElement.EnumerateArray())
        {
            if (Flag(r, "draft") || Flag(r, "prerelease") || VersionOfTag(Text(r, "tag_name")) is not { } version) continue;
            if (newest != null && version <= newest.Version) continue;
            if (!r.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array) continue;
            foreach (var a in assets.EnumerateArray())
            {
                var url = Text(a, "browser_download_url");
                if (!Text(a, "name").EndsWith(".zip", StringComparison.OrdinalIgnoreCase) || !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) continue;
                const string sha = "sha256:";
                var digest = Text(a, "digest");
                newest = new AppRelease(version, Text(r, "body").Trim(),
                    r.TryGetProperty("published_at", out var at) && at.ValueKind == JsonValueKind.String && at.TryGetDateTime(out var time) ? time.ToUniversalTime() : null,
                    Text(r, "html_url") is { Length: > 0 } page ? page : ReleasesPage, url,
                    a.TryGetProperty("size", out var size) && size.TryGetInt64(out var bytes) ? bytes : 0,
                    digest.StartsWith(sha, StringComparison.OrdinalIgnoreCase) ? digest[sha.Length..] : null);
                break;
            }
        }
        return newest;

        static string Text(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
        static bool Flag(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
    }

    /// <summary>The version in a tag of this client; null: another client's or not a version.</summary>
    internal static Version? VersionOfTag(string tag) =>
        tag.StartsWith(TagPrefix, StringComparison.OrdinalIgnoreCase) && Version.TryParse(tag[TagPrefix.Length..], out var v) ? Normal(v) : null;

    /// <summary>Three numbers: in <see cref="Version"/> a missing number is less than zero, so 2.0.1 would be older than 2.0.1.0.</summary>
    public static Version Normal(Version v) => new(v.Major, v.Minor, Math.Max(0, v.Build));

    public static string WorkFolder(string exe) => Path.Combine(Path.GetDirectoryName(exe)!, WorkFolderName);

    /// <summary>Removes what the previous update left. Files that are still in use stay until the next start.</summary>
    public static void CleanUp(string exe)
    {
        var work = WorkFolder(exe);
        if (!Directory.Exists(work)) return;
        try { Directory.Delete(work, true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* next time */ }
    }

    /// <summary>
    /// Downloads the release and unpacks it next to the program. Nothing of the program is changed yet.
    /// Returns the exe of the unpacked version: it does the replacing (<see cref="Replace"/>).
    /// </summary>
    public static async Task<string> PrepareAsync(AppRelease release, string exe, Version current, Action<double>? progress, CancellationToken cancel)
    {
        var work = WorkFolder(exe);
        if (Directory.Exists(work)) Directory.Delete(work, true);
        Directory.CreateDirectory(work); // shows at once whether files here may be changed
        File.SetAttributes(work, FileAttributes.Directory | FileAttributes.Hidden);
        var package = Path.Combine(work, "package.zip");
        await DownloadAsync(release, package, progress, cancel).ConfigureAwait(false);
        return await Task.Run(() => Unpack(package, Path.Combine(work, "new"), current), cancel).ConfigureAwait(false);
    }

    private static async Task DownloadAsync(AppRelease release, string file, Action<double>? progress, CancellationToken cancel)
    {
        using var client = NewClient(Timeout.InfiniteTimeSpan);
        using var answer = await client.GetAsync(release.PackageUrl, HttpCompletionOption.ResponseHeadersRead, cancel).WaitAsync(StallTimeout, cancel).ConfigureAwait(false);
        answer.EnsureSuccessStatusCode();
        var total = answer.Content.Headers.ContentLength ?? release.PackageSize;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using (var input = await answer.Content.ReadAsStreamAsync(cancel).ConfigureAwait(false))
        await using (var output = File.Create(file))
        {
            var buffer = new byte[128 * 1024];
            long done = 0;
            while (true)
            {
                var read = await input.ReadAsync(buffer, cancel).AsTask().WaitAsync(StallTimeout, cancel).ConfigureAwait(false);
                if (read == 0) break;
                hash.AppendData(buffer, 0, read);
                await output.WriteAsync(buffer.AsMemory(0, read), cancel).ConfigureAwait(false);
                done += read;
                if (total > 0) progress?.Invoke(Math.Min(1, (double)done / total));
            }
        }
        if (release.Sha256 is { } expected && !Convert.ToHexString(hash.GetHashAndReset()).Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw new BadPackageException("The checksum of the downloaded archive does not match");
    }

    /// <summary>Unpacks the archive and checks that it holds a newer version of the program. Returns its exe.</summary>
    internal static string Unpack(string package, string folder, Version current)
    {
        try { ZipFile.ExtractToDirectory(package, folder); }
        catch (InvalidDataException) { throw new BadPackageException("The archive is broken"); }
        // By the layout, not by the name: if the program is ever renamed, the versions installed before that must still update.
        var exe = Directory.GetFiles(folder, "*.exe", SearchOption.AllDirectories).OrderBy(f => f.Length)
            .FirstOrDefault(f => File.Exists(Path.Combine(Path.GetDirectoryName(f)!, FilesFolder, Path.GetFileNameWithoutExtension(f) + ".dll")));
        if (exe == null)
            throw new BadPackageException("The archive has no program in it");
        if (!Version.TryParse(FileVersionInfo.GetVersionInfo(exe).FileVersion, out var version) || Normal(version) <= Normal(current))
            throw new BadPackageException("The version in the archive is not newer");
        return exe;
    }

    /// <summary>
    /// Replaces the program at <paramref name="exe"/> with the unpacked one. The program itself must be closed. A library still held by somebody
    /// (the crash guard of the previous version) cannot be deleted, but it can be moved, so old files are moved away and deleted at the next start.
    /// On an error everything is put back.
    /// </summary>
    /// <param name="newExe">Its files are copied, not moved: the replacing process runs from them.</param>
    public static void Replace(string newExe, string exe)
    {
        var source = Path.GetDirectoryName(newExe)!;
        var target = Path.GetDirectoryName(exe)!;
        var work = WorkFolder(exe);
        var ready = Path.Combine(work, "ready");
        var exeName = Path.GetFileName(newExe);
        var old = Path.Combine(work, "old-" + DateTime.UtcNow.Ticks);

        // The slow part first: after it only renaming is left, and the program is incomplete for a moment only.
        var files = Directory.GetFiles(Path.Combine(source, FilesFolder), "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(source, f)).ToList();
        if (Directory.Exists(ready)) Directory.Delete(ready, true);
        foreach (var file in files.Append(exeName))
        {
            var to = Path.Combine(ready, file);
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Copy(file == exeName ? newExe : Path.Combine(source, file), to);
        }

        var undo = new Stack<(string From, string To)>();
        void Move(string from, string to)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Move(from, to);
            undo.Push((from, to));
        }
        try
        {
            // Everything in the program's folder goes, or files of old versions would pile up. The user's own files next to the exe stay.
            var installed = Path.Combine(target, FilesFolder);
            if (Directory.Exists(installed))
                foreach (var file in Directory.GetFiles(installed, "*", SearchOption.AllDirectories)) Move(file, Path.Combine(old, Path.GetRelativePath(target, file)));
            foreach (var file in files) Move(Path.Combine(ready, file), Path.Combine(target, file));
            // The exe last; the user may have renamed it.
            if (File.Exists(exe)) Move(exe, Path.Combine(old, Path.GetFileName(exe)));
            Move(Path.Combine(ready, exeName), exe);
        }
        catch
        {
            while (undo.TryPop(out var step))
                try { File.Move(step.To, step.From, true); }
                catch (Exception ex) { Journal.Log(ex); }
            throw;
        }
    }
}
