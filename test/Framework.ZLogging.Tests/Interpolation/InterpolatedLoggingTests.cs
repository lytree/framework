using Framework.ZLogging;
using Framework.ZLogging.Tests.Fixtures;
using Microsoft.Extensions.Logging;
using System.Text.Json;
using TUnit.Core;

namespace Framework.ZLogging.Tests.Interpolation;

/// <summary>
/// ZLogger 风格插值日志：<c>$"..."</c> 被捕获为消息模板 + 结构化参数。
/// </summary>
[ClassDataSource<TempDirectory>(Shared = SharedType.PerClass)]
public class InterpolatedLoggingTests(TempDirectory temp)
{
    sealed record Person(string Name, int Age);

    static Task<string> Write(TempDirectory temp, Action<ILogger> log,
        Action<SpectreLogOptions>? configure = null)
        => LogTestHelper.CaptureAsync(temp.NewFile(".log"), log, configure);

    [Test]
    public async Task InterpolatedMessage_RendersValues()
    {
        var user = "Alice";
        var content = await Write(temp, logger => logger.ZLogInformation($"Hello {user}!"));

        await Assert.That(content).Contains("Hello Alice!");
    }

    [Test]
    public async Task InterpolatedArguments_KeepNamesInJson()
    {
        var user = "Alice";
        var age = 30;
        var content = await Write(temp,
            logger => logger.ZLogInformation($"user {user} age {age}"),
            options => options.FileFormat = SpectreLogFileFormat.Json);

        using var document = JsonDocument.Parse(content.Trim());
        var root = document.RootElement;
        await Assert.That(root.GetProperty("Message").GetString()).IsEqualTo("user Alice age 30");
        await Assert.That(root.GetProperty("MessageTemplate").GetString()).IsEqualTo("user {user} age {age}");
        await Assert.That(root.GetProperty("Properties").GetProperty("user").GetString()).IsEqualTo("Alice");
        await Assert.That(root.GetProperty("Properties").GetProperty("age").GetInt32()).IsEqualTo(30);
    }

    [Test]
    public async Task FormatSpecifier_IsApplied()
    {
        var price = 1234.5m;
        var content = await Write(temp, logger => logger.ZLogInformation($"price {price:N2}"));

        await Assert.That(content).Contains("price 1,234.50");
    }

    [Test]
    public async Task SpectreDirective_IsApplied()
    {
        var order = new Person("Alice", 30);
        var content = await Write(temp, logger => logger.ZLogInformation($"order {order:table}"));

        await Assert.That(content).Contains("Name");
        await Assert.That(content).Contains("Alice");
        await Assert.That(content).Contains('│');
    }

    [Test]
    public async Task ComplexArgument_IsAutoDumped()
    {
        var order = new Person("Alice", 30);
        var content = await Write(temp, logger => logger.ZLogInformation($"order {order}"));

        await Assert.That(content).Contains("<0: Person>");
        await Assert.That(content).Contains("Alice");
        await Assert.That(content).Contains('│');
    }

    [Test]
    public async Task LiteralBraces_AreEscaped()
    {
        var value = 42;
        var content = await Write(temp, logger => logger.ZLogInformation($"{{literal}} {value}"));

        await Assert.That(content).Contains("{literal} 42");
    }

    [Test]
    public async Task DisabledLevel_IsSkipped()
    {
        var content = await Write(temp, logger =>
        {
            logger.ZLogTrace($"trace {1}");
            logger.ZLogInformation($"info {1}");
        }, options => options.FileMinimumLevel = LogLevel.Information);

        await Assert.That(content).Contains("info 1");
        await Assert.That(content).DoesNotContain("trace 1");
    }

    [Test]
    public async Task ExceptionOverload_RendersException()
    {
        var code = 500;
        var content = await Write(temp, logger =>
        {
            try { throw new InvalidOperationException("boom"); }
            catch (Exception exception) { logger.ZLogError(exception, $"failed {code}"); }
        });

        await Assert.That(content).Contains("failed 500");
        await Assert.That(content).Contains("InvalidOperationException");
        await Assert.That(content).Contains("boom");
    }

    [Test]
    public async Task EventIdOverload_IsWritten()
    {
        var count = 1;
        var content = await Write(temp, logger =>
            logger.ZLogInformation(new EventId(42, "OrderPlaced"), $"order {count}"));

        await Assert.That(content).Contains("OrderPlaced");
        await Assert.That(content).Contains("order 1");
    }

    [Test]
    public async Task GenericLevelOverload_Works()
    {
        var count = 7;
        var content = await Write(temp, logger => logger.ZLog(LogLevel.Warning, $"warn {count}"));

        await Assert.That(content).Contains("warn 7");
        await Assert.That(content).Contains("[WARN]");
    }

    [Test]
    public async Task DuplicateExpressions_GetUniquePropertyNames()
    {
        var value = 7;
        var content = await Write(temp,
            logger => logger.ZLogInformation($"a {value} b {value}"),
            options => options.FileFormat = SpectreLogFileFormat.Json);

        using var document = JsonDocument.Parse(content.Trim());
        var properties = document.RootElement.GetProperty("Properties");
        await Assert.That(properties.GetProperty("value").GetInt32()).IsEqualTo(7);
        await Assert.That(properties.GetProperty("value_2").GetInt32()).IsEqualTo(7);
    }

    [Test]
    public async Task Alignment_IsPreserved()
    {
        var count = 1;
        var content = await Write(temp, logger => logger.ZLogInformation($"value {count,5}|"));

        await Assert.That(content).Contains("value     1|");
    }

    [Test]
    public async Task NamedTuple_UsesExplicitPropertyName()
    {
        var orderId = 42;
        var content = await Write(temp,
            logger => logger.ZLogInformation($"id {(Name: "orderId", Value: orderId)}"),
            options => options.FileFormat = SpectreLogFileFormat.Json);

        using var document = JsonDocument.Parse(content.Trim());
        await Assert.That(document.RootElement.GetProperty("Properties").GetProperty("orderId").GetInt32())
            .IsEqualTo(42);
    }
}
