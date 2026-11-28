using Editor.Controls.HostIntegration;
using Editor.Core.Engine;
using Editor.Core.Lsp;
using Editor.Core.Models;

namespace Editor.Controls;

/// <summary>
/// location list（:lopen :lnext :lprev :ll :lfirst :llast :lvimgrep）。この窓（今のファイル）の一覧で、
/// 既定は今のファイルの診断（LSP とホストの問題）、:lvimgrep のあとはその一致。ホストが LocationList* の
/// イベントを購読していればそちらへ渡す（従来どおり）、していなければここで持つ。
/// </summary>
public partial class VimEditorControl
{
    private sealed record LocationEntry(int Line, int Column, string Text);

    private List<LocationEntry>? _grepLocations;   // :lvimgrep の結果。null なら診断
    private string? _grepLocationsPattern;
    private int _locationIndex = -1;

    private bool HostHandlesLocationList =>
        LocationListOpenRequested != null || LocationListNextRequested != null || LocationListGotoRequested != null;

    private List<LocationEntry> LocationEntries()
    {
        if (_grepLocations != null) return _grepLocations;
        var host = _hostDiagnostics.Select(d => new LocationEntry(d.Range.Start.Line, d.Range.Start.Column,
            $"{SeverityLabel(d.Severity switch
            {
                EditorDiagnosticSeverity.Error => DiagnosticSeverity.Error,
                EditorDiagnosticSeverity.Warning => DiagnosticSeverity.Warning,
                EditorDiagnosticSeverity.Information => DiagnosticSeverity.Information,
                _ => DiagnosticSeverity.Hint,
            })} {d.Message}"));
        var lsp = _lspView.CurrentDiagnostics.Select(d => new LocationEntry(d.Range.Start.Line, d.Range.Start.Character,
            $"{SeverityLabel(d.Severity)} {d.Message}"));
        return lsp.Concat(host).OrderBy(e => e.Line).ThenBy(e => e.Column).ToList();
    }

    private static string SeverityLabel(DiagnosticSeverity severity) => severity switch
    {
        DiagnosticSeverity.Error => "error",
        DiagnosticSeverity.Warning => "warning",
        DiagnosticSeverity.Information => "info",
        _ => "hint",
    };

    private string LocationListTitle => _grepLocations != null
        ? $"location list：/{_grepLocationsPattern}/ の一致"
        : "location list：このファイルの問題";

    /// <summary>:lopen — 一覧を複数行のメッセージで見せる。</summary>
    private void OpenLocationList()
    {
        var entries = LocationEntries();
        if (entries.Count == 0)
        {
            ShowMessageOnBar(_grepLocations != null ? "E776: No location list" : "このファイルに問題はありません");
            return;
        }
        var lines = entries.Select((e, i) =>
            $"{(i == _locationIndex ? ">" : " ")}{i + 1,3} {e.Line + 1}:{e.Column + 1}  {e.Text}");
        ShowMessageOnBar(LocationListTitle + "\n" + string.Join("\n", lines));
    }

    private void GotoLocation(int index)
    {
        var entries = LocationEntries();
        if (entries.Count == 0)
        {
            ShowMessageOnBar(_grepLocations != null ? "E: E776: No location list" : "E: E42: No Errors");
            return;
        }
        if (index < 0) index = Math.Max(0, _locationIndex);
        if (index >= entries.Count)
        {
            ShowMessageOnBar("E: E553: No more items");
            return;
        }
        _locationIndex = index;
        var entry = entries[index];
        NavigateTo(entry.Line, entry.Column);
        ShowMessageOnBar($"({index + 1} of {entries.Count}): {entry.Text}");
    }

    private void StepLocation(int delta)
    {
        var entries = LocationEntries();
        if (entries.Count == 0)
        {
            GotoLocation(0);
            return;
        }
        int start = _locationIndex < 0 ? (delta > 0 ? -1 : entries.Count) : _locationIndex;
        int target = start + delta;
        if (target < 0 || target >= entries.Count)
        {
            ShowMessageOnBar(delta > 0 ? "E: E553: No more items" : "E: E553: No more items");
            return;
        }
        GotoLocation(target);
    }

    /// <summary>:lvimgrep /pat/ — 今のファイルの一致を location list にする。</summary>
    private void GrepIntoLocationList(string pattern)
    {
        var regex = Editor.Core.Engine.ExCommands.RangeResolver.TryBuildRegex(
            pattern, _engine.Options.IgnoreCase, out var error, _engine.Options.SmartCase);
        if (regex == null)
        {
            ShowMessageOnBar("E: " + error);
            return;
        }
        var text = _engine.CurrentBuffer.Text;
        var found = new List<LocationEntry>();
        for (int l = 0; l < text.LineCount; l++)
        {
            var line = text.GetLine(l);
            foreach (System.Text.RegularExpressions.Match m in regex.Matches(line))
                found.Add(new LocationEntry(l, m.Index, line.Trim()));
        }
        if (found.Count == 0)
        {
            ShowMessageOnBar($"E: E480: No match: {pattern}");
            return;
        }
        _grepLocations = found;
        _grepLocationsPattern = pattern;
        _locationIndex = -1;
        GotoLocation(0);
    }

    private void HandleLocationListCommand(ListCommandRequestedEvent request)
    {
        var count = LocationEntries().Count;
        switch (request.Kind)
        {
            case ListCommandKind.Grep:
                GrepIntoLocationList(request.Argument ?? "");
                break;
            case ListCommandKind.First:
                GotoLocation(0);
                break;
            case ListCommandKind.Last:
                GotoLocation(Math.Max(0, count - 1));
                break;
            case ListCommandKind.Older or ListCommandKind.Newer:
                // 一覧は 1 つだけ：:lolder は診断へ戻す、:lnewer は何もしない
                if (request.Kind == ListCommandKind.Older && _grepLocations != null)
                {
                    _grepLocations = null;
                    _locationIndex = -1;
                    ShowMessageOnBar(LocationListTitle);
                }
                else ShowMessageOnBar("E: E380: At bottom of location list stack");
                break;
            case ListCommandKind.NextFile or ListCommandKind.PreviousFile:
                ShowMessageOnBar("E: E553: No more items");   // location list は今のファイルだけ
                break;
            case ListCommandKind.Do or ListCommandKind.FileDo:
            {
                if (request.Argument is not { Length: > 0 } command) break;
                var entries = LocationEntries();
                if (request.Kind == ListCommandKind.FileDo)
                {
                    ExecuteCommand(command);
                    break;
                }
                // 下から実行すると、行を増やす・消すコマンドでも上の印がずれない
                foreach (var entry in entries.OrderByDescending(e => e.Line).ThenByDescending(e => e.Column))
                {
                    NavigateTo(entry.Line, entry.Column);
                    ExecuteCommand(command);
                }
                break;
            }
        }
    }
}
