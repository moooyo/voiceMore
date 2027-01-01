using VoiceMore.Core.Models;
using VoiceMore.Platform.Audio;
using VoiceMore.Platform.Context;
using VoiceMore.Platform.Injection;
using VoiceMore.Platform.Input;
using VoiceMore.Platform.SystemServices;
using Xunit;

namespace VoiceMore.Platform.Tests;

/// <summary>
/// Strictly passive, read-only Windows integration tests that never create visible windows,
/// steal focus, synthesize keyboard/mouse input, touch the clipboard, or play sound.
/// </summary>
public sealed class ReadOnlySystemTests
{
    [Fact]
    public async Task WasapiDeviceManager_ListInputDevices_AndPassiveChecks_SucceedWithoutActivatingCapture()
    {
        using WasapiDeviceManager manager = new();

        IReadOnlyList<AudioInputDevice> devices = manager.ListInputDevices();
        IReadOnlyList<AudioDeviceInfo> infos = manager.GetInputDeviceInfos();

        Assert.NotNull(devices);
        Assert.Equal(infos.Count, devices.Count);

        int defaultCount = 0;
        foreach (AudioInputDevice device in devices)
        {
            Assert.False(string.IsNullOrWhiteSpace(device.Uid));
            Assert.False(string.IsNullOrWhiteSpace(device.Name));
            if (device.IsDefault)
            {
                defaultCount++;
            }
        }

        Assert.True(defaultCount <= 1);

        AudioInputDevice? defaultDevice = manager.GetDefaultInputDevice();
        if (defaultCount == 1)
        {
            Assert.NotNull(defaultDevice);
            Assert.True(defaultDevice.IsDefault);
        }

        // Passive output & session queries must succeed cleanly without touching audio hardware.
        _ = manager.IsDefaultOutputSpeaker();
        _ = manager.IsSystemAudioPlaying();
        _ = manager.ShouldEngageSpeakerEchoCancellation();

        // StartObserving on a ThreadPool thread (no pre-existing COM apartment) must succeed cleanly.
        await Task.Run(() =>
        {
            manager.StartObserving();
            manager.StopObserving();
        });

        // Pure classification rules sanity check.
        Assert.False(WasapiDeviceManager.IsSpeakerOutput(EndpointFormFactor.Headphones, "HDAUDIO", "Headphones"));
        Assert.False(WasapiDeviceManager.IsSpeakerOutput(EndpointFormFactor.Speakers, "BTHENUM", "Bluetooth Audio"));
        Assert.False(WasapiDeviceManager.IsSpeakerOutput(EndpointFormFactor.Speakers, "USB", "AirPods Pro"));
        Assert.False(WasapiDeviceManager.IsSpeakerOutput(EndpointFormFactor.Speakers, "USB", "蓝牙耳机"));
        Assert.True(WasapiDeviceManager.IsSpeakerOutput(EndpointFormFactor.Speakers, "HDAUDIO", "Realtek High Definition Audio"));
    }

    [Fact]
    public void AltGrLayoutDetector_IsAltGrLayout_IsDeterministicAndReadOnly()
    {
        nint hkl = AltGrLayoutDetector.GetActiveKeyboardLayout();
        Assert.NotEqual(nint.Zero, hkl);

        bool first = AltGrLayoutDetector.IsAltGrLayout();
        bool second = AltGrLayoutDetector.IsAltGrLayout(hkl);
        Assert.Equal(first, second);

        _ = AltGrLayoutDetector.HasAnyInstalledAltGrLayout();
    }

    [Fact]
    public void TsfRegistrationManager_QueryStatus_ReturnsDefinedState()
    {
        TsfRegistrationManager manager = new();
        ImeRegistrationState status = manager.QueryStatus();

        Assert.True(Enum.IsDefined(status));

        // Pure path sanitization checks.
        Assert.Equal("1.0.0", TsfRegistrationManager.SanitizeVersionFolder(null));
        Assert.Equal("1.0.0", TsfRegistrationManager.SanitizeVersionFolder("   "));
        Assert.Equal("1.2.3", TsfRegistrationManager.SanitizeVersionFolder("1.2.3"));
        string traversal = TsfRegistrationManager.SanitizeVersionFolder(@"..\..\evil/dir");
        Assert.DoesNotContain("..", traversal, StringComparison.Ordinal);
        Assert.DoesNotContain('\\', traversal);
        Assert.DoesNotContain('/', traversal);
    }

    [Fact]
    public void WindowsSystemServices_ElevationAndMicrophonePermission_AreReadOnlyAndConsistent()
    {
        bool staticElevated = WindowsSystemServices.IsCurrentProcessElevated();
        bool staticMicGranted = WindowsSystemServices.IsMicrophonePermissionGranted();

        // startPowerMonitor: false avoids creating even a hidden message window during read-only tests.
        using WindowsSystemServices services = new(startPowerMonitor: false);

        Assert.Equal(staticElevated, services.IsProcessElevated());
        Assert.Equal(staticMicGranted, services.HasMicrophonePermission());

        // Read-only startup inspection (never writes to Registry).
        _ = services.GetLaunchAtLoginEnabled();

        // Pure microphone consent evaluator truth table.
        Assert.True(WindowsSystemServices.EvaluateMicrophoneConsent("Allow", "Allow", "Allow", "Allow", "Allow"));
        Assert.True(WindowsSystemServices.EvaluateMicrophoneConsent(null, null, null, null, null));
        Assert.False(WindowsSystemServices.EvaluateMicrophoneConsent("Deny", "Allow", "Allow", "Allow", null));
        Assert.False(WindowsSystemServices.EvaluateMicrophoneConsent("Allow", "Deny", "Allow", "Allow", null));
        Assert.False(WindowsSystemServices.EvaluateMicrophoneConsent("Allow", "Allow", "Deny", "Allow", null));
        Assert.False(WindowsSystemServices.EvaluateMicrophoneConsent("Allow", "Allow", "Allow", "Deny", null));
        Assert.False(WindowsSystemServices.EvaluateMicrophoneConsent("Allow", "Allow", "Allow", "Allow", "Deny"));
    }

    [Fact]
    public async Task UiaContextCapture_ListRunningApps_AndMtaTimeoutProbe_SucceedPassively()
    {
        using UiaContextCapture capture = new(enableClipboardSelectionFallback: false);

        IReadOnlyList<RunningAppInfo> apps = capture.ListRunningApps();
        Assert.NotNull(apps);

        HashSet<string> seenBundles = new(StringComparer.OrdinalIgnoreCase);
        foreach (RunningAppInfo app in apps)
        {
            Assert.False(string.IsNullOrWhiteSpace(app.BundleId));
            Assert.False(string.IsNullOrWhiteSpace(app.AppName));
            Assert.True(seenBundles.Add(app.BundleId), $"Duplicate running app bundle '{app.BundleId}'.");
            Assert.NotEqual("ApplicationFrameHost.exe", app.BundleId, StringComparer.OrdinalIgnoreCase);
            Assert.NotEqual("TextInputHost.exe", app.BundleId, StringComparer.OrdinalIgnoreCase);
        }

        Assert.Equal(150u, capture.ConnectionTimeoutMs);
        Assert.Equal(150u, capture.TransactionTimeoutMs);

        IReadOnlyList<RunningAppInfo> viaInterface = capture.GetRunningApps();
        Assert.NotNull(viaInterface);

        // Passively capture foreground context with selection & clipboard fallback disabled (100% read-only).
        CapturedContext ctx = await capture.CaptureActiveContextAsync(captureSelection: false);
        Assert.NotNull(ctx);
        Assert.False(string.IsNullOrWhiteSpace(ctx.AppName));
        Assert.Equal(string.Empty, ctx.SelectedText);
        if (ctx.TargetWindowHandle != 0)
        {
            Assert.True(capture.IsAutomationInitialized);
        }
    }

    [Fact]
    public async Task SingleInstanceGuard_AndAppIconExtractor_WorkNonIntrusively()
    {
        // Isolated single-instance mutex + activation event test.
        string uniqueKey = $"PlatformTest.{Environment.ProcessId}.{Guid.NewGuid():N}";
        TaskCompletionSource<bool> activated = new(TaskCreationOptions.RunContinuationsAsynchronously);

        using (SingleInstanceGuard primary = new(uniqueKey))
        {
            Assert.True(primary.IsPrimaryInstance);
            primary.ActivationRequested += () => activated.TrySetResult(true);

            using SingleInstanceGuard secondary = new(uniqueKey);
            Assert.False(secondary.IsPrimaryInstance);
            Assert.True(secondary.TrySignalExistingInstance());

            Assert.True(await activated.Task.WaitAsync(TimeSpan.FromSeconds(3)));
        }

        // Passive GDI icon extraction into RGBA PNG bytes (zero windows created).
        AppIconExtractor extractor = new();
        Assert.Null(extractor.ExtractPngBytes(@"C:\NonExistent\VoiceMore_Missing_Exe_12345.exe"));

        string? systemExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        if (File.Exists(systemExe))
        {
            byte[]? png = extractor.ExtractPngBytes(systemExe, sizePx: 32);
            Assert.NotNull(png);
            Assert.True(png.Length > 32);
            // Verify standard 8-byte PNG signature.
            Assert.Equal([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A], png[..8]);
        }
    }
}
