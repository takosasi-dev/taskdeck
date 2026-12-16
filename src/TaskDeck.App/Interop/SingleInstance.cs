using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using TaskDeck.App.Services;

namespace TaskDeck.App.Interop;

/// <summary>
/// 多重起動防止（F-095）。Mutex で1つに絞り、2つ目の起動は名前付きパイプで1つ目に引数を渡して終わる。
/// 名前は AppPaths.InstanceKey（開発時はデータフォルダごとに別）＋ユーザー名。
/// パイプの形: 2つ目が引数の配列を JSON 1行で送り、1つ目が結果の数字を1行で返す（--add の終了コード。ただの起動は 0）。
/// </summary>
public sealed class SingleInstance : IDisposable
{
    private static readonly UTF8Encoding Utf8 = new(false);

    private readonly Mutex _mutex;
    private readonly string _pipeName;
    private readonly CancellationTokenSource _cts = new();

    private SingleInstance(Mutex mutex, string pipeName)
    {
        _mutex = mutex;
        _pipeName = pipeName;
    }

    /// <summary>最初の1つなら SingleInstance を返す。既に起動していれば null。</summary>
    public static SingleInstance? TryAcquire(string instanceKey)
    {
        var mutex = new Mutex(initiallyOwned: true, $@"Local\{instanceKey}", out var createdNew);
        if (!createdNew)
        {
            mutex.Dispose();
            return null;
        }
        return new SingleInstance(mutex, PipeName(instanceKey));
    }

    /// <summary>
    /// 起動済みのインスタンスに引数を送り、返事（数字）を待つ。つながらなければ null（まだ待ち受けていない・起動していない）。
    /// つないだ後の失敗（返事が無い・時間切れ・読めない返事）と、古い版の受け口（送るだけの形）には AddExitCode.Failed。
    /// </summary>
    public static async Task<int?> SendAsync(string instanceKey, IReadOnlyList<string> args, TimeSpan connectTimeout, TimeSpan replyTimeout)
    {
        await using var client = new NamedPipeClientStream(".", PipeName(instanceKey), PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            await client.ConnectAsync((int)connectTimeout.TotalMilliseconds);
        }
        catch (TimeoutException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return AddExitCode.Failed;
        }
        using var cts = new CancellationTokenSource(replyTimeout);
        try
        {
            await using (var writer = new StreamWriter(client, Utf8, leaveOpen: true))
            {
                await writer.WriteLineAsync(JsonSerializer.Serialize(args).AsMemory(), cts.Token);
                await writer.FlushAsync(cts.Token);
            }
            using var reader = new StreamReader(client, Utf8, false, 256, leaveOpen: true);
            var reply = await reader.ReadLineAsync(cts.Token);
            return ParseReply(reply);
        }
        catch (OperationCanceledException)
        {
            return AddExitCode.Failed;
        }
        catch (IOException)
        {
            return AddExitCode.Failed;
        }
    }

    /// <summary>返事の行を終了コードにする。はっきり 0 か 3 と読めたときだけその値、他は 4。</summary>
    internal static int ParseReply(string? reply) =>
        int.TryParse(reply, NumberStyles.None, CultureInfo.InvariantCulture, out var code) && code is AddExitCode.Added or AddExitCode.Empty
            ? code
            : AddExitCode.Failed;

    /// <summary>
    /// --add の呼び手。届くまで送り直し、つながらなければ一度だけ常駐を起こす（startResident。起こせなければ false）。
    /// budget を使い切ったら AddExitCode.Failed（呼び手は 5 秒で待つのをやめるので、それより短くする）。
    /// send には残り時間を渡す。
    /// </summary>
    public static async Task<int> SendWithStartAsync(Func<TimeSpan, Task<int?>> send, Func<bool> startResident, TimeSpan budget)
    {
        var watch = Stopwatch.StartNew();
        var started = false;
        while (budget - watch.Elapsed is var left && left > TimeSpan.Zero)
        {
            if (await send(left) is { } code)
            {
                return code;
            }
            if (!started)
            {
                if (!startResident())
                {
                    return AddExitCode.Failed;
                }
                started = true;
            }
            await Task.Delay(TimeSpan.FromMilliseconds(200));
        }
        return AddExitCode.Failed;
    }

    /// <summary>
    /// 2つ目の起動からの引数を待ち受ける（バックグラウンド）。onRequest はパイプのスレッドで呼ばれ、返した数字を返事にする。
    /// </summary>
    public void StartListening(Func<string[], Task<int>> onRequest, ILogger logger)
    {
        var token = _cts.Token;
        _ = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await using var server = new NamedPipeServerStream(
                        _pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                    await server.WaitForConnectionAsync(token);
                    string[] args;
                    using (var reader = new StreamReader(server, Utf8, false, 1024, leaveOpen: true))
                    {
                        var line = await reader.ReadLineAsync(token);
                        args = line is null ? [] : JsonSerializer.Deserialize<string[]>(line) ?? [];
                    }
                    var code = await onRequest(args);
                    await using (var writer = new StreamWriter(server, Utf8, leaveOpen: true))
                    {
                        await writer.WriteLineAsync(code.ToString(CultureInfo.InvariantCulture).AsMemory(), token);
                        await writer.FlushAsync(token);
                    }
                    // 返事を読み終わるまで閉じない（先に閉じると呼び手が読めないことがある）
                    server.WaitForPipeDrain();
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (IOException ex)
                {
                    logger.LogWarning(ex, "起動済みインスタンスへの合図を受け取れませんでした");
                }
                catch (JsonException ex)
                {
                    logger.LogWarning(ex, "起動済みインスタンスへの合図を読めませんでした");
                }
            }
        }, token);
    }

    public void Dispose()
    {
        _cts.Cancel();
        _cts.Dispose();
        _mutex.Dispose();
    }

    private static string PipeName(string instanceKey) => $"{instanceKey}-{Environment.UserName}";
}
