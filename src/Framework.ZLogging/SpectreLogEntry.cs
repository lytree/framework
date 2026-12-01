using Microsoft.Extensions.Logging;
using Spectre.Console.Rendering;
using System.Collections;
using System.Globalization;
using System.Text;

namespace Framework.ZLogging;

/// <summary>
/// 一条日志的不可变快照。
/// 在调用线程上完成结构化参数的物化，避免把 <c>TState</c> 的引用泄漏到后台线程
/// ——这是自建 Logger 相对借用第三方框架最容易出错的地方：
/// <see cref="ILogger.Log{TState}"/> 一返回，调用方就可以改写状态对象。
/// </summary>
sealed class SpectreLogEntry
{
    public required DateTimeOffset Timestamp { get; init; }
    public required LogLevel LogLevel { get; init; }
    public required string Category { get; init; }
    public required EventId EventId { get; init; }

    /// <summary>原始消息模板（来自 <c>{OriginalFormat}</c>）；为 <c>null</c> 表示无模板，走回退消息。</summary>
    public string? MessageTemplate { get; init; }

    /// <summary>与模板占位符对应的实参，已在调用线程拷贝为数组。</summary>
    public object?[] Arguments { get; init; } = [];

    /// <summary>
    /// 结构化属性的「名称 / 值」对，已在调用线程物化。
    /// <see cref="Arguments"/> 只保留值，供文本渲染；JSON 输出需要名称，故额外保留一份。
    /// </summary>
    public KeyValuePair<string, object?>[] Properties { get; init; } = [];

    /// <summary>模板缺失时由调用方 formatter 生成的回退消息。</summary>
    public string? FormattedMessage { get; init; }

    public Exception? Exception { get; init; }

    /// <summary>作用域文本，已在调用线程展开完毕。</summary>
    public string? Scopes { get; init; }

    /// <summary>把 <c>TState</c> 快照为不可变条目。整个过程必须同步完成。</summary>
    public static SpectreLogEntry Capture<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter,
        DateTimeOffset timestamp,
        string category,
        string? scopes,
        int maxMessageLength)
    {
        string? template = null;
        object?[] arguments;
        KeyValuePair<string, object?>[] properties;

        switch (state)
        {
            // 快路径：Microsoft 的结构化日志状态都实现了 IReadOnlyList<KVP>。
            case IReadOnlyList<KeyValuePair<string, object?>> readOnly:
                template = Extract(readOnly, maxMessageLength, out arguments!, out properties);
                break;

            case IEnumerable<KeyValuePair<string, object?>> enumerable:
                var buffer = enumerable as IReadOnlyList<KeyValuePair<string, object?>>
                             ?? enumerable.ToArray();
                template = Extract(buffer, maxMessageLength, out arguments!, out properties);
                break;

            default:
                return new SpectreLogEntry
                {
                    Timestamp = timestamp,
                    LogLevel = logLevel,
                    Category = category,
                    EventId = eventId,
                    FormattedMessage = Truncate(formatter(state, exception), maxMessageLength),
                    Exception = exception,
                    Scopes = Truncate(scopes, maxMessageLength)
                };
        }

        // 仍持有原始 state，可以直接复用官方 formatter 的语义，无需手工拼字符串。
        return new SpectreLogEntry
        {
            Timestamp = timestamp,
            LogLevel = logLevel,
            Category = category,
            EventId = eventId,
            MessageTemplate = template,
            Arguments = arguments,
            Properties = properties,
            FormattedMessage = template is null ? Truncate(formatter(state, exception), maxMessageLength) : null,
            Exception = exception,
            Scopes = Truncate(scopes, maxMessageLength)
        };
    }

    /// <summary>
    /// 按最大字符数截断文本并追加说明；<paramref name="maxLength"/> 为 <c>0</c> 时原样返回。
    /// 截断发生在捕获线程，超长报文不会进入队列，从而同时保护内存与磁盘。
    /// </summary>
    internal static string? Truncate(string? value, int maxLength)
    {
        if (value is null || maxLength <= 0 || value.Length <= maxLength) return value;

        // 避免把代理对（emoji 等）从中间切开。
        var length = maxLength;
        if (char.IsHighSurrogate(value[length - 1])) length--;

        var builder = new StringBuilder(length + 32);
        builder.Append(value, 0, length);
        builder.Append("…<截断 ")
            .Append((value.Length - maxLength).ToString(CultureInfo.InvariantCulture))
            .Append(" 字符>");
        return builder.ToString();
    }

    /// <summary>拆出 <c>{OriginalFormat}</c> 模板，其余键值按顺序成为实参与结构化属性。</summary>
    static string? Extract(IReadOnlyList<KeyValuePair<string, object?>> properties, int maxMessageLength,
        out object?[] arguments, out KeyValuePair<string, object?>[] structured)
    {
        string? template = null;
        List<KeyValuePair<string, object?>>? values = null;
        foreach (var property in properties)
        {
            if (property.Key == "{OriginalFormat}")
            {
                template = Truncate(property.Value as string, maxMessageLength);
                continue;
            }

            // 超长字符串实参同样在捕获阶段截断，避免队列里塞进整段报文。
            var value = property.Value is string text
                ? Truncate(text, maxMessageLength)
                : property.Value;
            (values ??= []).Add(new KeyValuePair<string, object?>(property.Key, value));
        }

        structured = values?.ToArray() ?? [];
        arguments = new object?[structured.Length];
        for (var i = 0; i < structured.Length; i++) arguments[i] = structured[i].Value;
        return template;
    }
}

/// <summary>
/// 把 <see cref="SpectreLogEntry"/> 渲染成消息正文与结构化对象列表。
/// 控制台与文件两条链路共用此解析，保证同一日志在两端的切分完全一致。
/// </summary>
sealed class SpectreMessageFormatter
{
    readonly SpectreLogOptions options;

    public SpectreMessageFormatter(SpectreLogOptions options) => this.options = options;

    /// <summary>
    /// 解析出一条日志：返回消息正文，以及命中的专用格式参数。
    /// 命中专用格式（如 <c>{Data:panel}</c>）的实参不拼进正文，单独交给渲染器。
    /// </summary>
    public (string? Message, IReadOnlyList<SpectreLogArgument> Objects) Format(SpectreLogEntry entry)
    {
        if (entry.MessageTemplate is null) return (entry.FormattedMessage, []);

        var template = entry.MessageTemplate;
        var arguments = entry.Arguments;
        var objects = new List<SpectreLogArgument>();
        var composite = new StringBuilder(template.Length);
        // 去掉格式说明符、只保留对齐的回退模板：未知指令 / 非法格式串不至于把整条消息吞掉。
        var fallback = new StringBuilder(template.Length);
        var values = new List<object?>();
        var argumentIndex = 0;

        for (var position = 0; position < template.Length;)
        {
            var character = template[position];
            if (character is '{' or '}' && position + 1 < template.Length && template[position + 1] == character)
            {
                composite.Append(character, 2);
                fallback.Append(character, 2);
                position += 2;
                continue;
            }

            if (character != '{')
            {
                composite.Append(character);
                fallback.Append(character);
                position++;
                continue;
            }

            var closing = template.IndexOf('}', position + 1);
            if (closing < 0 || argumentIndex >= arguments.Length)
            {
                // 模板与实参数量对不上（模板是动态拼接的）：原样输出，不做无谓猜测。
                return (template, objects);
            }

            var token = template[(position + 1)..closing];
            var colon = token.IndexOf(':');
            var comma = token.IndexOf(',');
            // 对齐与格式说明符的起点：两者取最先出现的那个。没有指令时要完整保留（如 {Price:N2}）。
            var formatStart = comma >= 0 && colon >= 0 ? Math.Min(comma, colon) : Math.Max(comma, colon);

            var value = arguments[argumentIndex];
            var format = colon >= 0 ? token[(colon + 1)..] : null;
            var renderer = default(Func<object?, SpectreObjectPrinter, IRenderable>);
            var explicitFormat = format is not null && options.TryGetFormat(format, out renderer);
            // 没有显式指令时，复杂对象自动按 Dumpify 布局展开；标量与自带 ToString 的类型不受影响。
            var autoDump = !explicitFormat && options.AutoDumpComplexArguments
                && SpectreObjectPrinter.CanAutoDump(value);
            if (autoDump)
                renderer = static (argument, printer) => printer.Render(argument, printer.Width);

            // 未注册的冒号后缀：只有看起来像 .NET 格式串（N2 / yyyy-MM-dd / 0.00）时才保留；
            // 否则按历史行为丢弃，避免 {Data:nosuchformat} 被数值类型当字面量输出。
            var keepFormat = !explicitFormat && !autoDump && format is { Length: > 0 }
                && IsDotNetFormat(format, value);

            if (explicitFormat || autoDump) objects.Add(new(argumentIndex, value, renderer!));

            // 专用格式在正文里留占位提示，避免读者以为参数丢了。
            values.Add(explicitFormat || autoDump
                ? $"<{argumentIndex}: {value?.GetType().Name ?? "null"}>"
                : value);

            composite.Append('{').Append(argumentIndex);
            fallback.Append('{').Append(argumentIndex);

            if (formatStart >= 0)
            {
                // 对齐部分（,10）始终保留；格式说明符仅在确认是 .NET 格式时保留。
                var hasAlignment = token[formatStart] == ',';
                var alignmentEnd = hasAlignment ? (colon > formatStart ? colon : token.Length) : formatStart;
                var suffixEnd = keepFormat ? token.Length : alignmentEnd;
                if (suffixEnd > formatStart)
                    composite.Append(token.AsSpan(formatStart, suffixEnd - formatStart));

                // 回退模板只保留对齐宽度，格式说明符在 string.Format 失败时被丢弃。
                if (hasAlignment)
                    fallback.Append(token.AsSpan(formatStart, alignmentEnd - formatStart));
            }
            composite.Append('}');
            fallback.Append('}');
            argumentIndex++;
            position = closing + 1;
        }

        // 没有专用格式时同样走重建后的模板。
        // 不能直接 string.Format(template)：命名占位符（{Index}）只有 LogValuesFormatter 才认识，
        // string.Format 只认位置索引 {0}，直接传会把命名占位符当成格式串而抛异常。
        var formatted = values.Select(FormatPlainArgument).ToArray();
        try
        {
            return (string.Format(CultureInfo.InvariantCulture, composite.ToString(), formatted), objects);
        }
        catch (FormatException)
        {
            try
            {
                return (string.Format(CultureInfo.InvariantCulture, fallback.ToString(), formatted), objects);
            }
            catch (FormatException)
            {
                return (template, objects);
            }
        }
    }

    /// <summary>
    /// 判断冒号后的参数是否是 .NET 格式串（<c>N2</c> / <c>X4</c> / <c>yyyy-MM-dd</c> / <c>0.00</c>），
    /// 用于区分标准格式化与未注册的 Spectre 指令。日期 / 时间类型的自定义格式一律放行。
    /// </summary>
    static bool IsDotNetFormat(string format, object? value)
    {
        if (value is null || format.Length == 0) return false;
        if (value is DateTime or DateTimeOffset or DateOnly or TimeOnly or TimeSpan) return true;
        if (value is not IFormattable) return false;

        if (char.IsLetter(format[0]))
        {
            // 标准格式：单字母（N / D / X / O …）或单字母 + 1~2 位数字（N2 / X4）。
            if (format.Length == 1) return true;
            if (format.Length > 3) return false;
            for (var index = 1; index < format.Length; index++)
                if (!char.IsDigit(format[index])) return false;
            return true;
        }

        // 自定义数字格式：0 # . , % ; E 等。
        foreach (var character in format)
            if (char.IsDigit(character) || character is '#' or '.' or ',' or '%' or ';' or 'E' or 'e')
                return true;
        return false;
    }

    /// <summary>把未命中专用格式的实参转成与 ILogger 原生一致的文本形态。</summary>
    static object FormatPlainArgument(object? value)
    {
        if (value is null) return "(null)";
        if (value is string || value is not IEnumerable enumerable) return value;

        var text = new StringBuilder();
        var first = true;
        foreach (var item in enumerable)
        {
            if (!first) text.Append(", ");
            text.Append(item ?? "(null)");
            first = false;
        }
        return text.ToString();
    }
}

/// <summary>一条命中的专用格式参数。</summary>
/// <param name="Index">在实参数组中的下标。</param>
/// <param name="Value">原始值。</param>
/// <param name="Renderer">专用格式对应的渲染函数。</param>
readonly record struct SpectreLogArgument(
    int Index,
    object? Value,
    Func<object?, SpectreObjectPrinter, IRenderable> Renderer);
