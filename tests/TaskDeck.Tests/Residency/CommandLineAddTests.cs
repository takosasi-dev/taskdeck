using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using TaskDeck.App.Interop;
using TaskDeck.App.Services;
using TaskDeck.Core;
using TaskDeck.Core.Abstractions;
using TaskDeck.Core.Entities;
using TaskDeck.Core.Services;
using TaskDeck.Tests.TestSupport;

namespace TaskDeck.Tests.Residency;

/// <summary>
/// 外からタスクを1件足すコマンドライン（--add / --note / --plain、QuickGate 仕様書 §9.6）。
/// 引数の解釈・足す内容・終了コード・パイプの往復（本物の名前付きパイプ。窓は出さない）。時計は JST 2026-09-22（火）10:00。
/// </summary>
public class CommandLineAddTests
{
    private readonly FixedClock _clock = FixedClock.AtLocal(2026, 9, 22, 10, 0);
    private readonly ITaskRepository _tasks = Substitute.For<ITaskRepository>();
    private readonly UndoStack _stack = new();
    private readonly List<NewTaskRequest> _added = [];
    private readonly CommandLineAddService _service;

    public CommandLineAddTests()
    {
        _tasks.AddAsync(Arg.Any<NewTaskRequest>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var request = call.Arg<NewTaskRequest>();
            _added.Add(request);
            var task = new TaskItem { Title = request.Title };
            return Task.FromResult(new TaskMutationResult(new ChangeSet([], [task.Id], []), [task], [task]));
        });
        _service = new CommandLineAddService(
            new QuickInputParser(_clock), _tasks, new UndoService(_tasks, _stack, NullLogger<UndoService>.Instance), NullLogger<CommandLineAddService>.Instance);
    }

    public static TheoryData<string[], string?, string?, bool> ParseCases => new()
    {
        { ["--add", "牛乳を買う"], "牛乳を買う", null, false },
        { ["--add", "記事", "--note", "https://example.com/a"], "記事", "https://example.com/a", false },
        { ["--note", "https://example.com/a", "--add", "記事"], "記事", "https://example.com/a", false },
        { ["--add", "明日の天気", "--plain"], "明日の天気", null, true },
        { ["--add", "--note"], "--note", null, false },   // 値はトークン1つ（「--」で始まっていても値）
        { ["--add"], "", null, false },
        { ["--note", "メモだけ"], "", "メモだけ", false },
        { ["--plain"], "", null, true },
    };

    [Theory]
    [MemberData(nameof(ParseCases))]
    public void TryParse_AddArguments_ReadsLineNoteAndPlain(string[] args, string? line, string? note, bool plain)
    {
        Assert.Equal(new AddCommand(line!, note, plain), AddCommand.TryParse(args));
    }

    [Theory]
    [InlineData]
    [InlineData("--tray")]
    [InlineData("-ToastActivated")]
    public void TryParse_NotAnAddLaunch_ReturnsNull(params string[] args)
    {
        Assert.Null(AddCommand.TryParse(args));
    }

    [Fact]
    public void IsBackgroundStart_AddLaunch_IsTrue()
    {
        Assert.True(ShellService.IsBackgroundStart(["--add", "x"]));
        Assert.False(ShellService.IsBackgroundStart([]));
    }

    [Fact]
    public async Task AddAsync_QuickInputLineWithNote_ParsesLikeQuickInputAndSetsNotes()
    {
        var code = await _service.AddAsync(new AddCommand("企画書を出す 明日 #提出 !3", "https://example.com/a", false));

        Assert.Equal(AddExitCode.Added, code);
        var request = Assert.Single(_added);
        Assert.Equal("企画書を出す", request.Title);
        Assert.Equal("https://example.com/a", request.Notes);
        Assert.Equal(["提出"], request.TagNames);
        Assert.Equal(Priority.High, request.Priority);
        Assert.NotNull(request.DueAt);
        Assert.Equal(1, _stack.Count); // 取り消しに積む（Ctrl+Z で戻せる）
    }

    [Fact]
    public async Task AddAsync_Plain_KeepsLineAsTitleWithoutParsing()
    {
        var code = await _service.AddAsync(new AddCommand("  明日の天気 #晴れ !3  ", null, true));

        Assert.Equal(AddExitCode.Added, code);
        var request = Assert.Single(_added);
        Assert.Equal("明日の天気 #晴れ !3", request.Title);
        Assert.Null(request.DueAt);
        Assert.Empty(request.TagNames);
        Assert.Equal(Priority.None, request.Priority);
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("　", false)]
    [InlineData("\t\n", true)]
    public async Task AddAsync_EmptyLine_Returns3AndAddsNothing(string line, bool plain)
    {
        Assert.Equal(AddExitCode.Empty, await _service.AddAsync(new AddCommand(line, "メモ", plain)));
        await _tasks.DidNotReceiveWithAnyArgs().AddAsync(default!, default);
    }

    [Fact]
    public async Task AddAsync_RepositoryFails_Returns4()
    {
        _tasks.AddAsync(Arg.Any<NewTaskRequest>(), Arg.Any<CancellationToken>()).ThrowsAsync(new SqliteException("disk I/O error", 10));

        Assert.Equal(AddExitCode.Failed, await _service.AddAsync(new AddCommand("牛乳を買う", null, false)));
        Assert.Equal(0, _stack.Count);
    }

    [Theory]
    [InlineData("0", 0)]
    [InlineData("3", 3)]
    [InlineData("4", 4)]
    [InlineData(null, 4)]
    [InlineData("", 4)]
    [InlineData("1", 4)]
    [InlineData("-0", 4)]
    [InlineData("abc", 4)]
    public void ParseReply_OnlyExplicit0Or3_ElseFailed(string? reply, int expected)
    {
        Assert.Equal(expected, SingleInstance.ParseReply(reply));
    }

    [Fact]
    public async Task SendAsync_RunningInstance_DeliversArgsAndReturnsReply()
    {
        var key = "TaskDeckTest-" + Guid.NewGuid().ToString("N");
        using var instance = SingleInstance.TryAcquire(key)!;
        string[]? received = null;
        instance.StartListening(args =>
        {
            received = args;
            return Task.FromResult(AddExitCode.Empty);
        }, NullLogger.Instance);

        // 改行・空の引数も崩れずに届く
        string[] sent = ["--add", "記事 #tag", "--note", "1行目\n2行目", ""];
        var code = await SingleInstance.SendAsync(key, sent, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));

        Assert.Equal(AddExitCode.Empty, code);
        Assert.Equal(sent, received);
    }

    [Fact]
    public async Task SendAsync_NoInstance_ReturnsNull()
    {
        var key = "TaskDeckTest-" + Guid.NewGuid().ToString("N");
        Assert.Null(await SingleInstance.SendAsync(key, ["--add", "x"], TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public async Task SendAsync_NoReplyInTime_ReturnsFailed()
    {
        var key = "TaskDeckTest-" + Guid.NewGuid().ToString("N");
        using var instance = SingleInstance.TryAcquire(key)!;
        var release = new TaskCompletionSource<int>();
        instance.StartListening(_ => release.Task, NullLogger.Instance);

        var code = await SingleInstance.SendAsync(key, ["--add", "x"], TimeSpan.FromSeconds(2), TimeSpan.FromMilliseconds(300));
        release.SetResult(AddExitCode.Added);

        Assert.Equal(AddExitCode.Failed, code);
    }

    [Fact]
    public async Task SendAsync_AfterTimedOutRequest_ListenerStillAnswers()
    {
        var key = "TaskDeckTest-" + Guid.NewGuid().ToString("N");
        using var instance = SingleInstance.TryAcquire(key)!;
        var first = new TaskCompletionSource<int>();
        var calls = 0;
        instance.StartListening(_ => ++calls == 1 ? first.Task : Task.FromResult(AddExitCode.Added), NullLogger.Instance);

        Assert.Equal(AddExitCode.Failed, await SingleInstance.SendAsync(key, ["--add", "x"], TimeSpan.FromSeconds(2), TimeSpan.FromMilliseconds(200)));
        first.SetResult(AddExitCode.Added); // 呼び手が去った後に返事を書く（受け側は IOException を受けて次を待つ）

        Assert.Equal(AddExitCode.Added, await SingleInstance.SendAsync(key, ["--add", "y"], TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task SendAsync_OldReceiveOnlyListener_ReturnsFailedWithoutThrowing()
    {
        // 0.1.x の常駐は受けるだけ（PipeDirection.In）で返事をしない
        var key = "TaskDeckTest-" + Guid.NewGuid().ToString("N");
        await using var old = new System.IO.Pipes.NamedPipeServerStream(
            $"{key}-{Environment.UserName}", System.IO.Pipes.PipeDirection.In, 1,
            System.IO.Pipes.PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.Asynchronous);
        var waiting = old.WaitForConnectionAsync();

        var code = await SingleInstance.SendAsync(key, ["--add", "x"], TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(500));

        Assert.Equal(AddExitCode.Failed, code);
        GC.KeepAlive(waiting);
    }

    [Fact]
    public async Task SendWithStartAsync_NotRunning_StartsResidentOnceThenReturnsReply()
    {
        var starts = 0;
        var attempts = 0;
        var code = await SingleInstance.SendWithStartAsync(
            _ => Task.FromResult(++attempts < 3 ? (int?)null : AddExitCode.Added),
            () => { starts++; return true; },
            TimeSpan.FromSeconds(4));

        Assert.Equal(AddExitCode.Added, code);
        Assert.Equal(1, starts);
        Assert.Equal(3, attempts);
    }

    [Fact]
    public async Task SendWithStartAsync_NeverReached_ReturnsFailedWithinBudget()
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var code = await SingleInstance.SendWithStartAsync(_ => Task.FromResult<int?>(null), () => true, TimeSpan.FromMilliseconds(500));

        Assert.Equal(AddExitCode.Failed, code);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task SendWithStartAsync_CannotStartResident_ReturnsFailed()
    {
        Assert.Equal(AddExitCode.Failed, await SingleInstance.SendWithStartAsync(_ => Task.FromResult<int?>(null), () => false, TimeSpan.FromSeconds(4)));
    }
}
