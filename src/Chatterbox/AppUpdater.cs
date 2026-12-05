using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Chatterbox.Stt;

namespace Chatterbox;

// The latest published release, when it is newer than this build. After a
// check the zip's size and hashes come from its SIGNED manifest
// (ReleaseManifest), not from the release page.
public sealed record UpdateInfo(
    Version Version, string Tag, string Title, string Notes, string PageUrl,
    string AssetName, string AssetUrl, long AssetSize, string Sha256)
{
    public string ManifestUrl { get; init; } = "";
    public string SignatureUrl { get; init; } = "";
    public string ExeSha256 { get; init; } = "";
    public long ExeSize { get; init; }
}

// What a check found: a newer release, or the latest version when this
// build is current, or why nothing could be determined.
public sealed record UpdateCheck(UpdateInfo? Update, Version? Latest, string? Error);

// In-app updates from the project's GitHub Releases page.
//
// Check: one request to the Releases API says what the latest release is.
// It counts as an update when its tag is a higher version than this build
// and it carries a win-x64 zip with a manifest SIGNED by the publisher's
// key (ReleaseManifest) that names this product, this platform, that same
// version and that zip. Install: the zip is downloaded, checked against the
// manifest's size and SHA-256, and Chatterbox.exe — checked against the
// manifest's own hash for it — is taken out of it and staged
// beside the running exe as Chatterbox.exe.new; a marker records the
// pending update; the app exits and the STAGED EXE runs as a helper
// (--finish-update, RunSwapHelper): it waits until this process and its
// WebView2 browser are gone, copies itself to a temporary file beside the
// exe, checks the copy, and replaces the exe with it in one step, keeping
// the old exe as Chatterbox.exe.old. The new version keeps that backup
// until its page has connected (CommitUpdate); a new version that fails
// to get that far on RollbackAfterBoots starts in a row is put back to the
// old one (TryRollback). Either way the next start reports it in the boot
// log and a toast.
//
// Why not swap in place and then restart (as 1.6.0–1.7.1 did)? A
// single-file .NET exe is its own assembly store: every assembly the app
// has not touched yet is read from the executable, by the path the host
// resolved at startup, the moment it is first needed. Windows lets a
// running exe be renamed, so the rename succeeded — and from then on the
// next first-time load opened the NEW file at the OLD bundle's offsets
// (verified on the Linux build, which dies with FileNotFoundException;
// the runtime's bundle reader is the same on both). The swap "worked"
// only as long as nothing new was loaded before the restart, which
// depends on what the session happened to do. So no managed code may run
// in a process whose file has changed; the helper copies rather than
// moves, so its own file never changes either.
//
// Privacy: the request carries nothing but the app's name and version in
// its User-Agent, like every model download. The startup check is a
// setting, off by default; the manual check is a button press.
public sealed class AppUpdater
{
    public const string ExeName = "Chatterbox.exe";
    private const int CheckTimeoutMs = 15_000;
    private const int MaxManifestBytes = 64 * 1024;
    // Generous for a ~45 MB release; a response beyond it is not ours.
    private const long MaxAssetBytes = 1L << 30;
    public const int RollbackAfterBoots = 2;
    private static readonly Regex AssetPattern = new(@"^Chatterbox-.*-win-x64\.zip$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // owner/name of the GitHub repository releases go to — set in the csproj
    // (<UpdateRepository>) and baked in as assembly metadata. Empty until
    // the project is on GitHub: the Updates section then says so and no
    // request is ever made.
    public static string Repository { get; } =
        typeof(AppUpdater).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "UpdateRepository")?.Value?.Trim() ?? "";

    // Test hook (--update-url): the full URL of a "latest release" JSON
    // document that stands in for the GitHub API. Safe to leave in release
    // builds: whatever it points at must still carry a manifest signed by
    // the publisher's key.
    public static string? LatestReleaseUrlOverride { get; set; }

    // The key a release manifest must be signed with (tests use their own).
    public string PublicKeyPem { get; init; } = ReleaseManifest.PublisherPublicKeyPem;
    // Plain http is refused for anything but a test source or this machine
    // (a local test release served with python -m http.server).
    public bool AllowInsecureForTests { get; init; }

    public static string? DefaultReleaseUrl =>
        LatestReleaseUrlOverride ??
        (Repository.Length > 0 ? $"https://api.github.com/repos/{Repository}/releases/latest" : null);

    public static bool IsConfigured => DefaultReleaseUrl != null;

    // Three-part version of this build (the csproj <Version>).
    public static Version CurrentVersion { get; } =
        typeof(AppUpdater).Assembly.GetName().Version is { } v
            ? new Version(v.Major, v.Minor, Math.Max(v.Build, 0))
            : new Version(0, 0, 0);

    private static readonly HttpClient Shared = new() { Timeout = Timeout.InfiniteTimeSpan };

    // Identifies the app to GitHub by name and version (a User-Agent is
    // required by its API) — see SttModelManager.SetUserAgent.
    public static void SetUserAgent(string ua) =>
        Shared.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", ua);

    private readonly HttpClient _http;

    // The "latest release" document to ask; tests point it at a fake.
    public string? ReleaseUrl { get; init; } = DefaultReleaseUrl;
    // The running exe (tests point this at a temp copy).
    public string ExePath { get; init; } = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, ExeName);
    // Written when an update is applied, read and removed by the next start.
    public string MarkerPath { get; init; } = Path.Combine(SttPaths.DataDir, "update_applied.json");

    public AppUpdater(HttpClient? http = null) => _http = http ?? Shared;

    // "v1.6.1" / "1.6.1" / "1.6" → a three-part version; null when the tag
    // is not a version at all.
    public static Version? ParseVersion(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return null;
        var s = tag.Trim();
        if (s[0] is 'v' or 'V') s = s[1..];
        int cut = s.IndexOfAny(new[] { '-', '+', ' ' });
        if (cut >= 0) s = s[..cut];
        var parts = s.Split('.');
        if (parts.Length is < 1 or > 4) return null;
        var nums = new int[3];
        for (int i = 0; i < Math.Min(parts.Length, 3); i++)
            if (!int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out nums[i])) return null;
        return new Version(nums[0], nums[1], nums[2]);
    }

    // Reads a GitHub "release" JSON document. Throws FormatException with
    // the reason when it can't be used as an update.
    public static UpdateInfo ParseRelease(string json)
    {
        var j = JObject.Parse(json);
        var tag = j["tag_name"]?.ToString() ?? "";
        var version = ParseVersion(tag) ?? throw new FormatException($"release tag '{tag}' is not a version number");
        var assets = j["assets"] as JArray ?? new JArray();
        var asset = assets.FirstOrDefault(a => AssetPattern.IsMatch(a["name"]?.ToString() ?? ""))
            ?? throw new FormatException("the release has no Chatterbox-<version>-win-x64.zip file");
        var url = asset["browser_download_url"]?.ToString() ?? "";
        if (url.Length == 0) throw new FormatException("the release's zip has no download address");
        var assetName = asset["name"]!.ToString();
        string AssetUrl(string name) =>
            assets.FirstOrDefault(a => string.Equals(a["name"]?.ToString(), name, StringComparison.Ordinal))?["browser_download_url"]?.ToString()
            ?? "";
        var manifestUrl = AssetUrl(assetName + ReleaseManifest.ManifestSuffix);
        var signatureUrl = AssetUrl(assetName + ReleaseManifest.SignatureSuffix);
        if (manifestUrl.Length == 0 || signatureUrl.Length == 0)
            throw new FormatException("the release is not signed (no manifest beside the zip), so it could not be verified");
        var notes = j["body"]?.ToString() ?? "";
        return new UpdateInfo(version, tag, j["name"]?.ToString() is { Length: > 0 } name ? name : tag, notes,
            j["html_url"]?.ToString() ?? "", assetName, url, asset["size"]?.Value<long>() ?? 0, "")
        { ManifestUrl = manifestUrl, SignatureUrl = signatureUrl };
    }

    // One request. Never throws: the result says what happened.
    public async Task<UpdateCheck> CheckAsync(CancellationToken ct = default)
    {
        var url = ReleaseUrl;
        if (url == null) return new UpdateCheck(null, null, "no update source is configured in this build");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(CheckTimeoutMs);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");
            using var response = await _http.SendAsync(request, timeout.Token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound)
                return new UpdateCheck(null, null, "GitHub shows no release — none has been published yet, or the repository is still private");
            if (!response.IsSuccessStatusCode)
                return new UpdateCheck(null, null, $"GitHub answered {(int)response.StatusCode} {response.ReasonPhrase}");
            var json = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            var release = ParseRelease(json);
            if (release.Version <= CurrentVersion) return new UpdateCheck(null, release.Version, null);
            // Only a release the publisher signed counts as an update.
            var manifestBytes = await GetSmallAsync(release.ManifestUrl, timeout.Token).ConfigureAwait(false);
            var signature = System.Text.Encoding.ASCII.GetString(await GetSmallAsync(release.SignatureUrl, timeout.Token).ConfigureAwait(false));
            var signed = ApplyManifest(release, ReleaseManifest.Verify(manifestBytes, signature, PublicKeyPem));
            return new UpdateCheck(signed, signed.Version, null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new UpdateCheck(null, null, $"no answer from GitHub within {CheckTimeoutMs / 1000} s");
        }
        catch (OperationCanceledException)
        {
            return new UpdateCheck(null, null, "check cancelled");
        }
        catch (Exception ex)
        {
            return new UpdateCheck(null, null, ex.Message);
        }
    }

    // The manifest must describe exactly this release of this product for
    // this platform; its size and hashes then replace the release page's.
    internal static UpdateInfo ApplyManifest(UpdateInfo release, ReleaseManifest m)
    {
        if (m.Product != ReleaseManifest.ProductName) throw new FormatException($"the signed manifest is for {m.Product}, not Chatterbox");
        if (m.Platform != ReleaseManifest.WindowsPlatform) throw new FormatException($"the signed manifest is for {m.Platform}, not Windows");
        if (m.Version != release.Version) throw new FormatException($"the release says {release.Version.ToString(3)} but its signed manifest says {m.Version.ToString(3)}");
        if (m.Asset != release.AssetName) throw new FormatException("the signed manifest names a different file than the release offers");
        if (m.Exe != ExeName) throw new FormatException($"the signed manifest's program is {m.Exe}, not {ExeName}");
        if (release.AssetSize > 0 && release.AssetSize != m.Size) throw new FormatException("the release's file size does not match its signed manifest");
        if (m.Size > MaxAssetBytes) throw new FormatException("the release is implausibly large");
        return release with { AssetSize = m.Size, Sha256 = m.Sha256, ExeSha256 = m.ExeSha256, ExeSize = m.ExeSize };
    }

    private async Task<byte[]> GetSmallAsync(string url, CancellationToken ct)
    {
        CheckUrl(url);
        using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        CheckUrl(response.RequestMessage?.RequestUri?.ToString() ?? url);
        await using var s = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        var buf = new byte[8192];
        int n;
        while ((n = await s.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
        {
            if (ms.Length + n > MaxManifestBytes) throw new FormatException("the release manifest is too large");
            ms.Write(buf, 0, n);
        }
        return ms.ToArray();
    }

    // Every update request and every redirect it ends at must be HTTPS
    // (the signature is the real guarantee; this keeps the transfer private
    // and refuses a downgraded source early). Plain http to a loopback
    // address never leaves the PC, so it is allowed: the offline update
    // test serves a signed release from 127.0.0.1.
    private void CheckUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) throw new FormatException("the release has a malformed download address");
        if (u.Scheme == Uri.UriSchemeHttps) return;
        if (u.Scheme == Uri.UriSchemeHttp && (AllowInsecureForTests || u.IsLoopback)) return;
        throw new FormatException("the release's download address is not HTTPS");
    }

    public static string FileSha256(string path)
    {
        using var s = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(s)).ToLowerInvariant();
    }

    // Downloads the release zip, verifies it against the signed manifest,
    // and stages its Chatterbox.exe next to the running one as
    // Chatterbox.exe.new. Returns that path, or the error.
    public async Task<(string? StagedExe, string? Error)> DownloadAsync(
        UpdateInfo update, Action<long, long> onProgress, CancellationToken ct = default)
    {
        var appDir = Path.GetDirectoryName(ExePath)!;
        var staged = Path.Combine(appDir, ExeName + ".new");
        var tempDir = Path.Combine(Path.GetDirectoryName(MarkerPath)!, "updates");
        // A name of our own, not one taken from the release metadata.
        var tempZip = SttDownload.NewStagingPath(tempDir, "update-", ".zip.partial");
        try
        {
            if (update.ExeSha256.Length != 64 || update.Sha256.Length != 64 || update.AssetSize <= 0)
                return (null, "the update was not verified against a signed manifest — check for updates again");
            CheckUrl(update.AssetUrl);
            Directory.CreateDirectory(tempDir);
            using var response = await SttDownload.GetForHeadersAsync(_http, update.AssetUrl, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            CheckUrl(response.RequestMessage?.RequestUri?.ToString() ?? update.AssetUrl);
            long total = update.AssetSize;
            SttDownload.EnsureFreeSpace(tempDir, Math.Max(total, 1) * 2);
            SttDownload.EnsureFreeSpace(appDir, Math.Max(total, 1) * 2);

            using var sha = SHA256.Create();
            long received;
            await using (var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var target = new FileStream(tempZip, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                // More bytes than the signed size: stop at once, not at EOF.
                try
                {
                    received = await SttDownload.CopyAsync(source, target, sha, got => onProgress(got, total), ct,
                        maxBytes: total).ConfigureAwait(false);
                }
                catch (InvalidDataException)
                {
                    return (null, $"the download is larger than the signed size ({total} bytes) — nothing was installed");
                }
            }
            if (received != update.AssetSize)
                return (null, $"size mismatch ({received} vs {update.AssetSize} bytes)");
            var hash = Convert.ToHexString(sha.Hash!).ToLowerInvariant();
            if (hash != update.Sha256)
                return (null, "SHA-256 mismatch — the download is corrupt or the release was changed; nothing was installed");

            using (var zip = ZipFile.OpenRead(tempZip))
            {
                // Only a top-level Chatterbox.exe counts (FullName carries any folder).
                var entry = zip.Entries.FirstOrDefault(e => string.Equals(e.FullName, ExeName, StringComparison.OrdinalIgnoreCase));
                if (entry == null) return (null, $"{ExeName} is not in the downloaded zip");
                if (entry.Length != update.ExeSize) return (null, $"{ExeName} in the zip is not the size its signed manifest says");
                entry.ExtractToFile(staged, overwrite: true);
                if (new FileInfo(staged).Length != update.ExeSize || FileSha256(staged) != update.ExeSha256)
                {
                    File.Delete(staged);
                    return (null, $"the extracted {ExeName} does not match its signed manifest — nothing was installed");
                }
            }
            _stagedSha = update.ExeSha256;
            return (staged, null);
        }
        catch (OperationCanceledException)
        {
            return (null, "download cancelled");
        }
        catch (Exception ex)
        {
            return (null, $"download failed — {ex.Message}");
        }
        finally
        {
            try { if (File.Exists(tempZip)) File.Delete(tempZip); } catch { }
        }
    }

    // The staged exe waiting beside the running one, once PrepareSwap
    // accepted it; null until then. Program starts it as the swap helper
    // when the window has closed.
    public string? PendingSwap { get; private set; }
    private string? _stagedSha;   // what the staged exe must hash to (from the signed manifest)

    // Accepts the staged exe for the swap: checks it is there, beside the
    // running exe, in a folder that can be written, records the pending
    // update in the marker the next start reads, and remembers the file
    // as PendingSwap. The files themselves are not touched — the helper
    // does that after this process has exited (see the note at the top).
    // Returns the error, or null.
    // expectedSha: what the staged exe must hash to; defaults to what the
    // last DownloadAsync verified against the signed manifest.
    public string? PrepareSwap(string stagedExe, Version to, string? expectedSha = null)
    {
        expectedSha ??= _stagedSha;
        try
        {
            if (!File.Exists(stagedExe)) return "the downloaded file is gone";
            var dir = Path.GetDirectoryName(Path.GetFullPath(ExePath))!;
            if (!string.Equals(Path.GetDirectoryName(Path.GetFullPath(stagedExe)), dir, StringComparison.OrdinalIgnoreCase))
                return "the downloaded file is not beside the running exe";
            // It is about to be run: it must still be the file that was verified.
            if (expectedSha == null || FileSha256(stagedExe) != expectedSha)
                return "the downloaded file changed after it was verified";
            // The helper renames and copies in this folder; say so now
            // rather than fail after the app has already quit.
            var probe = Path.Combine(dir, $".chatterbox-write-test-{Environment.ProcessId}");
            try { File.WriteAllText(probe, ""); File.Delete(probe); }
            catch (Exception ex) { return $"the app folder can't be written ({ex.Message})"; }
            Directory.CreateDirectory(Path.GetDirectoryName(MarkerPath)!);
            File.WriteAllText(MarkerPath, JsonConvert.SerializeObject(new
            {
                from = CurrentVersion.ToString(3),
                to = to.ToString(3),
                at = DateTime.UtcNow.ToString("o"),
                boots = 0,
            }));
            PendingSwap = stagedExe;
            return null;
        }
        catch (Exception ex)
        {
            return $"could not replace {ExeName} — {ex.Message}";
        }
    }

    // ── the swap, done by the staged exe after this process has exited ──

    public const string FinishSwitch = "--finish-update";

    // What the helper is told: the exe to take over, the pid to outlive,
    // whether to start the new version afterwards, and that start's own
    // arguments (the forwarded test switches).
    public sealed record HelperRequest(string Exe, int WaitForPid, bool Relaunch, string[] RelaunchArgs);

    public static List<string> HelperArgs(string exe, int waitForPid, bool relaunch, IEnumerable<string> relaunchArgs)
    {
        var list = new List<string> { FinishSwitch, exe, waitForPid.ToString(CultureInfo.InvariantCulture), relaunch ? "1" : "0" };
        list.AddRange(relaunchArgs);
        return list;
    }

    // null when these are not helper arguments.
    public static HelperRequest? ParseHelperArgs(string[] args)
    {
        if (args.Length < 4 || args[0] != FinishSwitch) return null;
        if (!int.TryParse(args[2], NumberStyles.None, CultureInfo.InvariantCulture, out var pid)) return null;
        return new HelperRequest(args[1], pid, args[3] == "1", args[4..]);
    }

    // Starts the staged exe as the helper for this process; it does its
    // work once this process is gone. Returns the error, or null.
    public static string? StartSwapHelper(string stagedExe, string exe, bool relaunch, IEnumerable<string> relaunchArgs)
    {
        try
        {
            var psi = new ProcessStartInfo(stagedExe)
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(exe) ?? "",
            };
            foreach (var a in HelperArgs(exe, Environment.ProcessId, relaunch, relaunchArgs)) psi.ArgumentList.Add(a);
            Process.Start(psi)?.Dispose();
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    // The helper's whole life — Program hands "--finish-update …" here
    // before anything else happens: wait for the old process (bounded; a
    // hung exit must not hold the update forever) and its browser to be
    // gone, swap, start the new version under its real name, leave.
    public static int RunSwapHelper(string[] args)
    {
        var req = ParseHelperArgs(args);
        if (req == null) return 2;
        // Logs go where the app's go (--data-dir is among the forwarded
        // arguments when a test instance updates).
        int d = Array.IndexOf(req.RelaunchArgs, "--data-dir");
        if (d >= 0 && d + 1 < req.RelaunchArgs.Length)
            try { SttPaths.DataDir = Path.GetFullPath(req.RelaunchArgs[d + 1]); } catch { }
        bool stillRunning = false;
        try
        {
            using var old = Process.GetProcessById(req.WaitForPid);
            stillRunning = !old.WaitForExit(60_000);
        }
        catch { /* already gone */ }
        if (stillRunning)
        {
            // Never replace the exe of a process that is still running; it
            // keeps working, and its next start explains the update did not
            // happen (the marker's version will not match).
            ErrorLog.WriteNote("AppUpdater.Helper", $"process {req.WaitForPid} did not exit within 60 s — update not applied");
            return 1;
        }
        WebViewProcesses.WaitForExit(req.WaitForPid, 10_000);
        var error = PerformSwap(req.Exe, Environment.ProcessPath ?? "");
        if (error != null) ErrorLog.WriteNote("AppUpdater.Helper", error);
        if (!req.Relaunch) return error == null ? 0 : 1;
        try
        {
            var psi = new ProcessStartInfo(req.Exe)
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(req.Exe) ?? "",
            };
            foreach (var a in req.RelaunchArgs) psi.ArgumentList.Add(a);
            psi.ArgumentList.Add("--after");
            psi.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
            Process.Start(psi)?.Dispose();
        }
        catch (Exception ex)
        {
            ErrorLog.WriteEntry("AppUpdater.Helper", ex);
            return 1;
        }
        return error == null ? 0 : 1;
    }

    // The swap itself, run by the helper from its own staged file. The
    // helper's file is COPIED (never moved: the file it runs from must stay
    // where its loader expects it) to a temporary name beside the exe, the
    // copy is checked byte for byte, and only then does one File.Replace put
    // it under the exe's name with the old exe kept as .old. Whatever moment
    // the power goes, the exe's name holds either the old program or the
    // new one, never nothing. Returns the error, or null.
    public static string? PerformSwap(string exe, string stagedSelf)
    {
        var old = exe + ".old";
        var tmp = exe + ".swap";
        try
        {
            if (!File.Exists(stagedSelf)) return $"the staged file is gone ({stagedSelf})";
            // An interrupted earlier swap may have left only the backup.
            if (!File.Exists(exe) && File.Exists(old)) File.Move(old, exe);
            File.Copy(stagedSelf, tmp, overwrite: true);
            if (FileSha256(tmp) != FileSha256(stagedSelf)) throw new IOException("the copied program does not match the downloaded one");
            if (File.Exists(exe)) File.Replace(tmp, exe, old, ignoreMetadataErrors: true);
            else File.Move(tmp, exe);
            return null;
        }
        catch (Exception ex)
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            return $"could not replace {Path.GetFileName(exe)} — {ex.Message}";
        }
    }

    // Called at boot. Clears what an earlier update left behind and reports
    // the update the previous start finished, if any. The backup of the
    // replaced exe (.old) is KEPT while the update is unconfirmed: the new
    // version confirms itself once its page has connected (CommitUpdate);
    // one that never gets that far is rolled back (ShouldRollBack).
    public string? FinishPendingUpdate()
    {
        foreach (var leftover in new[] { ExePath + ".new", ExePath + ".swap", ExePath + ".rollback" })
        {
            try { if (File.Exists(leftover)) File.Delete(leftover); }
            catch { /* still held by the old process or the helper — the next start gets it */ }
        }
        try
        {
            if (!File.Exists(MarkerPath))
            {
                // No update pending: a stray backup is from a confirmed one.
                try { if (File.Exists(ExePath + ".old")) File.Delete(ExePath + ".old"); } catch { }
                return null;
            }
            var marker = JObject.Parse(File.ReadAllText(MarkerPath));
            var from = marker["from"]?.ToString() ?? "?";
            var to = marker["to"]?.ToString() ?? "?";
            var now = CurrentVersion.ToString(3);
            if (marker["rolledBack"]?.Value<bool>() == true || now != to)
            {
                File.Delete(MarkerPath);
                try { if (File.Exists(ExePath + ".old")) File.Delete(ExePath + ".old"); } catch { }
                return marker["rolledBack"]?.Value<bool>() == true
                    ? $"the update to {to} did not start properly, so version {now} was put back"
                    : $"update to {to} was prepared, but this is version {now} — the exe was not swapped";
            }
            int boots = (marker["boots"]?.Value<int>() ?? 0) + 1;
            marker["boots"] = boots;
            File.WriteAllText(MarkerPath, marker.ToString());
            return boots == 1 ? $"updated from {from} to {to}" : null;
        }
        catch (Exception ex)
        {
            ErrorLog.WriteEntry("AppUpdater.Finish", ex);
            return null;
        }
    }

    // The new version reached its page: the update is confirmed, so the
    // marker and the backup go.
    public void CommitUpdate()
    {
        try
        {
            if (!File.Exists(MarkerPath)) return;
            File.Delete(MarkerPath);
            if (File.Exists(ExePath + ".old")) File.Delete(ExePath + ".old");
        }
        catch (Exception ex) { ErrorLog.WriteEntry("AppUpdater.Commit", ex); }
    }

    // This start is the RollbackAfterBoots-th of a new version in a row
    // whose page never connected, and the old exe is still there.
    public bool ShouldRollBack()
    {
        try
        {
            if (!File.Exists(MarkerPath) || !File.Exists(ExePath + ".old")) return false;
            var marker = JObject.Parse(File.ReadAllText(MarkerPath));
            return marker["to"]?.ToString() == CurrentVersion.ToString(3) &&
                   (marker["boots"]?.Value<int>() ?? 0) > RollbackAfterBoots;
        }
        catch { return false; }
    }

    // Puts the previous version back: a copy of the backup runs as the
    // swap helper (every version since 1.7.2 has one), replaces this exe
    // once this process has exited, and starts the old version, which
    // reads the marker and says what happened. Returns the error, or null
    // (the caller then exits at once).
    public string? StartRollback(IEnumerable<string> relaunchArgs)
    {
        try
        {
            var backup = ExePath + ".old";
            var helper = ExePath + ".rollback";
            File.Copy(backup, helper, overwrite: true);
            var marker = JObject.Parse(File.ReadAllText(MarkerPath));
            marker["rolledBack"] = true;
            File.WriteAllText(MarkerPath, marker.ToString());
            return StartSwapHelper(helper, ExePath, relaunch: true, relaunchArgs);
        }
        catch (Exception ex) { return ex.Message; }
    }
}
