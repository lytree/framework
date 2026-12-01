using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Framework.ZLogging;

/// <summary>
/// 日志注册入口：把 Spectre.Console 渲染能力接入 <see cref="ILoggingBuilder"/>。
/// </summary>
public static class SpectreLoggingExtensions
{
    /// <summary>
    /// 注册 Spectre.Console 日志提供程序，仅输出到控制台（<see cref="SpectreLogOptions.FilePath"/> 保持 <c>null</c>）。
    /// </summary>
    /// <param name="builder">日志构建器。</param>
    /// <param name="configure">配置委托，可设置时间格式、级别颜色、是否包含作用域等。</param>
    /// <returns>同一个 <paramref name="builder"/>，便于链式调用。</returns>
    public static ILoggingBuilder AddSpectreConsole(this ILoggingBuilder builder,
        Action<SpectreLogOptions>? configure = null)
    {
        var options = new SpectreLogOptions();
        configure?.Invoke(options);
        return builder.AddSpectre(options);
    }

    /// <summary>
    /// 注册 Spectre.Console 日志提供程序，把日志以纯文本写入 <paramref name="filePath"/>。
    ///
    /// 默认 <b>只写文件</b>（<see cref="SpectreLogOptions.ConsoleOutput"/> 预置为 <c>false</c>），
    /// 与 <see cref="AddSpectreConsoleAndFile"/> 区分开；需要同时输出到终端时，
    /// 在 <paramref name="configure"/> 里把它改回 <c>true</c> 即可（委托在预置之后执行）。
    /// <paramref name="filePath"/> 为空时不产生任何输出目标。
    /// </summary>
    /// <param name="builder">日志构建器。</param>
    /// <param name="filePath">日志文件路径；路径中可用 <c>{Date}</c> 占位符按天分文件（跨零点自动切换）。为空时不写文件。</param>
    /// <param name="configure">在默认配置之上做二次覆盖，可设置滚动、编码等。</param>
    /// <returns>同一个 <paramref name="builder"/>，便于链式调用。</returns>
    public static ILoggingBuilder AddSpectreFile(this ILoggingBuilder builder, string? filePath,
        Action<SpectreLogOptions>? configure = null)
    {
        var options = new SpectreLogOptions { FilePath = filePath, ConsoleOutput = false };
        configure?.Invoke(options);
        return builder.AddSpectre(options);
    }

    /// <summary>
    /// 注册控制台 + 文件双输出的日志提供程序（<see cref="SpectreLogOptions.ConsoleOutput"/> 保持默认 <c>true</c>）。
    /// </summary>
    /// <param name="builder">日志构建器。</param>
    /// <param name="filePath">日志文件路径；为 <c>null</c> / 空白时退化为仅控制台。</param>
    /// <param name="configure">在默认配置之上做二次覆盖。</param>
    public static ILoggingBuilder AddSpectreConsoleAndFile(this ILoggingBuilder builder, string? filePath,
        Action<SpectreLogOptions>? configure = null)
    {
        var options = new SpectreLogOptions { FilePath = filePath };
        configure?.Invoke(options);
        return builder.AddSpectre(options);
    }

    /// <summary>
    /// 用已构造好的配置注册提供程序。
    ///
    /// 刻意不提供 <c>AddSpectre(Action&lt;SpectreLogOptions&gt;)</c> 重载：
    /// lambda 会与本方法的 <see cref="SpectreLogOptions"/> 形参产生歧义，
    /// 调用点也无法用命名实参消歧。改用 <see cref="AddSpectreConsole"/> / <see cref="AddSpectreFile"/>。
    ///
    /// 生命周期由 DI 容器托管：容器释放时会调用 <see cref="SpectreConsoleLoggerProvider.DisposeAsync"/>，
    /// 排空队列并关闭日志文件句柄。
    /// </summary>
    public static ILoggingBuilder AddSpectre(this ILoggingBuilder builder, SpectreLogOptions options)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(options);

        // 用工厂委托注册：实例归容器所有，容器释放时才构造并负责 Dispose。
        // 若传入已构造好的实例（AddSingleton(instance) 或 AddProvider），
        // 容器 / LoggerFactory 都不会释放它，日志文件句柄会一直占用到进程结束。
        builder.Services.AddSingleton<ILoggerProvider>(_ => new SpectreConsoleLoggerProvider(options));
        return builder;
    }
}
