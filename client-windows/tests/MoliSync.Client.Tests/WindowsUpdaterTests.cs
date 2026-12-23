using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using MoliSync.Client.Logging;
using MoliSync.Client.Services;
using Xunit;

namespace MoliSync.Client.Tests;

public sealed class WindowsUpdaterTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        $"molisync-win-updater-{Guid.NewGuid():N}");

    public WindowsUpdaterTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch
        {
            // Best effort cleanup.
        }
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _respond;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) => _respond = respond;

        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(_respond(request));
        }
    }

    private static byte[] BuildZip(params (string EntryName, string Content)[] entries)
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                var entry = archive.CreateEntry(name);
                using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
                writer.Write(content);
            }
        }
        return ms.ToArray();
    }

    [Theory]
    [InlineData("https://github.com/Molirain/Moli_Sync/releases/download/desktop-v0.5.3/MoliSync-Windows-0.5.3.zip")]
    [InlineData("https://objects.githubusercontent.com/github-production-release-asset/foo.zip")]
    [InlineData("https://release-assets.githubusercontent.com/github-production-release-asset/foo.zip")]
    public void ValidateDownloadUriAcceptsTrustedHttpsHosts(string url)
    {
        var uri = WindowsUpdater.ValidateDownloadUri(url);
        Assert.Equal(Uri.UriSchemeHttps, uri.Scheme);
    }

    [Theory]
    [InlineData("http://github.com/Molirain/Moli_Sync/releases/download/desktop-v0.5.3/a.zip")]
    [InlineData("https://evil.example.com/MoliSync-Windows-0.5.3.zip")]
    [InlineData("file:///C:/temp/a.zip")]
    [InlineData("not-a-url")]
    public void ValidateDownloadUriRejectsHttpAndUntrustedHosts(string url)
    {
        Assert.Throws<InvalidOperationException>(() => WindowsUpdater.ValidateDownloadUri(url));
    }

    [Fact]
    public void ExtractToStagingHandlesFlatAndSingleWrapperArchives()
    {
        var flatZip = Path.Combine(_root, "flat.zip");
        File.WriteAllBytes(flatZip, BuildZip(
            (WindowsUpdater.ExecutableName, "exe-v2"),
            ("sub/lib.dll", "dll-v2")));

        var flatStaging = Path.Combine(_root, "staging-flat");
        WindowsUpdater.ExtractToStaging(flatZip, flatStaging, "0.5.3");

        Assert.True(WindowsUpdater.IsAlreadyStaged(flatStaging, "0.5.3"));
        Assert.False(WindowsUpdater.IsAlreadyStaged(flatStaging, "0.5.2"));
        Assert.Equal("exe-v2", File.ReadAllText(Path.Combine(flatStaging, WindowsUpdater.ExecutableName)));
        Assert.Equal("dll-v2", File.ReadAllText(Path.Combine(flatStaging, "sub", "lib.dll")));

        var wrappedZip = Path.Combine(_root, "wrapped.zip");
        File.WriteAllBytes(wrappedZip, BuildZip(
            ("MoliSync-Windows-0.5.3/" + WindowsUpdater.ExecutableName, "exe-wrapped"),
            ("MoliSync-Windows-0.5.3/README.md", "readme")));

        var wrappedStaging = Path.Combine(_root, "staging-wrapped");
        WindowsUpdater.ExtractToStaging(wrappedZip, wrappedStaging, "0.5.3");

        Assert.True(WindowsUpdater.IsAlreadyStaged(wrappedStaging, "0.5.3"));
        Assert.Equal("exe-wrapped", File.ReadAllText(Path.Combine(wrappedStaging, WindowsUpdater.ExecutableName)));
    }

    [Fact]
    public void ExtractToStagingRejectsZipSlipTraversal()
    {
        var maliciousZip = Path.Combine(_root, "slip.zip");
        File.WriteAllBytes(maliciousZip, BuildZip(
            (WindowsUpdater.ExecutableName, "exe"),
            ("../escaped.txt", "pwned")));

        var staging = Path.Combine(_root, "staging-slip");
        Assert.Throws<InvalidDataException>(() => WindowsUpdater.ExtractToStaging(maliciousZip, staging, "0.5.3"));
        Assert.False(File.Exists(Path.Combine(_root, "escaped.txt")));
        Assert.False(Directory.Exists(staging));
    }

    [Fact]
    public void ExtractToStagingRejectsArchiveWithoutExecutable()
    {
        var incompleteZip = Path.Combine(_root, "no-exe.zip");
        File.WriteAllBytes(incompleteZip, BuildZip(("README.md", "hello")));

        var staging = Path.Combine(_root, "staging-no-exe");
        Assert.Throws<InvalidDataException>(() => WindowsUpdater.ExtractToStaging(incompleteZip, staging, "0.5.3"));
        Assert.False(Directory.Exists(staging));
    }

    [Fact]
    public void SwapInPlaceReplacesFilesRecursivelyAndPreservesOldBackup()
    {
        var appDir = Path.Combine(_root, "app");
        Directory.CreateDirectory(Path.Combine(appDir, "runtimes"));
        File.WriteAllText(Path.Combine(appDir, WindowsUpdater.ExecutableName), "exe-v1");
        File.WriteAllText(Path.Combine(appDir, "runtimes", "native.dll"), "dll-v1");
        File.WriteAllText(Path.Combine(appDir, "local-note.txt"), "keep-me");

        var zipPath = Path.Combine(_root, "v2.zip");
        File.WriteAllBytes(zipPath, BuildZip(
            (WindowsUpdater.ExecutableName, "exe-v2"),
            ("runtimes/native.dll", "dll-v2"),
            ("added.dll", "new-dll"),
            ("assets/icon.bin", "icon-bytes")));

        var staging = Path.Combine(appDir, ".update-staging");
        WindowsUpdater.ExtractToStaging(zipPath, staging, "0.5.3");

        WindowsUpdater.SwapInPlace(staging, appDir);

        Assert.Equal("exe-v2", File.ReadAllText(Path.Combine(appDir, WindowsUpdater.ExecutableName)));
        Assert.Equal("dll-v2", File.ReadAllText(Path.Combine(appDir, "runtimes", "native.dll")));
        Assert.Equal("new-dll", File.ReadAllText(Path.Combine(appDir, "added.dll")));
        Assert.Equal("icon-bytes", File.ReadAllText(Path.Combine(appDir, "assets", "icon.bin")));
        Assert.Equal("keep-me", File.ReadAllText(Path.Combine(appDir, "local-note.txt")));
        Assert.False(File.Exists(Path.Combine(appDir, ".molisync-ready")));
        Assert.False(Directory.Exists(staging));

        var backupDir = Path.Combine(appDir, ".update-old");
        Assert.Equal("exe-v1", File.ReadAllText(Path.Combine(backupDir, WindowsUpdater.ExecutableName)));
        Assert.Equal("dll-v1", File.ReadAllText(Path.Combine(backupDir, "runtimes", "native.dll")));
    }

    [Fact]
    public async Task StageAsyncDownloadsThroughHttpsRedirectVerifiesSha256AndReusesStaging()
    {
        var appDir = Path.Combine(_root, "app-stage");
        var cacheDir = Path.Combine(_root, "cache-stage");
        Directory.CreateDirectory(appDir);

        var zipBytes = BuildZip(
            (WindowsUpdater.ExecutableName, "exe-053"),
            ("README.md", "notes"));
        var sha256 = Convert.ToHexString(SHA256.HashData(zipBytes)).ToLowerInvariant();

        const string initialUrl = "https://github.com/Molirain/Moli_Sync/releases/download/desktop-v0.5.3/MoliSync-Windows-0.5.3.zip";
        const string cdnUrl = "https://objects.githubusercontent.com/assets/MoliSync-Windows-0.5.3.zip";

        var handler = new StubHandler(req =>
        {
            if (req.RequestUri!.AbsoluteUri == initialUrl)
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri(cdnUrl);
                return redirect;
            }
            Assert.Equal(cdnUrl, req.RequestUri.AbsoluteUri);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(zipBytes),
            };
        });

        using var http = new HttpClient(handler);
        var updater = new WindowsUpdater(http, NullClientLog.Instance, appDir, cacheDir);
        var release = new UpdateRelease(
            Component: "desktop",
            Version: "0.5.3",
            Tag: "desktop-v0.5.3",
            Url: "https://github.com/Molirain/Moli_Sync/releases/tag/desktop-v0.5.3",
            Notes: null,
            PublishedAt: DateTimeOffset.UtcNow,
            DownloadUrl: initialUrl,
            AssetName: "MoliSync-Windows-0.5.3.zip",
            AssetSize: zipBytes.Length,
            Sha256: sha256);

        var staged = await updater.StageAsync(release, progress: null, CancellationToken.None);

        Assert.Equal("0.5.3", staged.Version);
        Assert.False(staged.RequiresElevation);
        Assert.True(WindowsUpdater.IsAlreadyStaged(staged.StagingDirectory, "0.5.3"));
        Assert.Equal(2, handler.Calls);
        Assert.False(File.Exists(Path.Combine(cacheDir, "MoliSync-Windows-0.5.3.zip")));

        // Second call reuses the verified staging directory with zero HTTP calls.
        var reused = await updater.StageAsync(release, progress: null, CancellationToken.None);
        Assert.Equal(staged.StagingDirectory, reused.StagingDirectory);
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task StageAsyncRejectsSha256MismatchAndHttpDowngrade()
    {
        var appDir = Path.Combine(_root, "app-bad");
        var cacheDir = Path.Combine(_root, "cache-bad");
        Directory.CreateDirectory(appDir);

        var zipBytes = BuildZip((WindowsUpdater.ExecutableName, "exe"));
        const string initialUrl = "https://github.com/Molirain/Moli_Sync/releases/download/desktop-v0.5.3/MoliSync-Windows-0.5.3.zip";

        var badHashHandler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(zipBytes),
        });
        using (var http = new HttpClient(badHashHandler))
        {
            var updater = new WindowsUpdater(http, NullClientLog.Instance, appDir, cacheDir);
            var release = new UpdateRelease(
                "desktop",
                "0.5.3",
                "desktop-v0.5.3",
                "https://github.com/Molirain/Moli_Sync/releases",
                null,
                DateTimeOffset.UtcNow,
                DownloadUrl: initialUrl,
                AssetName: "MoliSync-Windows-0.5.3.zip",
                AssetSize: zipBytes.Length,
                Sha256: new string('0', 64));

            await Assert.ThrowsAsync<InvalidDataException>(
                () => updater.StageAsync(release, progress: null, CancellationToken.None));
            Assert.False(Directory.Exists(Path.Combine(appDir, ".update-staging")));
        }

        var downgradeHandler = new StubHandler(_ =>
        {
            var redirect = new HttpResponseMessage(HttpStatusCode.Found);
            redirect.Headers.Location = new Uri("http://objects.githubusercontent.com/insecure.zip");
            return redirect;
        });
        using (var http = new HttpClient(downgradeHandler))
        {
            var updater = new WindowsUpdater(http, NullClientLog.Instance, appDir, cacheDir);
            var release = new UpdateRelease(
                "desktop",
                "0.5.3",
                "desktop-v0.5.3",
                "https://github.com/Molirain/Moli_Sync/releases",
                null,
                DateTimeOffset.UtcNow,
                DownloadUrl: initialUrl);

            await Assert.ThrowsAsync<InvalidOperationException>(
                () => updater.StageAsync(release, progress: null, CancellationToken.None));
        }
    }
}
