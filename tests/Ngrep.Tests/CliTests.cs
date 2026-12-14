using System.Text.Json;
using Ngrep.Cli;
using Ngrep.Output;

namespace Ngrep.Tests;

public class CliTests
{
    [Fact]
    public void Search_ndjson_and_exit_codes()
    {
        using var tree = Temp();
        File.WriteAllText(Path.Combine(tree, "App.cs"), "alpha\nbeta netgrep gamma\n");

        using var capture = new Capture();
        var found = NgrepCli.Run(["search", "netgrep", tree, "--format", "ndjson"]).GetAwaiter().GetResult();
        Assert.Equal(ExitCodes.Success, found);
        var line = capture.Stdout.Trim();
        using (var match = JsonDocument.Parse(line))
        {
            Assert.Equal("App.cs", match.RootElement.GetProperty("path").GetString());
            Assert.Equal(2, match.RootElement.GetProperty("line").GetInt32());
            Assert.Equal(6, match.RootElement.GetProperty("column").GetInt32());
            Assert.Equal("netgrep", match.RootElement.GetProperty("text").GetString());
        }

        capture.Clear();
        var missing = NgrepCli.Run(["search", "not-present", tree, "--format", "ndjson"]).GetAwaiter().GetResult();
        Assert.Equal(ExitCodes.NoMatches, missing);
        Assert.Equal("", capture.Stdout.Trim());

        capture.Clear();
        var bad = NgrepCli.Run(["search", "(", tree, "--regex", "--format", "json"]).GetAwaiter().GetResult();
        Assert.Equal(ExitCodes.Error, bad);
    }

    [Fact]
    public void Help_exits_zero()
    {
        using var capture = new Capture();
        var code = NgrepCli.Run(["--help"]).GetAwaiter().GetResult();
        Assert.Equal(ExitCodes.Success, code);
        Assert.Contains("search", capture.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain("watch", capture.Stdout, StringComparison.Ordinal);
        Assert.Contains("NGREP_CONFIG_PATH", capture.Stdout, StringComparison.Ordinal);
        Assert.Contains("--no-config", capture.Stdout, StringComparison.Ordinal);
    }

    [Fact]
    public void Sample_tree_hides_ignored_and_binary_hits()
    {
        var sample = FindSample();
        using var capture = new Capture();
        Assert.Equal(ExitCodes.Success, NgrepCli.Run(["search", "ngrep", sample, "--format", "ndjson"]).GetAwaiter().GetResult());
            var paths = capture.Stdout
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(line => JsonDocument.Parse(line).RootElement.GetProperty("path").GetString())
                .ToArray();
            Assert.Contains(paths, path => path == "src/Program.cs");
            Assert.Contains(paths, path => path == "src/Nested/keep.tmp");
            Assert.DoesNotContain(paths, path => path != null && path.EndsWith(".log", StringComparison.Ordinal));
            Assert.DoesNotContain(paths, path => path == "src/Nested/scratch.tmp");
            Assert.DoesNotContain(paths, path => path == "assets/icon.bin");

            capture.Clear();
            var hidden = NgrepCli.Run(["search", "ngrep-log", sample, "--format", "ndjson"]).GetAwaiter().GetResult();
            Assert.Equal(ExitCodes.NoMatches, hidden);
    }

    [Fact]
    public void Parallel_dump_keeps_each_file_together_and_matches_sequential_lines()
    {
        using var tree = Temp();
        const int files = 24;
        const int lines = 6;
        for (var f = 0; f < files; f++)
        {
            var dir = Path.Combine(tree, "d" + (f % 4));
            Directory.CreateDirectory(dir);
            var body = "";
            for (var line = 0; line < lines; line++)
            {
                body += $"keep-{f:00}-{line} token\n";
            }

            File.WriteAllText(Path.Combine(dir, $"f{f:00}.txt"), body);
        }

        using var capture = new Capture();
        Assert.Equal(ExitCodes.Success, NgrepCli.Run(["-F", "token", tree, "-j", "4", "--no-heading"]).GetAwaiter().GetResult());
        var parallel = capture.Stdout;
        capture.Clear();
        Assert.Equal(ExitCodes.Success, NgrepCli.Run(["-F", "token", tree, "-j", "1", "--no-heading"]).GetAwaiter().GetResult());
        var sequential = capture.Stdout;

        Assert.Equal(SortedLines(sequential), SortedLines(parallel));
        AssertFilesStayTogether(parallel, files, lines);
    }

    private static string[] SortedLines(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries).OrderBy(line => line, StringComparer.Ordinal).ToArray();

    private static void AssertFilesStayTogether(string text, int files, int linesPerFile)
    {
        string? path = null;
        var count = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var colon = line.IndexOf(':');
            Assert.True(colon > 0);
            var current = line[..colon];
            if (!string.Equals(path, current, StringComparison.Ordinal))
            {
                if (path != null)
                {
                    Assert.Equal(linesPerFile, count);
                    Assert.DoesNotContain(path, seen);
                    seen.Add(path);
                }

                path = current;
                count = 0;
            }

            count++;
        }

        Assert.NotNull(path);
        Assert.Equal(linesPerFile, count);
        seen.Add(path!);
        Assert.Equal(files, seen.Count);
    }

    private static string FindSample()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            var readme = Path.Combine(dir.FullName, "testdata", "sample", "README.md");
            if (File.Exists(readme))
            {
                return Path.Combine(dir.FullName, "testdata", "sample");
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("testdata/sample was not found.");
    }

    private static DisposableDir Temp() => new();

    private sealed class DisposableDir : IDisposable
    {
        public DisposableDir() => Path = Directory.CreateTempSubdirectory("ngrep-cli-").FullName;

        public string Path { get; }

        public static implicit operator string(DisposableDir dir) => dir.Path;

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }

    private sealed class Capture : IDisposable
    {
        private readonly TextWriter _stdout = Console.Out;
        private readonly TextWriter _stderr = Console.Error;
        private StringWriter _out = new();
        private StringWriter _err = new();

        public Capture()
        {
            Console.SetOut(_out);
            Console.SetError(_err);
        }

        public string Stdout => _out.ToString();

        public string Stderr => _err.ToString();

        public void Clear()
        {
            _out = new StringWriter();
            _err = new StringWriter();
            Console.SetOut(_out);
            Console.SetError(_err);
        }

        public void Dispose()
        {
            Console.SetOut(_stdout);
            Console.SetError(_stderr);
        }
    }
}
