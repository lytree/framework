using Framework.ZLogging;
using Framework.ZLogging.Tests.Fixtures;
using Microsoft.Extensions.Logging;
using TUnit.Core;

namespace Framework.ZLogging.Tests.ObjectDump;

/// <summary>
/// Dumpify 风格的自动格式化：复杂实参自动展开为表格，标量与自带 ToString 的类型保持原样。
/// </summary>
[ClassDataSource<TempDirectory>(Shared = SharedType.PerClass)]
public class AutoDumpTests(TempDirectory temp)
{
    sealed record Person(string Name, int Age);

    sealed class Broken
    {
        public string Boom => throw new InvalidOperationException("getter failed");
    }

    static Task<string> Write(TempDirectory temp, Action<SpectreLogOptions>? configure, Action<ILogger> log)
        => LogTestHelper.CaptureAsync(temp.NewFile(".log"), log, configure);

    [Test]
    public async Task ComplexArgument_IsAutoDumpedAsTable()
    {
        var content = await Write(temp, null, logger =>
            logger.LogInformation("order {Order}", new Person("Alice", 30)));

        // 正文里保留结构化参数的占位提示，后面跟自动展开的表格。
        await Assert.That(content).Contains("<0: Person>");
        await Assert.That(content).Contains("Name");
        await Assert.That(content).Contains("Alice");
        await Assert.That(content).Contains('│');
    }

    [Test]
    public async Task ObjectCollection_IsAutoDumpedHorizontally()
    {
        var content = await Write(temp, null, logger =>
            logger.LogInformation("people {People}",
                (object)new List<Person> { new("Alice", 30), new("Bob", 25) }));

        await Assert.That(content).Contains("Alice");
        await Assert.That(content).Contains("Bob");
        // 横表里同一行同时出现姓名和年龄；竖表会分成两行。
        var row = content.Split('\n').FirstOrDefault(line => line.Contains("Alice") && line.Contains("30"));
        await Assert.That(row).IsNotNull();
    }

    [Test]
    public async Task ScalarCollection_StaysInline()
    {
        var content = await Write(temp, null, logger =>
            logger.LogInformation("ids {Ids}", (object)new[] { 1, 2, 3 }));

        await Assert.That(content).Contains("1, 2, 3");
        await Assert.That(content.Contains('│')).IsFalse();
        await Assert.That(content).DoesNotContain("<0:");
    }

    [Test]
    public async Task CustomToString_StaysInline()
    {
        var content = await Write(temp, null, logger =>
            logger.LogInformation("version {Version}", new Version(1, 2, 3)));

        await Assert.That(content).Contains("1.2.3");
        await Assert.That(content.Contains('│')).IsFalse();
        await Assert.That(content).DoesNotContain("<0:");
    }

    [Test]
    public async Task AutoDump_CanBeDisabled()
    {
        var content = await Write(temp, options => options.AutoDumpComplexArguments = false, logger =>
            logger.LogInformation("order {Order}", new Person("Alice", 30)));

        // 关闭后回退 record 的 ToString，不生成表格。
        await Assert.That(content).Contains("Person {");
        await Assert.That(content.Contains('│')).IsFalse();
        await Assert.That(content).DoesNotContain("<0:");
    }

    [Test]
    public async Task ExplicitFormat_WinsOverAutoDump()
    {
        var content = await Write(temp, null, logger =>
            logger.LogInformation("payload {Data:json}", new Person("Alice", 30)));

        await Assert.That(content).Contains("\"Name\"");
        await Assert.That(content).Contains("\"Alice\"");
        await Assert.That(content.Contains('│')).IsFalse();
    }

    [Test]
    public async Task ThrowingGetter_DoesNotBreakLogging()
    {
        var content = await Write(temp, null, logger =>
        {
            logger.LogInformation("broken {Data}", new Broken());
            logger.LogInformation("after");
        });

        await Assert.That(content).Contains("broken");
        await Assert.That(content).Contains("after");
        await Assert.That(content).Contains("getter failed");
    }

    [Test]
    public async Task CanAutoDump_ClassifiesCommonValues()
    {
        await Assert.That(SpectreObjectPrinter.CanAutoDump(null)).IsFalse();
        await Assert.That(SpectreObjectPrinter.CanAutoDump("text")).IsFalse();
        await Assert.That(SpectreObjectPrinter.CanAutoDump(42)).IsFalse();
        await Assert.That(SpectreObjectPrinter.CanAutoDump(new Version(1, 2))).IsFalse();
        await Assert.That(SpectreObjectPrinter.CanAutoDump(new Exception("x"))).IsFalse();
        await Assert.That(SpectreObjectPrinter.CanAutoDump((object)new[] { 1, 2 })).IsFalse();
        await Assert.That(SpectreObjectPrinter.CanAutoDump(new Person("Alice", 30))).IsTrue();
        await Assert.That(SpectreObjectPrinter.CanAutoDump((object)new List<Person>())).IsTrue();
        await Assert.That(SpectreObjectPrinter.CanAutoDump(new { Name = "Alice" })).IsTrue();
        await Assert.That(SpectreObjectPrinter.CanAutoDump((1, "a"))).IsTrue();
    }

    [Test]
    public async Task DefaultLayout_IsAuto()
    {
        var printer = new SpectreObjectPrinter();
        await Assert.That(printer.DumpOptions.Table.Layout).IsEqualTo(SpectreTableLayout.Auto);
    }

    [Test]
    public async Task Printer_RendersObjectCollectionHorizontallyByDefault()
    {
        var printer = new SpectreObjectPrinter();
        var text = SpectreObjectPrinter.ExportText(
            printer.Render(new List<Person> { new("Alice", 30), new("Bob", 25) }, 0), 0);

        await Assert.That(text).Contains("Name");
        await Assert.That(text).Contains("Age");
        var row = text.Split('\n').FirstOrDefault(line => line.Contains("Alice") && line.Contains("30"));
        await Assert.That(row).IsNotNull();
    }
}
