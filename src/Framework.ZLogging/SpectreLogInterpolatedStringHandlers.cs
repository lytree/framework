using Microsoft.Extensions.Logging;
using System.Collections;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;

namespace Framework.ZLogging;

/// <summary>
/// ZLogger 风格的插值字符串处理器：把 <c>$"..."</c> 捕获为「消息模板 + 结构化参数」，
/// 再走与 <c>LogInformation("...{Name}", value)</c> 相同的快照 / 渲染链路。
///
/// <para>占位符名称取自表达式的源码文本（<see cref="CallerArgumentExpressionAttribute"/>），
/// 因此 <c>ZLogInformation($"用户 {user} 下单")</c> 的模板是 <c>用户 {user} 下单</c>，
/// JSON 输出里的属性名同样是 <c>user</c>。</para>
///
/// <para>格式说明符照常生效：<c>{price:N2}</c> 走数值格式化，
/// <c>{order:table}</c> 则复用本包的消息模板专用指令。</para>
/// </summary>
[InterpolatedStringHandler]
public ref struct SpectreLogInterpolatedStringHandler
{
    readonly ILogger logger;
    readonly StringBuilder? template;
    readonly List<object?>? arguments;
    readonly List<string>? names;

    /// <summary>创建处理器；不区分级别，只要任一链路启用就构建。</summary>
    public SpectreLogInterpolatedStringHandler(int literalLength, int formattedCount, ILogger logger,
        out bool shouldLog)
        : this(literalLength, formattedCount, logger, IsAnyLevelEnabled(logger), out shouldLog)
    {
    }

    /// <summary>创建处理器；按指定级别决定是否跳过构建。</summary>
    public SpectreLogInterpolatedStringHandler(int literalLength, int formattedCount, ILogger logger,
        LogLevel logLevel, out bool shouldLog)
        : this(literalLength, formattedCount, logger, logger.IsEnabled(logLevel), out shouldLog)
    {
    }

    SpectreLogInterpolatedStringHandler(int literalLength, int formattedCount, ILogger logger, bool enabled,
        out bool shouldLog)
    {
        this.logger = logger;
        shouldLog = enabled;
        if (enabled)
        {
            template = new StringBuilder(literalLength + formattedCount * 8);
            arguments = new List<object?>(formattedCount);
            names = new List<string>(formattedCount);
        }
        else
        {
            template = null;
            arguments = null;
            names = null;
        }
    }

    /// <summary>当前日志级别是否启用；禁用时所有 <c>Append</c> 调用都会直接返回。</summary>
    public readonly bool IsEnabled => template is not null;

    /// <summary>追加字面量片段；模板里的花括号需要转义，避免被当成占位符。</summary>
    public void AppendLiteral(string s)
    {
        if (template is null) return;

        foreach (var character in s)
        {
            if (character is '{' or '}')
                template.Append(character).Append(character);
            else
                template.Append(character);
        }
    }

    /// <summary>追加插值参数，并保留格式说明符与对齐宽度。</summary>
    public void AppendFormatted<T>(T value, int alignment = 0, string? format = null,
        [CallerArgumentExpression(nameof(value))] string? argumentName = null)
        => Append(value, argumentName, alignment, format);

    /// <summary>用 <c>(名称, 值)</c> 元组显式指定占位符名称，例如 <c>$"{(Name: "id", Value: orderId)}"</c>。</summary>
    public void AppendFormatted<T>((string Name, T Value) namedValue, int alignment = 0, string? format = null,
        string? _ = null)
        => Append(namedValue.Value, namedValue.Name, alignment, format);

    void Append(object? value, string? argumentName, int alignment, string? format)
    {
        if (template is null) return;

        var index = arguments!.Count;
        var name = EnsureUniqueName(SanitizeName(argumentName, index), names!);
        names.Add(name);
        arguments.Add(value);

        template.Append('{').Append(name);
        if (alignment != 0)
            template.Append(',').Append(alignment.ToString(CultureInfo.InvariantCulture));
        if (!string.IsNullOrEmpty(format))
            template.Append(':').Append(format);
        template.Append('}');
    }

    internal void Log(LogLevel level, EventId eventId = default, Exception? exception = null)
    {
        if (template is null || !logger.IsEnabled(level)) return;

        var state = new SpectreInterpolatedLogState(template.ToString(), names!, arguments!);
        // 模板始终存在，formatter 只用于 ILogger.Log 的契约兜底，不会被实际调用。
        logger.Log(level, eventId, state, exception, static (snapshot, _) => snapshot.Template);
    }

    static bool IsAnyLevelEnabled(ILogger logger)
        => logger.IsEnabled(LogLevel.Trace) || logger.IsEnabled(LogLevel.Debug)
           || logger.IsEnabled(LogLevel.Information) || logger.IsEnabled(LogLevel.Warning)
           || logger.IsEnabled(LogLevel.Error) || logger.IsEnabled(LogLevel.Critical);

    /// <summary>
    /// 把表达式文本规范成可安全放进模板的名称：保留字母、数字、下划线与点，
    /// 其余字符（如三元表达式里的 <c>:</c>）替换为下划线，避免被误解析成格式指令。
    /// </summary>
    static string SanitizeName(string? expression, int index)
    {
        if (string.IsNullOrWhiteSpace(expression))
            return "arg" + index.ToString(CultureInfo.InvariantCulture);

        var builder = new StringBuilder(expression.Length);
        foreach (var character in expression)
            builder.Append(char.IsLetterOrDigit(character) || character is '_' or '.' ? character : '_');
        return builder.ToString();
    }

    /// <summary>同名占位符追加 <c>_2</c>、<c>_3</c> 后缀，避免 JSON 出现重复属性键。</summary>
    static string EnsureUniqueName(string name, List<string> existing)
    {
        if (!existing.Contains(name)) return name;

        for (var suffix = 2; ; suffix++)
        {
            var candidate = string.Concat(name, "_", suffix.ToString(CultureInfo.InvariantCulture));
            if (!existing.Contains(candidate)) return candidate;
        }
    }
}

/// <summary>
/// 插值日志的结构化状态：首项 <c>{OriginalFormat}</c> 供 <see cref="SpectreLogEntry"/> 提取模板，
/// 其余项按占位符顺序保存「名称 / 值」。
/// </summary>
sealed class SpectreInterpolatedLogState : IReadOnlyList<KeyValuePair<string, object?>>
{
    readonly KeyValuePair<string, object?>[] entries;

    public SpectreInterpolatedLogState(string template, List<string> names, List<object?> values)
    {
        entries = new KeyValuePair<string, object?>[values.Count + 1];
        entries[0] = new KeyValuePair<string, object?>("{OriginalFormat}", template);
        for (var index = 0; index < values.Count; index++)
            entries[index + 1] = new KeyValuePair<string, object?>(names[index], values[index]);
    }

    internal string Template => (string)entries[0].Value!;

    public KeyValuePair<string, object?> this[int index] => entries[index];

    public int Count => entries.Length;

    public IEnumerator<KeyValuePair<string, object?>> GetEnumerator()
        => ((IEnumerable<KeyValuePair<string, object?>>)entries).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => entries.GetEnumerator();
}

/// <summary>
/// ZLogger 风格的插值日志入口。方法名带 <c>ZLog</c> 前缀，避免与
/// <c>LogInformation</c> 等实例方法冲突——插值字符串总是优先匹配实例方法，扩展方法不会被选中。
/// </summary>
public static class SpectreLogInterpolatedExtensions
{
    /// <summary>按指定级别写入插值日志，等价于 <c>logger.Log(level, $"...")</c>。</summary>
    public static void ZLog(this ILogger logger, LogLevel logLevel,
        [InterpolatedStringHandlerArgument("logger", "logLevel")]
        ref SpectreLogInterpolatedStringHandler handler)
        => handler.Log(logLevel);

    /// <summary>按指定级别与 <see cref="EventId"/> 写入插值日志。</summary>
    public static void ZLog(this ILogger logger, LogLevel logLevel, EventId eventId,
        [InterpolatedStringHandlerArgument("logger", "logLevel")]
        ref SpectreLogInterpolatedStringHandler handler)
        => handler.Log(logLevel, eventId);

    /// <summary>按指定级别写入带异常的插值日志。</summary>
    public static void ZLog(this ILogger logger, LogLevel logLevel, Exception exception,
        [InterpolatedStringHandlerArgument("logger", "logLevel")]
        ref SpectreLogInterpolatedStringHandler handler)
        => handler.Log(logLevel, exception: exception);

    /// <summary>按指定级别、<see cref="EventId"/> 与异常写入插值日志。</summary>
    public static void ZLog(this ILogger logger, LogLevel logLevel, EventId eventId, Exception exception,
        [InterpolatedStringHandlerArgument("logger", "logLevel")]
        ref SpectreLogInterpolatedStringHandler handler)
        => handler.Log(logLevel, eventId, exception);

    public static void ZLogTrace(this ILogger logger,
        [InterpolatedStringHandlerArgument("logger")] ref SpectreLogInterpolatedStringHandler handler)
        => handler.Log(LogLevel.Trace);

    public static void ZLogTrace(this ILogger logger, EventId eventId,
        [InterpolatedStringHandlerArgument("logger")] ref SpectreLogInterpolatedStringHandler handler)
        => handler.Log(LogLevel.Trace, eventId);

    public static void ZLogTrace(this ILogger logger, Exception exception,
        [InterpolatedStringHandlerArgument("logger")] ref SpectreLogInterpolatedStringHandler handler)
        => handler.Log(LogLevel.Trace, exception: exception);

    public static void ZLogTrace(this ILogger logger, EventId eventId, Exception exception,
        [InterpolatedStringHandlerArgument("logger")] ref SpectreLogInterpolatedStringHandler handler)
        => handler.Log(LogLevel.Trace, eventId, exception);

    public static void ZLogDebug(this ILogger logger,
        [InterpolatedStringHandlerArgument("logger")] ref SpectreLogInterpolatedStringHandler handler)
        => handler.Log(LogLevel.Debug);

    public static void ZLogDebug(this ILogger logger, EventId eventId,
        [InterpolatedStringHandlerArgument("logger")] ref SpectreLogInterpolatedStringHandler handler)
        => handler.Log(LogLevel.Debug, eventId);

    public static void ZLogDebug(this ILogger logger, Exception exception,
        [InterpolatedStringHandlerArgument("logger")] ref SpectreLogInterpolatedStringHandler handler)
        => handler.Log(LogLevel.Debug, exception: exception);

    public static void ZLogDebug(this ILogger logger, EventId eventId, Exception exception,
        [InterpolatedStringHandlerArgument("logger")] ref SpectreLogInterpolatedStringHandler handler)
        => handler.Log(LogLevel.Debug, eventId, exception);

    public static void ZLogInformation(this ILogger logger,
        [InterpolatedStringHandlerArgument("logger")] ref SpectreLogInterpolatedStringHandler handler)
        => handler.Log(LogLevel.Information);

    public static void ZLogInformation(this ILogger logger, EventId eventId,
        [InterpolatedStringHandlerArgument("logger")] ref SpectreLogInterpolatedStringHandler handler)
        => handler.Log(LogLevel.Information, eventId);

    public static void ZLogInformation(this ILogger logger, Exception exception,
        [InterpolatedStringHandlerArgument("logger")] ref SpectreLogInterpolatedStringHandler handler)
        => handler.Log(LogLevel.Information, exception: exception);

    public static void ZLogInformation(this ILogger logger, EventId eventId, Exception exception,
        [InterpolatedStringHandlerArgument("logger")] ref SpectreLogInterpolatedStringHandler handler)
        => handler.Log(LogLevel.Information, eventId, exception);

    public static void ZLogWarning(this ILogger logger,
        [InterpolatedStringHandlerArgument("logger")] ref SpectreLogInterpolatedStringHandler handler)
        => handler.Log(LogLevel.Warning);

    public static void ZLogWarning(this ILogger logger, EventId eventId,
        [InterpolatedStringHandlerArgument("logger")] ref SpectreLogInterpolatedStringHandler handler)
        => handler.Log(LogLevel.Warning, eventId);

    public static void ZLogWarning(this ILogger logger, Exception exception,
        [InterpolatedStringHandlerArgument("logger")] ref SpectreLogInterpolatedStringHandler handler)
        => handler.Log(LogLevel.Warning, exception: exception);

    public static void ZLogWarning(this ILogger logger, EventId eventId, Exception exception,
        [InterpolatedStringHandlerArgument("logger")] ref SpectreLogInterpolatedStringHandler handler)
        => handler.Log(LogLevel.Warning, eventId, exception);

    public static void ZLogError(this ILogger logger,
        [InterpolatedStringHandlerArgument("logger")] ref SpectreLogInterpolatedStringHandler handler)
        => handler.Log(LogLevel.Error);

    public static void ZLogError(this ILogger logger, EventId eventId,
        [InterpolatedStringHandlerArgument("logger")] ref SpectreLogInterpolatedStringHandler handler)
        => handler.Log(LogLevel.Error, eventId);

    public static void ZLogError(this ILogger logger, Exception exception,
        [InterpolatedStringHandlerArgument("logger")] ref SpectreLogInterpolatedStringHandler handler)
        => handler.Log(LogLevel.Error, exception: exception);

    public static void ZLogError(this ILogger logger, EventId eventId, Exception exception,
        [InterpolatedStringHandlerArgument("logger")] ref SpectreLogInterpolatedStringHandler handler)
        => handler.Log(LogLevel.Error, eventId, exception);

    public static void ZLogCritical(this ILogger logger,
        [InterpolatedStringHandlerArgument("logger")] ref SpectreLogInterpolatedStringHandler handler)
        => handler.Log(LogLevel.Critical);

    public static void ZLogCritical(this ILogger logger, EventId eventId,
        [InterpolatedStringHandlerArgument("logger")] ref SpectreLogInterpolatedStringHandler handler)
        => handler.Log(LogLevel.Critical, eventId);

    public static void ZLogCritical(this ILogger logger, Exception exception,
        [InterpolatedStringHandlerArgument("logger")] ref SpectreLogInterpolatedStringHandler handler)
        => handler.Log(LogLevel.Critical, exception: exception);

    public static void ZLogCritical(this ILogger logger, EventId eventId, Exception exception,
        [InterpolatedStringHandlerArgument("logger")] ref SpectreLogInterpolatedStringHandler handler)
        => handler.Log(LogLevel.Critical, eventId, exception);
}
