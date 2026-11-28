using Framework.ZLogging;
using Framework.ZLogging.Tests.Fixtures;
using Spectre.Console;
using TUnit.Core;

namespace Framework.ZLogging.Tests.FileConsole;

/// <summary>
/// 文件版 AnsiConsole：所有 Spectre 可渲染对象都能写入文件，并支持插值。
/// </summary>
[ClassDataSource<TempDirectory>(Shared = SharedType.PerClass)]
public class SpectreFileConsoleTests(TempDirectory temp)
{
    [Test]
    public async Task Write_RendersTableToFile()
    {
        var filePath = temp.NewFile(".log");
        using (var console = SpectreFileConsole.Create(filePath))
        {
            console.Write(new Table()
                .AddColumn("Name")
                .AddColumn("Age")
                .AddRow("Alice", "30"));
        }

        var content = await File.ReadAllTextAsync(filePath);
        await Assert.That(content).Contains("Name");
        await Assert.That(content).Contains("Alice");
        await Assert.That(content).Contains("30");
        // 边框字符说明确实走了 Spectre 渲染，而不是把对象 ToString。
        await Assert.That(content).Contains('│');
    }

    [Test]
    public async Task Write_SupportsAllCoreRenderables()
    {
        var filePath = temp.NewFile(".log");
        using (var console = SpectreFileConsole.Create(filePath))
        {
            console.Write(new Text("plain-text"));
            console.MarkupLine("[red]markup-text[/]");
            console.Write(new Panel("panel-content"));
            console.Write(new Rule("rule-title"));
            var tree = new Tree("root-node");
            tree.AddNode("child-node");
            console.Write(tree);
        }

        var content = await File.ReadAllTextAsync(filePath);
        foreach (var expected in new[]
                 {
                     "plain-text", "markup-text", "panel-content", "rule-title", "root-node", "child-node"
                 })
        {
            await Assert.That(content).Contains(expected);
        }

        // 文件里不能出现 ANSI 转义序列。
        await Assert.That(content.Contains('\u001b')).IsFalse();
    }

    [Test]
    public async Task MarkupLineInterpolated_SubstitutesAndEscapesValues()
    {
        var filePath = temp.NewFile(".log");
        const string name = "[not markup]";

        using (var console = SpectreFileConsole.Create(filePath))
        {
            console.MarkupLineInterpolated($"[green]Hello {name}[/]");
        }

        var content = await File.ReadAllTextAsync(filePath);
        await Assert.That(content).Contains("Hello [not markup]");
        await Assert.That(content.Contains('\u001b')).IsFalse();
    }

    [Test]
    public async Task WriteInterpolated_SubstitutesPlainText()
    {
        var filePath = temp.NewFile(".log");
        using (var console = SpectreFileConsole.Create(filePath))
        {
            console.WriteInterpolated($"total {1 + 2} items");
            console.WriteLineInterpolated($"sum {3 + 4}");
        }

        var content = await File.ReadAllTextAsync(filePath);
        await Assert.That(content).Contains("total 3 items");
        await Assert.That(content).Contains("sum 7");
    }

    [Test]
    public async Task AppendFalse_OverwritesAndAppendTrue_Preserves()
    {
        var filePath = temp.NewFile(".log");
        await File.WriteAllTextAsync(filePath, "stale-content");

        using (var console = SpectreFileConsole.Create(filePath, options => options.Append = false))
        {
            console.Write(new Text("fresh-content"));
        }

        var overwritten = await File.ReadAllTextAsync(filePath);
        await Assert.That(overwritten).DoesNotContain("stale-content");
        await Assert.That(overwritten).Contains("fresh-content");

        using (var console = SpectreFileConsole.Create(filePath))
        {
            console.Write(new Text("appended-content"));
        }

        var appended = await File.ReadAllTextAsync(filePath);
        await Assert.That(appended).Contains("fresh-content");
        await Assert.That(appended).Contains("appended-content");
    }

    [Test]
    public async Task MissingDirectory_IsCreated()
    {
        var filePath = Path.Combine(temp.Path, "nested", "reports", "ui.log");
        using (var console = SpectreFileConsole.Create(filePath))
        {
            console.Write(new Text("nested"));
        }

        await Assert.That(Directory.Exists(Path.GetDirectoryName(filePath)!)).IsTrue();
        await Assert.That(await File.ReadAllTextAsync(filePath)).Contains("nested");
    }

    [Test]
    public async Task DefaultEncoding_IsUtf8WithoutBom()
    {
        var filePath = temp.NewFile(".log");
        using (var console = SpectreFileConsole.Create(filePath))
        {
            console.Write(new Text("中文内容"));
        }

        var bytes = await File.ReadAllBytesAsync(filePath);
        var hasBom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
        await Assert.That(hasBom).IsFalse();
        await Assert.That(System.Text.Encoding.UTF8.GetString(bytes)).Contains("中文内容");
    }

    [Test]
    public async Task Dispose_FlushesBufferedContentWhenAutoFlushDisabled()
    {
        var filePath = temp.NewFile(".log");
        var console = SpectreFileConsole.Create(filePath, options => options.AutoFlush = false);
        console.Write(new Text("buffered-content"));
        await console.DisposeAsync();

        await Assert.That(await File.ReadAllTextAsync(filePath)).Contains("buffered-content");
    }

    [Test]
    public async Task DateToken_IsExpandedInFileName()
    {
        var filePath = Path.Combine(temp.Path, "ui-{Date}.log");
        using (var console = SpectreFileConsole.Create(filePath))
        {
            console.Write(new Text("dated"));
        }

        var expected = Path.Combine(temp.Path, $"ui-{DateTime.Now:yyyy-MM-dd}.log");
        await Assert.That(File.Exists(expected)).IsTrue();
        await Assert.That(await File.ReadAllTextAsync(expected)).Contains("dated");
    }

    [Test]
    public async Task ConcurrentWrites_AreSerialized()
    {
        var filePath = temp.NewFile(".log");
        using (var console = SpectreFileConsole.Create(filePath))
        {
            Parallel.For(0, 100, i => console.Write(new Text($"line-{i}\n")));
        }

        var content = await File.ReadAllTextAsync(filePath);
        for (var i = 0; i < 100; i++)
        {
            await Assert.That(content).Contains($"line-{i}");
        }
    }

    [Test]
    public async Task Create_RejectsMissingPath()
    {
        await Assert.That(() => SpectreFileConsole.Create("  ")).Throws<ArgumentException>();
        await Assert.That(() => SpectreFileConsole.Create((SpectreFileConsoleOptions)null!))
            .Throws<ArgumentNullException>();
    }
}
