using Silk.NET.OpenGL;
using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;

// =========================================================
// RenderManager - launcher window UI (OpenGOAL-style).
//   ADD ISO / PLAY buttons (HandleClick returns the pressed button label),
//   pipeline progress, decompiler stats, a medium GAME VIEWPORT, and a
//   full-width scrollable/copy-pasteable pipeline LOG pane at the bottom.
// The dedicated game window (GameViewWindow) owns the large session view.
// All public setter signatures are unchanged from the previous revision so
// Game.cs keeps compiling against the same surface.
// =========================================================
public class RenderManager
{
    private GL gl = null!;
    private GLUi? ui;

    private float _screenW = 1280f;
    private float _screenH = 720f;

    private string extractionStatus = "Drop ISO or press ADD ISO";
    private string extractionStage = "";
    private int extractionStep;
    private int extractionStepTotal;
    private string extractionLog = "";
    private bool isExtracting;
    private bool gameReady;

    private int functionsFound = -1;
    private int unknownInstructionCount = -1;
    private int compileErrorCount = -1;
    private int compileWarningCount = -1;

    private bool stubReady;
    private string executionResult = "NOT RUN";
    private bool canPlay;

    // Path-entry mode (keyboard fallback for ISO selection).
    private bool _pathEntryActive;
    private string _pathEntryText = "";
    private string? _pathEntryError;

    public void SetPathEntry(bool active, string text, string? error)
    {
        _pathEntryActive = active;
        _pathEntryText = text ?? "";
        _pathEntryError = error;
    }

    // Item 6: live native session state (mirrored into the compact status
    // strip here; the full session view lives in GameViewWindow).
    private bool sessionRunning;
    private int sessionExitCode = -1;
    private string? sessionBinaryPath;
    private string sessionLog = "";
    private int sessionDispatchCount;
    private string? sessionLastPc;
    private bool[] _heldKeys = new bool[0];
    private uint[] _sessionCovPages = Array.Empty<uint>();
    private int _sessionGsWrites;
    private int _sessionGsReads;
    private string[] _sessionSynthRet = Array.Empty<string>();

    private readonly List<(string label, float x, float y, float w, float h)> _buttons = new();
    private readonly LogPane _pipelineLog = new() { Title = "PIPELINE LOG" };
    private readonly ViewportPanel _viewport = new() { Title = "GAME VIEWPORT" };

    private static readonly Vector3 PanelColor = new(0.035f, 0.05f, 0.08f);
    private static readonly Vector3 ButtonColor = new(0.1f, 0.35f, 0.15f);
    private static readonly Vector3 ButtonEdge = new(0.2f, 0.75f, 0.3f);
    private static readonly Vector3 AddIsoColor = new(0.1f, 0.25f, 0.45f);
    private static readonly Vector3 AddIsoEdge = new(0.3f, 0.6f, 0.95f);

    // =========================================================
    // INIT
    // =========================================================
    public void Initialize(GL graphics)
    {
        gl = graphics;
        ui = new GLUi(graphics, _screenW, _screenH);
    }

    public void SetWindowSize(float w, float h)
    {
        if (w <= 0 || h <= 0) return;
        _screenW = w;
        _screenH = h;
        ui?.SetScreenSize(w, h);
    }

    public void SetFramebufferSize(float w, float h) => ui?.SetFramebufferSize(w, h);

    // =========================================================
    // MAIN RENDER
    // =========================================================
    public void Render()
    {
        var u = ui;
        if (u == null) return;

        u.Begin();

        float W = u.ScreenWidth;
        float H = u.ScreenHeight;

        _buttons.Clear();

        // ---------- Header ----------
        u.DrawRect(0f, 0f, W, 64f, PanelColor);
        u.DrawRect(0f, 62f, W, 2f, new Vector3(0.3f, 0.5f, 0.75f));
        u.DrawText("RAC DECOMPILER", 24f, 18f, 3f, new Vector3(0.95f));
        u.DrawText("PS2 ISO -> C -> NATIVE SESSION", 24f, 44f, 1.1f, new Vector3(0.45f, 0.55f, 0.75f));

        // ---------- Buttons (top right) ----------
        float btnW = 150f, btnH = 44f, btnY = 12f;
        AddButton(u, "TYPE PATH", W - 505f, btnY, btnW, btnH, AddIsoColor, AddIsoEdge);
        AddButton(u, "ADD ISO", W - 340f, btnY, btnW, btnH, AddIsoColor, AddIsoEdge);
        if (canPlay)
            AddButton(u, "PLAY", W - 175f, btnY, btnW, btnH, ButtonColor, ButtonEdge);
        else
        {
            // Disabled placeholder so the layout is stable.
            u.DrawRect(W - 175f, btnY, btnW, btnH, new Vector3(0.08f, 0.1f, 0.13f));
            u.DrawTextCentered("PLAY", W - 175f + btnW * 0.5f, btnY + 13f, 1.6f, new Vector3(0.3f, 0.35f, 0.4f));
        }

        // ---------- Path-entry input bar (keyboard ISO path fallback) ----------
        float statusY = 80f;
        if (_pathEntryActive)
        {
            float barY = statusY;
            u.DrawRect(24f, barY, W - 48f, 56f, new Vector3(0.08f, 0.12f, 0.2f));
            u.DrawRect(24f, barY, W - 48f, 2f, new Vector3(0.3f, 0.7f, 1f));
            u.DrawRect(24f, barY + 54f, W - 48f, 2f, new Vector3(0.3f, 0.7f, 1f));
            u.DrawText("ISO PATH (ENTER=run, ESC=cancel):", 36f, barY + 8f, 1.2f, new Vector3(0.6f, 0.85f, 1f));
            string display = _pathEntryText + "_";
            u.DrawText(display, 36f, barY + 28f, 1.8f, new Vector3(0.95f));
            if (!string.IsNullOrEmpty(_pathEntryError))
                u.DrawText("! " + _pathEntryError, W - 36f - u.TextWidth("! " + _pathEntryError, 1.3f), barY + 26f, 1.3f, new Vector3(1f, 0.45f, 0.4f));
        }
        u.DrawText(isExtracting
            ? "EXTRACTING..."
            : "STATUS: " + extractionStatus.ToUpperInvariant(),
            24f, statusY, 1.6f,
            isExtracting ? new Vector3(1f, 0.85f, 0.3f) : new Vector3(0.7f, 1f, 0.7f));

        if (extractionStepTotal > 0)
        {
            string stepStr = $"STEP {extractionStep}/{extractionStepTotal}";
            float sw = u.TextWidth(stepStr, 1.3f);
            u.DrawText(stepStr, W - 24f - sw, statusY + 2f, 1.3f, new Vector3(0.7f, 0.9f, 1f));

            float barX = 24f, barY = statusY + 26f, barW = W - 48f, barH = 10f;
            u.DrawRect(barX, barY, barW, barH, new Vector3(0.08f, 0.1f, 0.15f));
            float frac = Math.Min(1f, extractionStepTotal <= 0 ? 0f : extractionStep / (float)extractionStepTotal);
            u.DrawRect(barX, barY, barW * frac, barH, new Vector3(0.2f, 0.6f, 0.9f));
        }

        if (!string.IsNullOrWhiteSpace(extractionStage))
        {
            float sx = Math.Min(W - 24f - u.TextWidth("STAGE: " + extractionStage, 1.2f), 560f);
            u.DrawText("STAGE: " + extractionStage.ToUpperInvariant(), sx, statusY + 24f, 1.2f, new Vector3(0.65f, 0.75f, 0.95f));
        }

        // ---------- Layout regions ----------
        float leftX = 24f;
        float midY = statusY + 52f;

        // Stats column (left, narrow).
        float statsW = 250f;
        u.DrawRect(leftX, midY, statsW, 300f, PanelColor);
        DrawStats(u, leftX + 12f, midY + 12f);

        // Viewport (medium) in the middle.
        _viewport.X = leftX + statsW + 14f;
        _viewport.Y = midY;
        _viewport.W = W - _viewport.X - 340f;
        _viewport.H = 300f;
        _viewport.SetState(_sessionCovPages, _sessionGsWrites, _sessionGsReads, _sessionSynthRet, sessionRunning);
        _viewport.Draw(u);

        // Session status strip (right of viewport).
        DrawSessionStrip(u, W - 320f, midY, 296f, 300f);

        // ---------- Pipeline log pane (bottom, full width) ----------
        _pipelineLog.X = 24f;
        _pipelineLog.Y = midY + 314f;
        _pipelineLog.W = W - 48f;
        _pipelineLog.H = H - _pipelineLog.Y - 16f;
        _pipelineLog.SetContent(extractionLog);
        _pipelineLog.Draw(u);
    }

    private void AddButton(GLUi u, string label, float x, float y, float w, float h, Vector3 fill, Vector3 edge)
    {
        _buttons.Add((label, x, y, w, h));
        u.DrawRect(x, y, w, h, fill);
        u.DrawRect(x, y, w, 2f, edge);
        u.DrawRect(x, y + h - 2f, w, 2f, edge);
        u.DrawTextCentered(label, x + w * 0.5f, y + h * 0.5f - 7f, 1.7f, new Vector3(0.95f));
    }

    private void DrawStats(GLUi u, float x, float y)
    {
        u.DrawText("DECOMPILER", x, y, 1.5f, new Vector3(0.6f, 0.75f, 0.95f));
        float ly = y + 26f;
        void Row(string label, string value, Vector3 color)
        {
            u.DrawText(label, x, ly, 1.3f, new Vector3(0.55f, 0.65f, 0.8f));
            u.DrawText(value, x + 130f, ly, 1.3f, color);
            ly += 22f;
        }
        Row("FUNCTIONS", Format(functionsFound), new Vector3(0.8f, 0.9f, 1f));
        Row("UNKNOWN OPS", Format(unknownInstructionCount), new Vector3(1f, 0.75f, 0.5f));
        Row("COMPILE ERR", Format(compileErrorCount), new Vector3(1f, 0.5f, 0.5f));
        Row("COMPILE WARN", Format(compileWarningCount), new Vector3(1f, 0.9f, 0.5f));
        Row("STUB", stubReady ? "READY" : "NOT READY", stubReady ? new Vector3(0.5f, 1f, 0.6f) : new Vector3(0.9f, 0.6f, 0.6f));
        Row("RUN", executionResult, new Vector3(0.8f, 0.9f, 1f));

        u.DrawText("FLOW: ADD ISO -> PIPELINE", x, ly + 10f, 1.1f, new Vector3(0.45f, 0.55f, 0.7f));
        u.DrawText("-> PLAY OPENS GAME WINDOW", x, ly + 24f, 1.1f, new Vector3(0.45f, 0.55f, 0.7f));
    }

    private void DrawSessionStrip(GLUi u, float x, float y, float w, float h)
    {
        u.DrawRect(x, y, w, h, PanelColor);
        u.DrawText("SESSION", x + 12f, y + 12f, 1.5f, new Vector3(0.6f, 0.75f, 0.95f));

        string status = sessionRunning
            ? "RUNNING"
            : (sessionExitCode >= 0 ? "EXIT " + sessionExitCode : "IDLE");
        Vector3 sc = sessionRunning
            ? new Vector3(0.5f, 1f, 0.6f)
            : (sessionExitCode >= 0 ? new Vector3(0.8f, 0.85f, 0.95f) : new Vector3(0.5f, 0.55f, 0.65f));
        u.DrawText("STATUS: " + status, x + 12f, y + 40f, 1.4f, sc);

        float ly = y + 66f;
        if (sessionDispatchCount > 0)
        {
            u.DrawText("DISPATCHES: " + sessionDispatchCount, x + 12f, ly, 1.2f, new Vector3(0.75f, 0.9f, 1f));
            ly += 20f;
        }
        if (!string.IsNullOrEmpty(sessionLastPc))
        {
            u.DrawText("LAST PC: " + sessionLastPc, x + 12f, ly, 1.2f, new Vector3(0.75f, 0.9f, 1f));
            ly += 20f;
        }
        bool gsActive = _sessionGsWrites > 0 || _sessionGsReads > 0;
        u.DrawText(gsActive ? $"GS TAPS: {_sessionGsWrites}W / {_sessionGsReads}R" : "GS TAPS: NONE YET",
            x + 12f, ly, 1.2f, gsActive ? new Vector3(1f, 0.5f, 0.9f) : new Vector3(0.45f, 0.55f, 0.7f));
        ly += 20f;

        if (!string.IsNullOrWhiteSpace(sessionBinaryPath))
        {
            string bn = Path.GetFileName(sessionBinaryPath);
            if (u.TextWidth(bn, 1.1f) > w - 24f) bn = bn[..Math.Max(1, (int)((w - 40f) / 6.6f))];
            u.DrawText("BIN: " + bn, x + 12f, ly, 1.1f, new Vector3(0.6f, 0.7f, 0.85f));
            ly += 20f;
        }

        u.DrawText(sessionRunning
            ? "SESSION WINDOW IS OPEN -" : "PRESS PLAY TO OPEN THE",
            x + 12f, y + h - 46f, 1.1f, new Vector3(0.5f, 0.6f, 0.8f));
        u.DrawText(sessionRunning
            ? "SELECT/COPY ITS LOG" : "GAME WINDOW",
            x + 12f, y + h - 32f, 1.1f, new Vector3(0.5f, 0.6f, 0.8f));
    }

    // =========================================================
    // STATE SETTERS (signatures unchanged)
    // =========================================================
    public void SetExtractionStatus(string status, bool extracting)
    {
        extractionStatus = status ?? "Ready";
        isExtracting = extracting;
    }

    public void SetExtractionStage(string stage) => extractionStage = stage ?? string.Empty;

    public void SetExtractionStep(int step, int total)
    {
        extractionStep = step;
        extractionStepTotal = total;
    }

    public void SetExtractionLog(string log) => extractionLog = log ?? "";

    public void SetGameReady(bool ready) => gameReady = ready;

    public void SetCanPlay(bool ready) => canPlay = ready;

    /// <summary>
    /// Routes a click. Returns "PLAY" / "ADD ISO" if a button was hit,
    /// otherwise null (the click may still have been consumed by the log
    /// pane's text selection).
    /// </summary>
    public string? HandleClick(float x, float y)
    {
        foreach (var button in _buttons)
        {
            if (x >= button.x && x <= button.x + button.w &&
                y >= button.y && y <= button.y + button.h)
                return button.label;
        }

        _pipelineLog.HandleClick(x, y);
        return null;
    }

    public void HandleMouseMove(float x, float y) => _pipelineLog.HandleMouseDrag(x, y);

    public void HandleMouseUp() => _pipelineLog.HandleMouseUp();

    public void HandleWheel(float deltaY) => _pipelineLog.HandleWheel(deltaY);

    public void SetDecompSummary(int functions, int unknownOps, int compileErrors,
        int compileWarnings, bool stubReadyState, string runResult)
    {
        functionsFound = functions;
        unknownInstructionCount = unknownOps;
        compileErrorCount = compileErrors;
        compileWarningCount = compileWarnings;
        stubReady = stubReadyState;
        executionResult = string.IsNullOrWhiteSpace(runResult) ? "NOT RUN" : runResult;
    }

    // =========================================================
    // ITEM 6 - LIVE SESSION VIEW STATE (signatures unchanged)
    // =========================================================
    public void SetSessionState(bool running, int exitCode, string? binaryPath,
        int dispatchCount = 0, string? lastPc = null)
    {
        sessionRunning = running;
        sessionExitCode = exitCode;
        sessionBinaryPath = binaryPath;
        sessionDispatchCount = dispatchCount;
        sessionLastPc = lastPc;
    }

    public void SetSessionLog(string log) => sessionLog = log ?? "";

    public void SetSessionCoverage(uint[] pages) => _sessionCovPages = pages ?? Array.Empty<uint>();

    public void SetSessionGsTap(int writes, int reads, (uint addr, uint val, bool write)[] recent)
    {
        _sessionGsWrites = writes;
        _sessionGsReads = reads;
    }

    public void SetSessionUnwind(string[] unwinds) => _sessionSynthRet = unwinds ?? Array.Empty<string>();

    public void SetHeldKeys(IEnumerable<string> keys)
    {
        if (_heldKeys.Length != 128) _heldKeys = new bool[128];
        for (int i = 0; i < 128; i++) _heldKeys[i] = false;
        foreach (var k in keys)
        {
            int idx = 0;
            foreach (char c in k) idx = idx * 31 + (int)c;
            if (idx >= 0 && idx < _heldKeys.Length) _heldKeys[idx] = true;
        }
    }

    private static string Format(int v) => v < 0 ? "-" : v.ToString();
}