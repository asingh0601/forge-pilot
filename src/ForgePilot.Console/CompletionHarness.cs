using System.Diagnostics;
using ForgePilot.Services.Completions;

namespace ForgePilot.Console;

/// <summary>
/// Exercises the inline-completion path from the command line.
///
/// The point is latency. A completion that arrives after the user has typed
/// past it is worse than no completion, so the round trip has to be measured
/// before wiring anything into the editor — and it cannot be measured from
/// inside the editor, where the debounce and the cache hide the real number.
///
/// Usage:
///   ForgePilot.Console --complete &lt;file&gt; &lt;line&gt; &lt;column&gt; [runs]
/// Line and column are 1-based, matching what an editor shows.
/// </summary>
internal static class CompletionHarness
{
    public static async Task<int> RunAsync(string[] args)
    {
        if (args.Length < 3)
        {
            System.Console.Error.WriteLine(
                "usage: ForgePilot.Console --complete <file> <line> <column> [runs]");
            return 2;
        }

        var path = Path.GetFullPath(args[0]);
        if (!File.Exists(path))
        {
            System.Console.Error.WriteLine($"File not found: {path}");
            return 2;
        }

        if (!int.TryParse(args[1], out var line) || !int.TryParse(args[2], out var column))
        {
            System.Console.Error.WriteLine("Line and column must be integers (1-based).");
            return 2;
        }

        var runs = args.Length > 3 && int.TryParse(args[3], out var r) ? Math.Max(1, r) : 3;

        var text = File.ReadAllText(path);
        var offset = ToOffset(text, line, column);
        var context = CompletionContext.FromDocument(text, offset, path, GuessLanguage(path));

        // --no-warm turns the warm-up off, which is the only way to see the
        // cold-start cost the extension used to pay on every request.
        var warm = !args.Contains("--no-warm", StringComparer.OrdinalIgnoreCase);

        var options = new CompletionOptions { Enabled = true };
        using var provider = new ClaudeCliCompletionProvider(
            new ForgePilot.Services.Configuration.ForgePilotOptions
            {
                WorkingDirectory = Path.GetDirectoryName(path) ?? Environment.CurrentDirectory,
            },
            options);

        System.Console.WriteLine($"file    : {path}");
        System.Console.WriteLine($"caret   : line {line}, col {column} (offset {offset})");
        System.Console.WriteLine($"model   : {options.Model}");
        System.Console.WriteLine($"context : {context.Prefix.Length} chars before, {context.Suffix.Length} after");
        System.Console.WriteLine($"timeout : {options.TimeoutSeconds}s per request");
        System.Console.WriteLine($"warm-up : {(warm ? "on" : "off (--no-warm)")}");
        System.Console.WriteLine();

        if (warm)
        {
            var warmUp = Stopwatch.StartNew();
            System.Console.Write("warming the CLI... ");
            await provider.WarmUpAsync(CancellationToken.None);
            System.Console.WriteLine($"{warmUp.Elapsed.TotalMilliseconds:N0} ms");
            System.Console.WriteLine();
        }

        var timings = new List<double>();
        CompletionResult last = default;

        for (var i = 1; i <= runs; i++)
        {
            // Deliberately calls the provider directly, not the caching wrapper:
            // a cache hit would report ~0ms and tell us nothing about the CLI.
            //
            // Run 1 also pays for starting the CLI process, so it is reported
            // separately below rather than folded into the median — it is a
            // once-per-session cost, not a per-completion one.
            var sw = Stopwatch.StartNew();
            last = await provider.CompleteAsync(context, CancellationToken.None);
            sw.Stop();

            timings.Add(sw.Elapsed.TotalMilliseconds);

            // The status matters as much as the time. Reporting an empty answer
            // as "<no suggestion>" is what hid the real problem: a request that
            // ran out of budget looked identical to the model declining.
            var detail = last.Status switch
            {
                CompletionStatus.Suggested => $"{last.Text!.Length} chars",
                CompletionStatus.Declined => "declined - the model had nothing to add",
                CompletionStatus.TimedOut => $"TIMED OUT after {options.TimeoutSeconds}s",
                CompletionStatus.Failed => "FAILED - the CLI errored or exited",
                CompletionStatus.Busy => "busy - a request was already in flight",
                _ => last.Status.ToString().ToLowerInvariant(),
            };

            System.Console.WriteLine(
                $"run {i}: {sw.Elapsed.TotalMilliseconds,7:N0} ms  {detail}");
        }

        var startup = timings[0];
        var steady = timings.Count > 1 ? timings.GetRange(1, timings.Count - 1) : timings;
        steady.Sort();
        var median = steady[steady.Count / 2];

        System.Console.WriteLine();
        System.Console.WriteLine($"startup : {startup:N0} ms   (run 1{(warm ? ", already warmed above" : " — spawns the CLI and pays session set-up")})");
        System.Console.WriteLine($"median  : {median:N0} ms   (steady state, excluding run 1)");
        System.Console.WriteLine($"min/max : {steady[0]:N0} / {steady[steady.Count - 1]:N0} ms");
        System.Console.WriteLine();
        System.Console.WriteLine(
            "Expect a wide spread. Completion latency through the CLI has been measured");
        System.Console.WriteLine(
            "between 1.9s and over 30s for identical work, and it is not governed by");
        System.Console.WriteLine(
            "prompt size, turn count or warm-up depth. Re-run before reading anything");
        System.Console.WriteLine("into a single slow result.");

        if (last.HasText)
        {
            System.Console.WriteLine();
            System.Console.WriteLine("--- suggestion ---");
            System.Console.WriteLine(last.Text);
            System.Console.WriteLine("------------------");
        }

        // The gate is on the outcome, not the clock.
        //
        // This asserted a 500ms median once, which was never reachable through
        // the CLI, so it failed on every run and told nobody anything. The
        // obvious repair was a bigger number, and that is the same mistake:
        // measured over three separate probes a single completion ranges from
        // 1.9s to past 30s, with the same trivial priming turn taking 3.9s,
        // 7.9s and 10.7s on different runs. Nothing in this extension controls
        // that spread - not prompt size, not how many turns the process has
        // served, not how deeply it was primed. A latency threshold would
        // therefore be measuring the service, not this code, and would fail
        // often enough to be ignored.
        //
        // So the check is whether a completion came back at all, and the timing
        // is printed for a human to read.
        if (last.Status is CompletionStatus.TimedOut or CompletionStatus.Failed)
        {
            System.Console.Error.WriteLine($"FAIL: last run ended as {last.Status}.");
            return 1;
        }

        return 0;
    }

    /// <summary>Converts a 1-based line/column to a character offset.</summary>
    private static int ToOffset(string text, int line, int column)
    {
        var offset = 0;
        var currentLine = 1;

        while (currentLine < line && offset < text.Length)
        {
            var next = text.IndexOf('\n', offset);
            if (next < 0) break;
            offset = next + 1;
            currentLine++;
        }

        return Math.Min(offset + Math.Max(0, column - 1), text.Length);
    }

    private static string GuessLanguage(string path) =>
        Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".cs" => "CSharp",
            ".ts" or ".tsx" => "TypeScript",
            ".js" or ".jsx" => "JavaScript",
            ".py" => "Python",
            ".xaml" or ".xml" => "XML",
            ".json" => "JSON",
            ".sql" => "SQL",
            _ => "code",
        };
}
