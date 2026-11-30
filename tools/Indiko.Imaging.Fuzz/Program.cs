using System.Diagnostics;
using System.Globalization;
using System.IO.MemoryMappedFiles;
using System.Security.Cryptography;
using Indiko.Imaging.Fuzz;

// Commands:
//   run      [--seconds N | --iterations N] [--seed N] [--out DIR] [--timeout-ms N]
//   replay   <file or folder>
//   minimize <file> [--out FILE]
//   seeds    <folder>
// See docs/FUZZING.md.
var command = args.Length > 0 ? args[0] : "run";
var options = Arguments.Parse(args.Skip(1).ToArray());
return command switch
{
    "run" => Supervisor.Run(options),
    "worker" => Worker.Run(options),
    "replay" => Replay.Run(options),
    "minimize" => Minimizer.Run(options),
    "seeds" => WriteSeeds(options),
    _ => Usage(),
};

static int WriteSeeds(Arguments options)
{
    var folder = options.Positional ?? "seeds";
    Directory.CreateDirectory(folder);
    var seeds = Seeds.Create(s => Console.WriteLine($"skipped {s}"));
    foreach (var (name, data) in seeds)
    {
        File.WriteAllBytes(Path.Combine(folder, name + ".bin"), data);
    }

    Console.WriteLine($"{seeds.Count} seeds, {seeds.Sum(s => s.Data.Length):N0} bytes, in {Path.GetFullPath(folder)}");
    return 0;
}

static int Usage()
{
    Console.Error.WriteLine("usage: run [--seconds N | --iterations N] [--seed N] [--out DIR] | replay <path> | minimize <file> [--out FILE] | seeds <folder>");
    return 2;
}

namespace Indiko.Imaging.Fuzz
{
    internal sealed class Arguments
    {
        public long Seconds { get; private set; }

        public long Iterations { get; private set; }

        public int Seed { get; private set; } = 1;

        public string Out { get; private set; } = "fuzz-out";

        public int TimeoutMs { get; private set; } = 10_000;

        public string? Positional { get; private set; }

        public string? OutFile { get; private set; }

        public static Arguments Parse(string[] args)
        {
            var result = new Arguments();
            for (var i = 0; i < args.Length; i++)
            {
                string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value.");
                switch (args[i])
                {
                    case "--seconds": result.Seconds = long.Parse(Next(), CultureInfo.InvariantCulture); break;
                    case "--iterations": result.Iterations = long.Parse(Next(), CultureInfo.InvariantCulture); break;
                    case "--seed": result.Seed = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                    case "--out": var o = Next(); result.Out = o; result.OutFile = o; break;
                    case "--timeout-ms": result.TimeoutMs = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                    default: result.Positional = args[i]; break;
                }
            }

            if (result.Seconds == 0 && result.Iterations == 0)
            {
                result.Seconds = 60;
            }

            return result;
        }
    }

    /// <summary>
    /// The input being run, in a file mapped into memory: when the worker dies of something it
    /// cannot catch (a stack overflow, a crash, a hang), the supervisor still finds the input.
    /// Layout: iterations done (8 bytes), input length (4 bytes), input.
    /// </summary>
    internal sealed class CurrentInput : IDisposable
    {
        private const int Header = 12;
        private readonly MemoryMappedFile _file;
        private readonly MemoryMappedViewAccessor _view;

        public CurrentInput(string path, bool create)
        {
            if (create)
            {
                using var stream = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.ReadWrite);
                stream.SetLength(Header + Mutator.MaxLength);
            }

            _file = MemoryMappedFile.CreateFromFile(new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite), null, Header + Mutator.MaxLength, MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, leaveOpen: false);
            _view = _file.CreateViewAccessor();
        }

        public long Iterations => _view.ReadInt64(0);

        public void Write(byte[] data, long iteration)
        {
            _view.Write(8, data.Length);
            _view.WriteArray(Header, data, 0, data.Length);
            _view.Write(0, iteration);
        }

        public byte[] Read()
        {
            var length = Math.Clamp(_view.ReadInt32(8), 0, Mutator.MaxLength);
            var data = new byte[length];
            _view.ReadArray(Header, data, 0, length);
            return data;
        }

        public void Dispose()
        {
            _view.Dispose();
            _file.Dispose();
        }
    }

    /// <summary>Where findings are written: one input and one report per distinct defect.</summary>
    internal static class Findings
    {
        public static string Folder(string root) => Path.Combine(root, "findings");

        public static string Save(string root, string kind, string signature, byte[] data, string report)
        {
            var folder = Folder(root);
            Directory.CreateDirectory(folder);
            var name = $"{kind}-{Hash(signature)}";
            File.WriteAllBytes(Path.Combine(folder, name + ".bin"), data);
            File.WriteAllText(Path.Combine(folder, name + ".txt"), $"{signature}\n\n{report}\n");
            return name;
        }

        public static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)))[..12];
    }

    /// <summary>Runs workers until the time or iterations are spent, restarting one that dies.</summary>
    internal static class Supervisor
    {
        public static int Run(Arguments options)
        {
            Directory.CreateDirectory(options.Out);
            var currentPath = Path.Combine(options.Out, "current.bin");
            var clock = Stopwatch.StartNew();
            var done = 0L;
            var deaths = 0;
            for (var generation = 0; ; generation++)
            {
                var remainingSeconds = options.Seconds > 0 ? options.Seconds - (long)clock.Elapsed.TotalSeconds : 0;
                var remainingIterations = options.Iterations > 0 ? options.Iterations - done : 0;
                if ((options.Seconds > 0 && remainingSeconds <= 0) || (options.Iterations > 0 && remainingIterations <= 0))
                {
                    break;
                }

                using (new CurrentInput(currentPath, create: true))
                {
                }

                var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
                foreach (var a in new[]
                {
                    "worker", "--seed", (options.Seed + generation * 7919).ToString(CultureInfo.InvariantCulture),
                    "--out", options.Out, "--timeout-ms", options.TimeoutMs.ToString(CultureInfo.InvariantCulture),
                    options.Seconds > 0 ? "--seconds" : "--iterations",
                    (options.Seconds > 0 ? remainingSeconds : remainingIterations).ToString(CultureInfo.InvariantCulture),
                })
                {
                    start.ArgumentList.Add(a);
                }

                using var worker = Process.Start(start)!;
                worker.WaitForExit();
                using (var current = new CurrentInput(currentPath, create: false))
                {
                    done += current.Iterations + 1;
                    if (worker.ExitCode is 0 or 1)
                    {
                        if (worker.ExitCode == 1)
                        {
                            deaths = Math.Max(deaths, 1);
                        }

                        break;
                    }

                    if (worker.ExitCode != Worker.HangExitCode)
                    {
                        var name = Findings.Save(options.Out, "crash", $"crash|exit {worker.ExitCode}", current.Read(), $"The worker died with exit code {worker.ExitCode} (0x{worker.ExitCode:X8}).");
                        Console.WriteLine($"CRASH  exit 0x{worker.ExitCode:X8} -> {name}.bin");
                    }

                    deaths++;
                }
            }

            File.Delete(currentPath);
            var findings = Directory.Exists(Findings.Folder(options.Out)) ? Directory.GetFiles(Findings.Folder(options.Out), "*.bin").Length : 0;
            Console.WriteLine($"done: {done:N0} inputs in {clock.Elapsed.TotalSeconds:N0} s, {findings} finding(s) in {Path.GetFullPath(Findings.Folder(options.Out))}");
            return findings > 0 || deaths > 0 ? 1 : 0;
        }
    }

    /// <summary>One fuzzing process: mutate, run, keep what reached somewhere new.</summary>
    internal static class Worker
    {
        public const int HangExitCode = 3;

        public static int Run(Arguments options)
        {
            var random = new Random(options.Seed);
            var mutator = new Mutator(random);
            var configuration = FuzzTarget.CreateConfiguration();
            var corpus = Seeds.Create().Select(s => s.Data).ToList();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var reported = new HashSet<string>(StringComparer.Ordinal);
            using var current = new CurrentInput(Path.Combine(options.Out, "current.bin"), create: false);

            // Seeds first, unmutated: their tokens are the starting coverage.
            foreach (var seed in corpus)
            {
                var tokens = new List<string>();
                if (FuzzTarget.Run(seed, configuration, 0, tokens) is { } finding)
                {
                    Report(options.Out, finding, seed, reported);
                }

                seen.UnionWith(tokens);
            }

            var watchdog = new Watchdog(options.TimeoutMs, current, options.Out);
            var clock = Stopwatch.StartNew();
            var lastReport = clock.Elapsed;
            long iteration;
            for (iteration = 0; ; iteration++)
            {
                if ((options.Iterations > 0 && iteration >= options.Iterations) || (options.Seconds > 0 && clock.Elapsed.TotalSeconds >= options.Seconds))
                {
                    break;
                }

                var input = mutator.Mutate(corpus[random.Next(corpus.Count)], corpus);
                current.Write(input, iteration);
                var tokens = new List<string>();
                watchdog.Arm();
                var result = FuzzTarget.Run(input, configuration, (int)iteration, tokens);
                watchdog.Disarm();
                if (result is { } finding)
                {
                    Report(options.Out, finding, input, reported);
                }
                else
                {
                    var novel = false;
                    foreach (var token in tokens)
                    {
                        novel |= seen.Add(token);
                    }

                    if (novel && corpus.Count < 50_000)
                    {
                        corpus.Add(input);
                    }
                }

                if (clock.Elapsed - lastReport > TimeSpan.FromSeconds(10))
                {
                    lastReport = clock.Elapsed;
                    Console.WriteLine($"{iteration:N0} inputs, {iteration / clock.Elapsed.TotalSeconds:N0}/s, corpus {corpus.Count:N0}, paths {seen.Count:N0}, findings {reported.Count}");
                }
            }

            current.Write([], iteration - 1);
            Console.WriteLine($"{iteration:N0} inputs, corpus {corpus.Count:N0}, paths {seen.Count:N0}, findings {reported.Count}");
            return reported.Count > 0 ? 1 : 0;
        }

        private static void Report(string root, Finding finding, byte[] input, HashSet<string> reported)
        {
            if (reported.Add(finding.Signature))
            {
                var name = Findings.Save(root, finding.Step, finding.Signature, input, finding.Exception.ToString());
                Console.WriteLine($"FINDING  {finding.Signature} -> {name}.bin");
            }
        }
    }

    /// <summary>Ends the worker when one input runs longer than the timeout, keeping the input.</summary>
    internal sealed class Watchdog
    {
        private long _armedAt = -1;

        public Watchdog(int timeoutMs, CurrentInput current, string root)
        {
            var thread = new Thread(() =>
            {
                while (true)
                {
                    Thread.Sleep(100);
                    var armed = Interlocked.Read(ref _armedAt);
                    if (armed >= 0 && Stopwatch.GetElapsedTime(armed).TotalMilliseconds > timeoutMs)
                    {
                        var name = Findings.Save(root, "hang", "hang", current.Read(), $"One input ran longer than {timeoutMs} ms.");
                        Console.WriteLine($"HANG  -> {name}.bin");
                        Console.Out.Flush();
                        Environment.Exit(Worker.HangExitCode);
                    }
                }
            })
            { IsBackground = true, Name = "watchdog" };
            thread.Start();
        }

        public void Arm() => Interlocked.Exchange(ref _armedAt, Stopwatch.GetTimestamp());

        public void Disarm() => Interlocked.Exchange(ref _armedAt, -1);
    }

    /// <summary>Runs saved inputs and prints what happens to each.</summary>
    internal static class Replay
    {
        public static int Run(Arguments options)
        {
            var path = options.Positional ?? throw new ArgumentException("replay needs a file or folder.");
            var files = Directory.Exists(path) ? Directory.GetFiles(path, "*.bin").Order(StringComparer.Ordinal).ToArray() : [path];
            var failed = 0;
            foreach (var file in files)
            {
                var clock = Stopwatch.StartNew();
                var configuration = FuzzTarget.CreateConfiguration();
                configuration.Allocator.TrackAllocations = files.Length == 1;
                var finding = FuzzTarget.Run(File.ReadAllBytes(file), configuration, 0);
                Console.WriteLine($"{Path.GetFileName(file)}: {(finding is null ? "ok" : finding.Signature)} ({clock.ElapsedMilliseconds} ms)");
                if (finding is not null)
                {
                    failed++;
                    if (files.Length == 1)
                    {
                        Console.WriteLine(finding.Exception);
                    }
                }
            }

            return failed > 0 ? 1 : 0;
        }
    }

    /// <summary>Shrinks a failing input while it still fails the same way.</summary>
    internal static class Minimizer
    {
        public static int Run(Arguments options)
        {
            var path = options.Positional ?? throw new ArgumentException("minimize needs a file.");
            var data = File.ReadAllBytes(path);
            var configuration = FuzzTarget.CreateConfiguration();
            var signature = FuzzTarget.Run(data, configuration, 0)?.Signature;
            if (signature is null)
            {
                Console.WriteLine("The input does not fail; nothing to minimize.");
                return 1;
            }

            bool Fails(byte[] candidate) => FuzzTarget.Run(candidate, configuration, 0)?.Signature == signature;

            // Remove ever smaller ranges, then simplify bytes to zero.
            for (var chunk = Math.Max(1, data.Length / 2); chunk >= 1; chunk /= 2)
            {
                for (var at = 0; at + chunk <= data.Length;)
                {
                    var candidate = data[..at].Concat(data[(at + chunk)..]).ToArray();
                    if (Fails(candidate))
                    {
                        data = candidate;
                    }
                    else
                    {
                        at += chunk;
                    }
                }
            }

            for (var i = 0; i < data.Length; i++)
            {
                if (data[i] != 0)
                {
                    var candidate = (byte[])data.Clone();
                    candidate[i] = 0;
                    if (Fails(candidate))
                    {
                        data = candidate;
                    }
                }
            }

            var output = options.OutFile ?? Path.ChangeExtension(path, ".min.bin");
            File.WriteAllBytes(output, data);
            Console.WriteLine($"{signature}: {File.ReadAllBytes(path).Length:N0} -> {data.Length:N0} bytes, {output}");
            return 0;
        }
    }
}
