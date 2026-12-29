using Silk.NET.OpenGL;
using Silk.NET.Windowing;
using Silk.NET.Input;
using Silk.NET.Maths;
using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;

public class Game //generic name? for now
{
    private IWindow? window;
    private GL? gl;
    private RenderManager renderer = new();
    private IInputContext? inputContext;
    private IMouse? mouse;

    private bool rendererInit = false;

    private volatile bool isExtracting;
    private volatile string extractionStatus = "Drop ISO";
    private volatile string extractionStage = "";
    private volatile int extractionStep;
    private volatile int extractionStepTotal;
    private StringBuilder extractionLog = new();
    private readonly object _logLock = new();

    private string? isoPath;
    private string? decompiledPath;

    private int functionsFound = -1;
    private int unknownInstructionCount = -1;
    private int compileErrorCount = -1;
    private int compileWarningCount = -1;
    private bool stubReady = false;
    private volatile bool gameReady;
    private string executionResult = "NOT RUN";
    private string? generatedBinaryPath;

    // --- Item 6: native in-app session view (OpenGOAL-style backend) -----------------
    // PLAY launches DecompiledGame.exe as a child process, tails its stdout line-by-line
    // into `sessionLog`, and renders the live stream through the existing Silk.NET / OpenGL
    // window. The reconstructed game process runs natively on the host — no emulator,
    // no GS/VU/SPU modeling (those remain out of scope per plan item 5). What this adds:
    //   * a visible, in-app frame output for the session (a live console view), and
    //   * real keyboard capture during PLAY, logged as [INPUT] events.
    private Process? activeSessionProcess;
    // OpenGOAL-style dedicated game window: created on PLAY, runs on its own
    // thread with a large viewport + copy-pasteable session log.
    private GameViewWindow? gameViewWindow;
    private readonly StringBuilder sessionLog = new();
    private readonly object _sessionLogLock = new();
    private volatile bool sessionRunning;
    private int sessionExitCode = -1;
    // Item 6 (Round 12): structured progress parsed from [SESSION] alive lines.
    // The child process prints "[SESSION] alive: N top-level functions dispatched
    // (last 0xXXXXXXXX)" on each dispatch; we parse the last N and PC seen so the
    // renderer can show a live counter without re-scanning the full log every frame.
    private volatile int sessionDispatchCount;
    private volatile string? sessionLastPc;
    // Item 6 (Round 22): live code-coverage channel. The child prints "[COV] XXXXXXXX" once per
    // newly executed 4KB page of the 32MB RAM image; we collect them into a set and hand it to
    // the renderer each frame so the GAME VIEWPORT draws an address-space coverage histogram.
    private readonly HashSet<uint> _sessionCovPages = new();
    // Item 6 (Round 27): GS register tap + synthetic-return unwind channels. The child prints
    // "[GS] W addr=%08X val=%08X" / "[GS] R addr=%08X" for accesses into the Graphics Synthesizer
    // windows, and "[RET] flow terminus @%08X - synthetic return to caller continuation %08X"
    // when the shadow return stack unwinds. Parsed here into structured counters + recent-access
    // lists that the GAME VIEWPORT surfaces; real GS frame blits (items 4+5) will consume this
    // exact channel once flow reaches GS-window code.
    private volatile int sessionGsWrites;
    private volatile int sessionGsReads;
    private readonly List<(uint addr, uint val, bool write)> _sessionGsRecent = new();
    private readonly List<string> _sessionSynthRet = new();
    // Keyboard keys pressed during an active session; only logged while sessionRunning.
    private readonly HashSet<string> _activeKeys = new();

    private double time;
    private const double frame = 1.0 / 60.0;

    public Dictionary<uint, List<MIPSBasicBlockBuilder.BasicBlock>> Functions = new();

    public void Run()
    {
        var options = WindowOptions.Default;

        options.API = new GraphicsAPI(
            ContextAPI.OpenGL,
            ContextProfile.Core,
            ContextFlags.Default,
            new APIVersion(3, 3));

        options.Size = new Vector2D<int>(1280, 720);
        options.Title = "RaC Decompiler";
        
        options.IsEventDriven = false; 
        options.WindowState = WindowState.Normal;

        window = Window.Create(options);

        window.Load += Load;
        window.Update += Update;
        window.Render += Render;
        window.FileDrop += Drop;

        window.Run();
    }

    private void Load()
    {
        Log("[SYSTEM] Window created - waiting for GL init in Render()");

        try
        {
            inputContext = window?.CreateInput();
            mouse = inputContext?.Mice.FirstOrDefault();
            if (mouse != null)
            {
                mouse.Click += OnMouseClick;
                Log("[INPUT] Mouse click handler attached");
            }
            else
            {
                Log("[INPUT] No mouse available");
            }

            // Item 6: real keyboard capture during PLAY.
            var keyboard = inputContext?.Keyboards.FirstOrDefault();
            if (keyboard != null)
            {
                keyboard.KeyDown += OnKeyDown;
                keyboard.KeyUp += OnKeyUp;
                Log("[INPUT] Keyboard handler attached (active during PLAY sessions)");
            }

            // Log-pane text selection + scrolling on the launcher window.
            if (mouse != null)
                mouse.Scroll += (m, e) => renderer.HandleWheel(e.Y);
        }
        catch (Exception ex)
        {
            Log("[INPUT] Failed to initialize input: " + ex.Message);
        }
    }

    // =========================================================
    // UPDATE LOOP
    // =========================================================
    private void Update(double dt)
    {
        time += dt;
        while (time >= frame)
        {
            time -= frame;

            try
            {
                FUN_00226e08(); //UpdateGlobalFrameCounter
                FUN_00208840(); //UpdateCurrentGameState
            }
            catch (Exception ex)
            {
                Log($"[UPDATE ERROR] Loop calculation failure: {ex.Message}");
                time = 0;
                break;
            }
        }
    }

    // =========================================================
    // RENDER (SAFE GL INIT HERE)
    // =========================================================
    private void Render(double dt)
    {
        if (!rendererInit)
        {
            gl = GL.GetApi(window!);
            renderer.Initialize(gl);
            rendererInit = true;

            Log("[GL] Renderer initialized safely on active context");
        }

        renderer.SetExtractionStatus(extractionStatus, isExtracting);
        renderer.SetExtractionStage(extractionStage);
        renderer.SetExtractionStep(extractionStep, extractionStepTotal);
        renderer.SetCanPlay(!isExtracting && !string.IsNullOrWhiteSpace(generatedBinaryPath) && File.Exists(generatedBinaryPath));
        renderer.SetDecompSummary(
            functionsFound,
            unknownInstructionCount,
            compileErrorCount,
            compileWarningCount,
            stubReady,
            executionResult
        );

        // Track the real window size so the UI scales if the window is resized.
        if (window != null)
        {
            renderer.SetWindowSize(window.Size.X, window.Size.Y);
            renderer.SetFramebufferSize(window.FramebufferSize.X, window.FramebufferSize.Y);
        }

        lock (_logLock)
            renderer.SetExtractionLog(extractionLog.ToString());

        // Item 6: push the live session state into the renderer each frame.
        // Round 12: also pass structured dispatch progress parsed from [SESSION] alive lines.
        renderer.SetSessionState(
            running: sessionRunning,
            exitCode: sessionExitCode,
            binaryPath: generatedBinaryPath,
            dispatchCount: sessionDispatchCount,
            lastPc: sessionLastPc);
        string sessionLogSnapshot;
        lock (_sessionLogLock)
        {
            sessionLogSnapshot = sessionLog.ToString();
            renderer.SetSessionLog(sessionLogSnapshot);
        }

        // Item 6 (Round 12): push structured dispatch progress + held-key state each frame.
        renderer.SetHeldKeys(_activeKeys);
        // Item 6 (Round 22): snapshot the live coverage set for the GAME VIEWPORT histogram.
        uint[] covSnapshot;
        lock (_sessionLogLock) covSnapshot = _sessionCovPages.ToArray();
        renderer.SetSessionCoverage(covSnapshot);
        // Item 6 (Round 27): GS tap + unwind state for the viewport status line.
        (uint addr, uint val, bool write)[] gsSnapshot;
        string[] retSnapshot;
        lock (_sessionLogLock)
        {
            gsSnapshot = _sessionGsRecent.ToArray();
            retSnapshot = _sessionSynthRet.ToArray();
        }
        renderer.SetSessionGsTap(sessionGsWrites, sessionGsReads, gsSnapshot);
        renderer.SetSessionUnwind(retSnapshot);
        renderer.SetPathEntry(_pathEntryActive, _pathEntryText, _pathEntryError);
        renderer.Render();

        // Push the same state into the dedicated game window (if open).
        if (gameViewWindow != null && gameViewWindow.IsOpen)
        {
            string binName = string.IsNullOrWhiteSpace(generatedBinaryPath)
                ? ""
                : Path.GetFileName(generatedBinaryPath);
            gameViewWindow.PushState(
                running: sessionRunning,
                exitCode: sessionExitCode,
                logText: sessionLogSnapshot,
                covPages: covSnapshot,
                gsWrites: sessionGsWrites,
                gsReads: sessionGsReads,
                synthRet: retSnapshot,
                dispatchCount: sessionDispatchCount,
                lastPc: sessionLastPc,
                statusLine: executionResult,
                binaryName: binName);
        }
    }

    // =========================================================
    // ITEM 6 - INPUT CAPTURE DURING ACTIVE SESSION
    // Real keyboard events are captured only while a session is running, so the user can
    // drive (or observe) input without polluting non-PLAY logs. We subscribe once at
    // window load; each key edge is logged as [INPUT] KEY <name> down/up.
    // =========================================================
    private void OnKeyDown(IKeyboard keyboard, Key key, int repeatCount)
    {
        if (repeatCount > 0) return; // ignore auto-repeat
        string name = key.ToString().Replace("Key_", "");

        // Path-entry mode must be captured BEFORE the sessionRunning gate:
        // the user types an ISO path while no session is running.
        if (_pathEntryActive)
        {
            HandlePathEntryKey(name);
            return;
        }

        HandleSessionKey(name, true);
    }

    // =========================================================
    // PATH-ENTRY MODE - keyboard fallback for ISO selection.
    // If the native file dialog is unavailable/focus-broken (Silk.NET +
    // SDL window ownership), the user presses TYPE PATH and types the
    // absolute ISO path. Enter confirms, Escape cancels, Backspace deletes.
    // =========================================================
    private bool _pathEntryActive;
    private string _pathEntryText = "";
    private string? _pathEntryError;

    private void BeginPathEntry()
    {
        if (isExtracting)
        {
            Log("[INPUT] Pipeline already running - ignoring TYPE PATH");
            return;
        }
        _pathEntryActive = true;
        _pathEntryError = null;
        _pathEntryText = "";
        if (!string.IsNullOrWhiteSpace(isoPath))
            _pathEntryText = isoPath;
        Log("[INPUT] Path-entry mode: type the full .iso path, ENTER to confirm, ESC to cancel");
    }

    private void EndPathEntry()
    {
        _pathEntryActive = false;
        _pathEntryText = "";
    }

    private void HandlePathEntryKey(string name)
    {
        switch (name)
        {
            case "Escape":
                EndPathEntry();
                _pathEntryError = null;
                Log("[INPUT] Path entry cancelled");
                return;

            case "Enter":
                ConfirmPathEntry();
                return;

            case "Backspace":
                if (_pathEntryText.Length > 0)
                    _pathEntryText = _pathEntryText[..^1];
                _pathEntryError = null;
                return;

            case "Space":
                _pathEntryText += " ";
                _pathEntryError = null;
                return;

            default:
                // Silk key names: single uppercase letters "A"-"Z" and
                // digit-pad/number-row "D0"-"D9".
                string? ch = null;
                if (name.Length == 1 && name[0] >= 'A' && name[0] <= 'Z')
                    ch = char.ToLowerInvariant(name[0]).ToString();
                else if (name.Length == 2 && name[0] == 'D' && name[1] >= '0' && name[1] <= '9')
                    ch = name[1].ToString();
                if (ch != null)
                {
                    if (_pathEntryText.Length < 250)
                        _pathEntryText += ch;
                    _pathEntryError = null;
                }
                return;
        }
    }

    private void ConfirmPathEntry()
    {
        string typed = _pathEntryText.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(typed))
        {
            _pathEntryError = "type a path first";
            return;
        }
        if (!File.Exists(typed))
        {
            _pathEntryError = "file not found: " + typed;
            return;
        }

        EndPathEntry();
        isoPath = typed;
        extractionStatus = "Ready: " + Path.GetFileName(isoPath);
        Log("[INPUT] ISO path entered: " + isoPath);
        StartExtraction();
    }

    private void OnKeyUp(IKeyboard keyboard, Key key, int repeatCount)
    {
        HandleSessionKey(key.ToString().Replace("Key_", ""), false);
    }

    // =========================================================
    // SESSION KEY HANDLER
    // Single entry point for key edges from BOTH the launcher window and the
    // game window (GameViewWindow forwards its keys here). Keys are tracked in
    // `_activeKeys` and logged as [INPUT] events only while a session runs.
    // =========================================================
    public void HandleSessionKey(string name, bool down)
    {
        bool edge;
        lock (_activeKeys)
        {
            edge = down ? _activeKeys.Add(name) : _activeKeys.Remove(name);
        }

        if (!sessionRunning) return; // ignore input outside PLAY sessions
        if (edge) Log($"[INPUT] KEY {name} {(down ? "down" : "up")}");
    }

    private void OnMouseClick(IMouse mouse, MouseButton button, Vector2 position)
    {
        if (button != MouseButton.Left)
            return;

        string? clicked = renderer.HandleClick(position.X, position.Y);

        if (clicked == "PLAY")
        {
            Log("[INPUT] PLAY button activated");
            EnsureGameWindow();
            TryPlayGeneratedBinary();
        }
        else if (clicked == "ADD ISO")
        {
            Log("[INPUT] ADD ISO button activated");
            AddIso();
        }
        else if (clicked == "TYPE PATH")
        {
            Log("[INPUT] TYPE PATH button activated");
            BeginPathEntry();
        }
    }

    // =========================================================
    // ADD ISO (file dialog; drag-and-drop also works)
    // =========================================================
    private void AddIso()
    {
        if (isExtracting)
        {
            Log("[INPUT] Pipeline already running - ignoring ADD ISO");
            return;
        }

        string? initialDir = isoPath != null ? Path.GetDirectoryName(Path.GetFullPath(isoPath)) : null;
        if (!WinNative.TryOpenFileDialog("Select PS2 ISO", "ISO files|*.iso|All files|*.*", initialDir,
                out var picked, out bool cancelled, out var dialogError))
        {
            if (cancelled)
            {
                Log("[INPUT] ISO selection cancelled");
            }
            else
            {
                // The dialog itself failed - never let ISO selection be a dead
                // end: log the real error and fall back to keyboard path entry.
                Log("[INPUT] " + (dialogError ?? "ISO dialog failed"));
                Log("[INPUT] Falling back to keyboard path entry - type the ISO path, ENTER to confirm");
                BeginPathEntry();
            }
            return;
        }

        isoPath = picked!;
        extractionStatus = "Ready: " + Path.GetFileName(isoPath);
        Log("[INPUT] ISO selected: " + isoPath);
        StartExtraction();
    }

    // =========================================================
    // GAME WINDOW (OpenGOAL-style)
    // =========================================================
    private void EnsureGameWindow()
    {
        if (gameViewWindow != null && gameViewWindow.IsOpen)
            return; // already open

        gameViewWindow = new GameViewWindow();
        gameViewWindow.SessionKeyDown += (name, down) => HandleSessionKey(name, down);
        gameViewWindow.SessionKeyUp += (name, down) => HandleSessionKey(name, down);
        gameViewWindow.Start();
        Log("[PLAY] Game session window opened");
    }

    // =========================================================
    // FILE DROP
    // =========================================================
    private void Drop(string[] files)
    {
        if (files.Length == 0) return;

        isoPath = files[0];
        extractionStatus = "Ready: " + Path.GetFileName(isoPath);

        Log("[INPUT] ISO dropped: " + isoPath);

        StartExtraction();
    }

    // =========================================================
    // PIPELINE
    // =========================================================
    private void StartExtraction()
    {
        if (isExtracting) return;

        isExtracting = true;
        extractionLog.Clear();
        extractionStatus = "EXTRACTING";
        extractionStage = "Starting pipeline";
        extractionStep = 0;
        extractionStepTotal = 8;
        gameReady = false;

        Task.Run(() =>
        {
            try
            {
                Log("=== PIPELINE START ===");

                RunPipeline(isoPath ?? "RAC.iso");

                Log("=== PIPELINE SUCCESS ===");
            }
            catch (Exception ex)
            {
                Log(" PIPELINE CRASH (FULL TRACE):");
                Log(ex.ToString());
                extractionStatus = "FAILED";
                extractionStage = "Failed";
                extractionStep = extractionStepTotal;
            }
            finally
            {
                isExtracting = false;
                if (extractionStep == 0)
                    extractionStep = 1;
            }
        });
    }

    // =========================================================
    // PIPELINE CORE
    // =========================================================
    private void RunPipeline(string iso)
    {
        extractionStatus = "Reading ISO";
        extractionStage = "ISO reader init";
        Log("[1] ISO Reader Init");
        extractionStep = 1;
        var isoReader = new ISO9660Reader(iso);

        extractionStatus = "Parsing ISO";
        extractionStage = "Parsing ISO filesystem";
        Log("[2] ISO Parse");
        isoReader.Parse();

        extractionStatus = "Extracting ELF";
        extractionStage = "Extracting boot ELF";
        extractionStep = 2;
        Log("[3] Extract ELF");
        string elfPath = isoReader.ExtractBootElf();

        extractionStatus = "Loading ELF";
        extractionStage = "Loading ELF segments";
        extractionStep = 3;
        Log("[4] ELF Load");
        var elf = new ElfLoader(elfPath).Load();

        extractionStatus = "Initializing RAM";
        extractionStage = "Initializing PS2 RAM";
        extractionStep = 4;
        Log("[5] RAM Init");
        var ram = new PS2RAM();

        Log("[6] Writing segments: " + elf.Segments.Count);

        var codeRegions = new List<(uint Start, uint End)>();

        foreach (var seg in elf.Segments)
        {
            Log($"    SEG VAddr=0x{seg.VAddr:X8}, Size={seg.Data.Length}");

            if (seg.Data == null || seg.Data.Length == 0)
            {
                Log("Empty segment skipped");
                continue;
            }

            // Evaluate both the start location and trailing size.
            // PS2 Main Memory (EE RAM) maps up to exactly 32MB (0x02000000 bytes) Max.
            ulong endAddress = (ulong)seg.VAddr + (ulong)seg.Data.Length;

            if (seg.VAddr >= 0x02000000 || endAddress > 0x02000000)
            {
                Log($"Skipping out-of-bounds segment: VAddr=0x{seg.VAddr:X8}, Size={seg.Data.Length} (Ends at 0x{endAddress:X8})");
                continue;
            }

            ram.Write(seg.VAddr, seg.Data);

            // Fallback region (used only when the ELF has no usable section
            // table): the whole loaded span. Preferable to miss nothing.
            if (seg.VAddr >= 0x00100000)
                codeRegions.Add((seg.VAddr, (uint)endAddress)); // bounds-checked above: fits in uint
        }

        // Prefer real section boundaries for the Pass-3 sweep. A single PT_LOAD
        // covers ~1.29MB of mixed code+data; sweeping data regions wastes time
        // and risks false-positive "functions" inside rodata.
        if (elf.Sections.Count > 0)
        {
            var sectionRegions = new List<(uint, uint)>();
            foreach (var s in elf.Sections)
            {
                bool isCodeName = !string.IsNullOrEmpty(s.Name) &&
                    s.Name.Contains("text", StringComparison.OrdinalIgnoreCase);
                if (!isCodeName || s.VAddr < 0x00100000)
                    continue;

                ulong endS = (ulong)s.VAddr + (uint)(s.Size & ~3u); // align down to word boundary
                if (endS > 0x02000000 || endS <= s.VAddr) // out of Main Memory or empty section
                    continue;

                sectionRegions.Add((s.VAddr, (uint)endS));
                Log($"    CODE SECTION {s.Name}: 0x{s.VAddr:X8} - 0x{endS:X8}");
            }

            if (sectionRegions.Count > 0)
            {
                codeRegions.Clear();
                foreach (var r in sectionRegions)
                    codeRegions.Add(r);
                Log($"[PIPE] Code regions from {sectionRegions.Count} sections");
            }
        }

        // =========================================================
        // RAM completeness pass: PT_LOAD segments alone do not cover the whole
        // image. In this ELF family the main .text and most data sections sit
        // OUTSIDE the single PT_LOAD span, so without this pass they are absent
        // from PS2RAM — every RAM-based probe (seed validation, region sweep,
        // block building) then sees zeros where real code lives.
        // Write every in-range section at its virtual address, skipping spans a
        // segment already wrote (identical bytes there). Wrap each section so a
        // malformed offset can never crash the pipeline.
        // =========================================================
        int ramPatched = 0;
        try
        {
            using var elfStream = File.OpenRead(elfPath);
            foreach (var s in elf.Sections)
            {
                if (s.VAddr < 0x00100000 || s.Size == 0)
                    continue;

                ulong secEnd = (ulong)s.VAddr + (uint)(s.Size & ~3u); // word-align down, like codeRegions
                if (secEnd > 0x02000000U || secEnd <= s.VAddr) // out of Main Memory or empty
                    continue;

                bool covered = false;
                foreach (var seg in elf.Segments)
                {
                    ulong segStart = seg.VAddr;
                    ulong segLen = (ulong)(seg.Data?.Length ?? 0);
                    if (s.VAddr >= segStart && secEnd <= segStart + segLen)
                    { covered = true; break; }
                }
                if (covered) continue;

                try
                {
                    elfStream.Seek(s.Offset, SeekOrigin.Begin);
                    byte[] buf = new byte[(int)(secEnd - s.VAddr)];
                    int rd = 0;
                    while (rd < buf.Length)
                    {
                        int n = elfStream.Read(buf, rd, buf.Length - rd);
                        if (n <= 0) break;
                        rd += n;
                    }

                    if (rd == 0 || s.Offset >= (uint)elfStream.Length)
                    { Log($"[PIPE] RAM patch skipped: section '{s.Name}' has no file data"); continue; }

                    ram.Write(s.VAddr, buf); // PS2RAM masks to the 32MB window
                    ramPatched++;
                }
                catch (Exception ex)
                {
                    Log($"[PIPE] RAM patch failed for section '{s.Name}' @0x{s.VAddr:X8}: {ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            Log("[PIPE] Section-to-RAM pass aborted: " + ex.Message);
        }
        if (ramPatched > 0)
            Log($"[PIPE] RAM-patched {ramPatched} section(s) outside PT_LOAD");

        extractionStatus = "Discovering seeds";
        extractionStage = "Finding seed functions";
        extractionStep = 5;
        Log("[7] Seed Discovery");
        var seeds = FunctionSeedResolver.DiscoverSeeds(elfPath, elf.EntryPoint, ram, iso);
        Log("[SEED] Seeds: " + seeds.Count);

        extractionStatus = "Building CFG";
        extractionStage = "Building basic blocks";
        extractionStep = 6;
        Log("[8] CFG Build");
        var cfg = new MIPSBasicBlockBuilder(ram);

        // OpenGOAL-style section-scoped recovery: only decode, claim and
        // register entries inside these known code sections (the list holds
        // the ELF section table when available, else the whole loaded span).
        cfg.RegisterCodeRegions(codeRegions);

        // Register every function entry BEFORE building anything. While walking
        // a function the builder stops at any registered entry, so adjacent or
        // overlapping functions keep their own keys instead of being swallowed
        // by the first build (entry point) or falling through into neighbours.
        var seedSet = new HashSet<uint>(seeds);
        seedSet.Add(elf.EntryPoint);

        GhidraSymbolTable? ghidraSymbols = null;
        try { ghidraSymbols = GhidraSymbolTable.Load(); }
        catch (Exception ex) { Log("[SEED] Ghidra symbol table unavailable: " + ex.Message); }
        if (ghidraSymbols != null && ghidraSymbols.AddressCount > 0)
        {
            int added = 0;
            foreach (var addr in ghidraSymbols.FunctionAddresses)
                if (seedSet.Add(addr)) { seeds.Add(addr); added++; }
            Log($"[SEED] Ghidra symbols merged: +{added} (table size {ghidraSymbols.AddressCount}, named {ghidraSymbols.NamedCount})");
        }

        cfg.RegisterEntries(seedSet);

        var expanded = new Dictionary<uint, List<MIPSBasicBlockBuilder.BasicBlock>>();

        // Build from the entry point FIRST: with a shared-state builder each
        // address is claimed by only one function key. Seeds are address-sorted,
        // so without this, func_<entry> could end up empty and PLAY would
        // have nothing to run.
        try
        {
            // Default budget (500) — the old hard-coded 200 truncated long linear
            // runs mid-function and left function tails unclaimed.
            var entryBlocks = cfg.Build(elf.EntryPoint);
            if (entryBlocks != null && entryBlocks.Count > 0)
                expanded[elf.EntryPoint] = entryBlocks;
        }
        catch (Exception ex)
        {
            Log($"[SEED] Entry point build failed: {ex.Message}");
        }

        foreach (var seed in seeds)
        {
            try
            {
                var blocks = cfg.Build(seed);
                if (blocks != null && blocks.Count > 0)
                    expanded[seed] = blocks;
            }
            catch (Exception ex)
            {
                Log($"[SEED] Failed for 0x{seed:X8}: {ex.Message}");
            }
        }

        extractionStatus = "Expanding functions";
        extractionStage = "Expanding functions from calls";
        extractionStep = 7;
        Log("[9] Function Expansion");
        var expander = new MIPSFunctionExpander(ram, cfg);
        var expandedFromCalls = expander.Build(elf.EntryPoint);

        foreach (var kvp in expandedFromCalls)
        {
            if (!expanded.ContainsKey(kvp.Key))
                expanded[kvp.Key] = kvp.Value;
        }

        // =========================================================
        // PASS 2 — build every known entry that still has no blocks of
        // its own (call targets noted while walking, branch targets,
        // and seeds the first pass skipped). Build() on an already-
        // claimed address returns empty instantly, so this is cheap.
        // =========================================================
        int passedEntries = 0;
        foreach (var addr in cfg.GetUnbuiltFunctionEntries())
        {
            if (cfg.IsAddressClaimed(addr))
                continue;

            try
            {
                var blocks2 = cfg.Build(addr);
                if (blocks2 != null && blocks2.Count > 0)
                {
                    expanded[addr] = blocks2;
                    passedEntries++;
                }
            }
            catch (Exception ex)
            {
                Log($"[PIPE] Entry build failed for 0x{addr:X8}: {ex.Message}");
            }
        }
        Log("[PIPE] Pass 2 added " + passedEntries + " function bodies");

        // =========================================================
        // PASS 3 — sweep every unclaimed, in-bounds region of the loaded
        // segments and probe for functions that no call chain ever reached
        // (data-referenced / indirect-call targets). Validation is bounded:
        // reach a real return within budget AND decode at least one valid
        // instruction. The builder's shared claim model keeps this safe —
        // instructions already owned by another function are skipped.
        // =========================================================
        int sweepAdded = 0;
        foreach (var region in codeRegions)
        {
            uint start = region.Start & ~3u;
            for (uint addr = start; addr + 4 <= region.End && cfg.IsAddressClaimed(addr) == false; )
            {
                // Skip the whole contiguous claimed stretch in one jump.
                while (addr < region.End - 4 && cfg.IsAddressClaimed(addr))
                    addr += 4;

                if (addr + 4 > region.End)
                    break;

                bool isFn = false;
                List<MIPSBasicBlockBuilder.BasicBlock>? blocks3 = null;
                try { isFn = IsLikelyFunctionProbe(ram, addr); } catch { isFn = false; }

                if (isFn && !cfg.IsAddressClaimed(addr))
                {
                    try
                    {
                        blocks3 = cfg.Build(addr);
                        bool good = blocks3 != null && blocks3.Count > 0;
                        int totalInstrs = 0;
                        foreach (var b in blocks3) totalInstrs += b.Instructions.Count;
                        if (!good || totalInstrs < 2)
                            isFn = false;
                    }
                    catch { isFn = false; }
                }

                if (isFn)
                {
                    // The Build() above already claimed the code, so a second
                    // Build() would return empty — store the captured blocks.
                    expanded[addr] = blocks3;
                    sweepAdded++;
                    Log($"[PIPE] Sweep found function at 0x{addr:X8}");
                }

                addr += 4;
            }
        }
        Log("[PIPE] Pass 3 (region sweep) added " + sweepAdded + " functions");

        Log("[PIPE] Function map size: " + expanded.Count);
        Functions = expanded;
        functionsFound = Functions.Count;

        // Drop any keys whose body is empty — their instructions were claimed by
        // another function's key (or the region held no code), and an empty
        // body would emit a stub with no instructions in the C output.
        var nonEmpty = new Dictionary<uint, List<MIPSBasicBlockBuilder.BasicBlock>>();
        int droppedEmpty = 0;
        foreach (var kvp in expanded)
        {
            if (kvp.Value != null && kvp.Value.Count > 0)
                nonEmpty[kvp.Key] = kvp.Value;
            else
                droppedEmpty++;
        }
        if (droppedEmpty > 0)
            Log($"[PIPE] Dropped {droppedEmpty} empty function bodies");
        Functions = nonEmpty.Count == expanded.Count ? expanded : nonEmpty;

        var decompiler = new MIPSDecompiler(ram, addr => ghidraSymbols?.GetName(addr));
        var exportDir = Path.Combine(AppContext.BaseDirectory, "decompiled");
        extractionStatus = "Writing C output";
        extractionStage = "Generating C module";
        extractionStep = 8;
        decompiler.WriteCModule("DecompiledGame", elf.EntryPoint, Functions, exportDir);

        var ramDumpPath = Path.Combine(exportDir, "DecompiledGame_ram.bin");
        Directory.CreateDirectory(exportDir);
        File.WriteAllBytes(ramDumpPath, ram.GetRawBytes());
        Log("[C] Wrote C output to: " + exportDir);
        Log("[C] Wrote RAM image to: " + ramDumpPath);

        Log("[PIPE] Functions: " + functionsFound);

        renderer.SetGameReady(true);
        gameReady = true;
        executionResult = "COMPILING BINARY";
        extractionStatus = "COMPILING BINARY";
        extractionStage = "Binary compilation";
        extractionStep = extractionStepTotal;
        renderer.SetCanPlay(false);

        Log("[PLAY] Building fresh binary in background");
        Task.Run(() => CompileGeneratedBinary(decompiler, exportDir, "DecompiledGame"));

        Log("=== PIPELINE END ===");
    }

    private string? FindGeneratedBinary(string directory)
    {
        if (!Directory.Exists(directory))
            return null;

        string[] candidates =
        {
            Path.Combine(directory, "DecompiledGame"),
            Path.Combine(directory, "DecompiledGame.exe"),
            Path.Combine(directory, "MyModule")
        };

        foreach (var candidate in candidates)
        {
            if (File.Exists(candidate))
                return candidate;
        }

        return null;
    }

    private void CompileGeneratedBinary(MIPSDecompiler decompiler, string exportDir, string moduleName)
    {
        extractionStatus = "Compiling C module";
        extractionStage = "Compiling binary";
        Log("[C] Compilation started");

        if (decompiler.TryCompileModule(moduleName, exportDir, out var exePath, out var compileOutput))
        {
            generatedBinaryPath = exePath;
            executionResult = "BINARY READY";
            extractionStatus = "EXPORT READY";
            extractionStage = "Complete";
            renderer.SetCanPlay(true);
            Log("[PLAY] Binary ready: " + generatedBinaryPath);
        }
        else
        {
            generatedBinaryPath = null;
            executionResult = "COMPILE FAILED";
            extractionStatus = "COMPILE FAILED";
            extractionStage = "Compile failed";
            renderer.SetCanPlay(false);
            Log("[PLAY] Compile failed: " + compileOutput);
        }
    }

    // =========================================================
    // ITEM 6 - NATIVE IN-APP SESSION VIEW (OpenGOAL-style backend)
    // Replaces the old cmd/Terminal launch with an in-process child whose stdout we
    // pipe. The reconstructed game (DecompiledGame.exe) still runs natively on the host
    // -- no emulator, no GS/VU/SPU modeling. What changes: its output is tailed into
    // `sessionLog` and rendered live in the OpenGL window, real keyboard input is
    // captured during PLAY (see OnKeyDown/OnKeyUp), and the final exit code is surfaced.
    // This is a native backend for the session: a real process + a real render surface,
    // without adding any emulation layer.
    // =========================================================
    private void TryPlayGeneratedBinary()
    {
        if (string.IsNullOrWhiteSpace(generatedBinaryPath) || !File.Exists(generatedBinaryPath))
        {
            executionResult = "NO BINARY";
            Log("[PLAY] No binary available to launch");
            return;
        }

        // One session at a time; ignore re-clicks while one is already live.
        if (sessionRunning)
        {
            Log("[PLAY] A session is already running - ignoring PLAY click");
            return;
        }

        var targetPath = Path.GetFullPath(generatedBinaryPath);
        try
        {
            lock (_sessionLogLock)
                sessionLog.Clear();
            _activeKeys.Clear();
            sessionExitCode = -1;
            // Item 6 (Round 22): reset the structured coverage channel for the new session.
            // Round 27: also reset the GS tap / synthetic-return channels.
            lock (_sessionLogLock)
            {
                _sessionCovPages.Clear();
                _sessionGsRecent.Clear();
                _sessionSynthRet.Clear();
                sessionGsWrites = 0;
                sessionGsReads = 0;
            }

            Log("[PLAY] Launching decompiled game binary (native in-app session, no emulator): " + targetPath);
            AppendSessionLine("=== RaCREPO native session view ===");
            AppendSessionLine("binary: " + targetPath);
            AppendSessionLine("no emulation - reconstructed game functions run natively on the host");

            var psi = new ProcessStartInfo
            {
                FileName = targetPath,
                WorkingDirectory = Path.GetDirectoryName(targetPath) ?? AppContext.BaseDirectory,
                UseShellExecute = false,       // required to redirect streams
                CreateNoWindow = true,        // no console window; we render output ourselves
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            var process = new Process { StartInfo = psi };
            process.OutputDataReceived += (s, e) =>
            {
                if (e.Data == null) return;
                if (e.Data.StartsWith("[FRAME] ", StringComparison.Ordinal))
                {
                    HandleGameFrameLine(e.Data);
                    return;
                }
                // Item 6 (Round 12): pull structured progress out of [SESSION] alive lines
                // so the renderer can display a live dispatch counter + last PC.
                ParseSessionAliveLine(e.Data);
                // Item 6 (Round 27): GS tap + synthetic-return lines are low-volume by design
                // (first N then every k-th), so parse AND echo them into the scrolling log.
                ParseGsAndRetLine(e.Data);
                // Item 6 (Round 22): structured code-coverage lines. "[COV] XXXXXXXX" marks a
                // newly executed page; feed it to the viewport coverage map directly and do NOT
                // echo into the scrolling console log (thousands of pages would drown real lines).
                if (e.Data.StartsWith("[COV] ") && e.Data.Length == 14)
                {
                    if (uint.TryParse(e.Data.Substring(6), System.Globalization.NumberStyles.HexNumber,
                            System.Globalization.CultureInfo.InvariantCulture, out uint covPage))
                        lock (_sessionLogLock) _sessionCovPages.Add(covPage);
                    return;
                }
                AppendSessionLine(e.Data);
            };
            process.ErrorDataReceived += (s, e) =>
            {
                if (e.Data != null) AppendSessionLine("[stderr] " + e.Data);
            };

            process.Start();
            activeSessionProcess = process;
            sessionRunning = true;
            executionResult = "PLAYING";

            // Begin async stdout/stderr reads before waiting.
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            AppendSessionLine("[SESSION] started, PID " + process.Id + " - live output below (keyboard active)");

            // Poll via a background waiter; the window keeps rendering in the meantime.
            Task.Run(() =>
            {
                try { process.WaitForExit(); }
                catch (Exception ex) { AppendSessionLine("[SESSION] wait error: " + ex.Message); }
                finally
                {
                    int code;
                    try { code = process.ExitCode; } catch { code = -1; }
                    sessionExitCode = code;
                    sessionRunning = false;
                    // Drain any final buffered lines before flipping state.
                    AppendSessionLine("[SESSION] exited with code " + code);
                    executionResult = (code == 0) ? "SESSION COMPLETE (exit 0)" : ("GAME EXITED WITH ERROR (" + code + ")");
                    Log("[PLAY] Generated binary exited with code " + code);

                    try { process.WaitForExit(1500); } catch { }
                    activeSessionProcess?.Dispose();
                    activeSessionProcess = null;
                }
            });
        }
        catch (Exception ex)
        {
            sessionRunning = false;
            executionResult = "PLAY FAILED";
            Log("[PLAY] Failed: " + ex.Message);
            AppendSessionLine("[SESSION] launch failed: " + ex.Message);
        }
    }

    // Native renderer frames use a bounded, single-line base64 protocol from the generated
    // process so the OpenGL window can upload them on its own context thread.
    private void HandleGameFrameLine(string line)
    {
        const string prefix = "[FRAME] ";
        int widthEnd = line.IndexOf(' ', prefix.Length);
        int heightEnd = widthEnd < 0 ? -1 : line.IndexOf(' ', widthEnd + 1);
        if (widthEnd < 0 || heightEnd < 0 ||
            !int.TryParse(line.AsSpan(prefix.Length, widthEnd - prefix.Length),
                System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int width) ||
            !int.TryParse(line.AsSpan(widthEnd + 1, heightEnd - widthEnd - 1),
                System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int height))
        {
            AppendSessionLine("[VIDEO] Ignored malformed frame header");
            return;
        }

        const int maxFrameDimension = 2048;
        if (width <= 0 || height <= 0 || width > maxFrameDimension || height > maxFrameDimension)
        {
            AppendSessionLine($"[VIDEO] Ignored unsupported frame dimensions {width}x{height}");
            return;
        }

        int byteCount = checked(width * height * 4);
        int base64Length = ((byteCount + 2) / 3) * 4;
        ReadOnlySpan<char> encoded = line.AsSpan(heightEnd + 1);
        if (encoded.Length != base64Length)
        {
            AppendSessionLine($"[VIDEO] Ignored frame with {encoded.Length} base64 characters; expected {base64Length}");
            return;
        }

        byte[] rgba = new byte[byteCount];
        if (!Convert.TryFromBase64Chars(encoded, rgba, out int written) || written != byteCount)
        {
            AppendSessionLine("[VIDEO] Ignored frame with invalid base64 pixel data");
            return;
        }

        gameViewWindow?.SetGameFrame(rgba, width, height);
    }

    // Item 6 (Round 12): parse "[SESSION] alive: N ... (last 0xXXXXXXXX)" lines from the
    // child process's stdout into structured fields. The format is fixed by the generated
    // runtime, so a small prefix/suffix scan is sufficient - no regex needed.
    private void ParseSessionAliveLine(string line)
    {
        if (!line.StartsWith("[SESSION] alive:")) return;
        int colon = line.IndexOf(':');
        if (colon < 0) return;
        // Number starts right after "alive: ".
        int numStart = colon + 1;
        while (numStart < line.Length && line[numStart] == ' ') numStart++;
        int numEnd = numStart;
        while (numEnd < line.Length && char.IsDigit(line[numEnd])) numEnd++;
        if (numEnd > numStart)
            int.TryParse(line.Substring(numStart, numEnd - numStart), out sessionDispatchCount);

        // Last PC is the last "0x..." token in the line.
        int x = line.LastIndexOf("0x", StringComparison.OrdinalIgnoreCase);
        if (x >= 0)
        {
            int end = x;
            while (end < line.Length && char.IsAsciiHexDigit(line[end])) end++;
            sessionLastPc = "0x" + line.Substring(x + 2, Math.Max(0, end - x - 2));
        }
    }

    // Item 6 (Round 27): parse "[GS] ..." and "[RET] ..." child-stdout lines into structured
    // state. Hex fields are raw %08X (no 0x prefix) per the generated runtime's printf format.
    private static bool TryParseHex8(string s, out uint v)
        => uint.TryParse(s, System.Globalization.NumberStyles.HexNumber,
            System.Globalization.CultureInfo.InvariantCulture, out v);

    private void ParseGsAndRetLine(string line)
    {
        if (line.StartsWith("[GS] W addr="))
        {
            uint addr = 0, val = 0;
            foreach (var p in line.Split(' '))
            {
                if (p.StartsWith("addr=") && TryParseHex8(p.Substring(5), out var a)) addr = a;
                else if (p.StartsWith("val=") && TryParseHex8(p.Substring(4), out var v2)) val = v2;
            }
            lock (_sessionLogLock)
            {
                sessionGsWrites++;
                _sessionGsRecent.Add((addr, val, true));
                if (_sessionGsRecent.Count > 128) _sessionGsRecent.RemoveAt(0);
            }
        }
        else if (line.StartsWith("[GS] R addr="))
        {
            uint addr = 0;
            foreach (var p in line.Split(' '))
                if (p.StartsWith("addr=") && TryParseHex8(p.Substring(5), out var a)) { addr = a; break; }
            lock (_sessionLogLock)
            {
                sessionGsReads++;
                _sessionGsRecent.Add((addr, 0, false));
                if (_sessionGsRecent.Count > 128) _sessionGsRecent.RemoveAt(0);
            }
        }
        else if (line.StartsWith("[RET] "))
        {
            // "[RET] flow terminus @00118768 - synthetic return to caller continuation 01170120"
            int at = line.IndexOf('@');
            int sp = line.LastIndexOf(' ');
            if (at >= 0 && sp > at + 1)
            {
                string termTok = line.Substring(at + 1, Math.Min(8, line.Length - at - 1));
                string resTok = line.Substring(sp + 1, Math.Min(8, line.Length - sp - 1));
                if (TryParseHex8(termTok, out _) && TryParseHex8(resTok, out _))
                    lock (_sessionLogLock)
                    {
                        _sessionSynthRet.Add($"{termTok} -> {resTok}");
                        if (_sessionSynthRet.Count > 128) _sessionSynthRet.RemoveAt(0);
                    }
            }
        }
    }

    // Append one line to the live session view (thread-safe; called from stdout reader threads).
    private void AppendSessionLine(string line)
    {
        lock (_sessionLogLock)
        {
            // Trim from the front when we exceed ~2000 lines so a long session can't grow unbounded.
            if (sessionLog.Length > 0 && sessionLog.ToString().Length > 48000)
            {
                var all = sessionLog.ToString();
                int keepFrom = 0;
                for (int i = 1999 * 24; i < all.Length; i++)
                    if (all[i] == '\n') { keepFrom = i + 1; break; }
                if (keepFrom > 0) sessionLog.Remove(0, keepFrom);
            }
            sessionLog.AppendLine(line);
        }
    }

    // =========================================================
    // FUNCTION PROBING (region sweep validation)
    // Bounded control-flow probe: follow the code with a hard instruction
    // budget; it is a function if an explicit `jr $ra` return is reached
    // and at least one word decoded as real MIPS. Same model as the seed
    // resolver's IsLikelyFunction, inlined so no other file needs changing.
    // =========================================================
    private static bool IsLikelyFunctionProbe(PS2RAM ram, uint addr)
    {
        const int totalBudget = 512;
        const int segmentLimit = 64;

        var seen = new HashSet<uint>();
        var queue = new Queue<uint>(new[] { addr });
        int remaining = totalBudget;
        bool sawRealInstruction = false;

        while (queue.Count > 0 && remaining > 0)
        {
            uint pc = queue.Dequeue();

            if (!IsProbeTextAddress(pc))
                continue;

            for (int i = 0; i < segmentLimit && remaining > 0; i++)
            {
                if (!seen.Add(pc))
                    break;

                uint raw = ram.Read32(pc);
                var instr = MIPSDisassembler.Decode(pc, raw);
                remaining--;

                bool isRealInstruction = !string.IsNullOrEmpty(instr.Mnemonic) &&
                                         instr.Mnemonic != "unknown" &&
                                         instr.Mnemonic != "unimplemented";
                if (isRealInstruction)
                    sawRealInstruction = true;

                if (instr.IsReturn)
                    return sawRealInstruction;

                if (instr.Mnemonic == "jal" || instr.Mnemonic == "j")
                {
                    EnqueueProbeTarget(instr.TargetAddress);
                    break; // linear scan ends at a jump
                }

                if (instr.IsBranch)
                {
                    // MIPS/PS2 branch delay slots are REAL executed instructions.
                    // Functions very often end with `<branch>; jr $ra` — the return
                    // sits IN the slot. Decoding it here keeps valid functions from
                    // walking into the next function's bytes and burning the budget.
                    var slotInstr = MIPSDisassembler.Decode(pc + 4, ram.Read32(pc + 4));

                    bool slotIsRealInstruction = !string.IsNullOrEmpty(slotInstr.Mnemonic) &&
                                                 slotInstr.Mnemonic != "unknown" &&
                                                 slotInstr.Mnemonic != "unimplemented";
                    if (slotIsRealInstruction)
                        sawRealInstruction = true;

                    if (slotInstr.IsReturn)
                        return sawRealInstruction; // the return is in the delay slot

                    bool slotIsJType = slotInstr.Mnemonic == "jal" || slotInstr.Mnemonic == "j";
                    if (slotIsJType)
                        EnqueueProbeTarget(slotInstr.TargetAddress);

                    EnqueueProbeTarget(instr.BranchTarget);
                    pc += 8; // branch + its delay slot, both accounted for
                    continue;
                }

                pc += 4;
            }
        }

        return false;

        void EnqueueProbeTarget(uint target)
        {
            if (target >= 0x00100000 && target < 0x02000000 &&
                (target & 3) == 0 && !seen.Contains(target))
                queue.Enqueue(target);
        }
    }

    private static bool IsProbeTextAddress(uint addr)
    {
        if (addr < 0x00100000 || addr >= 0x02000000)
            return false;
        return (addr & 3) == 0;
    }

    // =========================================================
    // LOGGING
    // =========================================================
    private void Log(string msg)
    {
        lock (_logLock)
            extractionLog.AppendLine(msg);

        Console.WriteLine(msg);
    }

    // =========================================================
    // SIM HOOKS
    // =========================================================
    private int DAT_0015ee24;
    private int DAT_0015f5ec;
    private int DAT_0015ed80 = 1;
    private void FUN_00226e08() => DAT_0015ee24++; //UpdateGlobalFrameCounter
    private void FUN_00208840() { } //UpdateCurrentGameState
}
