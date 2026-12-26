using System.Diagnostics;
using System.Net.Http;
using System.Security.Cryptography;
using BitMagic.BennyBox.Core.Services;
using Microsoft.Extensions.Logging;

namespace BitMagic.BennyBox.Services;

// Downloads a release's installer (see UpdateInfo.WindowsInstaller) and runs it silently once the app
// has closed. The installer is the same Inno Setup one a manual download gets: fixed AppId, so it
// upgrades in place and keeps everything under %APPDATA%\BennyBox. Its /RELAUNCH=1 switch (see the
// [Run] section of installer/BennyBox.iss) starts the app again afterwards for "Restart now".
public sealed class UpdateInstaller
{
    public const string HttpClientName = "Updates";

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<UpdateInstaller> _logger;
    private readonly string _downloadFolder = Path.Combine(Path.GetTempPath(), "BennyBoxUpdate");

    private string? _readyInstallerPath;
    private bool _installOnExit;
    private bool _relaunchAfterInstall;

    public UpdateInstaller(IHttpClientFactory httpClientFactory, ILogger<UpdateInstaller> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    // The version whose installer is downloaded and checked, ready to run.
    public string? ReadyVersion { get; private set; }

    // Downloads (or reuses an earlier download of) the update's installer. False if the release has
    // no installer or the download failed or didn't match GitHub's checksum.
    // All of it on the thread pool: awaited from the UI thread, every await in here resumed back on it,
    // and the file writes (a non-async FileStream writes on the calling thread) and the SHA-256 of a
    // ~95MB installer then ran there too - the UI froze for the whole download.
    public Task<bool> DownloadAsync(UpdateInfo update, CancellationToken cancellationToken = default) =>
        Task.Run(() => DownloadCoreAsync(update, cancellationToken), cancellationToken);

    private async Task<bool> DownloadCoreAsync(UpdateInfo update, CancellationToken cancellationToken)
    {
        if (update.WindowsInstaller is not { } asset)
        {
            return false;
        }

        if (ReadyVersion == update.Version)
        {
            return true;
        }

        try
        {
            Directory.CreateDirectory(_downloadFolder);
            var path = Path.Combine(_downloadFolder, Path.GetFileName(asset.Name));

            if (!File.Exists(path) || !await MatchesAsync(path, asset.Sha256, cancellationToken))
            {
                // Clear out installers for older versions too, so they don't pile up in %TEMP%.
                foreach (var old in Directory.EnumerateFiles(_downloadFolder))
                {
                    TryDelete(old);
                }

                var partial = path + ".part";
                using (var client = _httpClientFactory.CreateClient(HttpClientName))
                using (var response = await client.GetAsync(asset.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken))
                {
                    response.EnsureSuccessStatusCode();
                    await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
                    await using var target = File.Create(partial);
                    await source.CopyToAsync(target, cancellationToken);
                }

                if (!await MatchesAsync(partial, asset.Sha256, cancellationToken))
                {
                    _logger.LogWarning("Downloaded installer {Name} didn't match its checksum", asset.Name);
                    TryDelete(partial);
                    return false;
                }

                File.Move(partial, path, overwrite: true);
            }

            _readyInstallerPath = path;
            ReadyVersion = update.Version;
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Couldn't download update {Version}", update.Version);
            return false;
        }
    }

    // Runs the downloaded installer when the app exits (see App's desktop.Exit handler).
    public void InstallOnExit(bool relaunch)
    {
        if (_readyInstallerPath is null)
        {
            return;
        }

        _installOnExit = true;
        _relaunchAfterInstall |= relaunch;
    }

    public void CancelInstallOnExit()
    {
        _installOnExit = false;
        _relaunchAfterInstall = false;
    }

    // Called as the process exits. /CLOSEAPPLICATIONS covers the moment between this starting the
    // installer and this process actually ending: Inno waits for (or closes) anything still holding
    // the app's files rather than failing on them.
    public void RunIfPending()
    {
        if (!_installOnExit || _readyInstallerPath is not { } path || !File.Exists(path))
        {
            return;
        }

        var arguments = "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS";
        if (_relaunchAfterInstall)
        {
            arguments += " /RELAUNCH=1";
        }

        try
        {
            Process.Start(new ProcessStartInfo(path, arguments) { UseShellExecute = true });
            _logger.LogInformation("Started installer for {Version} (relaunch {Relaunch})", ReadyVersion, _relaunchAfterInstall);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Couldn't start the installer for {Version}", ReadyVersion);
        }
    }

    private static async Task<bool> MatchesAsync(string path, string? sha256, CancellationToken cancellationToken)
    {
        if (new FileInfo(path).Length == 0)
        {
            return false;
        }

        if (sha256 is null)
        {
            return true;
        }

        await using var stream = File.OpenRead(path);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken);
        return Convert.ToHexStringLower(hash) == sha256;
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch
        {
            // A leftover file in %TEMP% is harmless.
        }
    }
}
