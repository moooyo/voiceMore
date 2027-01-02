using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.ApplicationModel.DynamicDependency;
using VoiceMore.App.Services;
using VoiceMore.App.ViewModels;
using VoiceMore.Core.Engines;
using VoiceMore.Core.Models;
using VoiceMore.Platform.Injection;
using VoiceMore.Platform.NativeDsp;
using VoiceMore.Platform.SystemServices;

namespace VoiceMore.App;

/// <summary>
/// Custom unpackaged WinUI 3 entry point supporting elevated IME registration flags,
/// headless DSP/llama.cpp benchmarking, background startup, isolated UI walkthrough runs,
/// Windows App SDK 1.8 dynamic bootstrap, and per-user single-instance activation.
/// </summary>
public static class Program
{
    private const uint WindowsAppSdkRelease18 = 0x00010008u;

    [STAThread]
    public static int Main(string[] args)
    {
        if (HasFlag(args, TsfRegistrationManager.RegisterImeArg))
        {
            TsfRegistrationManager manager = new();
            bool ok = manager.ExecuteElevatedRegister(AppContext.BaseDirectory, AppViewModel.AppVersionString);
            return ok ? 0 : 1;
        }

        if (HasFlag(args, TsfRegistrationManager.UnregisterImeArg))
        {
            TsfRegistrationManager manager = new();
            bool ok = manager.ExecuteElevatedUnregister();
            return ok ? 0 : 1;
        }

        if (HasFlag(args, "--benchmark"))
        {
            return RunHeadlessBenchmarkAsync().GetAwaiter().GetResult();
        }

        AppLaunchOptions launchOptions = ParseLaunchOptions(args);

        SingleInstanceGuard? singleInstanceGuard = null;
        if (!launchOptions.IsUiWalkthrough)
        {
            string? instanceKey = BuildDataDirInstanceKey(launchOptions.DataDirectory);
            singleInstanceGuard = new SingleInstanceGuard(instanceKey);
            if (!singleInstanceGuard.IsPrimaryInstance)
            {
                singleInstanceGuard.TrySignalExistingInstance();
                singleInstanceGuard.Dispose();
                return 0;
            }
        }

        bool isAutomatedRun = launchOptions.IsUiWalkthrough
            || launchOptions.UseSyntheticAudio
            || !string.IsNullOrWhiteSpace(launchOptions.DataDirectory);
        Bootstrap.InitializeOptions initOptions = isAutomatedRun
            ? Bootstrap.InitializeOptions.None
            : Bootstrap.InitializeOptions.OnNoMatch_ShowUI;

        bool bootstrapped = Bootstrap.TryInitialize(
            WindowsAppSdkRelease18,
            string.Empty,
            new PackageVersion(),
            initOptions,
            out int bootstrapHr);

        if (!bootstrapped)
        {
            singleInstanceGuard?.Dispose();
            return bootstrapHr != 0 ? bootstrapHr : -1;
        }

        try
        {
            WinRT.ComWrappersSupport.InitializeComWrappers();

            int exitCode = 0;
            Application.Start(callbackParams =>
            {
                DispatcherQueueSynchronizationContext context = new(DispatcherQueue.GetForCurrentThread());
                SynchronizationContext.SetSynchronizationContext(context);
                App app = new(launchOptions, singleInstanceGuard);
                app.WalkthroughCompleted += code => exitCode = code;
            });

            return launchOptions.IsUiWalkthrough ? exitCode : 0;
        }
        finally
        {
            Bootstrap.Shutdown();
        }
    }

    private static AppLaunchOptions ParseLaunchOptions(string[] args)
    {
        bool startInBackground = HasFlag(args, "--background");
        bool isUiWalkthrough = HasFlag(args, "--ui-walkthrough");
        bool useSyntheticAudio = HasFlag(args, "--e2e-synthetic-audio");
        string? walkthroughOut = GetOptionValue(args, "--out") ?? GetOptionValue(args, "--walkthrough-out");
        string? walkthroughScenario = GetOptionValue(args, "--scenario") ?? GetOptionValue(args, "--walkthrough-scenario");
        string? rawDataDir = GetOptionValue(args, "--data-dir");
        string? dataDirectory = string.IsNullOrWhiteSpace(rawDataDir) ? null : Path.GetFullPath(rawDataDir);

        return new AppLaunchOptions
        {
            StartInBackground = startInBackground,
            IsUiWalkthrough = isUiWalkthrough,
            WalkthroughOutputDirectory = walkthroughOut,
            WalkthroughScenario = walkthroughScenario,
            DataDirectory = dataDirectory,
            UseSyntheticAudio = useSyntheticAudio,
        };
    }

    private static string? BuildDataDirInstanceKey(string? dataDirectory)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory))
        {
            return null;
        }

        string normalized = Path.GetFullPath(dataDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .ToUpperInvariant();
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return $"DataDir_{Convert.ToHexString(hash)[..24]}";
    }

    private static bool HasFlag(string[] args, string flag)
    {
        foreach (string arg in args)
        {
            if (string.Equals(arg, flag, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string? GetOptionValue(string[] args, string optionName)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], optionName, StringComparison.OrdinalIgnoreCase))
            {
                return args[i + 1];
            }
        }

        return null;
    }

    private static async Task<int> RunHeadlessBenchmarkAsync()
    {
        Console.WriteLine("Voice More Windows Headless Benchmark");

        try
        {
            using NativeDspEngine dsp = new(autoLoadModels: true);
            Console.WriteLine($"NativeDSP ABI v{dsp.AbiVersion} | SileroVAD={dsp.IsVadLoaded} | DTLN128={dsp.IsDtlnLoaded} | AEC3={dsp.IsAec3Stage1Available}");

            if (dsp.IsVadLoaded)
            {
                using IVadSession vad = dsp.CreateVadSession();
                float[] frame = new float[512];
                Stopwatch sw = Stopwatch.StartNew();
                const int iterations = 100;
                float lastProb = 0f;
                for (int i = 0; i < iterations; i++)
                {
                    lastProb = vad.FeedFrame(frame);
                }

                sw.Stop();
                Console.WriteLine($"SileroVAD {iterations} frames: {sw.Elapsed.TotalMilliseconds:0.2} ms ({sw.Elapsed.TotalMilliseconds / iterations:0.3} ms/frame, prob={lastProb:0.4})");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"NativeDSP benchmark skipped: {ex.Message}");
        }

        LlamaCppClient client = new();
        LlamaHealthResult health = await client.CheckHealthAsync(LlamaCppClient.DefaultBaseUrl);
        Console.WriteLine($"llama.cpp ({LlamaCppClient.DefaultBaseUrl}): {health.State} {health.ServerVersion ?? string.Empty}".Trim());
        return 0;
    }
}
