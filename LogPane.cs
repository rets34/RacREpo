using System;
using System.Collections.Generic;
using System.Numerics;

// =========================================================
// LogPane - a scrollable, text-selectable, copy-pasteable log view.
// Used by BOTH the main launcher window (pipeline log) and the game window
// (session log). Rendering goes through a GLUi; the owner routes mouse
// events into MouseDown/MouseMove/MouseUp/Wheel and clicks via HandleClick.
//
// - Mouse wheel scrolls; auto-follow keeps the newest line visible until the
//   user scrolls up manually (scrolling back to the bottom resumes follow).
// - Click-drag selects text; selection is drawn as a highlight rect under
//   the text. COPY SEL / COPY ALL buttons (or Ctrl+C) put text on the
//   Windows clipboard via WinNative.SetClipboardText.
// - Lines are color-coded by prefix; census/syscall info lines are NOT red.
// =========================================================
public class LogPane
{
    public float X, Y, W, H;
    public string Title = "LOG";

    private const float TextScale = 2f;
    private const float CellW = GLUi.Advance * TextScale;   // 12 px
    private const float CellH = 16f;                        // 14 px glyph + 2 leading
    private const float HeaderH = 24f;
    private const float ScrollbarW = 10f;

    private string _text = "";
    private string[] _lines = Array.Empty<string>();
    private int _scrollTop;              // index of first visible line
    private bool _autoFollow = true;

    // Selection: (line, char) anchor -> focus. Inclusive of anchor.
    private bool _hasSelection;
    private (int line, int col) _selAnchor = (0, 0);
    private (int line, int col) _selFocus = (0, 0);
    private bool _dragging;

    private string _statusMsg = "";
    private double _statusUntil;

    // Button rects in header (rebuilt each draw).
    private readonly List<(string label, float x, float y, float w, float h)> _buttons = new();

    private static readonly Vector3 BgColor = new(0.02f, 0.03f, 0.055f);
    private static readonly Vector3 HeaderColor = new(0.08f, 0.11f, 0.17f);
    private static readonly Vector3 HeaderAccent = new(0.25f, 0.45f, 0.7f);
    private static readonly Vector3 SelColor = new(0.25f, 0.5f, 0.9f);
    private static readonly Vector3 ButtonColor = new(0.13f, 0.2f, 0.32f);
    private static readonly Vector3 ButtonTextColor = new(0.75f, 0.85f, 1f);

    public void SetContent(string text)
    {
        if (ReferenceEquals(text, _text)) return;
        _text = text ?? "";
        _lines = _text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        // Trim trailing empty line produced by a final '\n'.
        if (_lines.Length > 0 && _lines[^1].Length == 0)
            _lines = _lines[..^1];
    }

    public int LineCount => _lines.Length;

    // ---------------------------------------------------------
    // GEOMETRY HELPERS
    // ---------------------------------------------------------
    private float BodyX => X + 4f;
    private float BodyY => Y + HeaderH;
    private float BodyW => W - 8f - ScrollbarW;
    private float BodyH => H - HeaderH - 4f;
    private int VisibleLines => Math.Max(1, (int)(BodyH / CellH));
    private int MaxScrollTop => Math.Max(0, _lines.Length - VisibleLines);

    private (int line, int col) HitTest(float mx, float my)
    {
        if (mx < BodyX || my < BodyY) return (-1, -1);
        int line = _scrollTop + (int)((my - BodyY) / CellH);
        int col = (int)((mx - BodyX) / CellW);
        if (line < 0 || line >= _lines.Length) return (-1, -1);
        if (col < 0) col = 0;
        if (col > _lines[line].Length) col = _lines[line].Length;
        return (line, col);
    }

    // ---------------------------------------------------------
    // INPUT ROUTING (owner calls these from its window events)
    // ---------------------------------------------------------

    /// <summary>Returns true if the event was consumed (button hit or selection started).</summary>
    public bool HandleClick(float mx, float my)
    {
        // Header buttons first.
        foreach (var b in _buttons)
        {
            if (mx >= b.x && mx <= b.x + b.w && my >= b.y && my <= b.y + b.h)
            {
                if (b.label == "COPY SEL") CopySelection();
                else if (b.label == "COPY ALL") CopyAll();
                return true;
            }
        }

        var hit = HitTest(mx, my);
        if (hit.line >= 0)
        {
            _dragging = true;
            _hasSelection = true;
            _selAnchor = hit;
            _selFocus = hit;
            return true;
        }

        // Wheel area click: jump-scroll one page down.
        if (my >= BodyY && my <= BodyY + BodyH && mx > X + W - ScrollbarW - 4f)
        {
            ScrollBy(Math.Max(1, VisibleLines / 2), manual: true);
            return true;
        }

        return false;
    }

    public void HandleMouseDrag(float mx, float my)
    {
        if (!_dragging) return;
        var hit = HitTest(mx, my);
        if (hit.line >= 0)
        {
            _selFocus = hit;
            _hasSelection = true;
            // Auto-scroll while dragging past the edges.
            if (my < BodyY + CellH) ScrollBy(-2, manual: true);
            else if (my > BodyY + BodyH - CellH) ScrollBy(2, manual: true);
        }
    }

    public void HandleMouseUp()
    {
        _dragging = false;
    }

    public void HandleWheel(float deltaY)
    {
        if (Math.Abs(deltaY) < 0.001f) return;
        ScrollBy(deltaY > 0 ? -3 : 3, manual: true);
    }

    private void ScrollBy(int lines, bool manual)
    {
        int target = _scrollTop + lines;
        if (target <= 0)
        {
            _scrollTop = 0;
            if (!manual || _lines.Length <= VisibleLines) _autoFollow = true;
            return;
        }
        _autoFollow = false;
        _scrollTop = Math.Min(target, MaxScrollTop);
    }

    // ---------------------------------------------------------
    // COPY
    // ---------------------------------------------------------
    public string SelectedText()
    {
        if (!_hasSelection) return "";
        var (a, b) = NormalizeSelection();
        if (a == b) return "";

        var sb = new System.Text.StringBuilder();
        for (int i = a.line; i <= b.line; i++)
        {
            string line = _lines[i];
            int from = i == a.line ? a.col : 0;
            int to = i == b.line ? b.col : line.Length;
            if (to < from) to = from;
            if (from < line.Length)
                sb.Append(line, from, Math.Min(to, line.Length) - from);
            if (i < b.line) sb.Append('\n');
        }
        return sb.ToString();
    }

    private ((int line, int col) a, (int line, int col) b) NormalizeSelection()
    {
        var a = _selAnchor; var b = _selFocus;
        if (b.line < a.line || (b.line == a.line && b.col < a.col))
            (a, b) = (b, a);
        return (a, b);
    }

    public void CopySelection()
    {
        string sel = SelectedText();
        if (sel.Length == 0)
        {
            _statusMsg = "NOTHING SELECTED";
            _statusUntil = Environment.TickCount + 2000;
            return;
        }
        FinishCopy(sel, "COPIED ");
    }

    public void CopyAll()
    {
        FinishCopy(_text, "COPIED ALL ");
    }

    private void FinishCopy(string text, string prefix)
    {
        string? err = WinNative.SetClipboardText(text);
        _statusMsg = err == null
            ? prefix + text.Length + " CHARS"
            : "COPY FAILED: " + err.ToUpperInvariant();
        _statusUntil = Environment.TickCount + 3000;
    }

    public void ClearSelection()
    {
        _hasSelection = false;
        _dragging = false;
    }

    // ---------------------------------------------------------
    // LINE COLORING
    // ---------------------------------------------------------
    public static Vector3 ColorForLine(string line)
    {
        if (line.StartsWith("[EVENT]")) return new Vector3(0.9f, 0.8f, 0.4f);
        if (line.StartsWith("[GS]")) return new Vector3(1f, 0.5f, 0.9f);
        if (line.StartsWith("[RET]")) return new Vector3(1f, 0.75f, 0.45f);
        if (line.StartsWith("[KERNEL]")) return new Vector3(0.6f, 0.85f, 1f);
        if (line.StartsWith("[SESSION]")) return new Vector3(0.7f, 1f, 0.75f);
        if (line.StartsWith("[INPUT]")) return new Vector3(1f, 0.85f, 0.6f);
        if (line.StartsWith("[COV]")) return new Vector3(0.5f, 0.75f, 0.95f);

        // Census / syscall-info lines are informational, NOT errors:
        //   [SYSCALL CENSUS] ... / [UNKNOWN SYSCALL] ... / "v1 0x..." svc lines /
        //   "runtime hits" / "static sites" / "name provisional"
        if (line.StartsWith("[SYSCALL CENSUS]")) return new Vector3(0.55f, 0.95f, 0.8f);
        if (line.StartsWith("[stderr] UNKNOWN SYSCALL") || line.StartsWith("UNKNOWN SYSCALL"))
            return new Vector3(0.55f, 0.95f, 0.8f);
        if (line.Contains("SYSCALL CENSUS") || line.Contains("runtime_hits=") ||
            line.Contains("runtime hits") || line.Contains("static_sites=") ||
            line.Contains("static sites") || line.Contains("name provisional") ||
            (line.StartsWith("[stderr] v1 ") && line.Contains("svc ")))
            return new Vector3(0.55f, 0.95f, 0.8f);

        if (line.StartsWith("[stderr]") || line.Contains("ERROR") || line.Contains("CRASH") ||
            line.Contains("FAILED"))
            return new Vector3(1f, 0.55f, 0.5f);

        return new Vector3(0.75f, 0.85f, 1f);
    }

    // ---------------------------------------------------------
    // RENDER
    // ---------------------------------------------------------
    public void Draw(GLUi ui)
    {
        // Panel background + header.
        ui.DrawRect(X, Y, W, H, HeaderColor);
        ui.DrawRect(X, Y, W, 2f, HeaderAccent);
        ui.DrawRect(X + 4f, BodyY, BodyW + ScrollbarW, BodyH, BgColor);

        // Header: title + buttons + status.
        ui.DrawText(Title, X + 8f, Y + 7f, 1.6f, new Vector3(0.8f, 0.9f, 1f));

        _buttons.Clear();
        float bx = X + W - 8f - ScrollbarW;
        foreach (var (label, bw) in new[] { ("COPY ALL", 90f), ("COPY SEL", 90f) })
        {
            bx -= bw + 6f;
            _buttons.Add((label, bx, Y + 4f, bw, HeaderH - 8f));
            ui.DrawRect(bx, Y + 4f, bw, HeaderH - 8f, ButtonColor);
            ui.DrawTextCentered(label, bx + bw * 0.5f, Y + 8f, 1.4f, ButtonTextColor);
        }

        if (!string.IsNullOrEmpty(_statusMsg) && Environment.TickCount < _statusUntil)
            ui.DrawText(_statusMsg, X + 130f, Y + 8f, 1.4f, new Vector3(0.5f, 1f, 0.6f));
        else
        {
            string info = _lines.Length + " LINES  -  DRAG TO SELECT, WHEEL TO SCROLL";
            ui.DrawText(info, X + 130f, Y + 9f, 1.2f, new Vector3(0.45f, 0.55f, 0.7f));
        }

        // Auto-follow: snap to bottom when following and new lines arrived.
        if (_autoFollow)
            _scrollTop = MaxScrollTop;

        // Selection highlight (drawn UNDER the text).
        if (_hasSelection && _lines.Length > 0)
        {
            var (a, b) = NormalizeSelection();
            for (int i = a.line; i <= b.line && i < _lines.Length; i++)
            {
                if (i < _scrollTop || i >= _scrollTop + VisibleLines) continue;
                int from = i == a.line ? a.col : 0;
                int to = i == b.line ? b.col : _lines[i].Length;
                if (to < from) continue;
                float hy = BodyY + (i - _scrollTop) * CellH;
                float hx = BodyX + from * CellW;
                float hw = Math.Max(CellW * 0.6f, (to - from) * CellW);
                ui.DrawRect(hx, hy, hw, CellH - 2f, SelColor, 0.35f);
            }
        }

        // Text lines (clip by drawing only visible range).
        int first = Math.Max(0, _scrollTop);
        int last = Math.Min(_lines.Length, first + VisibleLines);
        for (int i = first; i < last; i++)
        {
            string line = _lines[i];
            Vector3 c = ColorForLine(line);
            float ly = BodyY + (i - first) * CellH + 1f;
            ui.DrawText(line, BodyX, ly, TextScale, c);
        }

        // Scrollbar.
        float sbX = X + W - ScrollbarW - 4f;
        ui.DrawRect(sbX, BodyY, ScrollbarW, BodyH, new Vector3(0.06f, 0.08f, 0.12f));
        if (_lines.Length > VisibleLines)
        {
            float thumbH = Math.Max(20f, BodyH * VisibleLines / (float)_lines.Length);
            float thumbY = BodyY + (BodyH - thumbH) * (_scrollTop / (float)MaxScrollTop);
            ui.DrawRect(sbX, thumbY, ScrollbarW, thumbH, new Vector3(0.3f, 0.45f, 0.65f));
        }
    }
}