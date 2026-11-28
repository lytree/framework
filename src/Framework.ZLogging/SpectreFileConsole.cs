using Spectre.Console;
using Spectre.Console.Rendering;
using System.Text;

namespace Framework.ZLogging;

/// <summary>
/// 文件版 <see cref="AnsiConsole"/> 的配置。
/// </summary>
public sealed class SpectreFileConsoleOptions
{
    /// <summary>目标文件路径。支持 <c>{Date}</c> 占位符、环境变量与相对路径（基于应用目录）。</summary>
    public string? FilePath { get; set; }

    /// <summary>为 <c>true</c> 追加写入；为 <c>false</c> 覆盖已有文件。默认追加。</summary>
    public bool Append { get; set; } = true;

    /// <summary>文件编码。默认不带 BOM 的 UTF-8。</summary>
    public Encoding Encoding { get; set; } = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    int _width = 120;

    /// <summary>
    /// 渲染宽度，默认 120。<c>0</c> 表示不折行（内部使用足够大的宽度），
    /// 适合表格 / 面板等需要完整展开的结构。
    /// </summary>
    public int Width
    {
        get => _width;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _width = value;
        }
    }

    /// <summary>每次写入后是否立即刷盘。默认 <c>true</c>，保证文件内容随时可读。</summary>
    public bool AutoFlush { get; set; } = true;
}

/// <summary>
/// 把 Spectre.Console 的渲染能力接到文件上：实现 <see cref="IAnsiConsole"/>，
/// 因此 <c>Table</c> / <c>Panel</c> / <c>Tree</c> / <c>Rule</c> / <c>Text</c> / <c>Markup</c>
/// 等所有 <see cref="IRenderable"/> 都能原样写入文件。
///
/// <para>输出为无 ANSI 转义的纯文本（<see cref="AnsiSupport.No"/>），
/// 同时保留边框、表格等结构；写入通过内部锁串行化，
/// 避免多个线程同时渲染时把内容交叉写坏。</para>
///
/// <para>插值：
/// 纯文本用 <see cref="SpectreFileConsoleExtensions.WriteInterpolated"/> /
/// <see cref="SpectreFileConsoleExtensions.WriteLineInterpolated"/>；
/// 带样式用 Spectre 自带的 <c>MarkupInterpolated</c> / <c>MarkupLineInterpolated</c>。</para>
/// </summary>
public sealed class SpectreFileConsole : IAnsiConsole, IDisposable, IAsyncDisposable
{
    /// <summary>渲染「不折行」用的宽度；取较大值以容纳表格，但避免 Spectre 的 int.MaxValue 溢出。</summary>
    internal const int NoWrapWidth = 20_000;

    readonly IAnsiConsole inner;
    readonly FileStream stream;
    readonly StreamWriter writer;
    readonly bool autoFlush;
    readonly object gate = new();
    int disposed;

    SpectreFileConsole(IAnsiConsole inner, FileStream stream, StreamWriter writer, string fileName, bool autoFlush)
    {
        this.inner = inner;
        this.stream = stream;
        this.writer = writer;
        this.autoFlush = autoFlush;
        FileName = fileName;
    }

    /// <summary>当前写入的物理文件路径（已展开 <c>{Date}</c> 与环境变量）。</summary>
    public string FileName { get; }

    /// <summary>创建一个写入文件的 <see cref="IAnsiConsole"/>。</summary>
    /// <param name="filePath">目标文件路径，支持 <c>{Date}</c> 占位符。</param>
    /// <param name="configure">在默认配置之上做覆盖。</param>
    public static SpectreFileConsole Create(string filePath, Action<SpectreFileConsoleOptions>? configure = null)
    {
        var options = new SpectreFileConsoleOptions { FilePath = filePath };
        configure?.Invoke(options);
        return Create(options);
    }

    /// <summary>用已构造好的配置创建文件控制台。</summary>
    public static SpectreFileConsole Create(SpectreFileConsoleOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.FilePath);

        var path = SpectreLogPath.Resolve(options.FilePath!, DateTime.Now);
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        var stream = new FileStream(
            path,
            options.Append ? FileMode.Append : FileMode.Create,
            FileAccess.Write,
            FileShare.ReadWrite | FileShare.Delete,
            4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        var writer = new StreamWriter(stream, options.Encoding, 4096, leaveOpen: true)
        {
            AutoFlush = false,
            NewLine = "\n"
        };

        var inner = AnsiConsole.Create(new AnsiConsoleSettings
        {
            // 文件里不要 ANSI 转义序列，否则普通编辑器会显示乱码。
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Interactive = InteractionSupport.No,
            Out = new AnsiConsoleOutput(writer)
        });
        inner.Profile.Width = options.Width == 0 ? NoWrapWidth : options.Width;

        return new SpectreFileConsole(inner, stream, writer, path, options.AutoFlush);
    }

    /// <inheritdoc />
    public Profile Profile => inner.Profile;

    /// <inheritdoc />
    public IAnsiConsoleCursor Cursor => inner.Cursor;

    /// <inheritdoc />
    public IAnsiConsoleInput Input => inner.Input;

    /// <inheritdoc />
    public IExclusivityMode ExclusivityMode => inner.ExclusivityMode;

    /// <inheritdoc />
    public RenderPipeline Pipeline => inner.Pipeline;

    /// <inheritdoc />
    public void Clear(bool home)
    {
        ThrowIfDisposed();
        lock (gate)
        {
            inner.Clear(home);
            FlushCore();
        }
    }

    /// <inheritdoc />
    public void Write(IRenderable renderable)
    {
        ThrowIfDisposed();
        lock (gate)
        {
            inner.Write(renderable);
            FlushCore();
        }
    }

    /// <inheritdoc />
    public void WriteAnsi(Action<AnsiWriter> action)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(action);
        lock (gate)
        {
            inner.WriteAnsi(action);
            FlushCore();
        }
    }

    /// <summary>立即把缓冲内容刷到磁盘。</summary>
    public void Flush()
    {
        ThrowIfDisposed();
        lock (gate) writer.Flush();
    }

    void FlushCore()
    {
        if (autoFlush) writer.Flush();
    }

    void ThrowIfDisposed()
        => ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) == 1, this);

    /// <summary>刷盘并关闭文件句柄。</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 1) return;

        lock (gate)
        {
            try { writer.Flush(); }
            catch (Exception) { /* 关闭阶段的异常不应影响调用方 */ }
            writer.Dispose();
            stream.Dispose();
        }
    }

    /// <summary>异步刷盘并关闭文件句柄。</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 1) return;

        try { await writer.FlushAsync().ConfigureAwait(false); }
        catch (Exception) { /* 关闭阶段的异常不应影响调用方 */ }
        await writer.DisposeAsync().ConfigureAwait(false);
        await stream.DisposeAsync().ConfigureAwait(false);
    }
}

/// <summary>
/// 文件控制台的插值输出扩展。样式插值直接用 Spectre 的
/// <c>MarkupInterpolated</c> / <c>MarkupLineInterpolated</c>，这里只补纯文本插值。
/// </summary>
public static class SpectreFileConsoleExtensions
{
    /// <summary>把插值字符串作为纯文本写入（不解析 Markup，方括号原样保留）。</summary>
    public static void WriteInterpolated(this IAnsiConsole console, FormattableString text)
    {
        ArgumentNullException.ThrowIfNull(console);
        ArgumentNullException.ThrowIfNull(text);
        console.Write(FormattableString.Invariant(text));
    }

    /// <summary>把插值字符串作为纯文本写入，并换行。</summary>
    public static void WriteLineInterpolated(this IAnsiConsole console, FormattableString text)
    {
        ArgumentNullException.ThrowIfNull(console);
        ArgumentNullException.ThrowIfNull(text);
        console.WriteLine(FormattableString.Invariant(text));
    }
}
