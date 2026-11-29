using Framework.ZLogging;
using Framework.ZLogging.Tests.Fixtures;
using Microsoft.Extensions.Logging;
using TUnit.Core;

namespace Framework.ZLogging.Tests.Filtering;

/// <summary>
/// 链路级最低级别：控制台与文件各自按级别过滤，互不影响。
/// LoggerFactory 的全局过滤仍在其之前生效，这里验证的是 Provider 内部行为。
/// </summary>
[ClassDataSource<TempDirectory>(Shared = SharedType.PerClass)]
public class LevelFilterTests(TempDirectory temp)
{
    [Test]
    public async Task FileMinimumLevel_DropsLowerLevels()
    {
        var filePath = temp.NewFile(".log");
        var content = await LogTestHelper.CaptureAsync(filePath, logger =>
        {
            logger.LogDebug("debug message");
            logger.LogInformation("info message");
            logger.LogWarning("warning message");
            logger.LogError("error message");
        }, options => options.FileMinimumLevel = LogLevel.Warning);

        await Assert.That(content).DoesNotContain("debug message");
        await Assert.That(content).DoesNotContain("info message");
        await Assert.That(content).Contains("warning message");
        await Assert.That(content).Contains("error message");
    }

    [Test]
    public async Task ConsoleMinimumLevel_ControlsIsEnabled()
    {
        var options = new SpectreLogOptions
        {
            ConsoleOutput = true,
            FilePath = null,
            ConsoleMinimumLevel = LogLevel.Warning
        };
        await using var provider = new SpectreConsoleLoggerProvider(options);
        var logger = provider.CreateLogger("Filter");

        await Assert.That(logger.IsEnabled(LogLevel.Information)).IsFalse();
        await Assert.That(logger.IsEnabled(LogLevel.Warning)).IsTrue();
        await Assert.That(logger.IsEnabled(LogLevel.Error)).IsTrue();
    }

    [Test]
    public async Task OneSinkAboveLevel_KeepsEntryEnabled()
    {
        var options = new SpectreLogOptions
        {
            ConsoleOutput = true,
            FilePath = temp.NewFile(".log"),
            FileAppend = false,
            ConsoleMinimumLevel = LogLevel.Error,
            FileMinimumLevel = LogLevel.Trace
        };
        await using var provider = new SpectreConsoleLoggerProvider(options);
        var logger = provider.CreateLogger("Filter");

        // 终端压制 Info，但文件要记录，因此整体仍应判定为启用。
        await Assert.That(logger.IsEnabled(LogLevel.Information)).IsTrue();
    }

    [Test]
    public async Task BothSinksDisabled_KeepsLegacyEnabledBehavior()
    {
        var options = new SpectreLogOptions { ConsoleOutput = false, FilePath = null };
        await using var provider = new SpectreConsoleLoggerProvider(options);

        // 没有输出目标时不做额外拦截，保持接入本包前的既有语义。
        await Assert.That(provider.CreateLogger("None").IsEnabled(LogLevel.Critical)).IsTrue();
    }
}
