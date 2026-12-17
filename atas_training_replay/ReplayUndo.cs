using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace TrainingPlanExport;

// ReplayBook replaces its plan array on each edit. Older arrays are immutable snapshots.
// Keep only plans here so undo cannot move the replay cursor or change imported IDs.
internal sealed record ReplayUndo(TrainingPlan[][] Steps, int ShortcutDepth)
{
    internal const int Limit = 32;
    public static readonly ReplayUndo Empty = new([], 0);
    public bool Available => Steps.Length != 0;

    public ReplayUndo Push(TrainingPlan[] plans) =>
        new([plans, .. Steps.Take(Limit - 1)], Math.Min(Limit, ShortcutDepth + 1));

    public ReplayUndo Pop() => new(Steps[1..], Math.Max(0, ShortcutDepth - 1));
}

public sealed partial class TrainingReplayIndicator
{
    private ReplayUndo _undo = ReplayUndo.Empty;
    private bool _undoPressed;
    private RecordingObjects? _undoReader;
    private RecordedShape[]? _undoDrawings;

    private void YieldUndoShortcut()
    {
        if (_undo.ShortcutDepth > 0) _undo = _undo with { ShortcutDepth = 0 };
        _undoReader = null;
        _undoDrawings = null;
    }

    private void ClearUndo()
    {
        _undo = ReplayUndo.Empty;
        YieldUndoShortcut();
    }

    // An ATAS tool can consume input before the indicator sees it. Check only at edit
    // boundaries, without subscribing to the chart or writing any native drawing.
    private void CheckNativeEdits()
    {
        if (ChartInfo is not { } chart) { YieldUndoShortcut(); return; }
        var reader = _undoReader ?? new RecordingObjects();
        var sample = reader.Read(chart, false);
        // The reader reuses the array for an unchanged chart. A missing shape is
        // provisional until a second read, so also yield on a possible removal.
        if (_undoDrawings != null && (!ReferenceEquals(sample.Shapes, _undoDrawings) ||
            sample.Warnings.Contains("drawing-removal-unconfirmed")))
            YieldUndoShortcut();
        _undoReader = reader;
        _undoDrawings = sample.Shapes;
    }

    private void UndoEdit()
    {
        if (!_undo.Available) return;
        // Advance history only after a successful store revision check and disk write.
        Save(_book with { Plans = _undo.Steps[0] });
        _undo = _undo.Pop();
        if (_undo.ShortcutDepth == 0) YieldUndoShortcut();
        _selected = null;
        _message = "已还原上一步模拟操作";
    }

    public override bool ProcessKeyDown(KeyEventArgs e) =>
        ProcessChartKey(e, Keyboard.Modifiers, Keyboard.FocusedElement, e.IsRepeat);

    internal bool ProcessChartKey(KeyEventArgs e, ModifierKeys modifiers, IInputElement? focus, bool repeat)
    {
        if (_disposed != 0 || !Visible || _reset != 0 || _session == null || _store == null || e.Handled ||
            focus is TextBoxBase or PasswordBox or ComboBox || e.OriginalSource is TextBoxBase or PasswordBox or ComboBox)
            return base.ProcessKeyDown(e);

        if (e.Key == Key.Z && !repeat) _undoPressed = false;
        if (e.Key == Key.Z && repeat && _undoPressed) { e.Handled = true; return true; }
        if (e.Key == Key.Z && modifiers == ModifierKeys.Control && !repeat)
        {
            if (HidePlans) return base.ProcessKeyDown(e);
            if (_drag == null)
            {
                if (_tool != Tool.Normal || _pressedReport != null || _undo.ShortcutDepth == 0)
                    return base.ProcessKeyDown(e);
                CheckNativeEdits();
                if (_undo.ShortcutDepth == 0) return base.ProcessKeyDown(e);
            }

            e.Handled = _undoPressed = true;
            try
            {
                if (_drag != null)
                {
                    // A preview has not been saved. Cancel it without consuming a committed step.
                    ResetTools();
                    RefreshSelected();
                    _recording?.Emit("action", new { action = "CancelDrag" });
                    ObserveRecording();
                }
                else Act(ActionId.Undo);
            }
            catch (Exception error) { ReportError(error); }
            RedrawChart();
            return true;
        }

        if (e.Key is Key.F2 or Key.F12 || (modifiers == ModifierKeys.Control && e.Key is Key.V or Key.X or Key.Y))
            YieldUndoShortcut();
        if (modifiers != ModifierKeys.None) return base.ProcessKeyDown(e);
        return ProcessPlainKey(e);
    }
}
