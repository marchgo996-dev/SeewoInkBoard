using System.Windows;
using System.Windows.Media.Imaging;

namespace SeewoInkBoard.Ink;

/// <summary>
/// 单个白板页（或屏幕批注层）的数据、模板背景、漫游偏移与撤销/重做历史
/// </summary>
public sealed class WhiteboardPage
{
    public List<InkStrokeData> Strokes { get; private set; } = new();
    public Vector PanOffset { get; set; } = new(0, 0);
    public double ZoomFactor { get; set; } = 1.0;
    public PaperTemplate Template { get; set; } = PaperTemplate.FreeCanvas;
    public BitmapSource? BackgroundPageImage { get; set; }
    private readonly Stack<List<InkStrokeData>> _undoStack = new();
    private readonly Stack<List<InkStrokeData>> _redoStack = new();

    public bool CanUndo => _undoStack.Count > 0;
    public bool CanRedo => _redoStack.Count > 0;

    private static List<InkStrokeData> CloneStrokes(List<InkStrokeData> source) =>
        source.Select(SeewoStrokeAlgorithm.CloneStroke).ToList();

    public void SaveUndoSnapshot()
    {
        _undoStack.Push(CloneStrokes(Strokes));
        _redoStack.Clear();

        // 限制历史深度，避免长时间授课占用过多内存
        if (_undoStack.Count > 80)
        {
            var trimmed = _undoStack.Take(80).Reverse().ToList();
            _undoStack.Clear();
            foreach (var item in trimmed)
            {
                _undoStack.Push(item);
            }
        }
    }

    public bool Undo()
    {
        if (_undoStack.Count == 0)
            return false;

        _redoStack.Push(CloneStrokes(Strokes));
        Strokes = _undoStack.Pop();
        return true;
    }

    public bool Redo()
    {
        if (_redoStack.Count == 0)
            return false;

        _undoStack.Push(CloneStrokes(Strokes));
        Strokes = _redoStack.Pop();
        return true;
    }

    public void ClearWithUndo()
    {
        if (Strokes.Count == 0)
            return;

        SaveUndoSnapshot();
        Strokes.Clear();
    }
}
