using Silk.NET.Input;
using Silk.NET.Maths;
using Silk.NET.OpenGL;
using Silk.NET.Windowing;
using System;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;

// =========================================================
// GameViewWindow - the OpenGOAL-style "game window": a second OS window
// (own thread, own GL context) where the decompiled game session is played
// and observed. Created by Game when PLAY is pressed; Game pushes the live
// session state in each frame via PushState(), and this window renders:
//   - a large GAME VIEWPORT (native frame when available, otherwise coverage and GS/VU status),
//   - a big scrollable, selectable, copy-pasteable session LOG pane,
//   - forwards keyboard input to Game.HandleSessionKey(name, down).
// =========================================================
public unsafe class GameViewWindow
{
    private IWindow? _window;
    private GL? _gl;
    private GLUi? _ui;
    private ViewportPanel? _viewport;
    private LogPane? _logPane;
    private bool _uiReady;
    private readonly object _frameLock = new();
    private PendingFrame? _pendingFrame;
    private uint _frameTexture;
    private int _frameTextureWidth;
    private int _frameTextureHeight;
    private int _maxTextureSize;

    private sealed record PendingFrame(byte[] Rgba, int Width, int Height);

    // ---------------------------------------------------------
    // State pushed from Game's render thread each frame. Strings/arrays are
    // reference-assigned atomically; plain fields are fine (last frame wins).
    // ---------------------------------------------------------
    private volatile bool _running;
    private volatile int _exitCode = -1;
    private volatile string _logText = "";
    private volatile uint[] _covPages = Array.Empty<uint>();
    private volatile int _gsWrites;
    private volatile int _gsReads;
    private volatile string[] _synthRet = Array.Empty<string>();
    private volatile int _dispatchCount;
    private volatile string? _lastPc;
    private volatile string _statusLine = "";
    private volatile string _binaryName = "";

    /// <summary>Raised for each session key edge; (key name without "Key_", isDown).</summary>
    public event Action<string, bool>? SessionKeyDown;
    public event Action<string, bool>? SessionKeyUp;

    public bool IsOpen => _window != null && !_window.IsClosing;

    // ---------------------------------------------------------
    // LIFECYCLE
    // ---------------------------------------------------------
    public void Start()
    {
        var options = WindowOptions.Default;
        options.API = new GraphicsAPI(ContextAPI.OpenGL, ContextProfile.Core, ContextFlags.Default, new APIVersion(3, 3));
        options.Size = new Vector2D<int>(1280, 800);
        options.Title = "RaC - GAME SESSION";
        options.IsEventDriven = false;
        options.WindowState = WindowState.Normal;

        var window = Window.Create(options);
        _window = window;

        window.Load += OnLoad;
        window.Render += OnRender;
        window.Closing += OnClosing;

        // Run the window loop on a background thread so the launcher window keeps running.
        Task.Run(() =>
        {
            try { window.Run(); }
            catch (Exception ex) { Console.WriteLine("[GAMEVIEW] window loop error: " + ex.Message); }
        });
    }

    private void OnLoad()
    {
        try
        {
            var input = _window?.CreateInput();
            var keyboard = input?.Keyboards.FirstOrDefault();
            if (keyboard != null)
            {
                keyboard.KeyDown += (k, key, repeat) =>
                {
                    if (repeat > 0) return;
                    string name = key.ToString().Replace("Key_", "");

                    // Ctrl+C copies the current selection (or everything).
                    if (key == Key.C && keyboard.IsKeyPressed(Key.ControlLeft))
                    {
                        if (_logPane != null) _logPane.CopySelection();
                        return;
                    }
                    SessionKeyDown?.Invoke(name, true);
                };
                keyboard.KeyUp += (k, key, repeat) =>
                {
                    string name = key.ToString().Replace("Key_", "");
                    SessionKeyUp?.Invoke(name, false);
                };
            }

            var mouse = input?.Mice.FirstOrDefault();
            if (mouse != null)
            {
                mouse.Click += (m, button, pos) =>
                {
                    if (button != MouseButton.Left) return;
                    _logPane?.HandleClick(pos.X, pos.Y);
                };
                mouse.MouseMove += (m, pos) =>
                {
                    if (m.IsButtonPressed(MouseButton.Left))
                        _logPane?.HandleMouseDrag(pos.X, pos.Y);
                    else
                        _logPane?.HandleMouseUp();
                };
                mouse.Scroll += (m, e) => _logPane?.HandleWheel(e.Y);
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine("[GAMEVIEW] input init failed: " + ex.Message);
        }
    }

    // ---------------------------------------------------------
    // STATE PUSH (called from Game's render thread)
    // ---------------------------------------------------------
    public void PushState(bool running, int exitCode, string logText,
        uint[] covPages, int gsWrites, int gsReads, string[] synthRet,
        int dispatchCount, string? lastPc, string statusLine, string binaryName)
    {
        _running = running;
        _exitCode = exitCode;
        _logText = logText;
        _covPages = covPages;
        _gsWrites = gsWrites;
        _gsReads = gsReads;
        _synthRet = synthRet;
        _dispatchCount = dispatchCount;
        _lastPc = lastPc;
        _statusLine = statusLine;
        _binaryName = binaryName;
    }

    /// <summary>
    /// Queues a top-down RGBA8 frame for presentation in the game viewport.
    /// The input is copied, so it may be reused or modified after this call returns.
    /// </summary>
    /// <exception cref="ArgumentNullException">The frame buffer is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Dimensions are not positive or overflow the supported buffer size.</exception>
    /// <exception cref="ArgumentException">The buffer length does not match width * height * 4.</exception>
    public void SetGameFrame(byte[] rgba, int width, int height)
    {
        ArgumentNullException.ThrowIfNull(rgba);
        if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width), "Frame width must be positive.");
        if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height), "Frame height must be positive.");

        long pixelCount = (long)width * height;
        if (pixelCount > int.MaxValue / 4)
            throw new ArgumentOutOfRangeException(nameof(width), "Frame dimensions exceed the maximum supported byte buffer size.");
        long expectedLength = pixelCount * 4;
        if (rgba.Length != expectedLength)
            throw new ArgumentException($"Expected {expectedLength} RGBA bytes for a {width}x{height} frame; received {rgba.Length}.", nameof(rgba));

        int maxTextureSize = Volatile.Read(ref _maxTextureSize);
        if (maxTextureSize > 0 && width > maxTextureSize)
            throw new ArgumentOutOfRangeException(nameof(width), $"Frame width exceeds the OpenGL texture limit of {maxTextureSize}.");
        if (maxTextureSize > 0 && height > maxTextureSize)
            throw new ArgumentOutOfRangeException(nameof(height), $"Frame height exceeds the OpenGL texture limit of {maxTextureSize}.");

        var snapshot = new PendingFrame((byte[])rgba.Clone(), width, height);
        lock (_frameLock)
            _pendingFrame = snapshot;
    }

    // ---------------------------------------------------------
    // RENDER (own thread + GL context)
    // ---------------------------------------------------------
    private void OnRender(double dt)
    {
        var window = _window;
        if (window == null) return;

        if (!_uiReady)
        {
            _gl = GL.GetApi(window);
            _maxTextureSize = _gl.GetInteger(GLEnum.MaxTextureSize);
            float w = (float)(window.Size.X > 0 ? window.Size.X : 1280);
            float h = (float)(window.Size.Y > 0 ? window.Size.Y : 800);
            _ui = new GLUi(_gl, w, h);

            _viewport = new ViewportPanel
            {
                X = 20f, Y = 56f,
                W = w - 40f,
                H = h * 0.56f - 66f
            };

            float logY0 = 56f + _viewport.H + 16f;
            _logPane = new LogPane
            {
                X = 20f, Y = logY0,
                W = w - 40f,
                H = h - logY0 - 20f,
                Title = "SESSION LOG"
            };

            _uiReady = true;
        }

        var ui = _ui!;
        UploadPendingFrame();
        float sw = (float)(window.Size.X > 0 ? window.Size.X : 1280);
        float sh = (float)(window.Size.Y > 0 ? window.Size.Y : 800);
        ui.SetScreenSize(sw, sh);
        ui.SetFramebufferSize(window.FramebufferSize.X, window.FramebufferSize.Y);
        ui.Begin();

        // Keep panels sized to the (possibly resized) window.
        _viewport!.W = sw - 40f;
        _viewport.H = sh * 0.56f - 66f;
        float logY = 56f + _viewport.H + 16f;
        _logPane!.Y = logY;
        _logPane.H = sh - logY - 20f;

        // Header strip.
        ui.DrawRect(0f, 0f, sw, 48f, new Vector3(0.04f, 0.06f, 0.1f));
        ui.DrawRect(0f, 46f, sw, 2f, new Vector3(0.3f, 0.5f, 0.75f));
        ui.DrawText("GAME SESSION", 20f, 14f, 2.2f, new Vector3(0.9f, 0.95f, 1f));

        string status = _running
            ? "RUNNING (native, no emulation)"
            : (_exitCode >= 0 ? $"COMPLETE - EXIT {_exitCode}" : "NOT RUNNING");
        Vector3 statusColor = _running
            ? new Vector3(0.5f, 1f, 0.6f)
            : (_exitCode >= 0 ? new Vector3(0.8f, 0.85f, 0.95f) : new Vector3(0.6f, 0.65f, 0.75f));
        float sx = sw - 20f - ui.TextWidth(status, 1.6f);
        ui.DrawText(status, sx, 16f, 1.6f, statusColor);

        if (!string.IsNullOrEmpty(_statusLine))
        {
            float tw = ui.TextWidth(_statusLine, 1.3f);
            ui.DrawText(_statusLine, Math.Max(260f, sw * 0.5f - tw * 0.5f), 18f, 1.3f, new Vector3(0.7f, 0.8f, 1f));
        }

        if (_dispatchCount > 0)
        {
            string pcStr = !string.IsNullOrEmpty(_lastPc) ? $" LAST PC {_lastPc}" : "";
            ui.DrawText($"DISPATCHES {_dispatchCount}{pcStr}", 20f, 50f - 0f, 1.1f, new Vector3(0.55f, 0.7f, 0.9f));
        }

        // Viewport + log.
        _viewport.SetState(_covPages, _gsWrites, _gsReads, _synthRet, _running);
        if (_frameTexture != 0)
        {
            _viewport.SetFrameSize(_frameTextureWidth, _frameTextureHeight);
            _viewport.Draw(ui,
                (x, y, w, h) => ui.DrawTexture(_frameTexture, x, y, w, h),
                $"HOST FRAME {_frameTextureWidth}X{_frameTextureHeight}");
        }
        else
        {
            _viewport.Draw(ui);
        }

        _logPane.SetContent(_logText);
        _logPane.Draw(ui);
    }

    private void UploadPendingFrame()
    {
        PendingFrame? frame;
        lock (_frameLock)
        {
            frame = _pendingFrame;
            _pendingFrame = null;
        }
        if (frame == null) return;

        var gl = _gl!;
        if (frame.Width > _maxTextureSize || frame.Height > _maxTextureSize)
        {
            Console.WriteLine($"[GAMEVIEW] frame upload rejected: {frame.Width}x{frame.Height} exceeds GL_MAX_TEXTURE_SIZE {_maxTextureSize}.");
            return;
        }

        if (_frameTexture == 0)
        {
            _frameTexture = gl.GenTexture();
            gl.BindTexture(GLEnum.Texture2D, _frameTexture);
            gl.TexParameter(GLEnum.Texture2D, GLEnum.TextureMinFilter, (int)GLEnum.Linear);
            gl.TexParameter(GLEnum.Texture2D, GLEnum.TextureMagFilter, (int)GLEnum.Linear);
            gl.TexParameter(GLEnum.Texture2D, GLEnum.TextureWrapS, (int)GLEnum.ClampToEdge);
            gl.TexParameter(GLEnum.Texture2D, GLEnum.TextureWrapT, (int)GLEnum.ClampToEdge);
        }
        else
        {
            gl.BindTexture(GLEnum.Texture2D, _frameTexture);
        }

        try
        {
            fixed (byte* pixels = frame.Rgba)
                gl.TexImage2D(GLEnum.Texture2D, 0, (int)GLEnum.Rgba8,
                    (uint)frame.Width, (uint)frame.Height, 0,
                    GLEnum.Rgba, GLEnum.UnsignedByte, pixels);
            var error = gl.GetError();
            if (error != GLEnum.NoError)
                throw new InvalidOperationException($"OpenGL returned {error} while uploading the RGBA frame.");

            _frameTextureWidth = frame.Width;
            _frameTextureHeight = frame.Height;
        }
        catch (Exception ex)
        {
            Console.WriteLine("[GAMEVIEW] frame upload failed: " + ex.Message);
        }
    }

    private void OnClosing()
    {
        if (_frameTexture != 0)
        {
            _gl?.DeleteTexture(_frameTexture);
            _frameTexture = 0;
        }
        _ui?.Dispose();
        _ui = null;
        _gl = null;
    }
}