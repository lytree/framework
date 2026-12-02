using Microsoft.Extensions.Logging;
using Spectre.Console;
using Spectre.Console.Rendering;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Text;
using System.Threading.Channels;

namespace Framework.ZLogging;

/// <summary>
/// <see cref="SpectreLogProcessor"/> 的全部配置项。
/// 控制台与文件两条输出链路共享同一份配置，保证同一日志在两端的语义一致。
/// </summary>
public sealed class SpectreLogOptions
{
    /// <summary>时间戳格式，默认 <c>yyyy-MM-dd HH:mm:ss</c>。</summary>
    public string TimeFormat { get; set; } = "yyyy-MM-dd HH:mm:ss";

    /// <summary>
    /// 时间戳是否按本地时区输出，默认 <c>true</c>。
    /// 为 <c>false</c> 时按 UTC 输出；JSON 落盘始终带偏移量，不受本项影响。
    /// </summary>
    public bool UseLocalTime { get; set; } = true;

    int _maxMessageLength;

    /// <summary>
    /// 单条日志里字符串值的最大字符数，<c>0</c> 表示不限制（默认）。
    /// 超过上限时在捕获阶段截断消息模板、字符串实参与作用域文本，
    /// 避免超大报文同时占满队列内存与日志文件。
    /// </summary>
    public int MaxMessageLength
    {
        get => _maxMessageLength;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _maxMessageLength = value;
        }
    }

    /// <summary>各 <see cref="LogLevel"/> 对应的 Spectre.Console 颜色名。未命中的级别回退为 <c>white</c>。</summary>
    public FrozenDictionary<LogLevel, string> LogLevelColors { get; set; } = CreateDefaultLogLevelColors();

    /// <summary>是否把 <see cref="ILogger.BeginScope{TState}"/> 的作用域内容写入日志。</summary>
    public bool IncludeScopes { get; set; }

    /// <summary>时间源；为 <c>null</c> 时使用 <see cref="TimeProvider.System"/>。</summary>
    public TimeProvider? TimeProvider { get; set; } = TimeProvider.System;

    /// <summary>后台写入循环内部发生异常时的回调；生产环境建议接入自己的告警通道。</summary>
    public Action<Exception>? InternalErrorLogger { get; set; }

    /// <summary>自定义异常渲染；为 <c>null</c> 时使用内置的类型名 / 消息 / 内部异常链 / 堆栈四段式输出。</summary>
    public Action<IAnsiConsole, Exception>? ExceptionFormatter
    {
        get => _exceptionFormatter;
        set => _exceptionFormatter = value;
    }
    Action<IAnsiConsole, Exception>? _exceptionFormatter;

    #region 队列

    int _queueCapacity = 12000;

    /// <summary>
    /// 有界队列容量。默认 12000，来自对高吞吐场景的实践取值。
    /// </summary>
    public int QueueCapacity
    {
        get => _queueCapacity;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            _queueCapacity = value;
        }
    }

    BoundedChannelFullMode _queueFullMode = BoundedChannelFullMode.DropWrite;

    /// <summary>
    /// 队列满时的处置策略，默认 <see cref="BoundedChannelFullMode.DropWrite"/>，可显式赋回该默认值。
    ///
    /// 生产侧统一走 <c>ChannelWriter.TryWrite</c>（绝不阻塞业务线程），因此三者在这里的实际表现是：
    /// <see cref="BoundedChannelFullMode.DropOldest"/> 挤掉最旧一条、给新消息腾位，日志时间窗连续；
    /// <see cref="BoundedChannelFullMode.DropWrite"/> 丢弃新消息、保留历史；
    /// <see cref="BoundedChannelFullMode.Wait"/> 由于 <c>TryWrite</c> 不会等待，等价于「入队失败即丢弃」。
    /// 日志不允许丢失时，应把 <see cref="QueueCapacity"/> 调大，而不是指望 <c>Wait</c>。
    /// </summary>
    public BoundedChannelFullMode QueueFullMode
    {
        get => _queueFullMode;
        set
        {
            if (!Enum.IsDefined(value))
                ThrowInvalidFullMode(value);
            _queueFullMode = value;
        }
    }

    /// <summary>后台消费时单批最多读取的消息条数，用于摊薄每次写盘的系统调用次数。</summary>
    public int BatchSize { get; set; } = 100;

    #endregion

    #region 控制台输出

    /// <summary>是否输出到控制台。<see cref="FilePath"/> 非空且此项为 <c>false</c> 时即为纯文件日志。</summary>
    public bool ConsoleOutput { get; set; } = true;

    /// <summary>
    /// 共享的 <see cref="IAnsiConsole"/> 实例；为 <c>null</c> 时自建一个非交互 console（默认）。
    ///
    /// 传入 <c>AnsiConsole.Console</c> 可让日志与 <c>Live</c> / <c>Progress</c> 等动态显示共用同一终端：
    /// Spectre 的渲染钩子会把日志行滚动到动态区域上方，避免互相覆盖。
    /// 共享实例由调用方负责释放，本包不会对它调用 <c>Dispose</c>；
    /// 此时 <see cref="ConsoleRenderWidth"/> 不再修改其 <c>Profile</c>。
    /// </summary>
    public IAnsiConsole? Console { get; set; }

    /// <summary>
    /// 控制台输出的最低级别，默认 <see cref="LogLevel.Trace"/>（不做额外过滤）。
    /// 与 LoggerFactory 的全局过滤叠加生效：全局已过滤掉的日志不会到达本项。
    /// </summary>
    public LogLevel ConsoleMinimumLevel { get; set; } = LogLevel.Trace;

    /// <summary>
    /// 控制台渲染宽度。<c>0</c> 表示跟随终端实际宽度；正数则强制该宽度，
    /// 便于表格等宽输出在重定向或快照测试中保持稳定。
    /// </summary>
    public int ConsoleRenderWidth { get; set; }

    #endregion

    #region 文件输出

    /// <summary>
    /// 文件输出格式，默认 <see cref="SpectreLogFileFormat.Text"/>。
    /// 控制台始终走 Spectre 渲染，本项只影响落盘内容。
    /// </summary>
    public SpectreLogFileFormat FileFormat { get; set; } = SpectreLogFileFormat.Text;

    int _jsonMaxPropertyLength;

    /// <summary>
    /// <see cref="SpectreLogFileFormat.Json"/> 下单条属性值的最大字符数，<c>0</c> 表示不限制（默认）。
    ///
    /// 超限时按类型降级：字符串直接截断；<see cref="byte"/> 数组改为
    /// <c>&lt;byte[长度] 前 16 字节十六进制&gt;</c> 摘要；其余对象先序列化为 JSON，
    /// 超长则整体作为一个带省略号的字符串写入，避免大集合 / 二进制撑爆日志文件。
    /// </summary>
    public int JsonMaxPropertyLength
    {
        get => _jsonMaxPropertyLength;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _jsonMaxPropertyLength = value;
        }
    }

    /// <summary>
    /// 文件输出的最低级别，默认 <see cref="LogLevel.Trace"/>（不做额外过滤）。
    /// 可用于「终端只看 Info、文件仍记 Debug」这类分级留存。
    /// </summary>
    public LogLevel FileMinimumLevel { get; set; } = LogLevel.Trace;

    /// <summary>
    /// 日志文件路径。为 <c>null</c> / 空白时关闭文件输出。
    /// 路径中可包含 <c>{Date}</c> 占位符，会替换为 <see cref="UseLocalTime"/> 对应时区的 <c>yyyy-MM-dd</c>；
    /// 常驻进程跨零点后会自动切换到新一天的文件，无需重启。
    /// </summary>
    public string? FilePath { get; set; }

    bool _fileAppend = true;

    /// <summary>为 <c>true</c> 追加写入已有文件；为 <c>false</c> 覆盖。</summary>
    public bool FileAppend
    {
        get => _fileAppend;
        set => _fileAppend = value;
    }

    /// <summary>文件编码。默认不带 BOM 的 UTF-8，避免外部编辑器显示乱码。</summary>
    public Encoding FileEncoding { get; set; } = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    long _fileSizeLimitBytes;

    /// <summary>
    /// 单文件体积上限（字节）。超过后滚动为 <c>name_1.log</c>、<c>name_2.log</c>……
    /// <c>0</c> 表示不按大小滚动。
    /// </summary>
    public long FileSizeLimitBytes
    {
        get => _fileSizeLimitBytes;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _fileSizeLimitBytes = value;
        }
    }

    int _maxRollingFiles;

    /// <summary>
    /// 滚动保留的最大文件数，超出后按最后写入时间淘汰最旧的滚动文件。
    /// <c>0</c> 表示不限制。<see cref="FileSizeLimitBytes"/> 为 <c>0</c> 时本项无效。
    ///
    /// <b>计数包含基文件本身</b>：<c>MaxRollingFiles = 5</c> 意味着「基文件 + 4 个 <c>_N</c> 滚动文件」；
    /// 基文件是用户配置的主日志，一旦写入就长期保留，只有带序号的滚动文件会被淘汰。
    /// </summary>
    public int MaxRollingFiles
    {
        get => _maxRollingFiles;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _maxRollingFiles = value;
        }
    }

    /// <summary>周期性刷盘的间隔。默认 1 秒，兼顾实时性与吞吐。</summary>
    public TimeSpan FlushInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>关闭时等待后台刷盘的时长，超时则放弃等待以免卡住进程退出。</summary>
    public TimeSpan ShutdownTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// 写入文件时用于渲染表格 / 面板的宽度；<c>0</c> 表示不折行（推荐）。
    /// </summary>
    public int FileRenderWidth { get; set; }

    /// <summary>文件写入失败（打开、滚动、删除旧文件）时的回调，可在其中切换降级路径。</summary>
    public Action<FileWriteError>? FileWriteErrorHandler { get; set; }

    #endregion

    #region 专用格式（自定义指令）

    /// <summary>对象渲染器：决定 <c>{Value:obj}</c> 这类结构化参数如何可视化。</summary>
    public SpectreObjectPrinter ObjectPrinter { get; } = new();

    /// <summary>
    /// 是否自动把复杂对象实参按 Dumpify 风格展开（表格 / 面板），而不是退化为 <c>ToString()</c>。
    /// 默认开启。标量、自带 <c>ToString</c> 的类型与标量集合不受影响；
    /// 显式指令（如 <c>{Data:json}</c>）始终优先。
    /// </summary>
    public bool AutoDumpComplexArguments { get; set; } = true;

    readonly ConcurrentDictionary<string, Func<object?, SpectreObjectPrinter, IRenderable>> _formats = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 注册消息模板中的专用格式指令，例如 <c>{Data:panel}</c>。
    /// 同名格式后注册者覆盖先注册者。格式名仅支持字母、数字、下划线与连字符。
    /// </summary>
    public SpectreLogOptions RegisterFormat(string format, Func<object?, SpectreObjectPrinter, IRenderable> render)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(format);
        ArgumentNullException.ThrowIfNull(render);
        if (format.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-')))
            throw new ArgumentException("格式名称仅支持字母、数字、下划线和连字符。", nameof(format));

        _formats[format] = render;
        return this;
    }

    /// <summary>注册一个按指定宽度渲染的格式；写文件时用它避免表格被折断。</summary>
    internal SpectreLogOptions RegisterFormat(string format, Func<object?, int, IRenderable> render, int width)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(format);
        ArgumentNullException.ThrowIfNull(render);

        _formats[format] = (value, _) => render(value, width);
        return this;
    }

    /// <summary>内置专用格式；构造时一次性注册，避免每个 Provider 重复注册。</summary>
    internal void RegisterDefaultFormats() => SpectreLogFormats.RegisterDefaults(this);

    internal bool TryGetFormat(string format, out Func<object?, SpectreObjectPrinter, IRenderable>? render)
        => _formats.TryGetValue(format, out render);

    #endregion

    /// <summary>
    /// <see cref="FilePath"/> 是否包含 <c>{Date}</c> 占位符。
    /// 含占位符时写入方需在跨天后重新解析路径并切换文件，否则常驻进程会一直写启动当天的文件名。
    /// </summary>
    internal bool HasDateToken
        => FilePath is { } path && path.Contains("{Date}", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 解析 <c>{Date}</c> 占位符、展开环境变量，并把相对路径转成基于应用目录的绝对路径。
    /// 相对路径基于 <see cref="AppContext.BaseDirectory"/> 而非当前工作目录，
    /// 避免进程工作目录漂移后日志写到别处。
    /// </summary>
    public string ResolveFilePath(DateTime now) => SpectreLogPath.Resolve(FilePath!, now);

    internal static FrozenDictionary<LogLevel, string> CreateDefaultLogLevelColors()
        => new Dictionary<LogLevel, string>
        {
            { LogLevel.Trace, "grey" },
            { LogLevel.Debug, "grey" },
            { LogLevel.Information, "green" },
            { LogLevel.Warning, "yellow" },
            { LogLevel.Error, "red" },
            { LogLevel.Critical, "red bold" }
        }.ToFrozenDictionary();

    static void ThrowInvalidFullMode(BoundedChannelFullMode value)
        => throw new ArgumentOutOfRangeException(nameof(value), value,
            "QueueFullMode 只支持 DropWrite / DropOldest / Wait。");

    /// <summary>最终生效的时间源，避免每条日志重复判空。</summary>
    internal TimeProvider Clock => TimeProvider ?? TimeProvider.System;

    /// <summary>
    /// 按 <see cref="UseLocalTime"/> 取当前时间。
    /// 文件内容的 Timestamp 与 <c>{Date}</c> 占位符都走这里，保证两者时区一致。
    /// </summary>
    internal DateTimeOffset Now() => UseLocalTime ? Clock.GetLocalNow() : Clock.GetUtcNow();
}

/// <summary>日志文件路径解析：展开环境变量与 <c>{Date}</c> 占位符，并把相对路径锚定到应用目录。</summary>
internal static class SpectreLogPath
{
    /// <summary>解析 <paramref name="path"/>；相对路径基于 <see cref="AppContext.BaseDirectory"/>。</summary>
    public static string Resolve(string path, DateTime now)
    {
        var resolved = Environment.ExpandEnvironmentVariables(path);
        if (resolved.Contains("{Date}", StringComparison.OrdinalIgnoreCase))
        {
            resolved = resolved.Replace("{Date}", now.ToString("yyyy-MM-dd"), StringComparison.OrdinalIgnoreCase);
        }
        if (!Path.IsPathRooted(resolved))
        {
            resolved = Path.Combine(AppContext.BaseDirectory, resolved);
        }
        return resolved;
    }
}

/// <summary>日志文件的输出格式。</summary>
public enum SpectreLogFileFormat
{
    /// <summary>
    /// 与 Spectre 控制台同源的纯文本：时间戳、级别、Category、消息，专用格式退化为等宽文本。
    /// </summary>
    Text,

    /// <summary>
    /// JSON Lines：每条日志一行 JSON，包含时间戳、级别、Category、EventId、
    /// 消息模板、结构化属性、作用域与异常，便于结构化检索。
    /// </summary>
    Json
}

/// <summary>文件写入失败时抛出的诊断信息，供 <see cref="SpectreLogOptions.FileWriteErrorHandler"/> 决策。</summary>
/// <param name="FileName">失败时正在写入的物理文件路径。</param>
/// <param name="Exception">底层异常。</param>
public readonly record struct FileWriteError(string FileName, Exception Exception);
