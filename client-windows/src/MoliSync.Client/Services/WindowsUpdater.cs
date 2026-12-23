using System.ComponentModel;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using MoliSync.Client.Logging;

namespace MoliSync.Client.Services;

public sealed record UpdateDownloadProgress(long DownloadedBytes, long TotalBytes)
{
    public double Percent => TotalBytes <= 0
        ? 0
        : Math.Clamp(DownloadedBytes * 100.0 / TotalBytes, 0, 100);
}

public sealed record StagedUpdate(
    string Version,
    string StagingDirectory,
    string ApplicationDirectory,
    bool RequiresElevation);

/// <summary>
/// VS Code-style background updater for the Windows portable client:
///
///  1. Silently downloads the release .zip over plain HTTPS (never presenting
///     the user's private mTLS certificate) and verifies size + SHA-256.
///  2. Pre-extracts the archive into a same-volume staging folder
///     (<c>&lt;AppDir&gt;\.update-staging</c> when writable) so the swap on
///     restart is an O(1) NTFS metadata rename.
///  3. On user click ("重启以更新"), renames the running .exe and loaded DLLs
///     into <c>.update-old</c>, moves the staged files into place atomically
///     (with full rollback on any error), launches the new executable with
///     <c>--cleanup-update &lt;oldPid&gt;</c>, and lets the old process exit.
///  4. If the application lives in a read-only folder (e.g. Program Files),
///     falls back to an elevated PowerShell helper that waits for exit and
///     replaces the files.
/// </summary>
public sealed class WindowsUpdater
{
    public const string CleanupArg = "--cleanup-update";
    public const string ExecutableName = "MoliSync.Client.exe";

    private const string StagingFolderName = ".update-staging";
    private const string OldFolderName = ".update-old";
    private const string ReadyMarkerFile = ".molisync-ready";
    private const int MaxRedirects = 5;
    private const int CopyBufferSize = 64 * 1024;
    private const long MaxArchiveBytes = 512L * 1024 * 1024;

    private static readonly HashSet<string> AllowedDownloadHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "github.com",
        "objects.githubusercontent.com",
        "release-assets.githubusercontent.com",
        "github-releases.githubusercontent.com",
    };

    private readonly HttpClient _http;
    private readonly IClientLog _log;
    private readonly string _appDirectory;
    private readonly string _cacheDirectory;

    public WindowsUpdater(
        HttpClient http,
        IClientLog log,
        string? appDirectory = null,
        string? cacheDirectory = null)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _appDirectory = NormalizeDirectory(appDirectory ?? AppContext.BaseDirectory);
        _cacheDirectory = NormalizeDirectory(cacheDirectory ?? Path.Combine(AppPaths.SettingsDirectory, "updates"));
    }

    public static HttpClient CreatePlainHttpClient()
    {
        // Manual redirect handling guarantees we never downgrade to HTTP and
        // never send the user's mTLS certificate to GitHub / CDN endpoints.
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(15),
        };
        return new HttpClient(handler, disposeHandler: true)
        {
            Timeout = TimeSpan.FromMinutes(15),
        };
    }

    /// <summary>
    /// Cleans up leftover <c>.update-old*</c> directories from a previous
    /// instant update. Safe to run in the background on every launch.
    /// </summary>
    public static void ScheduleStartupCleanup(string[] args, string? appDirectory = null)
    {
        int? previousPid = null;
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], CleanupArg, StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(args[i + 1], out var parsed) && parsed > 0)
            {
                previousPid = parsed;
                break;
            }
        }

        var dir = NormalizeDirectory(appDirectory ?? AppContext.BaseDirectory);
        _ = Task.Run(async () =>
        {
            try
            {
                if (previousPid is { } pid)
                {
                    await WaitForProcessExitAsync(pid, TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                }

                // Retry briefly in case antivirus or the exiting process holds
                // the renamed .exe for a few hundred milliseconds.
                for (var attempt = 0; attempt < 6; attempt++)
                {
                    var remaining = CleanupOldDirectories(dir);
                    if (remaining == 0)
                    {
                        break;
                    }
                    await Task.Delay(500 * (attempt + 1)).ConfigureAwait(false);
                }
            }
            catch
            {
                // Cleanup is strictly best effort and must never disturb startup.
            }
        });
    }

    /// <summary>
    /// Downloads, verifies, and extracts the release archive into a staging
    /// directory. Reuses an already-verified staging directory for the same
    /// version without hitting the network again.
    /// </summary>
    public async Task<StagedUpdate> StageAsync(
        UpdateRelease release,
        IProgress<UpdateDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(release);
        if (string.IsNullOrWhiteSpace(release.DownloadUrl))
        {
            throw new InvalidOperationException("该版本未提供可直接下载的 Windows 更新包");
        }
        ValidateDownloadUri(release.DownloadUrl);

        var writableAppDir = CanWriteDirectory(_appDirectory);
        var stagingDir = writableAppDir
            ? Path.Combine(_appDirectory, StagingFolderName)
            : Path.Combine(_cacheDirectory, $"staging-{release.Version}");

        if (IsAlreadyStaged(stagingDir, release.Version))
        {
            _log.Info($"update {release.Version} is already staged at {stagingDir}");
            return new StagedUpdate(release.Version, stagingDir, _appDirectory, RequiresElevation: !writableAppDir);
        }

        Directory.CreateDirectory(_cacheDirectory);
        var zipPath = Path.Combine(_cacheDirectory, $"MoliSync-Windows-{release.Version}.zip");
        var partPath = zipPath + ".part";

        if (!File.Exists(zipPath) || !VerifyExistingArchive(zipPath, release))
        {
            await DownloadVerifiedArchiveAsync(release, partPath, zipPath, progress, cancellationToken)
                .ConfigureAwait(false);
        }
        else if (release.AssetSize > 0)
        {
            progress?.Report(new UpdateDownloadProgress(release.AssetSize, release.AssetSize));
        }

        ExtractToStaging(zipPath, stagingDir, release.Version);
        TryDeleteFile(zipPath);
        _log.Info($"update {release.Version} staged and ready at {stagingDir}");

        return new StagedUpdate(release.Version, stagingDir, _appDirectory, RequiresElevation: !writableAppDir);
    }

    /// <summary>
    /// Applies a staged update and launches the new executable. When the
    /// application directory is writable this completes in milliseconds via
    /// same-volume NTFS rename with automatic rollback on failure.
    /// </summary>
    public void ApplyAndRestart(StagedUpdate staged)
    {
        ArgumentNullException.ThrowIfNull(staged);
        if (!IsAlreadyStaged(staged.StagingDirectory, staged.Version))
        {
            throw new InvalidOperationException("更新包尚未准备就绪，请重新检查更新");
        }

        if (staged.RequiresElevation)
        {
            ApplyElevatedAndRestart(staged);
            return;
        }

        SwapInPlace(staged.StagingDirectory, staged.ApplicationDirectory);

        var newExe = Path.Combine(staged.ApplicationDirectory, ExecutableName);
        var startInfo = new ProcessStartInfo
        {
            FileName = newExe,
            WorkingDirectory = staged.ApplicationDirectory,
            UseShellExecute = false,
        };
        startInfo.ArgumentList.Add(CleanupArg);
        startInfo.ArgumentList.Add(Environment.ProcessId.ToString());

        Process.Start(startInfo);
        _log.Info($"launched updated MoliSync {staged.Version}; shutting down current instance");
    }

    /// <summary>
    /// Performs the NTFS same-volume file swap with full rollback on error.
    /// Exposed as internal so unit tests can exercise both normal swaps and
    /// rollback behavior without launching processes.
    /// </summary>
    internal static void SwapInPlace(string stagingDirectory, string applicationDirectory)
    {
        var staging = NormalizeDirectory(stagingDirectory);
        var appDir = NormalizeDirectory(applicationDirectory);
        var oldDir = AllocateOldDirectory(appDir);
        Directory.CreateDirectory(oldDir);

        var movedOld = new List<(string OriginalPath, string BackupPath, bool IsDirectory)>();
        var movedNew = new List<(string StagedPath, string TargetPath, bool IsDirectory)>();

        try
        {
            SwapDirectoryContents(staging, appDir, oldDir, movedOld, movedNew, skipMarker: true);
        }
        catch
        {
            // Roll back every move in reverse order so the existing install stays intact.
            for (var i = movedNew.Count - 1; i >= 0; i--)
            {
                var (stagedPath, targetPath, isDir) = movedNew[i];
                try
                {
                    if (isDir && Directory.Exists(targetPath))
                    {
                        Directory.Move(targetPath, stagedPath);
                    }
                    else if (!isDir && File.Exists(targetPath))
                    {
                        var stagedParent = Path.GetDirectoryName(stagedPath);
                        if (!string.IsNullOrEmpty(stagedParent))
                        {
                            Directory.CreateDirectory(stagedParent);
                        }
                        File.Move(targetPath, stagedPath, overwrite: true);
                    }
                }
                catch
                {
                    // Best-effort rollback.
                }
            }
            for (var i = movedOld.Count - 1; i >= 0; i--)
            {
                var (originalPath, backupPath, isDir) = movedOld[i];
                try
                {
                    if (isDir && Directory.Exists(backupPath))
                    {
                        Directory.Move(backupPath, originalPath);
                    }
                    else if (!isDir && File.Exists(backupPath))
                    {
                        var origParent = Path.GetDirectoryName(originalPath);
                        if (!string.IsNullOrEmpty(origParent))
                        {
                            Directory.CreateDirectory(origParent);
                        }
                        File.Move(backupPath, originalPath, overwrite: true);
                    }
                }
                catch
                {
                    // Best-effort rollback.
                }
            }
            throw;
        }

        try
        {
            Directory.Delete(staging, recursive: true);
        }
        catch (IOException)
        {
            // Marker file cleanup is best effort.
        }
        catch (UnauthorizedAccessException)
        {
            // Best effort.
        }
    }

    private static void SwapDirectoryContents(
        string stagingDir,
        string targetDir,
        string backupDir,
        List<(string OriginalPath, string BackupPath, bool IsDirectory)> movedOld,
        List<(string StagedPath, string TargetPath, bool IsDirectory)> movedNew,
        bool skipMarker)
    {
        foreach (var stagedEntry in Directory.EnumerateFileSystemEntries(stagingDir))
        {
            var name = Path.GetFileName(stagedEntry);
            if (skipMarker && string.Equals(name, ReadyMarkerFile, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var isDirectory = Directory.Exists(stagedEntry);
            var targetPath = Path.Combine(targetDir, name);
            var backupPath = Path.Combine(backupDir, name);

            if (isDirectory && Directory.Exists(targetPath))
            {
                // Recurse file-by-file so loaded DLLs inside subdirectories can
                // be renamed individually on Windows NTFS (renaming a directory
                // that holds an open file handle would fail).
                Directory.CreateDirectory(backupPath);
                SwapDirectoryContents(stagedEntry, targetPath, backupPath, movedOld, movedNew, skipMarker: false);
                continue;
            }

            if (File.Exists(targetPath))
            {
                File.Move(targetPath, backupPath, overwrite: false);
                movedOld.Add((targetPath, backupPath, IsDirectory: false));
            }
            else if (Directory.Exists(targetPath))
            {
                Directory.Move(targetPath, backupPath);
                movedOld.Add((targetPath, backupPath, IsDirectory: true));
            }

            if (isDirectory)
            {
                Directory.Move(stagedEntry, targetPath);
                movedNew.Add((stagedEntry, targetPath, IsDirectory: true));
            }
            else
            {
                File.Move(stagedEntry, targetPath, overwrite: false);
                movedNew.Add((stagedEntry, targetPath, IsDirectory: false));
            }
        }
    }

    private void ApplyElevatedAndRestart(StagedUpdate staged)
    {
        Directory.CreateDirectory(_cacheDirectory);
        var scriptPath = Path.Combine(_cacheDirectory, "apply-update.ps1");
        var pid = Environment.ProcessId;
        var script = $$"""
            param(
              [int]$OldPid,
              [string]$StagingDir,
              [string]$TargetDir,
              [string]$ExeName
            )
            $ErrorActionPreference = 'Stop'
            for ($i = 0; $i -lt 80; $i++) {
              if (-not (Get-Process -Id $OldPid -ErrorAction SilentlyContinue)) { break }
              Start-Sleep -Milliseconds 250
            }
            Get-ChildItem -LiteralPath $StagingDir | Where-Object { $_.Name -ne '{{ReadyMarkerFile}}' } | ForEach-Object {
              Copy-Item -LiteralPath $_.FullName -Destination $TargetDir -Recurse -Force
            }
            Start-Process -FilePath (Join-Path $TargetDir $ExeName) -WorkingDirectory $TargetDir
            Remove-Item -LiteralPath $StagingDir -Recurse -Force -ErrorAction SilentlyContinue
            """;
        File.WriteAllText(scriptPath, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        var safeStaging = NormalizeDirectory(staged.StagingDirectory);
        var safeTarget = NormalizeDirectory(staged.ApplicationDirectory);
        var startInfo = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden,
            Arguments =
                $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\" " +
                $"-OldPid {pid} -StagingDir \"{safeStaging}\" " +
                $"-TargetDir \"{safeTarget}\" -ExeName \"{ExecutableName}\"",
        };

        try
        {
            Process.Start(startInfo);
        }
        catch (Win32Exception exception) when (exception.NativeErrorCode == 1223)
        {
            throw new OperationCanceledException("已取消管理员权限授权", exception);
        }
    }

    private async Task DownloadVerifiedArchiveAsync(
        UpdateRelease release,
        string partPath,
        string zipPath,
        IProgress<UpdateDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        using var response = await SendFollowingHttpsRedirectsAsync(release.DownloadUrl!, cancellationToken)
            .ConfigureAwait(false);

        var totalBytes = response.Content.Headers.ContentLength ?? release.AssetSize;
        if (totalBytes > MaxArchiveBytes)
        {
            throw new InvalidDataException("更新包大小超出允许上限");
        }

        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var downloaded = 0L;
        var lastReport = Stopwatch.StartNew();

        try
        {
            await using (var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            await using (var sink = new FileStream(
                partPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                CopyBufferSize,
                useAsync: true))
            {
                var buffer = new byte[CopyBufferSize];
                while (true)
                {
                    var read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                    if (read == 0)
                    {
                        break;
                    }
                    downloaded += read;
                    if (downloaded > MaxArchiveBytes)
                    {
                        throw new InvalidDataException("更新包大小超出允许上限");
                    }
                    hasher.AppendData(buffer, 0, read);
                    await sink.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);

                    if (lastReport.ElapsedMilliseconds >= 150)
                    {
                        progress?.Report(new UpdateDownloadProgress(downloaded, totalBytes));
                        lastReport.Restart();
                    }
                }
                await sink.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            if (downloaded == 0)
            {
                throw new InvalidDataException("下载的更新包为空");
            }
            if (release.AssetSize > 0 && downloaded != release.AssetSize)
            {
                throw new InvalidDataException($"更新包大小不一致（已下载 {downloaded} / 预期 {release.AssetSize} 字节）");
            }

            var actualSha256 = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
            if (!string.IsNullOrEmpty(release.Sha256) &&
                !string.Equals(actualSha256, release.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("更新包 SHA-256 校验失败，已丢弃文件");
            }

            File.Move(partPath, zipPath, overwrite: true);
            progress?.Report(new UpdateDownloadProgress(downloaded, totalBytes > 0 ? totalBytes : downloaded));
        }
        catch
        {
            TryDeleteFile(partPath);
            throw;
        }
    }

    private async Task<HttpResponseMessage> SendFollowingHttpsRedirectsAsync(
        string initialUrl,
        CancellationToken cancellationToken)
    {
        var current = ValidateDownloadUri(initialUrl);
        for (var hop = 0; hop <= MaxRedirects; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            request.Headers.UserAgent.ParseAdd("MoliSync-Desktop-Updater");

            var response = await _http
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            if (IsRedirect(response.StatusCode) && response.Headers.Location is { } location)
            {
                var next = location.IsAbsoluteUri ? location : new Uri(current, location);
                response.Dispose();
                if (!string.Equals(next.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException("更新下载拒绝降级到非 HTTPS 链接");
                }
                current = next;
                continue;
            }

            if (!response.IsSuccessStatusCode)
            {
                var code = (int)response.StatusCode;
                response.Dispose();
                throw new HttpRequestException($"下载更新失败（HTTP {code}）");
            }

            return response;
        }

        throw new InvalidOperationException("更新下载重定向次数过多");
    }

    internal static void ExtractToStaging(string zipPath, string stagingDir, string version)
    {
        stagingDir = NormalizeDirectory(stagingDir);
        var tempExtract = stagingDir + ".tmp";
        TryDeleteDirectory(tempExtract);
        Directory.CreateDirectory(tempExtract);

        try
        {
            var fullRoot = Path.GetFullPath(tempExtract);
            var rootPrefix = Path.EndsInDirectorySeparator(fullRoot)
                ? fullRoot
                : fullRoot + Path.DirectorySeparatorChar;

            using (var archive = ZipFile.OpenRead(zipPath))
            {
                foreach (var entry in archive.Entries)
                {
                    var normalized = entry.FullName.Replace('/', Path.DirectorySeparatorChar);
                    var destination = Path.GetFullPath(Path.Combine(fullRoot, normalized));
                    if (!destination.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidDataException($"更新包包含非法路径：{entry.FullName}");
                    }

                    if (string.IsNullOrEmpty(entry.Name))
                    {
                        Directory.CreateDirectory(destination);
                        continue;
                    }

                    var parent = Path.GetDirectoryName(destination);
                    if (!string.IsNullOrEmpty(parent))
                    {
                        Directory.CreateDirectory(parent);
                    }
                    entry.ExtractToFile(destination, overwrite: true);
                }
            }

            // Support both flat archives and archives with a single wrapper folder.
            var payloadRoot = fullRoot;
            if (!File.Exists(Path.Combine(payloadRoot, ExecutableName)))
            {
                var subDirs = Directory.GetDirectories(payloadRoot);
                if (subDirs.Length == 1 && File.Exists(Path.Combine(subDirs[0], ExecutableName)))
                {
                    payloadRoot = subDirs[0];
                }
                else
                {
                    throw new InvalidDataException($"更新包中未找到 {ExecutableName}");
                }
            }

            TryDeleteDirectory(stagingDir);
            if (string.Equals(payloadRoot, fullRoot, StringComparison.OrdinalIgnoreCase))
            {
                Directory.Move(fullRoot, stagingDir);
            }
            else
            {
                Directory.Move(payloadRoot, stagingDir);
                TryDeleteDirectory(fullRoot);
            }

            File.WriteAllText(Path.Combine(stagingDir, ReadyMarkerFile), version, Encoding.UTF8);
        }
        catch
        {
            TryDeleteDirectory(tempExtract);
            TryDeleteDirectory(stagingDir);
            throw;
        }
    }

    internal static bool IsAlreadyStaged(string stagingDir, string expectedVersion)
    {
        try
        {
            var marker = Path.Combine(stagingDir, ReadyMarkerFile);
            var exe = Path.Combine(stagingDir, ExecutableName);
            if (!File.Exists(marker) || !File.Exists(exe))
            {
                return false;
            }
            var stagedVersion = File.ReadAllText(marker, Encoding.UTF8).Trim();
            return string.Equals(stagedVersion, expectedVersion, StringComparison.Ordinal);
        }
        catch (IOException)
        {
            return false;
        }
    }

    internal static Uri ValidateDownloadUri(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("更新包地址必须是有效的 https:// 链接");
        }
        if (!AllowedDownloadHosts.Contains(uri.Host))
        {
            throw new InvalidOperationException($"不受信任的更新下载域名：{uri.Host}");
        }
        return uri;
    }

    private static bool VerifyExistingArchive(string zipPath, UpdateRelease release)
    {
        try
        {
            var info = new FileInfo(zipPath);
            if (!info.Exists || info.Length == 0)
            {
                return false;
            }
            if (release.AssetSize > 0 && info.Length != release.AssetSize)
            {
                return false;
            }
            if (!string.IsNullOrEmpty(release.Sha256))
            {
                using var stream = File.OpenRead(zipPath);
                var digest = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
                if (!string.Equals(digest, release.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static bool CanWriteDirectory(string directory)
    {
        try
        {
            var probe = Path.Combine(directory, $".molisync-write-probe-{Guid.NewGuid():N}");
            using (File.Create(probe))
            {
            }
            File.Delete(probe);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static string AllocateOldDirectory(string appDir)
    {
        var primary = Path.Combine(appDir, OldFolderName);
        if (!Directory.Exists(primary))
        {
            return primary;
        }
        TryDeleteDirectory(primary);
        if (!Directory.Exists(primary))
        {
            return primary;
        }
        return Path.Combine(appDir, $"{OldFolderName}-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}");
    }

    private static int CleanupOldDirectories(string appDir)
    {
        var remaining = 0;
        if (!Directory.Exists(appDir))
        {
            return 0;
        }
        foreach (var entry in Directory.EnumerateDirectories(appDir, OldFolderName + "*"))
        {
            TryDeleteDirectory(entry);
            if (Directory.Exists(entry))
            {
                remaining++;
            }
        }
        return remaining;
    }

    private static async Task WaitForProcessExitAsync(int pid, TimeSpan timeout)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            using var cts = new CancellationTokenSource(timeout);
            await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        catch
        {
            // Process already exited or cannot be inspected.
        }
    }

    private static string NormalizeDirectory(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static bool IsRedirect(HttpStatusCode status) => status is
        HttpStatusCode.MovedPermanently or
        HttpStatusCode.Found or
        HttpStatusCode.SeeOther or
        HttpStatusCode.TemporaryRedirect or
        HttpStatusCode.PermanentRedirect;

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best effort.
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
            // Best effort.
        }
    }
}
