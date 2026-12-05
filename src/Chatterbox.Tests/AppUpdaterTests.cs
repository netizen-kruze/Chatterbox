using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using Chatterbox;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Chatterbox.Tests;

// The in-app updater against a fake GitHub: release parsing, the version
// gate, the SHA-256 gate on the download, the exe swap, and the cleanup
// the next start performs. No network, no real exe.
public class AppUpdaterTests : IDisposable
{
    private const string LatestUrl = "http://fake.invalid/latest";
    private const string ZipUrl = "http://fake.invalid/Chatterbox-99.1.2-win-x64.zip";
    private const string ManifestUrl = ZipUrl + ".manifest.json";
    private const string SigUrl = ZipUrl + ".manifest.sig";

    // A publisher key of the tests' own; the app's real key is never used here.
    private static readonly ECDsa TestKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private static readonly string TestPublicPem = TestKey.ExportSubjectPublicKeyInfoPem();
    private static readonly string TestPrivatePem = TestKey.ExportPkcs8PrivateKeyPem();

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "chatterbox-tests-" + Guid.NewGuid().ToString("N"));
    private readonly string _appDir;
    private readonly string _exe;
    private readonly string _marker;

    public AppUpdaterTests()
    {
        _appDir = Path.Combine(_dir, "app");
        Directory.CreateDirectory(_appDir);
        _exe = Path.Combine(_appDir, AppUpdater.ExeName);
        _marker = Path.Combine(_dir, "data", "update_applied.json");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    // A single-file release zip holding "Chatterbox.exe" with these bytes.
    private static byte[] Zip(byte[] exeBytes)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = zip.CreateEntry(AppUpdater.ExeName);
            using var s = entry.Open();
            s.Write(exeBytes);
        }
        return ms.ToArray();
    }

    private static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static string ReleaseJson(string tag, string sha, long size, string assetName = "Chatterbox-99.1.2-win-x64.zip", bool signed = true)
    {
        var assets = new JArray(
            new JObject { ["name"] = "Source code (zip)", ["browser_download_url"] = "http://fake.invalid/src.zip", ["size"] = 5 },
            new JObject { ["name"] = assetName, ["browser_download_url"] = ZipUrl, ["size"] = size });
        if (signed)
        {
            assets.Add(new JObject { ["name"] = assetName + ".manifest.json", ["browser_download_url"] = ManifestUrl, ["size"] = 300 });
            assets.Add(new JObject { ["name"] = assetName + ".manifest.sig", ["browser_download_url"] = SigUrl, ["size"] = 88 });
        }
        return new JObject
        {
            ["tag_name"] = tag,
            ["name"] = "Chatterbox " + tag.TrimStart('v'),
            ["html_url"] = "http://fake.invalid/releases/" + tag,
            ["body"] = "Live local captions for VRChat. Windows 10/11 x64. SHA-256: " + sha.ToUpperInvariant(),
            ["assets"] = assets,
        }.ToString();
    }

    // The manifest + signature routes for a zip holding these exe bytes.
    private static void Sign(FakeHandler h, byte[] zip, byte[] exeBytes, string version = "99.1.2",
        string platform = "win-x64", string asset = "Chatterbox-99.1.2-win-x64.zip", string? key = null)
    {
        var m = new ReleaseManifest("Chatterbox", platform, Version.Parse(version), asset, zip.Length, Sha(zip),
            "Chatterbox.exe", exeBytes.Length, Sha(exeBytes));
        var sig = ReleaseManifest.Sign(m.ToJson(), key ?? TestPrivatePem, out var bytes);
        h.Routes[ManifestUrl] = () => Bytes(bytes);
        h.Routes[SigUrl] = () => Text(sig);
    }

    private sealed class FakeHandler : HttpMessageHandler
    {
        public readonly Dictionary<string, Func<HttpResponseMessage>> Routes = new();
        public readonly List<string> Requested = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!.ToString();
            Requested.Add(url);
            return Task.FromResult(Routes.TryGetValue(url, out var make) ? make() : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private AppUpdater Updater(FakeHandler handler, string? url = LatestUrl) =>
        new(new HttpClient(handler))
        {
            ReleaseUrl = url, ExePath = _exe, MarkerPath = _marker,
            PublicKeyPem = TestPublicPem, AllowInsecureForTests = true,
        };

    private static HttpResponseMessage Text(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body) };

    private static HttpResponseMessage Bytes(byte[] body) =>
        new(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };

    // ── parsing ──

    [Theory]
    [InlineData("v1.6.1", "1.6.1")]
    [InlineData("1.6.1", "1.6.1")]
    [InlineData("V2.0", "2.0.0")]
    [InlineData("v1.7.0-beta.1", "1.7.0")]
    public void ParseVersion_ReadsTags(string tag, string expected) =>
        Assert.Equal(Version.Parse(expected), AppUpdater.ParseVersion(tag));

    [Theory]
    [InlineData("")]
    [InlineData("latest")]
    [InlineData("release-2")]
    [InlineData("v1.x")]
    public void ParseVersion_RejectsNonVersions(string tag) =>
        Assert.Null(AppUpdater.ParseVersion(tag));

    [Fact]
    public void ParseRelease_PicksTheWinZipAndItsManifest()
    {
        var info = AppUpdater.ParseRelease(ReleaseJson("v99.1.2", new string('a', 64), 1234));
        Assert.Equal(new Version(99, 1, 2), info.Version);
        Assert.Equal("Chatterbox-99.1.2-win-x64.zip", info.AssetName);
        Assert.Equal(ZipUrl, info.AssetUrl);
        Assert.Equal(ManifestUrl, info.ManifestUrl);
        Assert.Equal(SigUrl, info.SignatureUrl);
        Assert.Equal("", info.Sha256);           // trusted only once the manifest is verified
        Assert.Equal("Chatterbox 99.1.2", info.Title);
    }

    [Fact]
    public void ParseRelease_RefusesAnUnsignedRelease()
    {
        var ex = Assert.Throws<FormatException>(() =>
            AppUpdater.ParseRelease(ReleaseJson("v99.1.2", new string('a', 64), 1, signed: false)));
        Assert.Contains("not signed", ex.Message);
    }

    [Fact]
    public void ParseRelease_RefusesReleasesWithoutTheWinZip()
    {
        var ex = Assert.Throws<FormatException>(() =>
            AppUpdater.ParseRelease(ReleaseJson("v99.0.0", new string('b', 64), 1, assetName: "Chatterbox-99.0.0-linux-x64")));
        Assert.Contains("win-x64", ex.Message);
    }

    // ── check ──

    [Fact]
    public async Task Check_ReportsANewerRelease()
    {
        var exe = new byte[] { 1, 2, 3 };
        var zip = Zip(exe);
        var handler = new FakeHandler();
        handler.Routes[LatestUrl] = () => Text(ReleaseJson("v99.1.2", Sha(zip), zip.Length));
        Sign(handler, zip, exe);
        var r = await Updater(handler).CheckAsync();
        Assert.Null(r.Error);
        Assert.NotNull(r.Update);
        Assert.Equal(new Version(99, 1, 2), r.Latest);
        Assert.Equal(Sha(zip), r.Update!.Sha256);
        Assert.Equal(Sha(exe), r.Update.ExeSha256);
    }

    [Fact]
    public async Task Check_RefusesAManifestSignedWithAnotherKey()
    {
        var exe = new byte[] { 1, 2, 3 };
        var zip = Zip(exe);
        var handler = new FakeHandler();
        handler.Routes[LatestUrl] = () => Text(ReleaseJson("v99.1.2", Sha(zip), zip.Length));
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Sign(handler, zip, exe, key: other.ExportPkcs8PrivateKeyPem());
        var r = await Updater(handler).CheckAsync();
        Assert.Null(r.Update);
        Assert.Contains("not signed by", r.Error);
    }

    [Fact]
    public async Task Check_RefusesATamperedManifest()
    {
        var exe = new byte[] { 1, 2, 3 };
        var zip = Zip(exe);
        var handler = new FakeHandler();
        handler.Routes[LatestUrl] = () => Text(ReleaseJson("v99.1.2", Sha(zip), zip.Length));
        Sign(handler, zip, exe);
        var good = handler.Routes[ManifestUrl];
        handler.Routes[ManifestUrl] = () =>
        {
            var bytes = good().Content.ReadAsByteArrayAsync().Result;
            var text = System.Text.Encoding.UTF8.GetString(bytes).Replace(Sha(exe), new string('0', 64));
            return Bytes(System.Text.Encoding.UTF8.GetBytes(text));
        };
        var r = await Updater(handler).CheckAsync();
        Assert.Null(r.Update);
        Assert.Contains("not signed by", r.Error);
    }

    [Theory]
    [InlineData("98.0.0", "win-x64", "Chatterbox-99.1.2-win-x64.zip", "signed manifest says")]   // an old build relabelled
    [InlineData("99.1.2", "linux-x64", "Chatterbox-99.1.2-win-x64.zip", "not Windows")]
    [InlineData("99.1.2", "win-x64", "Chatterbox-1.0.0-win-x64.zip", "different file")]
    public async Task Check_RefusesAManifestForSomethingElse(string version, string platform, string asset, string expected)
    {
        var exe = new byte[] { 1, 2, 3 };
        var zip = Zip(exe);
        var handler = new FakeHandler();
        handler.Routes[LatestUrl] = () => Text(ReleaseJson("v99.1.2", Sha(zip), zip.Length));
        Sign(handler, zip, exe, version, platform, asset);
        var r = await Updater(handler).CheckAsync();
        Assert.Null(r.Update);
        Assert.Contains(expected, r.Error);
    }

    [Fact]
    public async Task Check_RefusesPlainHttpOutsideTests()
    {
        var exe = new byte[] { 1 };
        var zip = Zip(exe);
        var handler = new FakeHandler();
        handler.Routes[LatestUrl] = () => Text(ReleaseJson("v99.1.2", Sha(zip), zip.Length));
        Sign(handler, zip, exe);
        var updater = new AppUpdater(new HttpClient(handler)) { ReleaseUrl = LatestUrl, ExePath = _exe, MarkerPath = _marker, PublicKeyPem = TestPublicPem };
        var r = await updater.CheckAsync();
        Assert.Null(r.Update);
        Assert.Contains("HTTPS", r.Error);
    }

    [Theory]
    [InlineData("http://127.0.0.1:8000/")]
    [InlineData("http://localhost:8000/")]
    [InlineData("http://[::1]:8000/")]
    public async Task Check_AcceptsPlainHttpOnlyToThisMachine(string local)
    {
        // A local test release (python -m http.server) still has to be signed.
        var exe = new byte[] { 1, 2 };
        var zip = Zip(exe);
        const string asset = "Chatterbox-99.1.2-win-x64.zip";
        var handler = new FakeHandler();
        var json = ReleaseJson("v99.1.2", Sha(zip), zip.Length)
            .Replace(ZipUrl, local + asset).Replace("http://fake.invalid/", local);
        handler.Routes[local + "latest"] = () => Text(json);
        var m = new ReleaseManifest("Chatterbox", "win-x64", new Version(99, 1, 2), asset, zip.Length, Sha(zip),
            "Chatterbox.exe", exe.Length, Sha(exe));
        var sig = ReleaseManifest.Sign(m.ToJson(), TestPrivatePem, out var bytes);
        handler.Routes[local + asset + ".manifest.json"] = () => Bytes(bytes);
        handler.Routes[local + asset + ".manifest.sig"] = () => Text(sig);
        var updater = new AppUpdater(new HttpClient(handler)) { ReleaseUrl = local + "latest", ExePath = _exe, MarkerPath = _marker, PublicKeyPem = TestPublicPem };
        var r = await updater.CheckAsync();
        Assert.Null(r.Error);
        Assert.NotNull(r.Update);
        Assert.StartsWith(local, r.Update!.AssetUrl);
        handler.Routes[local + asset] = () => Bytes(zip);
        var (staged, error) = await updater.DownloadAsync(r.Update, (_, _) => { });
        Assert.Null(error);
        Assert.NotNull(staged);
    }

    [Fact]
    public async Task Check_AnOlderOrEqualReleaseIsUpToDate()
    {
        var handler = new FakeHandler();
        handler.Routes[LatestUrl] = () => Text(ReleaseJson("v0.0.1", new string('c', 64), 1));
        var r = await Updater(handler).CheckAsync();
        Assert.Null(r.Error);
        Assert.Null(r.Update);
        Assert.Equal(new Version(0, 0, 1), r.Latest);
    }

    [Fact]
    public async Task Check_NoReleaseYet_IsAPlainMessageNotAnException()
    {
        var r = await Updater(new FakeHandler()).CheckAsync();   // 404
        Assert.Null(r.Update);
        Assert.Contains("no release", r.Error);
    }

    [Fact]
    public async Task Check_UnconfiguredBuild_NeverRequests()
    {
        var handler = new FakeHandler();
        var r = await Updater(handler, url: null).CheckAsync();
        Assert.Empty(handler.Requested);
        Assert.Contains("no update source", r.Error);
    }

    // ── download + stage ──

    [Fact]
    public async Task Download_VerifiesAndStagesTheExe()
    {
        var exeBytes = new byte[] { 0x4D, 0x5A, 9, 9, 9 };
        var zip = Zip(exeBytes);
        var handler = new FakeHandler();
        handler.Routes[LatestUrl] = () => Text(ReleaseJson("v99.1.2", Sha(zip), zip.Length));
        Sign(handler, zip, exeBytes);
        handler.Routes[ZipUrl] = () => Bytes(zip);
        var updater = Updater(handler);
        var check = await updater.CheckAsync();

        long lastGot = -1, lastTotal = -1;
        var (staged, error) = await updater.DownloadAsync(check.Update!, (got, total) => { lastGot = got; lastTotal = total; });
        Assert.Null(error);
        Assert.Equal(Path.Combine(_appDir, "Chatterbox.exe.new"), staged);
        Assert.Equal(exeBytes, File.ReadAllBytes(staged!));
        Assert.Equal(zip.Length, lastGot);
        Assert.Equal(zip.Length, lastTotal);
        Assert.Empty(Directory.GetFiles(Path.Combine(_dir, "data", "updates")));   // no .partial left
    }

    [Fact]
    public async Task Download_RefusesAHashMismatch()
    {
        var exe = new byte[] { 1 };
        var zip = Zip(exe);
        var swapped = Zip(new byte[] { 2 });                 // same size, other bytes
        var handler = new FakeHandler();
        handler.Routes[LatestUrl] = () => Text(ReleaseJson("v99.1.2", Sha(zip), zip.Length));
        Sign(handler, zip, exe);
        handler.Routes[ZipUrl] = () => Bytes(swapped);
        var updater = Updater(handler);
        var check = await updater.CheckAsync();
        Assert.Equal(zip.Length, swapped.Length);

        var (staged, error) = await updater.DownloadAsync(check.Update!, (_, _) => { });
        Assert.Null(staged);
        Assert.Contains("SHA-256", error);
        Assert.False(File.Exists(Path.Combine(_appDir, "Chatterbox.exe.new")));
    }

    [Fact]
    public async Task Download_StopsAtTheSignedSize()
    {
        var exe = new byte[] { 1 };
        var zip = Zip(exe);
        var handler = new FakeHandler();
        handler.Routes[LatestUrl] = () => Text(ReleaseJson("v99.1.2", Sha(zip), zip.Length));
        Sign(handler, zip, exe);
        handler.Routes[ZipUrl] = () => Bytes(zip.Concat(new byte[100_000]).ToArray());
        var updater = Updater(handler);
        var check = await updater.CheckAsync();
        var (staged, error) = await updater.DownloadAsync(check.Update!, (_, _) => { });
        Assert.Null(staged);
        Assert.Contains("larger than the signed size", error);
    }

    [Fact]
    public async Task Download_RefusesAnUpdateThatWasNeverVerified()
    {
        var info = new UpdateInfo(new Version(99, 1, 2), "v99.1.2", "x", "", "", "Chatterbox-99.1.2-win-x64.zip", ZipUrl, 10, new string('a', 64));
        var (staged, error) = await Updater(new FakeHandler()).DownloadAsync(info, (_, _) => { });
        Assert.Null(staged);
        Assert.Contains("signed manifest", error);
    }

    // ── prepare, the helper's swap, and the next start ──

    [Fact]
    public void PrepareSwap_StagesWithoutTouchingTheRunningExe()
    {
        var oldBytes = new byte[] { 1, 1, 1 };
        var newBytes = new byte[] { 2, 2, 2, 2 };
        File.WriteAllBytes(_exe, oldBytes);
        var staged = _exe + ".new";
        File.WriteAllBytes(staged, newBytes);
        var updater = Updater(new FakeHandler());

        Assert.Null(updater.PendingSwap);
        Assert.Null(updater.PrepareSwap(staged, new Version(99, 1, 2), Sha(newBytes)));
        // Nothing moved: the process that runs _exe keeps reading its own
        // file until it has exited (see the note in AppUpdater).
        Assert.Equal(oldBytes, File.ReadAllBytes(_exe));
        Assert.Equal(newBytes, File.ReadAllBytes(staged));
        Assert.False(File.Exists(_exe + ".old"));
        Assert.Equal(staged, updater.PendingSwap);
        Assert.True(File.Exists(_marker));
        var marker = JObject.Parse(File.ReadAllText(_marker));
        Assert.Equal(AppUpdater.CurrentVersion.ToString(3), marker["from"]?.ToString());
        Assert.Equal("99.1.2", marker["to"]?.ToString());
    }

    [Fact]
    public void TheHelperCopiesItselfOverTheExeAndKeepsItsOwnFile()
    {
        var oldBytes = new byte[] { 1, 1, 1 };
        var newBytes = new byte[] { 2, 2, 2, 2 };
        File.WriteAllBytes(_exe, oldBytes);
        var staged = _exe + ".new";
        File.WriteAllBytes(staged, newBytes);
        var updater = Updater(new FakeHandler());
        Assert.Null(updater.PrepareSwap(staged, new Version(99, 1, 2), Sha(newBytes)));

        // What the staged exe does once the old process is gone.
        Assert.Null(AppUpdater.PerformSwap(_exe, staged));
        Assert.Equal(newBytes, File.ReadAllBytes(_exe));          // the new exe under the real name
        Assert.Equal(oldBytes, File.ReadAllBytes(_exe + ".old")); // the old one aside
        Assert.Equal(newBytes, File.ReadAllBytes(staged));        // the helper's own file, untouched

        // The "next start" (same test build, so the version doesn't match 99.1.2).
        var note = updater.FinishPendingUpdate();
        Assert.Contains("99.1.2", note);
        Assert.False(File.Exists(_exe + ".old"));
        Assert.False(File.Exists(staged));
        Assert.False(File.Exists(_marker));
        Assert.Null(updater.FinishPendingUpdate());   // nothing twice
    }

    [Fact]
    public void PrepareSwap_RefusesAStagedFileThatChangedAfterVerification()
    {
        File.WriteAllBytes(_exe, new byte[] { 1 });
        var staged = _exe + ".new";
        File.WriteAllBytes(staged, new byte[] { 6, 6 });
        var updater = Updater(new FakeHandler());
        Assert.Contains("changed", updater.PrepareSwap(staged, new Version(99, 1, 2), Sha(new byte[] { 2, 2 })));
        Assert.Null(updater.PendingSwap);
    }

    [Fact]
    public void TheSwapRecoversFromAnEarlierInterruptedOne()
    {
        // Power lost between "exe moved aside" and "new exe in place" by an
        // older helper: only the backup is left.
        File.WriteAllBytes(_exe + ".old", new byte[] { 1 });
        var staged = _exe + ".new";
        File.WriteAllBytes(staged, new byte[] { 2, 2 });
        Assert.Null(AppUpdater.PerformSwap(_exe, staged));
        Assert.Equal(new byte[] { 2, 2 }, File.ReadAllBytes(_exe));
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(_exe + ".old"));
        Assert.False(File.Exists(_exe + ".swap"));
    }

    // The version under test is CurrentVersion: write a marker as an
    // update to it would, then walk the starts.
    private void MarkUpdatedToThisVersion()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_marker)!);
        File.WriteAllText(_marker, new JObject { ["from"] = "1.0.0", ["to"] = AppUpdater.CurrentVersion.ToString(3), ["boots"] = 0 }.ToString());
        File.WriteAllBytes(_exe, new byte[] { 2 });
        File.WriteAllBytes(_exe + ".old", new byte[] { 1 });
    }

    [Fact]
    public void TheBackupStaysUntilTheNewVersionReachesItsPage()
    {
        MarkUpdatedToThisVersion();
        var updater = Updater(new FakeHandler());
        Assert.Contains("updated from 1.0.0", updater.FinishPendingUpdate());
        Assert.True(File.Exists(_exe + ".old"));     // not yet confirmed
        Assert.False(updater.ShouldRollBack());
        updater.CommitUpdate();                      // the page connected
        Assert.False(File.Exists(_exe + ".old"));
        Assert.False(File.Exists(_marker));
        Assert.Null(updater.FinishPendingUpdate());
    }

    [Fact]
    public void ANewVersionThatNeverReachesItsPageIsRolledBack()
    {
        MarkUpdatedToThisVersion();
        var updater = Updater(new FakeHandler());
        for (int start = 1; start <= AppUpdater.RollbackAfterBoots; start++)
        {
            updater.FinishPendingUpdate();
            Assert.False(updater.ShouldRollBack());  // give it a fair chance first
        }
        updater.FinishPendingUpdate();
        Assert.True(updater.ShouldRollBack());
        // What the restored old version reads afterwards: the message names
        // the update that failed and the version now running.
        var marker = JObject.Parse(File.ReadAllText(_marker));
        marker["rolledBack"] = true;
        marker["to"] = "9.9.9";
        File.WriteAllText(_marker, marker.ToString());
        Assert.Equal($"the update to 9.9.9 did not start properly, so version {AppUpdater.CurrentVersion.ToString(3)} was put back",
            updater.FinishPendingUpdate());
        Assert.False(File.Exists(_marker));
    }

    [Fact]
    public void TheHelperWithoutItsStagedFileLeavesTheExeAlone()
    {
        File.WriteAllBytes(_exe, new byte[] { 7 });
        var error = AppUpdater.PerformSwap(_exe, _exe + ".new");
        Assert.Contains("staged file is gone", error);
        Assert.Equal(new byte[] { 7 }, File.ReadAllBytes(_exe));
        Assert.False(File.Exists(_exe + ".old"));
    }

    [Fact]
    public void HelperArgumentsRoundTripWithSpacesAndForwardedSwitches()
    {
        var exe = Path.Combine("C:\\Users\\Some One\\Chatterbox", "Chatterbox.exe");
        var args = AppUpdater.HelperArgs(exe, 4242, relaunch: true, new[] { "--data-dir", "D:\\x y", "--assume-vrchat-running" });
        Assert.Equal(AppUpdater.FinishSwitch, args[0]);
        var req = AppUpdater.ParseHelperArgs(args.ToArray());
        Assert.NotNull(req);
        Assert.Equal(exe, req!.Exe);
        Assert.Equal(4242, req.WaitForPid);
        Assert.True(req.Relaunch);
        Assert.Equal(new[] { "--data-dir", "D:\\x y", "--assume-vrchat-running" }, req.RelaunchArgs);
        Assert.False(AppUpdater.ParseHelperArgs(AppUpdater.HelperArgs(exe, 1, relaunch: false, Array.Empty<string>()).ToArray())!.Relaunch);
        Assert.Null(AppUpdater.ParseHelperArgs(new[] { "--data-dir", "x" }));
        Assert.Null(AppUpdater.ParseHelperArgs(new[] { AppUpdater.FinishSwitch, exe, "not-a-pid", "1" }));
        Assert.Null(AppUpdater.ParseHelperArgs(new[] { AppUpdater.FinishSwitch, exe }));
    }

    [Fact]
    public void PrepareSwap_WithoutAStagedFile_LeavesTheExeAlone()
    {
        File.WriteAllBytes(_exe, new byte[] { 7 });
        var updater = Updater(new FakeHandler());
        var error = updater.PrepareSwap(_exe + ".new", new Version(99, 0, 0));
        Assert.NotNull(error);
        Assert.Null(updater.PendingSwap);
        Assert.Equal(new byte[] { 7 }, File.ReadAllBytes(_exe));
        Assert.False(File.Exists(_marker));
    }

    [Fact]
    public void PrepareSwap_RefusesAFileThatIsNotBesideTheExe()
    {
        File.WriteAllBytes(_exe, new byte[] { 7 });
        var stray = Path.Combine(_dir, "Chatterbox.exe.new");   // the data folder, not the app folder
        File.WriteAllBytes(stray, new byte[] { 8 });
        var updater = Updater(new FakeHandler());
        Assert.Contains("beside", updater.PrepareSwap(stray, new Version(99, 0, 0)));
        Assert.Null(updater.PendingSwap);
        Assert.False(File.Exists(_marker));
    }
}
