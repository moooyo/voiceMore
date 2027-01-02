using System.Diagnostics;
using VoiceMore.Core.Models;
using VoiceMore.Core.Storage;

namespace VoiceMore.E2E.Infrastructure;

/// <summary>
/// Manages an isolated <c>VoiceMore.App.exe --data-dir &lt;temp&gt; --e2e-synthetic-audio</c> process
/// and its temporary storage directory, guaranteeing deterministic termination and cleanup in <see cref="Dispose"/>.
/// </summary>
public sealed class AppProcessSession : IDisposable
{
    private readonly string _appExePath;
    private readonly bool _deleteDataDirOnDispose;
    private Process? _process;
    private bool _disposed;

    public string DataDirectory { get; }
    public string SettingsPath => Path.Combine(DataDirectory, "settings.json");
    public string DatabasePath => Path.Combine(DataDirectory, "voicemore.sqlite");
    public string StyleProfilePath => Path.Combine(DataDirectory, "style_profile.json");
    public string RecordingsDirectory => Path.Combine(DataDirectory, "recordings");

    public Process Process => _process ?? throw new InvalidOperationException("App process has not been started.");
    public int Pid => Process.Id;
    public bool HasExited => _process is null || _process.HasExited;

    public AppProcessSession(string appExePath, string label, bool deleteDataDirOnDispose = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appExePath);
        if (!File.Exists(appExePath))
        {
            throw new FileNotFoundException($"VoiceMore.App.exe not found at '{appExePath}'.", appExePath);
        }

        _appExePath = Path.GetFullPath(appExePath);
        _deleteDataDirOnDispose = deleteDataDirOnDispose;
        DataDirectory = Path.Combine(Path.GetTempPath(), $"VoiceMore_E2E_{label}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(DataDirectory);
    }

    public void Start(bool useSyntheticAudio = true, bool startInBackground = false)
    {
        if (_process is not null)
        {
            throw new InvalidOperationException("App process already started.");
        }

        List<string> args = ["--data-dir", DataDirectory];
        if (useSyntheticAudio)
        {
            args.Add("--e2e-synthetic-audio");
        }

        if (startInBackground)
        {
            args.Add("--background");
        }

        ProcessStartInfo psi = new(_appExePath)
        {
            WorkingDirectory = Path.GetDirectoryName(_appExePath)!,
            UseShellExecute = false,
        };
        foreach (string a in args)
        {
            psi.ArgumentList.Add(a);
        }

        _process = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to launch '{_appExePath}'.");
    }

    /// <summary>
    /// Launches a second <c>VoiceMore.App.exe --data-dir &lt;DataDirectory&gt;</c> instance to test
    /// per-data-dir single-instance activation and waits for it to exit.
    /// </summary>
    public async Task<(bool Exited, int ExitCode)> LaunchSecondaryInstanceAsync(int timeoutMs = 5000)
    {
        ProcessStartInfo psi = new(_appExePath)
        {
            WorkingDirectory = Path.GetDirectoryName(_appExePath)!,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add("--data-dir");
        psi.ArgumentList.Add(DataDirectory);

        using Process secondary = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to launch secondary VoiceMore.App.exe instance.");

        using CancellationTokenSource cts = new(timeoutMs);
        try
        {
            await secondary.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            return (true, secondary.ExitCode);
        }
        catch (OperationCanceledException)
        {
            try { secondary.Kill(entireProcessTree: true); } catch { }
            return (false, -1);
        }
    }

    public AppSettings ReadSettings()
    {
        SettingsStore store = new(SettingsPath);
        return store.Load();
    }

    public void WriteSettings(AppSettings settings)
    {
        SettingsStore store = new(SettingsPath);
        store.Save(settings);
    }

    public async Task<bool> WaitForExitAsync(int timeoutMs = 8000)
    {
        if (_process is null)
        {
            return true;
        }

        using CancellationTokenSource cts = new(timeoutMs);
        try
        {
            await _process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return _process.HasExited;
        }
    }

    public void StopGracefullyOrKill()
    {
        if (_process is null)
        {
            return;
        }

        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
                _process.WaitForExit(3000);
            }
        }
        catch
        {
            // Ignore termination race.
        }
        finally
        {
            _process.Dispose();
            _process = null;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        StopGracefullyOrKill();

        if (_deleteDataDirOnDispose && Directory.Exists(DataDirectory))
        {
            for (int attempt = 0; attempt < 8; attempt++)
            {
                try
                {
                    Directory.Delete(DataDirectory, recursive: true);
                    break;
                }
                catch
                {
                    Thread.Sleep(80);
                }
            }
        }
    }
}
