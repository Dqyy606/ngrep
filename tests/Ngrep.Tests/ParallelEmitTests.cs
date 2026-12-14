using System.Collections.Concurrent;
using System.Text;
using Ngrep.Output;
using Ngrep.Search;

namespace Ngrep.Tests;

public class ParallelEmitTests
{
    [Fact]
    public void Concurrent_text_files_do_not_interleave()
    {
        var previous = Console.Out;
        using var buffer = new StringWriter();
        Console.SetOut(buffer);
        try
        {
            var stream = new MachineOutput.MatchStream(
                OutputFormat.Text,
                new SearchPresentation(ReportMode.Matches, OnlyMatching: false, Color: false, Column: false),
                holdAutoHeading: false);
            stream.EnableConcurrentEmit();
            const int files = 8;
            const int lines = 8;
            var start = new Barrier(files);
            var tasks = new Task[files];
            for (var f = 0; f < files; f++)
            {
                var id = f;
                tasks[id] = Task.Run(() =>
                {
                    var matches = new List<SearchMatch>(lines);
                    for (var line = 1; line <= lines; line++)
                    {
                        var text = $"F{id:00}-L{line}";
                        matches.Add(new SearchMatch($"f{id:00}.txt", line, 1, text, text));
                    }

                    start.SignalAndWait();
                    stream.File(new SearchBatch
                    {
                        Path = $"f{id:00}.txt",
                        Examined = true,
                        Matched = true,
                        Matches = matches,
                    });
                });
            }

            Task.WaitAll(tasks);
            stream.FlushBuffered();
            var output = buffer.ToString();
            for (var f = 0; f < files; f++)
            {
                var block = new StringBuilder();
                for (var line = 1; line <= lines; line++)
                {
                    block.Append($"f{f:00}.txt:{line}:F{f:00}-L{line}").Append('\n');
                }

                Assert.Contains(block.ToString(), output.Replace("\r\n", "\n"), StringComparison.Ordinal);
            }
        }
        finally
        {
            Console.SetOut(previous);
        }
    }

    [Fact]
    public void Concurrent_raw_rows_match_the_single_threaded_writer()
    {
        var batch = RawBatch("a.txt", "alpha-unique", "beta-unique");
        var single = Capture(stream => stream.File(batch));
        var parallel = Capture(stream =>
        {
            stream.EnableConcurrentEmit();
            stream.File(batch);
        });
        Assert.Equal(single, parallel);
        Assert.Contains("a.txt:1:1:alpha-unique", parallel, StringComparison.Ordinal);
        Assert.Contains("a.txt:2:1:beta-unique", parallel, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Parallel_quiet_counts_match_sequential_without_the_emit_lock()
    {
        using var tree = new TempDir();
        for (var i = 0; i < 30; i++)
        {
            File.WriteAllText(tree.File($"f{i:00}.txt"), i % 2 == 0 ? "hit\n" : "nope\n");
        }

        var sequential = await Search(tree.Root, workers: 1);
        var parallel = await Search(tree.Root, workers: 4);
        Assert.Equal(15, sequential.MatchCount);
        Assert.Equal(sequential.MatchCount, parallel.MatchCount);
        Assert.Equal(sequential.LinesMatched, parallel.LinesMatched);
        Assert.Equal(sequential.FilesSearched, parallel.FilesSearched);
        Assert.Equal(0, parallel.WithoutCount);
    }

    [Fact]
    public async Task Parallel_files_without_match_lists_the_same_paths()
    {
        using var tree = new TempDir();
        for (var i = 0; i < 20; i++)
        {
            File.WriteAllText(tree.File($"f{i:00}.txt"), i % 2 == 0 ? "hit\n" : "nope\n");
        }

        var sequential = await Without(tree.Root, workers: 1);
        var parallel = await Without(tree.Root, workers: 4);
        Assert.Equal(sequential, parallel.OrderBy(path => path, StringComparer.Ordinal).ToArray());
        Assert.Equal(10, parallel.Length);
    }

    private static async Task<SearchOutcome> Search(string root, int workers) =>
        await Searcher.Search(new SearchQuery
        {
            Pattern = "hit",
            Path = root,
            NoIgnore = true,
            IncludeHidden = true,
            Report = ReportMode.Quiet,
            Stats = true,
            EmitEmptyFiles = false,
            MaxDegreeOfParallelism = workers,
            Events = new SearchEvents
            {
                Batch = static _ => { },
                SerializeBatch = false,
            },
        });

    private static async Task<string[]> Without(string root, int workers)
    {
        var found = new ConcurrentBag<string>();
        await Searcher.Search(new SearchQuery
        {
            Pattern = "hit",
            Path = root,
            NoIgnore = true,
            IncludeHidden = true,
            Report = ReportMode.FilesWithoutMatch,
            EmitEmptyFiles = true,
            MaxDegreeOfParallelism = workers,
            Events = new SearchEvents
            {
                SerializeBatch = false,
                Batch = batch =>
                {
                    if (batch.Examined && !batch.Matched)
                    {
                        found.Add(batch.Path);
                    }
                },
            },
        });
        return found.OrderBy(path => path, StringComparer.Ordinal).ToArray();
    }

    private static string Capture(Action<MachineOutput.MatchStream> write)
    {
        var previous = Console.Out;
        using var buffer = new StringWriter();
        Console.SetOut(buffer);
        try
        {
            var stream = new MachineOutput.MatchStream(
                OutputFormat.Text,
                new SearchPresentation(ReportMode.Matches, OnlyMatching: false, Color: false),
                holdAutoHeading: false);
            write(stream);
            stream.Complete(new SearchOutcome { Matches = [] });
            return buffer.ToString();
        }
        finally
        {
            Console.SetOut(previous);
        }
    }

    private static SearchBatch RawBatch(string path, string firstText, string secondText)
    {
        var first = Encoding.UTF8.GetBytes(firstText);
        var second = Encoding.UTF8.GetBytes(secondText);
        var body = new byte[first.Length + second.Length];
        first.CopyTo(body);
        second.CopyTo(body.AsSpan(first.Length));
        return new SearchBatch
        {
            Path = path,
            Examined = true,
            Matched = true,
            Matches = [],
            RawBody = body,
            RawRows =
            [
                new RawLine(1, 1, 0, first.Length),
                new RawLine(2, 1, first.Length, second.Length),
            ],
        };
    }

    private sealed class TempDir : IDisposable
    {
        public TempDir() => Root = Directory.CreateTempSubdirectory("ngrep-emit-").FullName;

        public string Root { get; }

        public string File(string relative)
        {
            var path = Path.Combine(Root, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            return path;
        }

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
