using System.Text;
using VoiceMore.Core.Models;
using VoiceMore.E2E.Infrastructure;
using VoiceMore.E2E.Suites;
using VoiceMore.Platform.NativeDsp;

namespace VoiceMore.E2E;

/// <summary>
/// Real foreground desktop E2E automation runner for Voice More Windows.
/// Protects user data (isolated temp --data-dir), user clipboard (ClipboardGuard),
/// modifier state (InputDriver.ReleaseAllModifiersSafe), and desktop cleanliness (window/process teardown).
/// </summary>
public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;

        string suiteFilter = GetOptionValue(args, "--suite") ?? "all";
        string? explicitAppExe = GetOptionValue(args, "--app-exe");
        string? jsonOutPath = GetOptionValue(args, "--json-out");
        bool printJsonToStdout = HasFlag(args, "--json");

        if (HasFlag(args, "--verify-vad"))
        {
            return VerifySyntheticAudioAgainstSileroVad();
        }

        string appExePath = ResolveAppExePath(explicitAppExe);
        Console.WriteLine($"Voice More Real Foreground E2E Suite");
        Console.WriteLine($"Target executable: {appExePath}");
        Console.WriteLine($"Suite selection  : {suiteFilter}");
        Console.WriteLine();

        E2eReporter reporter = new(appExePath);

        using (new ClipboardGuard())
        using (UiaDriver uia = new())
        {
            try
            {
                if (ShouldRun(suiteFilter, "1", "onboarding"))
                {
                    await Suite1OnboardingAndSingleInstance.RunAsync(reporter, uia, appExePath).ConfigureAwait(false);
                }

                if (ShouldRun(suiteFilter, "2", "mainwindow"))
                {
                    await Suite2MainWindowAndSettings.RunAsync(reporter, uia, appExePath).ConfigureAwait(false);
                }

                if (ShouldRun(suiteFilter, "3", "dictation"))
                {
                    await Suite3RealDictationAndVoiceBar.RunAsync(reporter, uia, appExePath).ConfigureAwait(false);
                }
            }
            finally
            {
                InputDriver.ReleaseAllModifiersSafe();
            }
        }

        E2eRunReport report = reporter.BuildReport();
        string reportJson = E2eReporter.SerializeJson(report);

        if (!string.IsNullOrWhiteSpace(jsonOutPath))
        {
            string fullOut = Path.GetFullPath(jsonOutPath);
            string? dir = Path.GetDirectoryName(fullOut);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            File.WriteAllText(fullOut, reportJson, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            Console.WriteLine($"JSON report written to: {fullOut}");
        }

        Console.WriteLine();
        Console.WriteLine($"=== E2E SUMMARY: {report.PassedCases}/{report.TotalCases} passed, {report.FailedCases} failed ({report.TotalDurationMs} ms) ===");

        if (printJsonToStdout)
        {
            Console.WriteLine(reportJson);
        }

        return report.AllPassed ? 0 : 1;
    }

    private static bool ShouldRun(string filter, string num, string alias) =>
        string.Equals(filter, "all", StringComparison.OrdinalIgnoreCase)
        || string.Equals(filter, num, StringComparison.OrdinalIgnoreCase)
        || string.Equals(filter, alias, StringComparison.OrdinalIgnoreCase);

    private static string ResolveAppExePath(string? explicitPath)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            string full = Path.GetFullPath(explicitPath);
            if (!File.Exists(full))
            {
                throw new FileNotFoundException($"Specified VoiceMore.App.exe not found: '{full}'.", full);
            }

            return full;
        }

        // Probe upward from AppContext.BaseDirectory to find windows\VoiceMore.App\bin\x64\{Debug|Release}\...
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null)
        {
            string candidateDebug = Path.Combine(dir.FullName, "VoiceMore.App", "bin", "x64", "Debug", "net10.0-windows10.0.26100.0", "win-x64", "VoiceMore.App.exe");
            string candidateRelease = Path.Combine(dir.FullName, "VoiceMore.App", "bin", "x64", "Release", "net10.0-windows10.0.26100.0", "win-x64", "VoiceMore.App.exe");

            if (File.Exists(candidateDebug) && File.Exists(candidateRelease))
            {
                return File.GetLastWriteTimeUtc(candidateDebug) >= File.GetLastWriteTimeUtc(candidateRelease)
                    ? candidateDebug
                    : candidateRelease;
            }

            if (File.Exists(candidateDebug)) return candidateDebug;
            if (File.Exists(candidateRelease)) return candidateRelease;

            dir = dir.Parent;
        }

        throw new FileNotFoundException("Could not auto-locate VoiceMore.App.exe. Build VoiceMore.App first or pass --app-exe <path>.");
    }

    private static int VerifySyntheticAudioAgainstSileroVad()
    {
        using NativeDspEngine dsp = new(autoLoadModels: true);
        Console.WriteLine($"NativeDSP SileroVAD={dsp.IsVadLoaded}");
        if (!dsp.IsVadLoaded)
        {
            Console.WriteLine("SileroVAD model not loaded.");
            return 2;
        }

        // Reproduce the exact formant speech generator used in SyntheticSpeechAudioRecorder to verify SileroVAD probs.
        float[] speech = GenerateProbeSpeech(16_000 * 2);
        using IVadSession vad = dsp.CreateVadSession();
        int totalFrames = speech.Length / 512;
        int speechFrames = 0;
        float maxProb = 0f;
        float sumProb = 0f;
        for (int i = 0; i < totalFrames; i++)
        {
            float p = vad.FeedFrame(speech.AsSpan(i * 512, 512));
            if (p >= 0.50f) speechFrames++;
            if (p > maxProb) maxProb = p;
            sumProb += p;
            if (i < 30) Console.Write($"{i}:{p:F2} ");
        }
        Console.WriteLine();

        Console.WriteLine($"Probe frames={totalFrames}, speechFrames(>=0.50)={speechFrames}, avgProb={sumProb / totalFrames:F3}, maxProb={maxProb:F3}");
        return speechFrames >= 10 ? 0 : 1;
    }

    private static float[] GenerateProbeSpeech(int totalSamples)
    {
        (double F1, double F2, double F3, double B1, double B2, double B3)[] vowels =
        [
            (730.0, 1090.0, 2440.0, 80.0, 95.0, 140.0),
            (530.0, 1840.0, 2480.0, 70.0, 100.0, 140.0),
            (570.0, 840.0, 2410.0, 75.0, 90.0, 130.0),
            (300.0, 2290.0, 3010.0, 60.0, 110.0, 160.0),
            (440.0, 1020.0, 2240.0, 70.0, 90.0, 130.0),
        ];

        float[] output = new float[totalSamples];
        double f1y1 = 0, f1y2 = 0, f2y1 = 0, f2y2 = 0, f3y1 = 0, f3y2 = 0;
        double prevGlottal = 0, glottalPhase = 0;
        uint rng = 0x564D_1234u;

        for (int n = 0; n < totalSamples; n++)
        {
            double t = n / 16000.0;
            double sp = t / 0.13;
            int sNum = (int)Math.Floor(sp);
            int vIdx = sNum % vowels.Length;
            int nvIdx = (vIdx + 2) % vowels.Length;
            double frac = sp - sNum;
            double glide = 0.5 - 0.5 * Math.Cos(Math.PI * Math.Clamp(frac, 0.0, 1.0));
            var v0 = vowels[vIdx];
            var v1 = vowels[nvIdx];
            double f1 = v0.F1 + (v1.F1 - v0.F1) * glide;
            double f2 = v0.F2 + (v1.F2 - v0.F2) * glide;
            double f3 = v0.F3 + (v1.F3 - v0.F3) * glide;
            double b1 = v0.B1 + (v1.B1 - v0.B1) * glide;
            double b2 = v0.B2 + (v1.B2 - v0.B2) * glide;
            double b3 = v0.B3 + (v1.B3 - v0.B3) * glide;

            double f0 = 158.0 + 34.0 * Math.Sin(2.0 * Math.PI * 3.1 * t) + 14.0 * Math.Sin(2.0 * Math.PI * 6.7 * t);
            glottalPhase += f0 / 16000.0;
            if (glottalPhase >= 1.0) glottalPhase -= 1.0;

            double g = glottalPhase < 0.40
                ? 0.5 * (1.0 - Math.Cos(Math.PI * (glottalPhase / 0.40)))
                : (glottalPhase < 0.56 ? Math.Cos(0.5 * Math.PI * ((glottalPhase - 0.40) / 0.16)) : 0.0);

            double dg = g - prevGlottal;
            prevGlottal = g;
            rng ^= rng << 13; rng ^= rng >> 17; rng ^= rng << 5;
            double white = (rng & 0xFFFFu) / 32768.0 - 1.0;
            double ex = (frac < 0.08 ? 0.35 : 1.0) * dg + (frac < 0.12 ? 0.18 : 0.03) * white;

            double y1 = Res(ex, f1, b1, ref f1y1, ref f1y2);
            double y2 = Res(ex, f2, b2, ref f2y1, ref f2y2);
            double y3 = Res(ex, f3, b3, ref f3y1, ref f3y2);
            double env = 0.20 + 0.80 * Math.Pow(Math.Sin(Math.PI * Math.Clamp(frac, 0.0, 1.0)), 0.65);
            output[n] = (float)((0.55 * y1 + 0.32 * y2 + 0.13 * y3) * env);
        }

        float maxAbs = output.Max(MathF.Abs);
        if (maxAbs > 1e-6f)
        {
            float gain = 0.42f / maxAbs;
            for (int i = 0; i < output.Length; i++) output[i] *= gain;
        }

        return output;

        static double Res(double x, double f, double bw, ref double y1, ref double y2)
        {
            double r = Math.Exp(-Math.PI * bw / 16000.0);
            double c = -(r * r);
            double b = 2.0 * r * Math.Cos(2.0 * Math.PI * f / 16000.0);
            double a = 1.0 - b - c;
            double y = a * x + b * y1 + c * y2;
            y2 = y1;
            y1 = y;
            return y;
        }
    }

    private static bool HasFlag(string[] args, string flag) =>
        args.Any(a => string.Equals(a, flag, StringComparison.OrdinalIgnoreCase));

    private static string? GetOptionValue(string[] args, string name)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
            {
                return args[i + 1];
            }
        }

        return null;
    }
}
