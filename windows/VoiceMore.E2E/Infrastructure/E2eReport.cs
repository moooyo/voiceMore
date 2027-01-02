using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace VoiceMore.E2E.Infrastructure;

public sealed record E2eCaseResult(
    string Suite,
    string Name,
    bool Passed,
    long DurationMs,
    string? Details = null,
    string? Error = null);

public sealed record E2eRunReport(
    DateTimeOffset StartedAtUtc,
    DateTimeOffset FinishedAtUtc,
    long TotalDurationMs,
    int TotalCases,
    int PassedCases,
    int FailedCases,
    string AppExePath,
    IReadOnlyList<E2eCaseResult> Cases)
{
    public bool AllPassed => FailedCases == 0 && TotalCases > 0;
}

public sealed class E2eAssertionsException : Exception
{
    public E2eAssertionsException(string message) : base(message) { }
}

public static class E2eAssert
{
    public static void True(bool condition, string message)
    {
        if (!condition)
        {
            throw new E2eAssertionsException(message);
        }
    }

    public static void False(bool condition, string message)
    {
        if (condition)
        {
            throw new E2eAssertionsException(message);
        }
    }

    public static void Equal<T>(T expected, T actual, string label)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            throw new E2eAssertionsException($"{label}: expected '{expected}', got '{actual}'.");
        }
    }

    public static void Contains(string haystack, string needle, string label)
    {
        if (haystack is null || !haystack.Contains(needle, StringComparison.Ordinal))
        {
            throw new E2eAssertionsException($"{label}: expected text containing '{needle}', got '{haystack ?? "<null>"}'.");
        }
    }

    public static void DoesNotContain(string haystack, string needle, string label)
    {
        if (haystack is not null && haystack.Contains(needle, StringComparison.Ordinal))
        {
            throw new E2eAssertionsException($"{label}: expected text NOT containing '{needle}', got '{haystack}'.");
        }
    }
}

public sealed class E2eReporter
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly DateTimeOffset _startedAtUtc = DateTimeOffset.UtcNow;
    private readonly Stopwatch _totalWatch = Stopwatch.StartNew();
    private readonly List<E2eCaseResult> _results = [];

    public string AppExePath { get; }

    public E2eReporter(string appExePath)
    {
        AppExePath = appExePath;
    }

    public async Task<bool> RunCaseAsync(string suite, string name, Func<Task<string?>> body)
    {
        Stopwatch sw = Stopwatch.StartNew();
        Console.WriteLine($"[RUN ] {suite} :: {name}");
        try
        {
            string? details = await body().ConfigureAwait(false);
            sw.Stop();
            E2eCaseResult res = new(suite, name, Passed: true, sw.ElapsedMilliseconds, details, Error: null);
            _results.Add(res);
            string suffix = string.IsNullOrWhiteSpace(details) ? string.Empty : $" -- {details}";
            Console.WriteLine($"[PASS] {suite} :: {name} ({sw.ElapsedMilliseconds} ms){suffix}");
            return true;
        }
        catch (Exception ex)
        {
            sw.Stop();
            string err = ex is E2eAssertionsException ? ex.Message : $"{ex.GetType().Name}: {ex.Message}";
            E2eCaseResult res = new(suite, name, Passed: false, sw.ElapsedMilliseconds, Details: null, Error: err);
            _results.Add(res);
            Console.WriteLine($"[FAIL] {suite} :: {name} ({sw.ElapsedMilliseconds} ms) -- {err}");
            return false;
        }
    }

    public Task<bool> RunCaseAsync(string suite, string name, Func<Task> body) =>
        RunCaseAsync(suite, name, async () =>
        {
            await body().ConfigureAwait(false);
            return null;
        });

    public E2eRunReport BuildReport()
    {
        _totalWatch.Stop();
        int passed = _results.Count(static r => r.Passed);
        int failed = _results.Count - passed;
        return new E2eRunReport(
            StartedAtUtc: _startedAtUtc,
            FinishedAtUtc: DateTimeOffset.UtcNow,
            TotalDurationMs: _totalWatch.ElapsedMilliseconds,
            TotalCases: _results.Count,
            PassedCases: passed,
            FailedCases: failed,
            AppExePath: AppExePath,
            Cases: _results.ToArray());
    }

    public static string SerializeJson(E2eRunReport report) =>
        JsonSerializer.Serialize(report, JsonOptions);
}
