using Framework.ZLogging;
using Microsoft.Extensions.Logging;
using Spectre.Console;
using TUnit.Core;

namespace Framework.ZLogging.Tests.Sharing;

/// <summary>
/// 共享 <see cref="IAnsiConsole"/>：让日志接入应用自己的终端实例，
/// 从而与 Live / Progress 等动态显示共用同一套渲染钩子。
/// </summary>
public class SharedConsoleTests
{
    [Test]
    public async Task SharedConsole_ReceivesConsoleLogs()
    {
        var writer = new StringWriter();
        var console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Interactive = InteractionSupport.No,
            Out = new AnsiConsoleOutput(writer)
        });
        console.Profile.Width = 80;

        await using var provider = new SpectreConsoleLoggerProvider(new SpectreLogOptions
        {
            Console = console,
            FilePath = null
        });

        var logger = provider.CreateLogger("Test");
        logger.LogInformation("hello {Name}", "shared");
        await provider.DisposeAsync();

        await Assert.That(writer.ToString()).Contains("hello shared");
    }
}
