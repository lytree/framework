# YLFramework.ZLogging

基于 [Spectre.Console](https://spectreconsole.net/) 的彩色控制台日志 + 异步文件输出扩展。**不依赖 ZLogger**，
`ILoggerProvider` / `ILogger` 均为自研实现，仅依赖 `Microsoft.Extensions.Logging` 与 `Spectre.Console`。

## 功能概览

| 文件 | 类型 | 作用 |
|------|------|------|
| `SpectreLogOptions.cs` | `SpectreLogOptions` | 配置项：时间格式、级别颜色、队列策略、文件路径 / 滚动 / 编码 / 刷盘、专用格式注册 |
| `SpectreConsoleLoggerProvider.cs` | `SpectreConsoleLoggerProvider` / `SpectreLogProcessor` / `SpectreLogger` | `ILoggerProvider` + `ISupportExternalScope`；后台单消费者统一处理控制台与文件双输出 |
| `SpectreLogEntry.cs` | `SpectreLogEntry` / `SpectreMessageFormatter` | 调用线程上的结构化参数快照；消息模板解析与专用格式切分 |
| `FileLogWriter.cs` | `FileLogWriter` | 长连接 `FileStream` + 批量写 + 按体积滚动 + 断连重连 + IO 退避重试 |
| `JsonLogFormatter.cs` | `JsonLogFormatter` | JSON Lines 落盘：每条日志一行 JSON，含结构化属性与异常 |
| `SpectreFileConsole.cs` | `SpectreFileConsole` | 文件版 `IAnsiConsole`：所有 Spectre 渲染对象与插值直接写入文件 |
| `SpectreObjectPrinter.cs` | `SpectreObjectPrinter` | 任意对象 → 表格 / 树 / JSON / 十六进制；循环引用与深度保护 |
| `SpectreLogFormats.cs` | 内置格式注册 | `{Value:table}`、`{Value:panel}`、`{Value:json}` 等指令的默认实现 |
| `SpectreLoggingExtensions.cs` | `SpectreLoggingExtensions` | 注册扩展：仅控制台 / 仅文件 / 双输出 |
| `SpectreLogInterpolatedStringHandlers.cs` | `SpectreLogInterpolatedExtensions` | ZLogger 风格 `$"..."` 插值日志（模板 + 结构化参数） |

## 快速上手

```csharp
// 1) 仅控制台（不设 FilePath，不产生文件）
builder.Logging.AddSpectreConsole(options =>
{
    options.TimeFormat = "HH:mm:ss.fff";
    options.IncludeScopes = true;
});

// 2) 控制台 + 文件（异步批量写）
builder.Logging.AddSpectreConsoleAndFile("logs/app.log", options =>
{
    options.FileSizeLimitBytes = 64 * 1024 * 1024; // 单文件上限，超过后滚动
    options.MaxRollingFiles = 10;                  // 最多保留 10 个文件（含基文件）
    options.FileAppend = true;
});

// 3) 纯文件（CLI / 服务端后台日志）：该方法默认就关闭控制台
builder.Logging.AddSpectreFile("logs/app-{Date}.log", options =>
{
    options.FileSizeLimitBytes = 64 * 1024 * 1024;
});

// 需要「写文件但也要控制台」时，用 AddSpectreFile 并把 ConsoleOutput 改回 true 同样可以
builder.Logging.AddSpectreFile("logs/app.log", options => options.ConsoleOutput = true);
```

三个入口的差异只有两点：是否预置 `FilePath`、是否预置 `ConsoleOutput = false`。
`configure` 委托在预置之后执行，所以任何预置都可以被覆盖。

## 完整示例

一个可直接放进 `Program.cs` 的控制台 / 常驻服务示例：终端看 Info、文件留 Debug，按天分文件并按体积滚动，
Provider 的生命周期交给 DI 容器托管。

```csharp
using Framework.ZLogging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

var builder = Host.CreateApplicationBuilder(args);

// 先清掉默认控制台 Provider，避免与 Spectre 重复输出。
builder.Logging.ClearProviders();
builder.Logging.SetMinimumLevel(LogLevel.Debug); // 全局放开，链路级过滤再各自收紧
builder.Logging.AddSpectreConsoleAndFile("logs/app-{Date}.log", options =>
{
    options.TimeFormat = "yyyy-MM-dd HH:mm:ss.fff";
    options.UseLocalTime = true;                  // 时间戳与 {Date} 都用本地时区
    options.IncludeScopes = true;
    options.MaxMessageLength = 16 * 1024;         // 超长报文入队前截断
    options.ConsoleMinimumLevel = LogLevel.Information;
    options.FileMinimumLevel = LogLevel.Debug;
    options.FileSizeLimitBytes = 64 * 1024 * 1024;
    options.MaxRollingFiles = 10;                 // 含基文件共 10 个
});

using var host = builder.Build();

var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Demo");

logger.LogInformation("服务启动，进程号 {Pid}", Environment.ProcessId);
logger.LogDebug("这条只写入文件，不出现在终端");
logger.LogWarning("订单 {OrderId} 金额异常：{Amount}", 1001, 99.5m);

// 对象直接可视化：table / panel / json / hex 等指令见下文
logger.LogInformation("配置 {Config:table}", new { Host = "0.0.0.0", Port = 8080 });

try
{
    throw new InvalidOperationException("模拟异常");
}
catch (Exception ex)
{
    logger.LogError(ex, "处理订单失败 {OrderId}", 1001);
}

host.Run();
```

要点：

- 不要用 `builder.Logging.AddProvider(new SpectreConsoleLoggerProvider(...))` 传入外部实例，`LoggerFactory` 不负责释放它，文件句柄会一直占用到进程结束；用上面的扩展方法注册即可。
- 进程正常退出时容器会调用 `DisposeAsync` 排空队列并关闭文件；强制结束进程时缓冲区里最多一个刷盘周期（默认 1 秒）的日志可能丢失。
- 日志文件路径支持 `{Date}` 占位符，常驻进程跨零点会自动切换到新一天的文件。

## 文件输出格式

默认把日志写成与控制台同源的纯文本；把 `FileFormat` 设为 `Json` 即可切换为 JSON Lines
（每条日志一行 JSON，便于 Elasticsearch / Loki 等按字段检索）：

```csharp
builder.Logging.AddSpectreConsoleAndFile("logs/app-{Date}.log", options =>
{
    options.FileFormat = SpectreLogFileFormat.Json;
});
```

```json
{"Timestamp":"2026-11-28T10:00:00.0000000+00:00","LogLevel":"Information","Category":"Order","EventId":42,"EventIdName":"OrderPlaced","MessageTemplate":"下单 {OrderId} 金额 {Amount}","Message":"下单 7 金额 99.5","Properties":{"OrderId":7,"Amount":99.5},"Scopes":"request-1"}
```

字段约定：

| 字段 | 说明 |
|------|------|
| `Timestamp` | ISO 8601（带偏移量） |
| `LogLevel` | `LogLevel` 枚举名，如 `Information` |
| `Category` | 日志类别 |
| `EventId` / `EventIdName` | 仅在 `EventId` 非零或有名称时出现 |
| `MessageTemplate` / `Message` | 原始模板与渲染后的消息 |
| `Properties` | 结构化参数，按占位符名称原样序列化 |
| `Scopes` | 启用 `IncludeScopes` 时出现 |
| `Exception` | 类型、消息、堆栈与内部异常链 |

`Properties` 默认原样序列化；大集合、图片字节等会把单行 JSON 撑得很大。
需要限制单条属性值时设置 `JsonMaxPropertyLength`：

```csharp
options.JsonMaxPropertyLength = 2048;
```

超限时字符串截断并追加 `…`；`byte[]` 变为 `<byte[长度] 前 16 字节十六进制>` 摘要；
其余对象先序列化为 JSON，超长则整体降级为带省略号的字符串，保证每行仍是合法 JSON。

## 时区、消息截断与链路分级

```csharp
builder.Logging.AddSpectreConsoleAndFile("logs/app-{Date}.log", options =>
{
    // 时间戳按本地时区输出（默认），{Date} 也用同一个时区；false 则两者都改用 UTC。
    options.UseLocalTime = true;

    // 单条消息上限：超长模板 / 字符串实参在入队前就被截断，保护内存与磁盘。
    options.MaxMessageLength = 16 * 1024;

    // 两条链路各留各的级别：终端只看 Info，文件仍保留 Debug。
    options.ConsoleMinimumLevel = LogLevel.Information;
    options.FileMinimumLevel = LogLevel.Debug;
});
```

- 时间戳与 `{Date}` 文件名共用 `UseLocalTime`，不会再出现“文件名是本地日期、内容是 UTC”的错位。
- `MaxMessageLength = 0`（默认）不截断；正数时截断处追加 `…<截断 N 字符>`，JSON 模式下的 `Properties` 字符串同样受限。
- 链路级过滤在 `LoggerFactory` 全局过滤之后生效；要看到 `Debug`，全局最低级别也必须放开到 `Debug`。

## 文件写入方案

| 关注点 | 做法 | 原因 |
|--------|------|------|
| 写入模式 | `FileOptions.Asynchronous \| SequentialScan` | 走异步 IO 路径并提示顺序访问，让 OS 合并写 |
| 共享模式 | `FileShare.ReadWrite \| Delete` | `tail -f` / VS 可实时读取；logrotate 可在写入期间搬走文件 |
| 刷盘 | 批末或定时器（默认 1s），不用 `AutoFlush` | 每条都 flush 会把吞吐拖垮一个数量级 |
| 批量 | 单批最多 100 条，一次 `WriteAsync` | 摊薄系统调用次数 |
| 按天分文件 | 路径含 `{Date}` 时按本地日期命名，**跨零点自动切换到新一天的文件** | 常驻进程不重启也能按天归档 |
| 按体积滚动 | 超过 `FileSizeLimitBytes` 切到 `_1`、`_2`…，序号循环覆盖 | 磁盘占用有上界；基文件永不删除 |
| 断连 | 每 100 次写入检查文件是否还在，不在则重连 | 外部删除 / 移动后句柄会静默失效 |
| 瞬时错误 | `IOException` 线性退避重试 3 次 | 抗住 logrotate 搬文件时的短暂冲突 |

生命周期由 DI 容器托管：容器释放时调用 `DisposeAsync` 排空队列并关闭文件句柄。
**注意**：不要用 `builder.AddProvider(new SpectreConsoleLoggerProvider(...))` 传入外部实例——
`LoggerFactory` 不负责释放外部实例，日志文件句柄会一直占用到进程结束。

## 文件版 AnsiConsole

`SpectreFileConsole` 实现 `IAnsiConsole`，因此 Spectre.Console 的所有输出格式
（`Table` / `Panel` / `Tree` / `Rule` / `Text` / `Markup` / `BarChart` …）都能原样写入文件：

```csharp
using var console = SpectreFileConsole.Create("logs/ui-{Date}.log", options =>
{
    options.Width = 0;         // 0 = 不折行，表格完整展开
    options.Append = true;
    options.AutoFlush = true;
});

console.Write(new Table()
    .AddColumn("Name").AddColumn("Age")
    .AddRow("Alice", "30"));
console.Write(new Panel("处理完成"));
console.Write(new Rule("分隔线"));

// 纯文本插值（方括号原样保留，不解析 Markup）
console.WriteInterpolated($"处理 {count} 条记录");
console.WriteLineInterpolated($"耗时 {elapsed.TotalMilliseconds:F0} ms");

// 带样式插值（Spectre 自带；插值值中的方括号会自动转义）
console.MarkupLineInterpolated($"[green]完成 {name}[/]");
```

- 输出为**无 ANSI 转义**的纯文本，但保留表格边框等结构，普通编辑器可直接阅读。
- `Width = 0` 表示不折行；默认 120。
- 写入内部加锁串行化，可从多个线程调用。
- 与日志 Provider 的文件输出相互独立；**不要配置成同一个文件路径**，否则两个写入方会互相覆盖。
- 支持 `{Date}` 占位符、环境变量与相对路径（基于应用目录），默认无 BOM 的 UTF-8。

## ZLogger 风格插值日志

`ZLog*` 扩展用 C# 插值字符串处理器把 `$"..."` 直接变成「消息模板 + 结构化参数」，
不需要再写 `{Name}` 占位符：

```csharp
logger.ZLogInformation($"用户 {user} 下单 {orderId}");
logger.ZLogError(exception, $"支付失败 {orderId}，金额 {amount:N2}");
logger.ZLog(LogLevel.Warning, $"重试第 {attempt} 次");
```

- 属性名取自表达式的源码文本（`CallerArgumentExpression`），JSON 落盘可直接按字段检索；
- 格式说明符照常生效（`{amount:N2}`），Spectre 指令同样可用（`{order:table}`）；
- 复杂对象仍按自动转储规则展开（`{order}`）；
- 级别未启用时处理器直接跳过，不构建模板与参数；
- 需要显式命名时用 `(名称, 值)` 元组：`$"{(Name: \"id\", Value: orderId)}"`。

> 方法名必须带 `ZLog` 前缀：`LogInformation` 等实例方法优先于扩展方法，直接写
> `logger.LogInformation($"...")` 会走 Microsoft 原生实现，插值结果被当成普通消息文本。

## 与 Live / Progress 共存

默认使用自建的非交互 console。若应用自己用 `AnsiConsole` 做动态显示，把同一个实例传给日志：

```csharp
options.Console = AnsiConsole.Console;
```

Spectre 的渲染钩子会把日志行滚动到 Live / Progress 区域上方，避免互相覆盖；
共享实例由应用负责释放，本包不会对它调用 `Dispose`，`ConsoleRenderWidth` 也不会修改它的 `Profile`。

## 自定义指令（消息模板专用格式）

在消息模板里用 `{参数:指令}` 指定渲染方式：

```csharp
logger.LogInformation("订单 {Order:table}", order);        // 表格
logger.LogInformation("详情 {Order:panel}", order);       // 面板
logger.LogInformation("原始报文 {Raw:json}", payload);     // 缩进 JSON
logger.LogInformation("结构体 {Data:obj}", data);          // 对象转储
logger.LogInformation("内存 {Bytes:hex}", bytes);         // 十六进制
logger.LogInformation("异常 {Ex:exception}", ex);         // Spectre 异常视图
logger.LogInformation("截图 {Path:image}", path);         // 图片元数据摘要
```

内置指令：`obj` `table` `dump` `dumptext` `array` `dictionary` `tuple` `datatable` `dataset`
`enum` `guid` `time` `type` `task` `lazy` `vertical` `horizontal` `json` `text` `markup`
`panel` `tree` `hex` `base64` `image` `exception`

`:image` 不依赖图像解码库，只输出路径、体积、修改时间、格式与前 64KB 的 SHA-256 指纹；
需要终端缩略图时可用 `RegisterFormat("image", ...)` 覆盖为 ImageSharp 渲染。

自定义自己的指令：

```csharp
options.RegisterFormat("money", (value, printer) => new Text($"￥{value:N2}"));
options.RegisterFormat("avatar", (value, printer) => LoadImage((string)value!));

logger.LogInformation("应付 {Amount:money}", 1234.5);   // ￥1,234.50
```

> ⚠️ **集合实参需显式装箱**：`logger.LogInformation("{Data:table}", array)` 会走
> `params object[]` 展开，把数组拆成多个占位符。要传整个集合请写
> `logger.LogInformation("{Data:table}", (object)array)`。

专用格式在控制台渲染为表格 / 面板，在日志文件中退化为等宽纯文本——信息不丢失，但控制台的
ANSI 颜色不会写入文件。

## 自动对象转储（Dumpify 风格）

未加指令的复杂对象实参默认就会自动展开，不需要写 `:obj`：

```csharp
logger.LogInformation("订单 {Order}", order);             // 单个对象 → 竖表
logger.LogInformation("列表 {Items}", (object)items);     // 对象集合 → 横表
logger.LogInformation("字典 {Map}", (object)map);         // 键值表
```

正文里保留 `<0: Order>` 占位提示，随后附上展开内容。自动判断规则：

| 值 | 行为 |
|----|------|
| 标量（`int` / `string` / `DateTime` / `Guid` …） | 原样内联 |
| `Exception` / `IRenderable` | 原样内联（异常另有专门链路） |
| 自带 `ToString` 的类型（`Version` / `IPAddress` …） | 原样内联 |
| 标量集合（`int[]` / `string[]`） | 原样内联为 `1, 2, 3` |
| record / 匿名类型 / 元组 / 元素为复杂对象的集合 | 自动展开 |

布局由 `ObjectPrinter.DumpOptions.Table.Layout` 控制，默认 `Auto`：单个对象竖表、
对象集合横表、字典键值表。显式指令（`{Data:json}`、`{Data:panel}` 等）始终优先。
需要回到纯 `ToString()` 行为时关闭：

```csharp
options.AutoDumpComplexArguments = false;
```

## 需要注意的行为约定

| 约定 | 说明 |
|------|------|
| 级别过滤分两层 | 全局级别仍由 `LoggerFactory` 的 rules（`SetMinimumLevel` / `AddFilter`）决定；本包的 `ConsoleMinimumLevel` / `FileMinimumLevel` 是在此之上的链路内二次过滤，两者叠加生效 |
| `AddSpectreFile` 默认关闭控制台 | 它预置 `ConsoleOutput = false`；双输出请用 `AddSpectreConsoleAndFile`，或在 `configure` 里改回 `true` |
| `QueueFullMode` 的实际语义 | 生产侧用 `ChannelWriter.TryWrite`，绝不阻塞业务线程：`DropOldest` 挤掉最旧一条、`DropWrite` 丢弃新消息、`Wait` 因 `TryWrite` 不等待而等价于丢弃。不允许丢日志请调大 `QueueCapacity` |
| `MaxRollingFiles` 含基文件 | `= 5` 表示「基文件 + 4 个 `_N` 滚动文件」；基文件永不淘汰，只有带序号的滚动文件按最后写入时间淘汰 |
| 文件内容默认是纯文本 | `FileFormat = Text` 时控制台的 ANSI 颜色不会写入文件，专用格式（表格 / 面板）退化为等宽文本；`Json` 模式下改为 JSON Lines |
| 文件写入失败不冒泡 | 统一走 `FileWriteErrorHandler` / `InternalErrorLogger`，文件不可写时静默降级，控制台链路不受影响 |

## 性能设计

- **调用线程只做快照**：结构化参数在 `ILogger.Log` 内同步物化为不可变条目，
  避免把 `TState` 引用泄漏到后台线程（`Log` 一返回调用方即可改写状态对象）。
- **后台单消费者**：消费队列固定 1 个读取者，控制台输出天然串行。
  这点很关键——`AnsiConsole` 本身并非线程安全，单消费者省掉了一层锁和一处死锁风险。
- **队列满不阻塞**：默认 `BoundedChannelFullMode.DropWrite`，丢弃新消息并立即返回，
  绝不阻塞业务线程。`Wait` 不会真正等待（`TryWrite` 不阻塞），需要不丢日志请调大 `QueueCapacity`。
- **日志失败不影响业务**：所有异常在内部捕获并交给 `InternalErrorLogger`，绝不冒泡打断业务代码。

## 配置项速查

| 分类 | 属性 | 默认值 |
|------|------|--------|
| 通用 | `TimeFormat` | `yyyy-MM-dd HH:mm:ss` |
| | `UseLocalTime` | `true`（`false` 时按 UTC 输出，`{Date}` 同步改用 UTC 日期） |
| | `MaxMessageLength` | `0`（不限制；设正数后超长模板 / 字符串实参会截断） |
| | `LogLevelColors` | 各级别默认配色（`FrozenDictionary`） |
| | `IncludeScopes` | `false` |
| | `TimeProvider` | `TimeProvider.System` |
| | `InternalErrorLogger` | `null` |
| 队列 | `QueueCapacity` | `12000` |
| | `QueueFullMode` | `DropWrite`（`DropOldest` / `Wait` 亦可显式设置，语义见上表） |
| | `BatchSize` | `100` |
| 控制台 | `ConsoleOutput` | `true`（`AddSpectreFile` 会预置为 `false`） |
| | `Console` | `null`（自建非交互实例；可传入 `AnsiConsole.Console` 与 Live / Progress 共享） |
| | `ConsoleMinimumLevel` | `Trace`（仅过滤控制台链路） |
| | `ConsoleRenderWidth` | `0`（跟随终端） |
| 文件 | `FileFormat` | `Text`（可改为 `Json` 输出 JSON Lines） |
| | `JsonMaxPropertyLength` | `0`（不限制；正数限制单条 JSON 属性值长度） |
| | `FileMinimumLevel` | `Trace`（仅过滤文件链路） |
| | `FilePath` | `null`（支持 `{Date}` 占位并按天自动切换） |
| | `FileAppend` | `true` |
| | `FileEncoding` | 无 BOM 的 UTF-8 |
| | `FileSizeLimitBytes` | `0`（不滚动） |
| | `MaxRollingFiles` | `0`（不限制） |
| | `FlushInterval` | 1 秒 |
| | `FileRenderWidth` | `0`（不折行） |
| | `ShutdownTimeout` | 5 秒 |

## 版本

`2.0.0-alpha.1`，版本由本项目 csproj 的 `<Version>` 独立声明。
