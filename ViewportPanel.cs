using System;
using System.Numerics;

// =========================================================
// ViewportPanel - the "GAME VIEWPORT" panel, extracted from the old
// RenderManager.DrawSessionView so both the main window (medium) and the
// game window (large) can render it at any size. Shows the live code
// coverage histogram over the 32MB RAM image fed by the child process's
// [COV] channel, plus GS tap / synthetic-return status lines. A host-provided
// RGBA frame can replace the histogram while retaining the telemetry strip.
// =========================================================
public class ViewportPanel
{
    public float X, Y, W, H;
    public string Title = "GAME VIEWPORT";

    // Session-derived state, pushed each frame by the owner.
    private uint[] _covPages = Array.Empty<uint>();
    private int _gsWrites;
    private int _gsReads;
    private string[] _synthRet = Array.Empty<string>();
    private bool _sessionRunning;
    private string _placeholder = "AWAITING SESSION DATA - PRESS PLAY";
    private int _frameWidth;
    private int _frameHeight;

    public void SetState(uint[] covPages, int gsWrites, int gsReads, string[] synthRet, bool sessionRunning)
    {
        _covPages = covPages ?? Array.Empty<uint>();
        _gsWrites = gsWrites;
        _gsReads = gsReads;
        _synthRet = synthRet ?? Array.Empty<string>();
        _sessionRunning = sessionRunning;
    }

    public void SetFrameSize(int width, int height)
    {
        _frameWidth = width;
        _frameHeight = height;
    }

    public void Draw(GLUi ui, Action<float, float, float, float>? drawFrame = null, string? frameStatus = null)
    {
        // Frame + background.
        ui.DrawRect(X - 4f, Y - 4f, W + 8f, H + 8f, new Vector3(0.03f, 0.04f, 0.07f));
        ui.DrawRect(X, Y, W, H, new Vector3(0.01f, 0.02f, 0.04f));
        ui.DrawRect(X, Y, W, 2f, new Vector3(0.4f, 0.5f, 0.7f)); // top border

        float ts = ui.TextWidth(Title, 1.4f) < W - 16f ? 1.4f : 1.0f;
        ui.DrawText(Title, X + 8f, Y + 6f, ts, new Vector3(0.55f, 0.65f, 0.85f));

        // Histogram: 128 columns x 256KB each spans the whole 32MB image.
        const int covColumns = 128;
        const uint ramEnd = 0x2000000u;
        const int pagesPerColumn = (int)(ramEnd / 12u / covColumns); // 4KB pages per column

        var covCounts = new int[covColumns];
        foreach (uint p in _covPages)
        {
            if (p >= ramEnd) continue; // defensive: only RAM-image addresses map
            int col = (int)(p / 12u / (uint)pagesPerColumn);
            covCounts[col]++;
        }
        int maxColCount = 1;
        foreach (int c in covCounts) if (c > maxColCount) maxColCount = c;

        float plotX = X + 10f;
        float plotY = Y + 6f + ts * 10f + 8f;      // below the title
        float plotW = W - 20f;
        float axisH = 46f;                          // axis labels + status lines
        float plotH = H - (plotY - Y) - axisH;
        if (plotH < 20f) plotH = 20f;

        if (drawFrame != null)
        {
            float frameW = plotW;
            float frameH = plotH;
            float frameAspect = _frameWidth / (float)_frameHeight;
            float plotAspect = plotW / plotH;
            if (frameAspect > plotAspect)
                frameH = plotW / frameAspect;
            else
                frameW = plotH * frameAspect;
            drawFrame(plotX + (plotW - frameW) * 0.5f, plotY + (plotH - frameH) * 0.5f, frameW, frameH);
        }
        else
        {
            float colW = plotW / covColumns;
            for (int i = 0; i < covColumns; i++)
            {
                if (covCounts[i] == 0) continue;
                float rel = covCounts[i] / (float)maxColCount; // dim blue -> bright cyan
                Vector3 colColor = new(
                    0.15f + 0.25f * rel,
                    0.45f + 0.55f * rel,
                    0.75f - 0.05f * rel);
                float barH = plotH * rel;
                if (barH < 2f) barH = 2f; // a single covered page is still visible
                ui.DrawRect(plotX + i * colW, plotY + (plotH - barH), colW - 1f, barH, colColor);
            }
        }

        if (drawFrame == null)
        {
            // Coverage histogram baseline + RAM axis labels.
            ui.DrawRect(plotX, plotY + plotH, plotW, 1f, new Vector3(0.35f, 0.45f, 0.6f));
            ui.DrawText("0X0", plotX + 2f, plotY + plotH + 5f, 1.1f, new Vector3(0.4f, 0.5f, 0.7f));
            ui.DrawText("0X2000000 (32MB RAM)", plotX + plotW - 150f, plotY + plotH + 5f, 1.1f,
                new Vector3(0.4f, 0.5f, 0.7f));
            ui.DrawText($"{_covPages.Length} OF {ramEnd / 12u} PAGES EXECUTED",
                plotX + 2f, plotY + plotH + 18f, 1.1f, new Vector3(0.5f, 0.75f, 0.9f));

            if (_covPages.Length == 0)
                ui.DrawText(_placeholder, plotX + plotW * 0.5f - ui.TextWidth(_placeholder, 1.2f) * 0.5f,
                    plotY + plotH * 0.5f, 1.2f, new Vector3(0.4f, 0.5f, 0.7f));
        }
        else
        {
            ui.DrawText(frameStatus ?? "HOST FRAME",
                plotX + 2f, plotY + plotH + 8f, 1.1f, new Vector3(0.5f, 0.75f, 0.9f));
        }

        // GS tap + synthetic-return status strip.
        float gsY = plotY + plotH + 32f;
        bool gsActive = _gsWrites > 0 || _gsReads > 0;
        ui.DrawText(gsActive
                ? $"GS TAPS: {_gsWrites} W / {_gsReads} R"
                : "GS TAPS: NONE YET (FLOW HAS NOT REACHED GS WINDOWS)",
            plotX + 2f, gsY, 1.1f,
            gsActive ? new Vector3(1f, 0.5f, 0.9f) : new Vector3(0.4f, 0.5f, 0.7f));

        if (_synthRet.Length > 0)
        {
            string last = _synthRet[^1];
            ui.DrawText($"SYNTH RETURNS: {_synthRet.Length} (LAST {last})",
                plotX + 2f, gsY + 15f, 1.1f, new Vector3(1f, 0.75f, 0.45f));
        }
    }
}