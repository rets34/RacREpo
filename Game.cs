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
        renderer.SetCanPlay(!isExtracting && !string.IsNullOrWhiteSpace(generatedBinaryPath));
        renderer.SetDecompSummary(
            functionsFound,
            unknownInstructionCount,
            compileErrorCount,
            compileWarningCount,
            stubReady,
            executionResult
        );

        lock (_logLock)
            renderer.SetExtractionLog(extractionLog.ToString());

        renderer.Render();
    }

    private void OnMouseClick(IMouse mouse, MouseButton button, Vector2 position)
    {
        if (button != MouseButton.Left)
            return;

        if (renderer.HandleClick(position.X, position.Y))
        {
            TryPlayGeneratedBinary();
        }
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
        }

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
        var expanded = new Dictionary<uint, List<MIPSBasicBlockBuilder.BasicBlock>>();

        foreach (var seed in seeds)
        {
            try
            {
                var blocks = cfg.Build(seed, 200);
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

        Log("[PIPE] Function map size: " + expanded.Count);
        Functions = expanded;
        functionsFound = Functions.Count;

        var decompiler = new MIPSDecompiler(ram);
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

    private void TryPlayGeneratedBinary()
    {
        if (string.IsNullOrWhiteSpace(generatedBinaryPath) || !File.Exists(generatedBinaryPath))
        {
            executionResult = "NO BINARY";
            Log("[PLAY] No binary available to launch");
            return;
        }

        try
        {
            var targetPath = Path.GetFullPath(generatedBinaryPath);
            ProcessStartInfo startInfo;

            if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            {
                var binaryDir = Path.GetDirectoryName(targetPath) ?? AppContext.BaseDirectory;
                var binaryName = Path.GetFileName(targetPath);
                var escapedBinaryDir = binaryDir.Replace("\\", "\\\\").Replace("\"", "\\\"");
                var escapedBinaryName = binaryName.Replace("\\", "\\\\").Replace("\"", "\\\"");
                var shellCommand = $"cd '{escapedBinaryDir}' && './{escapedBinaryName}'; echo EXIT:$?; echo 'Press any key to close...'; read -k 1";
                var appleScript = $"tell application \"Terminal\"\n activate\n do script \"{shellCommand}\"\nend tell";

                startInfo = new ProcessStartInfo
                {
                    FileName = "/usr/bin/osascript",
                    UseShellExecute = false,
                    CreateNoWindow = true
                };

                startInfo.ArgumentList.Add("-e");
                startInfo.ArgumentList.Add(appleScript);
            }
            else
            {
                startInfo = new ProcessStartInfo
                {
                    FileName = targetPath,
                    WorkingDirectory = Path.GetDirectoryName(targetPath) ?? AppContext.BaseDirectory,
                    UseShellExecute = true
                };
            }

            using var process = Process.Start(startInfo);
            if (process == null)
                throw new InvalidOperationException("Process.Start returned null");

            executionResult = RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? "TERMINAL OPENED" : "PLAYING";
            Log("[PLAY] Started: " + targetPath);
        }
        catch (Exception ex)
        {
            executionResult = "PLAY FAILED";
            Log("[PLAY] Failed: " + ex.Message);
        }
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
