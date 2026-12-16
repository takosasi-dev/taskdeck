using Microsoft.Extensions.Logging;
using TaskDeck.App.ViewModels;
using TaskDeck.Core.Abstractions;
using TaskDeck.Core.Entities;
using TaskDeck.Core.Services;

namespace TaskDeck.App.Services;

/// <summary>
/// 外からタスクを1件足すコマンドライン（QuickGate 仕様書 §9.6。FerroTab が題とメモ＝URL を渡す）の終了コード。
/// 呼び手は 5 秒で待つのをやめる。
/// </summary>
public static class AddExitCode
{
    public const int Added = 0;

    /// <summary>1行が空、または題が空になった（何も足さない）。</summary>
    public const int Empty = 3;

    /// <summary>TaskDeck の中のエラー・常駐に届かなかった・返事が来なかった。</summary>
    public const int Failed = 4;
}

/// <summary>
/// <c>TaskDeck.exe --add "&lt;1行&gt;" [--note "&lt;メモ&gt;"] [--plain]</c>。
/// --plain は1行をクイック入力として読まず、前後の空白だけ削ってそのまま題にする（ページの題「明日の天気」が期限に化けないように）。
/// 値はトークン1つ（「--」で始まっていても値として取る）。--note・--plain だけで --add が無いときも追加の起動として扱い、Line は空（終了コード 3）。
/// </summary>
public sealed record AddCommand(string Line, string? Note, bool Plain)
{
    public bool IsEmpty => string.IsNullOrWhiteSpace(Line);

    /// <summary>追加の起動でなければ null（--add・--note・--plain のどれも無い）。</summary>
    public static AddCommand? TryParse(IReadOnlyList<string> args)
    {
        string? line = null;
        string? note = null;
        var plain = false;
        var found = false;
        for (var i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--add":
                    found = true;
                    line = i + 1 < args.Count ? args[++i] : "";
                    break;
                case "--note":
                    found = true;
                    note = i + 1 < args.Count ? args[++i] : null;
                    break;
                case "--plain":
                    found = true;
                    plain = true;
                    break;
            }
        }
        return found ? new AddCommand(line ?? "", note, plain) : null;
    }
}

/// <summary>
/// コマンドラインから届いた1件を足す（常駐している側。UI スレッドで呼ぶ）。
/// クイック入力の窓と同じ経路（QuickInputParser → ITaskRepository.AddAsync → 取り消しに積む）で、DB には直接書かない。
/// 窓は出さない。クイック入力の履歴には入れない（↑ で呼び出す物に外から来た題が混ざらないように）。
/// </summary>
public sealed class CommandLineAddService(
    QuickInputParser parser,
    ITaskRepository tasks,
    UndoService undo,
    ILogger<CommandLineAddService> logger)
{
    public async Task<int> AddAsync(AddCommand command)
    {
        if (BuildRequest(command) is not { } request)
        {
            return AddExitCode.Empty;
        }
#pragma warning disable CA1031 // 外から来た追加の最上位: 失敗はログに残し、終了コード 4 で呼び手に返す（常駐と待ち受けは続ける）
        try
        {
            var result = await tasks.AddAsync(request);
            var created = result.Created.FirstOrDefault();
            undo.Record(result, DisplayText.Quote(created?.Title ?? request.Title) + "を追加しました", UndoKind.Other, showToast: false);
            // 題・メモはログに出さない（ID だけ）
            logger.LogInformation("コマンドラインからタスクを追加しました {TaskId}", created?.Id);
            return AddExitCode.Added;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "コマンドラインからのタスクの追加に失敗しました");
            return AddExitCode.Failed;
        }
#pragma warning restore CA1031
    }

    /// <summary>足す内容。1行が空か、題が空になるなら null。</summary>
    internal NewTaskRequest? BuildRequest(AddCommand command)
    {
        if (command.IsEmpty)
        {
            return null;
        }
        var request = command.Plain
            ? new NewTaskRequest { Title = command.Line.Trim() }
            : parser.Parse(command.Line).ToRequest();
        if (TextNormalizer.ForTitle(request.Title, TaskItem.TitleMaxLength).Length == 0)
        {
            return null;
        }
        return request with { Notes = command.Note };
    }
}
