using System.Text;
using System.Text.RegularExpressions;
using Ngrep.Cli;
using Ngrep.Search;

namespace Ngrep.Tests;

public sealed class LineScanTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ngrep-lines-").FullName;

    private string Write(string text, string name = "a.txt", bool bom = false)
    {
        var file = Path.Combine(_root, name);
        File.WriteAllText(file, text, new UTF8Encoding(bom));
        return file;
    }

    private static async Task<(int Code, string Output)> Run(params string[] args)
    {
        var previous = Console.Out;
        using var writer = new StringWriter();
        try
        {
            Console.SetOut(writer);
            var code = await NgrepCli.Run(["--no-config", "--no-ignore", "--color", "never", .. args]);
            return (code, writer.ToString().Replace("\r\n", "\n", StringComparison.Ordinal));
        }
        finally
        {
            Console.SetOut(previous);
        }
    }

    [Theory]
    [InlineData("alpha", "alpha\nalpha alpha\n", "2\n", "")]
    [InlineData("请求", "🚀请求 请求\r\n\n未命中\n请求", "2\n", "2\n")]
    [InlineData("👋", "👋👋\n再见\n没有\n", "1\n", "2\n")]
    [InlineData("x", "x\n\n\nx", "2\n", "2\n")]
    [InlineData("x", "", "", "")]
    [InlineData("x", "\n", "", "1\n")]
    [InlineData("absent", "abc\nabc\nabc", "", "3\n")]
    public async Task Counts_distinct_lines_and_inverts_after_removing_bom(
        string pattern, string text, string count, string inverse)
    {
        var file = Write(text, bom: true);
        Assert.Equal((count.Length == 0 ? 1 : 0, count), await Run("-F", "-c", pattern, file));
        Assert.Equal((inverse.Length == 0 ? 1 : 0, inverse), await Run("-F", "-v", "-c", pattern, file));
        Assert.Equal((inverse.Length == 0 ? 1 : 0, inverse.Length == 0 ? "" : "1\n"),
            await Run("-F", "-v", "-c", "-m", "1", pattern, file));
    }

    [Theory]
    [InlineData("1")]
    [InlineData("4")]
    public async Task Borrowed_rows_keep_utf8_paths_columns_and_first_hit_across_patterns(string workers)
    {
        Write("miss\r\n🙂x请求 end\r\nbar 请求 bar\r\n请求", "数据.txt", bom: true);
        var got = await Run("-F", "-j", workers, "-0", "-e", "bar", "-e", "请求", _root);
        Assert.Equal((0, "数据.txt\0" + "2:4:🙂x请求 end\n数据.txt\0" + "3:1:bar 请求 bar\n数据.txt\0" + "4:1:请求\n"), got);
        Assert.Equal((0, "数据.txt:3\n"), await Run("-F", "-c", "-e", "bar", "-e", "请求", _root));
        Assert.Equal((0, "数据.txt\n"), await Run("-F", "-l", "请求", _root));
    }

    [Fact]
    public async Task Invalid_utf8_is_decoded_once_and_keeps_sequential_order()
    {
        Write("first hit\n", "1.txt");
        var path = Path.Combine(_root, "2.txt");
        File.WriteAllBytes(path, [.. "hit\n"u8, 0xff, .. " hit\n"u8]);
        Write("hit last\n", "3.txt");
        Assert.Equal((0, "1.txt:1:7:first hit\n2.txt:1:1:hit\n2.txt:2:3:\uFFFD hit\n3.txt:1:1:hit last\n"),
            await Run("-j", "1", "-F", "hit", _root));
        Assert.Equal((0, "1\n"), await Run("-c", "-F", "\uFFFD", path));
    }

    [Fact]
    public async Task Word_matching_observes_unicode_neighbors()
    {
        var file = Write("中文cat\ncat字\n猫 cat!\ncat\n");
        Assert.Equal((0, "3:3:猫 cat!\n4:1:cat\n"), await Run("-w", "-F", "cat", file));
        Assert.Equal((0, "2\n"), await Run("-w", "-F", "-c", "cat", file));
    }

    [Fact]
    public async Task Stop_state_preserves_partial_needles_and_long_lines_on_mapping()
    {
        var file = Write(new string('x', 128 * 1024 - 2) + "target target\n" +
            new string('y', 160 * 1024) + "target\ntarget\ntarget");
        Assert.Equal((0, "2\n"), await Run("-m", "2", "-F", "-c", "target", file));
        Assert.Equal((0, "4\n"), await Run("-m", "8", "-F", "-c", "target", file));
        Assert.Equal((0, ""), await Run("-F", "-q", "target", file));
        Assert.Equal((1, ""), await Run("-F", "-q", "nope", file));
        Assert.Equal((0, "a.txt\n"), await Run("-F", "--files-without-match", "nope", file));
    }

    [Fact]
    public async Task Repeated_hits_use_utf16_columns_and_preserve_overlaps_across_needles()
    {
        var file = Write("🙂x猫x\n猫xx🚀x\n");
        Assert.Equal((0, "1:3:x\n1:5:x\n2:2:x\n2:3:x\n2:6:x\n"), await Run("-F", "-o", "x", file));
        Assert.Equal((0, "1:3:x\n1:5:x\n2:2:x\n2:2:xx\n2:3:x\n2:6:x\n"),
            await Run("-F", "-o", "-e", "xx", "-e", "x", file));
    }

    [Theory]
    [InlineData("^[a-z]+[0-9]+$")]
    [InlineData("^(abc|bar)[0-9]+")]
    [InlineData("^[a-z]+")]
    [InlineData("[a-z]{1,3}?")]
    [InlineData("[0-9]+")]
    [InlineData("abc[0-9]+")]
    [InlineData("abc[0-9]*")]
    [InlineData("abc[0-9]+X")]
    [InlineData("abc|xyz|bar")]
    [InlineData("abc|abc12")]
    [InlineData("abc[0-9]+|bar")]
    [InlineData("^abc|bar")]
    public async Task Count_and_rows_match_first_dotnet_hit_per_line(string pattern)
    {
        const string text = "\nabc12\nabc13X xyz45\n0bar2\nzz\nabc1\r\nbar2\nabc456";
        var regex = new Regex(pattern, RegexOptions.NonBacktracking | RegexOptions.Multiline);
        var expected = new List<string>();
        var lines = text.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var match = regex.Match(lines[i]);
            if (match.Success)
            {
                expected.Add($"{i + 1}:{match.Index + 1}:{lines[i].TrimEnd('\r')}\n");
            }
        }

        var file = Write(text, bom: true);
        Assert.NotEmpty(expected);
        Assert.Equal((0, string.Concat(expected)), await Run(pattern, file));
        Assert.Equal((0, $"{expected.Count}\n"), await Run("-c", pattern, file));
        Assert.Equal((0, expected[0]), await Run("-m", "1", pattern, file));
        Assert.Equal((0, "1\n"), await Run("-c", "-m", "1", pattern, file));
    }

    [Fact]
    public async Task Parallel_ranges_scan_each_selected_file_once_including_partial_last_range()
    {
        for (var i = 0; i < 203; i++)
        {
            Write(i % 3 == 0 ? "cat cat\ncat" : "no\n", $"item{i:000}.txt");
        }

        Write("cat", "filtered.log");
        var expected = Enumerable.Range(0, 203).Where(i => i % 3 == 0).Select(i => $"item{i:000}.txt:2").ToArray();
        for (var iteration = 0; iteration < 3; iteration++)
        {
            var (code, output) = await Run("-j", "4", "-g", "*.txt", "-F", "-c", "cat", _root);
            Assert.Equal(0, code);
            Assert.Equal(expected, output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Order(StringComparer.Ordinal));
        }
    }

    [Fact]
    public async Task Stored_batches_do_not_reuse_file_bytes_or_row_lists()
    {
        Write("a\nabc", "one.txt");
        Write("abc!\nabc!!!", "two.txt");
        var stored = new List<SearchBatch>();
        await Searcher.Search(new SearchQuery
        {
            Path = _root, Pattern = "abc", RawTextLines = true, OneRowPerLine = true,
            MaxDegreeOfParallelism = 1, Events = new SearchEvents { Batch = stored.Add },
        });
        Assert.Equal(2, stored.Count);
        Assert.Equal("abc", Encoding.UTF8.GetString(stored[0].RawBody!));
        Assert.Equal(2, Assert.Single(stored[0].RawRows!).Line);
        Assert.Equal("abc!abc!!!", Encoding.UTF8.GetString(stored[1].RawBody!));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
