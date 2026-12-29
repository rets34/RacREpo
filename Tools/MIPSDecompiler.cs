using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

public class MIPSDecompiler
{
    private readonly PS2RAM _ram;
    // Optional resolver (e.g. Ghidra symbols) that maps a function address to its real name.
    private readonly Func<uint, string?>? _nameResolver;
    private HashSet<uint> _generatedFunctionTargets = new();
    private HashSet<uint> _currentFunctionLabels = new();
    // Round 20 delay-slot fix: every recovered instruction indexed by address, populated once per
    // module in GenerateCModule. Used to inline the pc+4 side effects of branches/jumps before
    // their transfer executes (MIPS delay-slot semantics). See TryInlineDelaySlot.
    private Dictionary<uint, MIPSInstruction>? _delaySlotIndex;

    public MIPSDecompiler(PS2RAM ram, Func<uint, string?>? nameResolver = null)
    {
        _ram = ram;
        _nameResolver = nameResolver;
    }

    // C identifiers that already live in the single translation unit the launcher builds
    // (DecompiledGame_runtime.c + DecompiledGame.c): runtime statics, register macros,
    // typedefs/macros/arrays and helpers from both generated files, plus libc symbols from
    // the stdio.h/stdlib.h/string.h headers. A resolved symbol with one of these names is
    // emitted prefixed so it cannot redefine a runtime function or get macro-expanded.
    private static readonly HashSet<string> ReservedCNames = new()
    {
        // Runtime support file (DecompiledGame_runtime.c)
        "UnknownSyscall", "UnresolvedBranch", "KernelJump", "ExitProgram", "PrintSyscall", "IO",
        "FlushCache", "EnableInterrupts", "DisableInterrupts", "InitRegisters", "LoadMemoryImage",
        // Item 4 semantic table (Round 15, rekeyed to $v1 in Round 21)
        "Ps2SvcEntry", "g_ps2_svc_table", "PS2_SVC_TABLE_SIZE", "g_ps2_svc_counts",
        "g_ps2_svc_unpopulated", "g_ps2_svc_unmatched",
        "Ps2SvcLookup", "RaPrintSyscallCensus",
        // Generated game-file helpers, arrays, macros and typedefs
        "load_u32", "store_u32", "gpr", "mem", "MEM_SIZE", "MEM_MASK", "s32", "u32", "u8", "ra_u64",
        "g_vu_vf", "gpr128", "RaVuReadLane", "RaVuWriteLane", "RaVuLoadQ", "RaVuStoreQ",
        "RaLoadQ", "RaStoreQ",
        "RaGsFrameBase", "RaGsFrameStride", "RaGsPutPixel", "RaGsDrawLine",
        "RaGsDrawTriangle", "RaGsPresent", "RaGsSubmitVertex", "RaGsWriteRegister",
        "RaGifData", "RaGsReadQword", "RaGifTransfer", "RaDmaStart", "RaDmaWrite", "RaDmaRead",
        "g_ra_gs_vram", "g_ra_gs_regs", "g_ra_dma_gif", "g_ra_gif_pending",
        "g_ra_gif_nreg", "g_ra_gif_index", "g_ra_gif_mode", "g_ra_gif_reg",
        "g_ra_gif_image_warned",
        "g_ra_gs_prim", "g_ra_gs_rgba", "g_ra_gs_ofx", "g_ra_gs_ofy",
        "g_ra_gs_sx0", "g_ra_gs_sy0", "g_ra_gs_sx1", "g_ra_gs_sy1",
        "g_ra_gs_vx", "g_ra_gs_vy", "g_ra_gs_vc", "g_ra_gs_vcount",
        "g_ra_gs_dirty", "g_ra_gs_bad_psm", "g_ra_gs_last_frame",
        "RA_GS_VRAM_SIZE", "RA_GS_WIDTH", "RA_GS_HEIGHT",
        // Launcher / session engine (no-emulation flow continuation)
        "main", "FlowNext", "CallIndirect", "g_ra_flow_next", "RaLogEvent",
        // Item 6 coverage channel (Round 22)
        "RaMarkCoverage", "g_ra_cov", "RA_COV_PAGES",
        // Round 27 synthetic return-address convention + GS register tap
        "RaTailPush", "RaSynthReturn", "RaJrRa", "g_ra_tail", "g_ra_synth_resumes", "g_ra_synth_pending",
        "RaGsTap", "RaGsWindow", "g_ra_gs_writes", "g_ra_gs_reads",
        // Register macros (#define v0 gpr[2] etc. in both generated .c files)
        "zero", "at", "v0", "v1", "a0", "a1", "a2", "a3",
        "t0", "t1", "t2", "t3", "t4", "t5", "t6", "t7",
        "s0", "s1", "s2", "s3", "s4", "s5", "s6", "s7",
        "t8", "t9", "k0", "k1", "gp", "sp", "fp", "ra",
        // libc symbols available through the runtime's included headers
        "printf", "fprintf", "sprintf", "snprintf", "malloc", "calloc", "realloc", "free",
        "exit", "abort", "atoi", "atof", "abs", "rand", "srand", "time", "clock",
        "memcpy", "memset", "memcmp", "strlen", "strcpy", "strcmp", "strcat", "strchr",
        "qsort", "system", "getenv", "fopen", "fclose", "fread", "fwrite",
        "fseek", "ftell", "perror", "fflush", "remove", "rename"
    };

    // Real symbol name when the resolver knows it, otherwise func_XXXXXXXX.
    private string BuildFunctionName(uint addr)
    {
        var n = _nameResolver?.Invoke(addr);
        if (!string.IsNullOrWhiteSpace(n))
            return ReservedCNames.Contains(n) ? $"fn_{n}" : n;
        return $"func_{addr:X8}";
    }

    // =========================================================
    // ENTRY: FUNCTION DECOMPILATION (PSEUDOCODE MODE)
    // =========================================================
    public string DecompileFunction(uint entryPoint, List<MIPSBasicBlockBuilder.BasicBlock> blocks)
    {
        var builder = new PseudocodeBuilder();
        builder.StartFunction(entryPoint);

        foreach (var block in blocks.OrderBy(b => b.StartAddress))
        {
            builder.StartBlock(block.StartAddress);

            foreach (var instr in block.Instructions)
        {
        builder.EmitInstruction(instr);
        }

            builder.SetExits(block.Exits);
        }

        builder.EndFunction();
        return builder.BuildText();
    }

    // =========================================================
    // ENTRY: C# MODULE GENERATION (UNIFIED PIPELINE VERSION)
    // =========================================================
    public string GenerateCSharpModule(
        string className,
        uint entryPoint,
        Dictionary<uint, List<MIPSBasicBlockBuilder.BasicBlock>> functionBlocks,
        FunctionDiscoveryEngine? discoveryEngine = null)
    {
        Console.WriteLine("=== FUNCTION PIPELINE DEBUG ===");
        Console.WriteLine($"Raw functions: {functionBlocks.Count}");

        // =====================================================
        // OPTIONAL: UNIFIED DISCOVERY FILTER
        // =====================================================
        if (discoveryEngine != null)
        {
            var discovered = discoveryEngine.DiscoverFunctions();
            Console.WriteLine($"Discovered functions: {discovered.Count}");

            functionBlocks = functionBlocks
                .Where(f => discovered.Contains(f.Key))
                .ToDictionary(x => x.Key, x => x.Value);
        }

        var lines = new List<string>
        {
            "using System;",
            "",
            $"public static class {className}",
            "{",
            "    public static int zero, at, v0, v1, a0, a1, a2, a3, t0, t1, t2, t3, t4, t5, t6, t7, s0, s1, s2, s3, s4, s5, s6, s7, t8, t9, gp, sp, fp, ra;",
            "    public static int[] MEM = new int[0x02000000 / 4];",
            "",
            "    public static int LoadWord(int addr) => MEM[(addr & 0x01FFFFFF) >> 2];",
            "    public static void StoreWord(int addr, int val) => MEM[(addr & 0x01FFFFFF) >> 2] = val;",
            ""
        };

        foreach (var fn in functionBlocks.OrderBy(k => k.Key))
        {
            var body = DecompileFunctionToCSharp(fn.Key, fn.Value);
            lines.AddRange(body.Split(Environment.NewLine));
            lines.Add("");
        }

        lines.Add("}");
        return string.Join(Environment.NewLine, lines);
    }

    // =========================================================
    // FUNCTION → C# TRANSLATION
    // =========================================================
    public string DecompileFunctionToCSharp(
        uint entryPoint,
        List<MIPSBasicBlockBuilder.BasicBlock> blocks)
    {
        var builder = new CSharpCodeBuilder();
        builder.StartFunction(entryPoint);

        foreach (var block in blocks.OrderBy(b => b.StartAddress))
        {
            builder.StartBlock(block.StartAddress);

            foreach (var instr in block.Instructions)
{
    if (instr.IsSyscall)
    {
        var semantic = MIPSSemanticLayer.Analyze(instr.SyscallCode);
        builder.EmitSyscall(instr.SyscallCode, semantic);
        continue;
    }

    builder.EmitInstruction(instr);
}

            builder.SetExits(block.Exits);
        }

        builder.EndFunction();
        return builder.BuildText();
    }

    public void WriteCModule(
        string moduleName,
        uint entryPoint,
        Dictionary<uint, List<MIPSBasicBlockBuilder.BasicBlock>> functionBlocks,
        string outputDirectory)
    {
        Directory.CreateDirectory(outputDirectory);

        var cPath = Path.Combine(outputDirectory, moduleName + ".c");
        var launcherPath = Path.Combine(outputDirectory, moduleName + "_launcher.c");
        var runtimePath = Path.Combine(outputDirectory, moduleName + "_runtime.c");

        var cSource = GenerateCModule(moduleName, entryPoint, functionBlocks);
        var launcherSource = GenerateCLauncher(moduleName, entryPoint);
        var runtimeSource = GenerateCRuntime(moduleName);

        File.WriteAllText(cPath, cSource);
        File.WriteAllText(launcherPath, launcherSource);
        File.WriteAllText(runtimePath, runtimeSource);
    }

    // Translate the instruction at branchAddress+4 into a pure side-effect C statement suitable
    // for inlining into a taken-branch/jump body. Returns null (keep prior behavior) when there
    // is no recovered pc+4, when it is control flow itself (architecturally UB as a delay slot),
    // or when its translation is not a plain effect statement.
    private string? TryInlineDelaySlot(uint branchAddress)
    {
        if (_delaySlotIndex == null || !_delaySlotIndex.TryGetValue(branchAddress + 4u, out var ds))
            return null;
        if (ds.IsBranch || ds.IsJump || ds.IsSyscall)
            return null;

        string stmt = TranslateInstructionToC(ds, ds.Address);
        if (string.IsNullOrWhiteSpace(stmt))
            return null;
        string trimmed = stmt.TrimStart();
        if (trimmed.StartsWith("/*") || trimmed.StartsWith("//"))
            return null; // nop or untranslated: no side effects to model
        foreach (var kw in new[] { "return", "FlowNext", "goto", "CallIndirect", "KernelJump", "longjmp" })
            if (stmt.Contains(kw))
                return null; // not a pure effect statement: refuse to inline blindly

        return stmt;
    }

    public string GenerateCModule(
        string moduleName,
        uint entryPoint,
        Dictionary<uint, List<MIPSBasicBlockBuilder.BasicBlock>> functionBlocks)
    {
        _generatedFunctionTargets = new HashSet<uint>(functionBlocks.Keys);

        // Round 20: index every recovered instruction by address so branch/jump emission can inline
        // delay-slot side effects (see TryInlineDelaySlot). First occurrence wins; addresses are
        // unique image-wide, so collisions cannot occur in practice.
        _delaySlotIndex = new Dictionary<uint, MIPSInstruction>();
        foreach (var fnBlocks in functionBlocks.Values)
            foreach (var block in fnBlocks)
                foreach (var instr in block.Instructions)
                    if (!_delaySlotIndex.ContainsKey(instr.Address))
                        _delaySlotIndex[instr.Address] = instr;

        var lines = new List<string>
        {
            "#ifndef __RA_C_DECOMPILER_TYPES__",
            "#define __RA_C_DECOMPILER_TYPES__",
            "#include <stdint.h>",
            "#include <stdio.h>",
            "#include <string.h>",
            "typedef int32_t s32;",
            "typedef uint32_t u32;",
            "typedef uint8_t u8;",
            "#endif",
            "",
            "#define MEM_SIZE 0x02000000",
            "#define MEM_MASK 0x01FFFFFF",
            "",
            "#define zero gpr[0]",
            "#define at gpr[1]",
            "#define v0 gpr[2]",
            "#define v1 gpr[3]",
            "#define a0 gpr[4]",
            "#define a1 gpr[5]",
            "#define a2 gpr[6]",
            "#define a3 gpr[7]",
            "#define t0 gpr[8]",
            "#define t1 gpr[9]",
            "#define t2 gpr[10]",
            "#define t3 gpr[11]",
            "#define t4 gpr[12]",
            "#define t5 gpr[13]",
            "#define t6 gpr[14]",
            "#define t7 gpr[15]",
            "#define s0 gpr[16]",
            "#define s1 gpr[17]",
            "#define s2 gpr[18]",
            "#define s3 gpr[19]",
            "#define s4 gpr[20]",
            "#define s5 gpr[21]",
            "#define s6 gpr[22]",
            "#define s7 gpr[23]",
            "#define t8 gpr[24]",
            "#define t9 gpr[25]",
            "#define k0 gpr[26]",
            "#define k1 gpr[27]",
            "#define gp gpr[28]",
            "#define sp gpr[29]",
            "#define fp gpr[30]",
            "#define ra gpr[31]",
            "",
            "u32 gpr[32];",
            "static u32 gpr128[32][4];",
            "u8 mem[MEM_SIZE];",
            "static u32 g_vu_vf[32][4];",
            "",
            "static u32 RaVuReadLane(u32 reg, u32 lane)",
            "{",
            "    reg &= 31u;",
            "    lane &= 3u;",
            "    if (reg == 0u) return lane == 3u ? 0x3F800000u : 0u;",
            "    return g_vu_vf[reg][lane];",
            "}",
            "",
            "static void RaVuWriteLane(u32 reg, u32 lane, u32 value)",
            "{",
            "    reg &= 31u;",
            "    if (reg != 0u) g_vu_vf[reg][lane & 3u] = value;",
            "}",
            "",
            "static void RaVuLoadQ(u32 addr, u32 reg)",
            "{",
            "    u32 base = addr & MEM_MASK;",
            "    for (u32 lane = 0; lane < 4u; lane++)",
            "    {",
            "        u32 a = (base + lane * 4u) & MEM_MASK;",
            "        u32 value = (u32)mem[a] | ((u32)mem[(a + 1u) & MEM_MASK] << 8) |",
            "                    ((u32)mem[(a + 2u) & MEM_MASK] << 16) | ((u32)mem[(a + 3u) & MEM_MASK] << 24);",
            "        RaVuWriteLane(reg, lane, value);",
            "    }",
            "}",
            "",
            "static void RaVuStoreQ(u32 addr, u32 reg)",
            "{",
            "    u32 base = addr & MEM_MASK;",
            "    for (u32 lane = 0; lane < 4u; lane++)",
            "    {",
            "        u32 value = RaVuReadLane(reg, lane);",
            "        u32 a = (base + lane * 4u) & MEM_MASK;",
            "        mem[a] = (u8)value;",
            "        mem[(a + 1u) & MEM_MASK] = (u8)(value >> 8);",
            "        mem[(a + 2u) & MEM_MASK] = (u8)(value >> 16);",
            "        mem[(a + 3u) & MEM_MASK] = (u8)(value >> 24);",
            "    }",
            "}",
            "",
            // ===== Round 27 Item-6: GS register-space tap (diagnostics only) =====
            // Observes loads/stores inside the graphics-register windows and prints a
            // rate-limited [GS] line on stdout for the host viewport. Pure observation:
            // no control-flow or architectural-state effect, so it is baseline-safe.
            "static unsigned long g_ra_gs_writes = 0;",
            "static unsigned long g_ra_gs_reads = 0;",
            "",
            "/* EE GS registers (KUSEG) plus the window the recovered engine code touches. */",
            "static int RaGsWindow(u32 a)",
            "{",
            "    return ((a >= 0x10000000u && a < 0x10004000u) ||",
            "            (a >= 0x12000000u && a < 0x12004000u));",
            "}",
            "",
            "static void RaGsTap(u32 addr, u32 value, int is_write)",
            "{",
            "    unsigned long* n = is_write ? &g_ra_gs_writes : &g_ra_gs_reads;",
            "    (*n)++;",
            "    if ((*n) <= 128 || ((*n) % 4096) == 0)",
            "    {",
            "        if (is_write)",
            "            printf(\"[GS] W addr=%08X val=%08X\\n\", addr, value);",
            "        else",
            "            printf(\"[GS] R addr=%08X\\n\", addr);",
            "    }",
            "}",
            "",
            "static int RaDmaRead(u32 addr, u32* value)",
            "{",
            "    (void)addr;",
            "    (void)value;",
            "    return 0;",
            "}",
            "",
            "static int RaDmaWrite(u32 addr, u32 value)",
            "{",
            "    (void)addr;",
            "    (void)value;",
            "    return 0;",
            "}",
            "",
            "static u32 load_u32(u32 addr)",
            "{",
            "    u32 deviceValue;",
            "    if (RaDmaRead(addr, &deviceValue)) return deviceValue;",
            "    if (RaGsWindow(addr)) RaGsTap(addr, 0, 0); /* pre-mask: GS taps key on raw address */",
            "    u32 baseAddr = addr & MEM_MASK;",
            "    /* Little-endian (PS2 EE) — Round 19 endianness fix. */",
            "    return ((u32)mem[baseAddr]) |",
            "           ((u32)mem[baseAddr + 1] << 8) |",
            "           ((u32)mem[baseAddr + 2] << 16) |",
            "           ((u32)mem[baseAddr + 3] << 24);",
            "}",
            "",
            "static void store_u32(u32 addr, u32 value)",
            "{",
            "    if (RaDmaWrite(addr, value)) return;",
            "    if (RaGsWindow(addr)) RaGsTap(addr, value, 1); /* pre-mask: GS taps key on raw address */",
            "    u32 baseAddr = addr & MEM_MASK;",
            "    mem[baseAddr] = (u8)value;",
            "    mem[baseAddr + 1] = (u8)(value >> 8);",
            "    mem[baseAddr + 2] = (u8)(value >> 16);",
            "    mem[baseAddr + 3] = (u8)(value >> 24);",
            "}",
            "",
            "static void RaLoadQ(u32 addr, u32 reg)",
            "{",
            "    reg &= 31u;",
            "    if (reg == 0u) return;",
            "    for (u32 lane = 0; lane < 4u; lane++)",
            "        gpr128[reg][lane] = load_u32(addr + lane * 4u);",
            "    gpr[reg] = gpr128[reg][0];",
            "}",
            "",
            "static void RaStoreQ(u32 addr, u32 reg)",
            "{",
            "    reg &= 31u;",
            "    for (u32 lane = 0; lane < 4u; lane++)",
            "    {",
            "        u32 value = reg == 0u ? 0u : (lane == 0u ? gpr[reg] : gpr128[reg][lane]);",
            "        store_u32(addr + lane * 4u, value);",
            "    }",
            "}",
            ""
        };

        var allKnownFunctionTargets = new HashSet<uint>(functionBlocks.Keys);
        var calledFunctionTargets = new HashSet<uint>();

        foreach (var fn in functionBlocks.Values)
        {
            foreach (var block in fn)
            {
                foreach (var instr in block.Instructions)
                {
                    // Include jal to 0x0: it is never a real function, but emitting the call
                    // requires a declaration and definition or the link step fails. The trailing
                    // fallback-definition pass below defines unresolved targets as exit(1) stubs.
                    if (instr.Mnemonic == "jal")
                        calledFunctionTargets.Add(instr.TargetAddress);
                }
            }
        }


        foreach (var fn in functionBlocks.OrderBy(k => k.Key))
        {
            lines.Add($"void {BuildFunctionName(fn.Key)}(void);");
        }

        foreach (var target in calledFunctionTargets.OrderBy(a => a))
        {
            if (!allKnownFunctionTargets.Contains(target))
                lines.Add($"void {BuildFunctionName(target)}(void);");
        }

        lines.Add("");

        // Indirect calls are common in PS2 code: a function address is loaded
        // into t9/a register and reached with jalr. Emit a real dispatcher for
        // every recovered function instead of terminating at the first jalr.
        // Returns 1 when the target was a recovered function (and it ran), 0 otherwise. The
        // session engine in main() uses that result to know whether top-level flow resolved.
        lines.Add("static int CallIndirect(u32 target)");
        lines.Add("{");
        lines.Add("    switch (target)");
        lines.Add("    {");
        foreach (var target in allKnownFunctionTargets.OrderBy(a => a))
        {
            lines.Add($"        case 0x{target:X8}u: {BuildFunctionName(target)}(); return 1;");
        }
        lines.Add("        default: RaLogEvent(\"indirect-call\", target); return 0;");
        lines.Add("    }");
        lines.Add("}");
        lines.Add("");

        foreach (var fn in functionBlocks.OrderBy(k => k.Key))
        {
            _currentFunctionLabels = new HashSet<uint> { fn.Key };
            foreach (var block in fn.Value)
            {
                _currentFunctionLabels.Add(block.StartAddress);
                foreach (var exit in block.Exits)
                    _currentFunctionLabels.Add(exit);
            }

            lines.Add($"void {BuildFunctionName(fn.Key)}(void)");
            lines.Add("{");

            var labels = new HashSet<uint> { fn.Key };
            foreach (var block in fn.Value)
            {
                labels.Add(block.StartAddress);
                foreach (var exit in block.Exits)
                    labels.Add(exit);

                foreach (var instr in block.Instructions)
                {
                    if (instr.IsBranch && instr.BranchTarget != 0)
                        labels.Add(instr.BranchTarget);

                    if (instr.IsJump && instr.TargetAddress != 0)
                        labels.Add(instr.TargetAddress);
                }
            }

            var orderedLabelAddresses = new List<uint> { fn.Key };
            orderedLabelAddresses.AddRange(labels.Where(a => a != fn.Key).OrderBy(a => a));

            foreach (var labelAddr in orderedLabelAddresses)
            {
                lines.Add($"    {BuildLabelName(fn.Key, labelAddr)}:");
            }

            var orderedBlocks = fn.Value
                .OrderBy(b => b.StartAddress == fn.Key ? uint.MinValue : b.StartAddress)
                .ToList();

            // Step-budget watchdog: every entry into a recovered function is counted; a spin loop
            // (e.g. waiting on PS2 hardware state we do not emulate) longjmps back to main()
            // with diagnostics instead of hanging the session forever.
            lines.Add("    if (++g_ra_step >= RA_STEP_BUDGET) longjmp(g_ra_env, 1); /* step budget */");

            bool emittedStatement = false;
            foreach (var block in orderedBlocks)
            {
                foreach (var instr in block.Instructions)
                {
                    var line = TranslateInstructionToC(instr, fn.Key);
                    if (!string.IsNullOrWhiteSpace(line))
                    {
                        lines.Add("    " + line);

                        // A bare comment does NOT satisfy C's "label must be followed by a statement" rule.
                        string trimmedLine = line.TrimStart();
                        if (!trimmedLine.StartsWith("/*") && !trimmedLine.StartsWith("//"))
                            emittedStatement = true;
                    }
                }

                if (block.Exits.Count > 0)
                {
                    foreach (var exit in block.Exits.Distinct())
                    {
                        lines.Add($"    /* fallthrough/branch target: 0x{exit:X8} */");
                    }
                }
            }

            // C requires every label to be followed by a statement; if this function translated
            // entirely to comments, add an empty statement so the labels remain valid.
            if (!emittedStatement)
                lines.Add("    ; /* empty function body */");

            // Reconstructed-flow continuation (no emulation): when C control reaches the end of
            // this recovered slice linearly, real MIPS execution would continue at the first PC
            // after the last decoded instruction. Report it so main() can dispatch the next
            // recovered function. A tail that ended in an explicit return leaves Exits empty and
            // emits nothing - a genuine flow terminus for the session.
            if (orderedBlocks.Count > 0)
            {
                var lastBlock = orderedBlocks[orderedBlocks.Count - 1];
                if (lastBlock.Exits.Count > 0)
                {
                    long contNext = (long)lastBlock.StartAddress + ((long)lastBlock.Instructions.Count * 4L);
                    if (contNext >= 0x00100000 && contNext < 0x02000000)
                        lines.Add($"    FlowNext(0x{contNext:X8}u); /* continue reconstructed flow */");
                }
            }

            lines.Add("}");
            lines.Add("");
        }

        foreach (var target in calledFunctionTargets.OrderBy(a => a))
        {
            if (!allKnownFunctionTargets.Contains(target))
            {
                // Log and continue: the session must survive unresolved call targets so the
                // reconstructed process stays alive (no emulation, no hard failure).
                lines.Add($"void {BuildFunctionName(target)}(void)");
                lines.Add("{");
                lines.Add($"    RaLogEvent(\"unresolved-call\", 0x{target:X8}u);");
                lines.Add("}");
                lines.Add("");
            }
        }

        return string.Join(Environment.NewLine, lines);
    }

    public string GenerateCLauncher(string moduleName, uint entryPoint)
    {
        // No-emulation session engine: dispatch top-level flow through the recovered functions.
        // Each slice reports its real next PC via FlowNext(); the loop follows it until the flow
        // terminates naturally or a PC has no recovered function. Plain interpolated strings keep
        // literal braces/quotes unambiguous; \n in the output below is the C newline escape.
        return $"#include \"{moduleName}_runtime.c\"\n#include \"{moduleName}.c\"\n\n" +
               "int main(void)\n{\n    InitRegisters();\n    LoadMemoryImage();\n\n" +
               "    printf(\"[SESSION] RaCREPO decompiled native session (no emulation)\\n\");\n" +
               $"    printf(\"[SESSION] entry point 0x{entryPoint:X8}\\n\");\n" +
               "    fflush(stdout);\n\n" +
               $"    u32 pc = 0x{entryPoint:X8}u;\n    unsigned long dispatches = 0;\n\n" +
               "    for (;;)\n    {\n        if (dispatches >= 5000000ul)\n        {\n            printf(\"[SESSION] stop: dispatch cap reached after %lu top-level functions\\n\", dispatches);\n            break;\n        }\n\n" +
               "        g_ra_flow_next = 0;\n        g_ra_step = 0;\n        if (setjmp(g_ra_env) != 0)\n        {\n            printf(\"[SESSION] step budget exhausted inside function at pc 0x%08X after %lu dispatches - spin or hardware wait detected, session stops cleanly\\n\", pc, dispatches);\n            fflush(stdout);\n            break;\n        }\n\n        int resolved = CallIndirect(pc);\n        if (!resolved)\n        {\n            if (g_ra_synth_pending)\n            {\n                g_ra_synth_pending = 0;\n                u32 synth2 = RaSynthReturn(pc); /* Round 27: bad resume - pop next candidate */\n                if (synth2 != 0) { pc = synth2; g_ra_synth_pending = 1; continue; }\n            }\n            /* Round-9 zero-wall boundary: an all-zero park region holds no code. Verified for 0x133168,\n               where the PT_LOAD file bytes are zero in the source ELF image, so this is a flow-divergence\n               boundary, not missing decompilation; real hardware would spin identically here. Stop cleanly\n               with an explicit diagnostic (behavior unchanged: clean stop, exit code 0). */\n            int zw_zero = 0;\n            u32 zw_base = pc & ~3u;\n            if (zw_base + 64u <= MEM_SIZE)\n            {\n                zw_zero = 1;\n                for (int zw_i = 0; zw_i < 64 && zw_zero; zw_i++)\n                    if (mem[zw_base + (u32)zw_i] != 0) zw_zero = 0;\n            }\n            if (zw_zero)\n            {\n                printf(\"[SESSION] zero-wall boundary @ pc 0x%08X: no recovered function and the surrounding RAM is all zeros - no code exists at this address in the source image, flow divergence upstream suspected; session stops cleanly after %lu dispatches\\n\", pc, dispatches);\n            }\n            else\n            {\n                printf(\"[SESSION] stop: no recovered function at pc 0x%08X after %lu dispatches\\n\", pc, dispatches);\n            }\n            fflush(stdout);\n            break;\n        }\n\n" +
               "        g_ra_synth_pending = 0; /* Round 27: resolved normally - clear retry state */\n        dispatches++;\n        RaMarkCoverage(pc); /* item-6 Round-22: live coverage channel */\n        {\n            /* Round-36: tight-loop detection so the log stays readable. A 4-instruction loop at\n               0x12D854 previously emitted thousands of [FLOW] lines; once every pc has been seen\n               in the last 16 dispatches for 256 dispatches running, we report the loop once and\n               drop to a 1-line summary every 4096 dispatches. */\n            static unsigned long flow_ring[16];\n            static int flow_ring_n = 0, flow_ring_i = 0;\n            static unsigned long flow_loop_streak = 0;\n            static int flow_loop_reported = 0;\n            int flow_dup = 0;\n            for (int flow_k = 0; flow_k < flow_ring_n; flow_k++)\n                if (flow_ring[flow_k] == (unsigned long)pc) { flow_dup = 1; break; }\n            flow_ring[flow_ring_i] = (unsigned long)pc;\n            flow_ring_i = (flow_ring_i + 1) & 15;\n            if (flow_ring_n < 16) flow_ring_n++;\n            if (flow_dup) flow_loop_streak++;\n            else flow_loop_streak = 0;\n            if (!flow_loop_reported)\n            {\n                if (dispatches <= 64 || (dispatches % 1024) == 0)\n                    fprintf(stderr, \"[FLOW] #%lu pc=0x%08X -> next=0x%08X%s\\n\", dispatches, pc, g_ra_flow_next, g_ra_flow_next ? \"\" : \" (terminus)\");\n                if (flow_loop_streak >= 256)\n                {\n                    flow_loop_reported = 1;\n                    fprintf(stderr, \"[FLOW LOOP] pc=0x%08X: %lu consecutive dispatches whose pc was already seen in the last 16 dispatches - execution is stuck in a tight loop (spin/hardware wait); per-dispatch [FLOW] trace suppressed, 1-line summary every 4096 dispatches\\n\", (unsigned long)pc, flow_loop_streak);\n                    fflush(stderr);\n                }\n            }\n            else if ((dispatches % 4096) == 0)\n                fprintf(stderr, \"[FLOW] #%lu pc=0x%08X -> next=0x%08X (loop-suppressed)\\n\", dispatches, pc, g_ra_flow_next);\n        }\n        if (dispatches <= 2 || (dispatches % 10000ul) == 0) /* Round-36: was <=32 (one heartbeat line per dispatch); 2 is enough liveness proof */\n        {\n            printf(\"[SESSION] alive: %lu top-level functions dispatched (last 0x%08X)\\n\", dispatches, pc);\n            fflush(stdout);\n        }\n\n" +
               "        if (g_ra_flow_next == 0)\n        {\n            u32 synth = RaSynthReturn(pc); /* Round 27: unwind synthetic caller continuations */\n            if (synth != 0) { pc = synth; g_ra_synth_pending = 1; continue; }\n            printf(\"[SESSION] flow terminus reached after %lu dispatches - session complete\\n\", dispatches);\n            break;\n        }\n\n" +
               "        pc = g_ra_flow_next;\n    }\n\n" +
               "    printf(\"[SESSION] ended: %lu top-level functions executed (last pc 0x%08X)\\n\", dispatches, pc);\n    printf(\"[SESSION] code coverage: %lu distinct 4KB pages executed\\n\", g_ra_cov_count);\n    printf(\"[SESSION] synthetic returns: %lu (tail stack overflow %lu)\\n\", g_ra_synth_resumes, g_ra_tail_overflow); /* Round 27 */\n    printf(\"[SESSION] GS taps: %lu writes, %lu reads\\n\", g_ra_gs_writes, g_ra_gs_reads); /* Round 27 diagnostics */\n    fflush(stdout);\n    RaPrintSyscallCensus(); /* item 4 census -> stderr; stdout lines above stay byte-identical */\n    return 0;\n}\n";
    }


    public string GenerateCRuntime(string moduleName)
    {


        var lines = new List<string>
        {
            "#include <stdint.h>",
            "#include <stdio.h>",
            "#include <stdlib.h>",
            "#include <string.h>",
            "#include <setjmp.h>",
            "",
            "#ifndef __RA_C_DECOMPILER_TYPES__",
            "#define __RA_C_DECOMPILER_TYPES__",
            "typedef int32_t s32;",
            "typedef uint32_t u32;",
            "typedef uint8_t u8;",
            "#endif",
            "#define MEM_SIZE 0x02000000",
            "",
            "extern u32 gpr[32];",
            "extern u8 mem[MEM_SIZE];",
            "#define zero gpr[0]",
            "#define at gpr[1]",
            "#define v0 gpr[2]",
            "#define v1 gpr[3]",
            "#define a0 gpr[4]",
            "#define a1 gpr[5]",
            "#define a2 gpr[6]",
            "#define a3 gpr[7]",
            "#define t0 gpr[8]",
            "#define t1 gpr[9]",
            "#define t2 gpr[10]",
            "#define t3 gpr[11]",
            "#define t4 gpr[12]",
            "#define t5 gpr[13]",
            "#define t6 gpr[14]",
            "#define t7 gpr[15]",
            "#define s0 gpr[16]",
            "#define s1 gpr[17]",
            "#define s2 gpr[18]",
            "#define s3 gpr[19]",
            "#define s4 gpr[20]",
            "#define s5 gpr[21]",
            "#define s6 gpr[22]",
            "#define s7 gpr[23]",
            "#define t8 gpr[24]",
            "#define t9 gpr[25]",
            "#define k0 gpr[26]",
            "#define k1 gpr[27]",
            "#define gp gpr[28]",
            "#define sp gpr[29]",
            "#define fp gpr[30]",
            "#define ra gpr[31]",
            "",
            // ============ Step-budget watchdog: a recovered function that spins forever (e.g.
            // waiting on PS2 hardware state we do not emulate) is bounded; longjmp back to the
            // session engine in main(). static linkage: all users are #included into one TU. ============
            "static jmp_buf g_ra_env;",
            "static u32 g_ra_step = 0; /* function entries since last top-level dispatch */",
            "static const unsigned long RA_STEP_BUDGET = 40000000ul;",
            "",
            // ============ Item-6 increment (Round 22): live code-coverage channel ============
            // Each dispatched function marks its 4KB page once and emits `[COV] <page>` on stdout.
            // The host app parses these into structured viewport state: the GAME VIEWPORT draws a
            // live histogram of executed regions across the whole 32MB RAM image. This is the first
            // real session-derived graphics in the viewport (previously an 'awaiting GS/VU output'
            // placeholder) and shares the child stdout channel used by the initial native frame path.
            // Diagnostics/render-channel only - no
            // register-state or control-flow effect, so walk semantics are unchanged.
            "#define RA_COV_PAGE_SHIFT 12",
            "#define RA_COV_PAGES ((int)(MEM_SIZE >> RA_COV_PAGE_SHIFT))", // MEM_SIZE is a power of two
            "static unsigned char g_ra_cov[RA_COV_PAGES];",
            "static unsigned long g_ra_cov_count = 0;",
            "static void RaMarkCoverage(unsigned int addr)",
            "{",
            "    int pg = (int)((addr >> RA_COV_PAGE_SHIFT) & (unsigned)(RA_COV_PAGES - 1));",
            "    if (!g_ra_cov[pg])",
            "    {",
            "        g_ra_cov[pg] = 1;",
            "        g_ra_cov_count++;",
            "        printf(\"[COV] %08X\\n\", addr & ~((1u << RA_COV_PAGE_SHIFT) - 1u));",
            "        fflush(stdout);",
            "    }",
            "}",
            "",
            // ============ Session engine state (no-emulation reconstructed flow) ============
            "static u32 g_ra_flow_next = 0; /* next top-level PC, set by FlowNext() at the end of each slice */",
            "",
            "static void FlowNext(u32 addr)",
            "{",
            "    g_ra_flow_next = addr;",
            "}",
            "",
            // ===== Round 27 Item-6: synthetic return-address convention =====
            // Tail transfers into recovered slices (taken branches / j to function) emit
            // `return;` once the callee returns, so no real link-register value survives in this
            // engine. Transfer sites now push a plausible caller continuation (fall-through after
            // the branch+delay-slot = "as if not taken") onto a shadow stack; main() unwinds it
            // when flow_next==0 instead of ending the session at every stub-table terminus.
            // 4096 entries: Round-27 first walk overflowed a 512-entry stack 2,230 times.
            "static u32 g_ra_tail[4096];",
            "static int g_ra_tail_sp = 0;",
            "static unsigned long g_ra_tail_overflow = 0;",
            "",
            "static void RaTailPush(u32 cont)",
            "{",
            "    if (g_ra_tail_sp < 4096)",
            "        g_ra_tail[g_ra_tail_sp++] = cont;",
            "    else",
            "        g_ra_tail_overflow++;",
            "}",
            "",
            // Consumed resume addresses are blacklisted so a deterministic ping-pong
            // (resume -> same taken branch -> re-push the same continuation -> terminus)
            // cannot loop forever.
            "static u32 g_ra_synth_used[64];",
            "static int g_ra_synth_n = 0;",
            "static unsigned long g_ra_synth_resumes = 0;",
            /* Set when a synthetic resume is in flight: an unresolved CallIndirect then pops
               the next candidate instead of ending the session (Round 27 pop-and-retry). */
            "static int g_ra_synth_pending = 0;",
            "",
            /* Returns 1 (and blacklists) when a is already consumed; marks a on miss. */
            "static int RaSynthBlacklist(u32 a)",
            "{",
            "    for (int i = 0; i < g_ra_synth_n; i++)",
            "        if (g_ra_synth_used[i] == a) return 1;",
            "    if (g_ra_synth_n < 64)",
            "        g_ra_synth_used[g_ra_synth_n++] = a;",
            "    return 0;",
            "}",
            "",
            /* Pops until an unconsumed continuation is found. Returns 0 when exhausted. */
            "static u32 RaSynthReturn(u32 terminus_pc)",
            "{",
            "    while (g_ra_tail_sp > 0)",
            "    {",
            "        u32 c = g_ra_tail[--g_ra_tail_sp];",
            "        if (c != 0 && !RaSynthBlacklist(c))",
            "        {",
            "            g_ra_synth_resumes++;",
            "            if (g_ra_synth_resumes <= 64 || (g_ra_synth_resumes % 1024) == 0)",
            "                printf(\"[RET] flow terminus @%08X - synthetic return to caller continuation %08X\\n\", terminus_pc, c);",
            "            fflush(stdout);",
            "            return c;",
            "        }",
            "    }",
            "    return 0;",
            "}",
            "",
            // `jr $ra` with a real in-window link register: model it as flow continuation. This
            // engine forces ra=0 during nested jal calls, so this rarely fires - correctness for
            // the case where recovered data sets a real ra.
            "static void RaJrRa(void)",
            "{",
            "    if (gpr[31] >= 0x00100000u && gpr[31] < 0x02000000u)",
            "        FlowNext(gpr[31]);",
            "}",
            "",
            "static unsigned long g_ra_event_total = 0;",
            "static void RaLogEvent(const char* kind, u32 addr)",
            "{",
            "    g_ra_event_total++;",
            "    if (g_ra_event_total <= 16 || (g_ra_event_total % 100000ul) == 0)",
            "    {",
            "        printf(\"[EVENT] %s @ 0x%08X (total %lu)\\n\", kind, addr, g_ra_event_total);",
            "        fflush(stdout);",
            "    }",
            "}",
            "",
            // ============ Item-4 rekey (Round 21): per-service table keyed on $v1. Ground truth
            // is a static census of the image: all 90 core.text syscall sites carry an `addiu v1,
            // zero, N` setup within <=8 instructions; 73 of them sit in the stub-table region
            // ~0x118740+ (`addiu v1,zero,N / syscall / jr ra`). The census yields 81 distinct $v1
            // values (small positives 0..252 plus 16 negative codes -254..-26). `sites` = static
            // setup-site count per value, so runtime hits can be sanity-checked against it.
            // Diagnostics only - no register-state changes - so the walk is preserved exactly.
            //
            // Round 23 (Item-4 naming): provisional semantic labels via call-site evidence. The
            // image identifies as Ratchet & Clank ("/************RATCHET/save%d.bin") and carries
            // real Sony SDK strings (sceGsDefDispEnv @0x153040 xref'd from GS lib code, "Rebooted
            // IOP", loaders.cpp resource-catalog names at 0x160C90+: "sky texs"/"tie texs"/...). 
            // The kernel stub table was decoded: 72 entries at 0x118740, stride 0x10,
            // `addiu v1,zero,N / syscall / jr ra`, N in {0,2,4,8,...,130} - these are the EE
            // kernel service numbers used by the statically-linked SDK libraries. svc 60/61 fire
            // during boot from engine code (function entry ~0x12D71C) with buffer+size pointer
            // arguments toward top-of-RAM, so they carry evidence-based PROVISIONAL labels here.
            // Official Sony names do not exist for these numbers in-image; labels are empirical
            // and will be refined as deeper flow reaches more call sites. NULL name = unnamed.
            //
            // Round 28 (Item-4 naming, pass 2): static census re-validated with corrected scan
            // ($v1 = reg 3: mask (w & 0xFFFF0000) == 0x24030000; instructions are LE-stored BE
            // words -> struct.unpack('<I')). 91 syscall sites carry `addiu v1,r0,N` within <=8
            // preceding insns; 85 canonical trampolines image-wide (region extends past core.text,
            // range 0x118740..0x121AB8). Five services named from structural evidence:
            //   * A {num,payload} REGISTRY lives at 0x130038: entries {5A->0x11D070},
            //     {5B->0x80075000 kseg buf}, {54->0x11D540}, then consecutive numbers 55..59.
            //   * One kernel-style manager module spans ~0x11D0E8-0x11DBF0 (prologue @0x11D0C8,
            //     lui v0,0x13): it iterates the registry, calls svc 74 with registered numbers as
            //     args, stores the result to [0x130030], and its handler entry for 54 is a
            //     COP0/COP1 save-restore routine (lwc1/mtc1 from table @0x1696C0). The module sits
            //     beside the in-image SDK version tag "PsIIlibkernl 2540" @0x12FBE0 (tag family
            //     also includes libcdvd/libgraph/libdma/libmc/libdbc/libpad2/libvib/libmpeg/
            //     libipu/libscf @0x1312C0-0x1330BF - future naming anchors).
            //   * svc 5A is called with (a0=0x80075000 kseg dst, a1=code blob @0x12FCB8 whose
            //     contents build 0x8007xxxx pointers and scan that buffer, a2=0x330 size).
            //   * svc 12 has two caller clusters: (5, code-ish blob @0x12A948) via stub 0x1187B0
            //     and (3, zeroed region @0x13A2D8) via stub 0x1187C0.
            //   * String-xref evidence around all these callers came up NEGATIVE (no lui/ori string
            //     pointers within +-400 words), so labels are structural, not name-derived.
            "typedef struct { unsigned int svc; unsigned short sites; const char* name; } Ps2SvcEntry;",
            "",
            "static const Ps2SvcEntry g_ps2_svc_table[] =",
            "{",
            "    /* 90 core.text syscall sites, 81 distinct $v1 values (Round-21 static census). */",
            "            { 0x00000000u, 1 },",
            "            { 0x00000002u, 1 },",
            "            { 0x00000004u, 1 },",
            "            { 0x00000008u, 1 },",
            "            { 0x0000000Cu, 1 },",
            "            { 0x00000010u, 1 },",
            "            { 0x00000011u, 1 },",
            "    /* R28: typed registry request; cluster A site 0x11A608 passes (5, blob@0x12A948 - mixed code/data incl COP2 words); cluster B sites 0x12A4B0/0x12A7AC pass (3, zeroed region @0x13A2D8). */",
            "            { 0x00000012u, 2, \"PROVISIONAL: typed_tbl_req_12 ((type in {3,5}, ptr-to-blob/table); callers reach stubs 0x1187B0/0x1187C0)\" },",
            "            { 0x00000013u, 1 },",
            "            { 0x00000014u, 1 },",
            "            { 0x00000015u, 1 },",
            "            { 0x00000016u, 1 },",
            "            { 0x00000017u, 1 },",
            "            { 0x00000020u, 1 },",
            "            { 0x00000021u, 1 },",
            "            { 0x00000022u, 1 },",
            "            { 0x00000023u, 1 },",
            "            { 0x00000025u, 1 },",
            "            { 0x00000029u, 1 },",
            "            { 0x0000002Bu, 1 },",
            "            { 0x0000002Fu, 1 },",
            "            { 0x00000030u, 1 },",
            "            { 0x00000032u, 1 },",
            "            { 0x00000033u, 1 },",
            "            { 0x00000037u, 1 },",
            "            /* R23: boot-transfer pair, engine func @~0x12D71C; args = (.data buf, ~top-of-RAM dst, 0x4000 size). */",
            "            { 0x0000003Cu, 1, \"PROVISIONAL: boot_buf_xfer_A (src=.data@0x16xxxx -> dst~0x01FFC000, size=0x4000; sites 0x12D894/0x12D6F8/0x120284/0x12033C)\" },",
            "            { 0x0000003Du, 1, \"PROVISIONAL: boot_buf_xfer_B (dst~0x01FFF800 top-of-RAM scratch, 0x4000; site 0x12D8B0)\" },",
            "            { 0x0000003Eu, 1 },",
            "            { 0x00000040u, 1 },",
            "            { 0x00000041u, 1 },",
            "            { 0x00000042u, 1 },",
            "            { 0x00000044u, 1 },",
            "            { 0x00000045u, 1 },",
            "            { 0x0000004Au, 1 },",
            "            { 0x0000004Bu, 1 },",
            "            { 0x0000004Eu, 1 },",
            "            { 0x00000052u, 1 },",
            "    /* R28: called from the registry manager module (@0x11D280/0x11D2E8/0x11D360/0x11D3A4) with a 4-word struct {a1,a2,a3,t0} loaded from registry entries; sibling of svc 74/5A/5B in the same module. */",
            "            { 0x00000056u, 2, \"PROVISIONAL: mgr_struct_call_56 (4-word struct args from registry @0x130038 region; manager-module callers only)\" },",
            "    /* R28: kseg blob copy/setup - called with (dst=0x80075000, src=code blob @0x12FCB8 that scans/copies the dst buffer via 0x8007xxxx pointers, size=0x330). */",
            "            { 0x0000005Au, 3, \"PROVISIONAL: kseg_blob_copy_5A ((kseg-dst 0x80075000, code-blob-src 0x12FCB8, size 0x330); registry pair {5A->handler 0x11D070})\" },",
            "    /* R28: per-entry op inside the same manager loop; called with registry entry pointers (a0=[s1] over entries @0x130040+). */",
            "            { 0x0000005Bu, 3, \"PROVISIONAL: regtbl_entry_call_5B (per-entry op in registry-manager loop; sibling of svc 74/5A)\" },",
            "            { 0x0000005Du, 1 },",
            "            { 0x0000005Fu, 1 },",
            "            { 0x00000061u, 1 },",
            "            { 0x00000062u, 1 },",
            "            { 0x00000064u, 1 },",
            "            { 0x0000006Bu, 1 },",
            "            { 0x0000006Cu, 1 },",
            "            { 0x0000006Fu, 1 },",
            "            { 0x00000070u, 1 },",
            "            { 0x00000071u, 1 },",
            "            { 0x00000072u, 1 },",
            "            { 0x00000073u, 1 },",
            "    /* R28: dispatch over the {num,payload} registry @0x130038; arg = registered numbers (values 0x54..0x59 observed); result stored to [0x130030]. All 9 call sites live in one manager module 0x11D0E8-0x11DBF0 next to the PsIIlibkernl tag @0x12FBE0. */",
            "            { 0x00000074u, 4, \"PROVISIONAL: regtbl_dispatch_74 (registry-table dispatch; args are registered svc numbers 0x54..0x59; result -> [0x130030]; single manager module)\" },",
            "            { 0x00000076u, 1 },",
            "            { 0x00000077u, 1 },",
            "            { 0x00000078u, 1 },",
            "            { 0x00000079u, 1 },",
            "            { 0x0000007Au, 1 },",
            "            { 0x0000007Bu, 1 },",
            "            { 0x0000007Cu, 1 },",
            "            { 0x0000007Fu, 1 },",
            "            { 0x00000080u, 1 },",
            "            { 0x00000082u, 1 },",
            "            { 0x00000083u, 1 },",
            "            { 0x000000FCu, 1 },",
            "            { 0xFFFFFF02u, 1 },",
            "            { 0xFFFFFF88u, 1 },",
            "            { 0xFFFFFF89u, 1 },",
            "            { 0xFFFFFF99u, 1 },",
            "            { 0xFFFFFFA6u, 1 },",
            "            { 0xFFFFFFACu, 1 },",
            "            { 0xFFFFFFBAu, 1 },",
            "            { 0xFFFFFFBDu, 1 },",
            "            { 0xFFFFFFC6u, 1 },",
            "            { 0xFFFFFFCAu, 1 },",
            "            { 0xFFFFFFCCu, 1 },",
            "            { 0xFFFFFFD1u, 1 },",
            "            { 0xFFFFFFD2u, 1 },",
            "            { 0xFFFFFFD6u, 1 },",
            "            { 0xFFFFFFDAu, 1 },",
            "            { 0xFFFFFFE6u, 1 },",
            "};",
            "#define PS2_SVC_TABLE_SIZE ((int)(sizeof(g_ps2_svc_table) / sizeof(g_ps2_svc_table[0])))",
            "",
            "static unsigned long g_ps2_svc_counts[PS2_SVC_TABLE_SIZE];",
            "static unsigned long g_ps2_svc_unpopulated = 0; /* svc==0: $v1 zero (unset, or genuine service 0) */",
            "static unsigned long g_ps2_svc_unmatched   = 0; /* non-zero service with no static-census entry */",
            "",
            "static int Ps2SvcLookup(unsigned int svc)",
            "{",
            "    for (int i = 0; i < PS2_SVC_TABLE_SIZE; i++)",
            "        if (g_ps2_svc_table[i].svc == svc) return i;",
            "    return -1;",
            "}",
            "",
            // Round-21 rekey: this runtime carries its service number in $v1 (static ground truth:
            // all 90 core.text syscall sites are preceded by `addiu v1, zero, N`). Matching is on
            // the exact full 32-bit value - negative codes like 0xFFFFFF88 are legitimate table
            // entries and must not be masked. svc==0 stays a separate bucket because runtime state
            // cannot distinguish \"$v1 never written\" from \"genuine service 0\" (the census does
            // contain one real addiu v1,zero,0 site).
            "static void UnknownSyscall(unsigned int svc, unsigned int pc) // pc = syscall site address (service tracing)",
            "{",
            "    const char* label;",
            "    unsigned long hits;",
            "    if (svc == 0u)",
            "    {",
            "        g_ps2_svc_unpopulated++; hits = g_ps2_svc_unpopulated;",
            "        label = \"SVC-0 ($v1 zero: unset or genuine service 0)\";",
            "    }",
            "    else",
            "    {",
            "        int idx = Ps2SvcLookup(svc);",
            "        if (idx >= 0)",
            "        {",
            "            g_ps2_svc_counts[idx]++; hits = g_ps2_svc_counts[idx];",
            "            /* R23: provisional semantic name when the entry carries one, else generic hit tag. */",
            "            label = g_ps2_svc_table[idx].name ? g_ps2_svc_table[idx].name : \"static-census hit\";",
            "        }", 
            "        else",
            "        { g_ps2_svc_unmatched++;    hits = g_ps2_svc_unmatched;    label = \"UNMATCHED (non-zero service, not in static census)\"; }",
            "    }",
            "",
            "    fprintf(stderr,",
            "            \"[UNKNOWN SYSCALL] pc=0x%08X v1=0x%08X svc=%d hits=%lu | %s\\n\",",
            "            pc, svc, (int)svc, hits, label);",
            "    fflush(stderr);",
            "}",
            "",
            // End-of-session census (stderr). Called from the launcher after the final [SESSION]
            // stdout line so that line and every other stdout byte stay unchanged.
            "static void RaPrintSyscallCensus(void)",
            "{",
            "    fprintf(stderr, \"[SYSCALL CENSUS] item-4 $v1 semantic-table hit counts:\\n\");",
            "    for (int i = 0; i < PS2_SVC_TABLE_SIZE; i++)",
            "        if (g_ps2_svc_counts[i] > 0)",
            "        {",
            "            fprintf(stderr, \"  v1=0x%08X (svc=%d) runtime_hits=%lu / static_sites=%u\\n\",",
            "                    g_ps2_svc_table[i].svc,",
            "                    (int)g_ps2_svc_table[i].svc,",
            "                    g_ps2_svc_counts[i], g_ps2_svc_table[i].sites);",
            "            /* R23: emit the provisional name on its own line so the counts stay parseable. */",
            "            if (g_ps2_svc_table[i].name)",
            "                fprintf(stderr, \"      name: %s\\n\", g_ps2_svc_table[i].name);",
            "        }", 
            "    fprintf(stderr, \"  svc==0 events ($v1 zero): %lu\\n\", g_ps2_svc_unpopulated);",
            "    if (g_ps2_svc_unmatched > 0)",
            "        fprintf(stderr, \"  unmatched: %lu\\n\", g_ps2_svc_unmatched);",
            "    fflush(stderr);",
            "}",
            "",
            "static void UnresolvedBranch(const char* kind, unsigned int reg)",
            "{",
            "    /* Rate-limited diagnostics; continue instead of terminating the session. */",
            "    RaLogEvent(kind, reg);",
            "}",
            "",
            // PS2 EE kernel/service-region jump targets that the pipeline did not recover
            // (the image has no bytes for them - outside the 32MB RAM window). Census of all
            // generated call sites (Nov-26 run): 6129 sites / 1746 distinct targets, ALL out-
            // of-window: low service region [0x0, 0x100000) and high regions >= 0x200000
            // (dominant hub 0x3800C x1627). No-emulation model: any out-of-window target is a
            // completed kernel/service call - v0=0, caller continues at the fallthrough PC.
            // An in-window unrecovered jump would be a genuine decompiler anomaly and still
            // stops the session cleanly (none exist in the image today). Observed-on-boot
            // provenance: 0x21090, 0x8028D40, 0x3800C, 0x98FEC04, 0xD603140, 0x7E10000
            // (trampoline hub in 0x11xxxx), 0x1CC98.
            "static unsigned long g_ra_kernel_total = 0;",
            // Modeled per-target service state (round 8): target 0xC90 is the j at 0x12A2DC,
            // the last kernel call before the park branch beq $a3,$zero at 0x12A2E0. Leaving
            // a3=1 models the service-ready result and keeps that park branch off so flow can
            // enter the recovered stub region at 0x12A2E4 and onward.
            "static int KernelJump(u32 target)",
            "{",
            "    g_ra_kernel_total++;",
            "    if (target >= 0x00100000u && target < 0x02000000u) {",
            "        RaLogEvent(\"kernel-jump-inwindow\", target);",
            "        return 0;",
            "    }",
            "    v0 = 0; /* plausible service-success state */",
            "    int modeled_a3 = 0;",
            "    if (target == 0x00000C90u) { a3 = 1u; modeled_a3 = 1; } /* modeled service-ready state for the park branch at 0x12A2E0 */",
            "    if (g_ra_kernel_total <= 16 || (g_ra_kernel_total % 10000ul) == 0) {",
            "        if (modeled_a3)",
            "            printf(\"[KERNEL] jump to EE service region 0x%08X completed x%lu (modeled success, v0=0, a3=1 service-ready model)\\n\", target, g_ra_kernel_total);",
            "        else",
            "            printf(\"[KERNEL] jump to EE service region 0x%08X completed x%lu (modeled success, v0=0)\\n\", target, g_ra_kernel_total);",
            "    }",
            "    fflush(stdout);",
            "    return 1;",
            "}",
            "",
            // PS2 kernel program-exit service. In the no-emulation build this is a stub: the game
            // asked an absent kernel to terminate, so log it and let the session engine continue.
            "static void ExitProgram(unsigned int pc)",
            "{",
            "    RaLogEvent(\"ps2-exit-requested\", pc);",
            "}",
            "",
            "static void PrintSyscall(unsigned int value)",
            "{",
            "    printf(\"[PS2 PRINT] %u\\n\", value);",
            "}",
            "",
            "static void IO(unsigned int arg0, unsigned int arg1, unsigned int arg2, unsigned int arg3)",
            "{",
            "    printf(\"[PS2 IO] a0=%08x a1=%08x a2=%08x a3=%08x\\n\", arg0, arg1, arg2, arg3);",
            "}",
            "",
            "static void FlushCache(void) {}",
            "static void EnableInterrupts(void) {}",
            "static void DisableInterrupts(void) {}",
            "",
            "static void InitRegisters(void)",
            "{",
            "    for (int i = 0; i < 32; i++) gpr[i] = 0;",
            "    sp = 0x01FFFE00u;",
            "    /* Ensure assembler temporary register is non-zero to follow boot path */",
            "    at = 1;",
            "    gp = 0x00000000u;",
            "    fp = 0x00000000u;",
            "    ra = 0u;",
            "    v0 = 0;",
            "    v1 = 0;",
            "    a0 = 0;",
            "    a1 = 0;",
            "    a2 = 0;",
            "    a3 = 0;",
            "    gpr[27] = 0x00000000u;",  
            "}",
            "",
            "static void LoadMemoryImage(void)",
            "{",
            "    FILE* file = fopen(\"DecompiledGame_ram.bin\", \"rb\");",
            "    if (!file) { perror(\"Failed to open RAM image\"); exit(1); }",
            "    size_t read = fread(mem, 1, MEM_SIZE, file);",
            "    if (read != MEM_SIZE) { fprintf(stderr, \"Expected %d bytes, read %zu\\n\", MEM_SIZE, read); fclose(file); exit(1); }",
            "    fclose(file);",
            "}",
            ""


        };

        return string.Join(Environment.NewLine, lines);
    }

    private static string BuildLabelName(uint functionAddress, uint labelAddress)
    {
        return $"L_{functionAddress:X8}_{labelAddress:X8}";
    }

    private string TranslateInstructionToC(MIPSInstruction instr, uint functionAddress)
    {
        if (instr.Mnemonic == "addiu" || instr.Mnemonic == "addi")
            return $"gpr[{instr.Rt}] = (u32)((s32)gpr[{instr.Rs}] + {instr.Immediate});";

        if (instr.Mnemonic == "addu" || instr.Mnemonic == "add")
            return $"gpr[{instr.Rd}] = gpr[{instr.Rs}] + gpr[{instr.Rt}];";

        if (instr.Mnemonic == "subu" || instr.Mnemonic == "sub")
            return $"gpr[{instr.Rd}] = gpr[{instr.Rs}] - gpr[{instr.Rt}];";

        if (instr.Mnemonic == "and")
            return $"gpr[{instr.Rd}] = gpr[{instr.Rs}] & gpr[{instr.Rt}];";

        if (instr.Mnemonic == "or")
            return $"gpr[{instr.Rd}] = gpr[{instr.Rs}] | gpr[{instr.Rt}];";

        if (instr.Mnemonic == "xor")
            return $"gpr[{instr.Rd}] = gpr[{instr.Rs}] ^ gpr[{instr.Rt}];";

        if (instr.Mnemonic == "nor")
            return $"gpr[{instr.Rd}] = ~(gpr[{instr.Rs}] | gpr[{instr.Rt}]);";

        if (instr.Mnemonic == "sll")
            return $"gpr[{instr.Rd}] = gpr[{instr.Rt}] << {instr.Shamt};";

        if (instr.Mnemonic == "srl")
            return $"gpr[{instr.Rd}] = gpr[{instr.Rt}] >> {instr.Shamt};";

        if (instr.Mnemonic == "sra")
            return $"gpr[{instr.Rd}] = (u32)((s32)gpr[{instr.Rt}] >> {instr.Shamt});";

        // Variable shifts: shift amount lives in Rs on MIPS; mask to 5 bits for safety.
        if (instr.Mnemonic == "srlv")
            return $"gpr[{instr.Rd}] = gpr[{instr.Rt}] >> (gpr[{instr.Rs}] & 0x1F);";

        if (instr.Mnemonic == "srav")
            return $"gpr[{instr.Rd}] = (u32)((s32)gpr[{instr.Rt}] >> (gpr[{instr.Rs}] & 0x1F));";

        if (instr.Mnemonic == "sllv")
            return $"gpr[{instr.Rd}] = gpr[{instr.Rt}] << (gpr[{instr.Rs}] & 0x1F);";

        if (instr.Mnemonic == "ori")
            return $"gpr[{instr.Rt}] = gpr[{instr.Rs}] | 0x{instr.UImmediate:X};";

        if (instr.Mnemonic == "andi")
            return $"gpr[{instr.Rt}] = gpr[{instr.Rs}] & 0x{instr.UImmediate:X};";

        if (instr.Mnemonic == "xori")
            return $"gpr[{instr.Rt}] = gpr[{instr.Rs}] ^ 0x{instr.UImmediate:X};";

        // slti/sltiu: immediate compare, result written to Rt as 1 or 0 (MIPS semantics)
        if (instr.Mnemonic == "slti")
            return $"gpr[{instr.Rt}] = ((s32)gpr[{instr.Rs}] < {instr.Immediate}) ? 1u : 0u;";

        if (instr.Mnemonic == "sltiu")
            return $"gpr[{instr.Rt}] = (gpr[{instr.Rs}] < 0x{instr.UImmediate:X}u) ? 1u : 0u;";

        if (instr.Mnemonic == "lui")
            return $"gpr[{instr.Rt}] = 0x{instr.UImmediate:X} << 16;";

        if (instr.Mnemonic == "lw")
            return $"gpr[{instr.Rt}] = load_u32(gpr[{instr.Rs}] + {instr.Immediate});";

        if (instr.Mnemonic == "sw")
            return $"store_u32(gpr[{instr.Rs}] + {instr.Immediate}, gpr[{instr.Rt}]);";

        if (instr.Mnemonic == "lq")
            return $"RaLoadQ(gpr[{instr.Rs}] + (u32)(s32){instr.Immediate}, {instr.Rt}u);";

        if (instr.Mnemonic == "sq")
            return $"RaStoreQ(gpr[{instr.Rs}] + (u32)(s32){instr.Immediate}, {instr.Rt}u);";

        if (instr.Mnemonic == "lqc2")
            return $"RaVuLoadQ(gpr[{instr.Rs}] + (u32)(s32){instr.Immediate}, {instr.Rt}u);";

        if (instr.Mnemonic == "sqc2")
            return $"RaVuStoreQ(gpr[{instr.Rs}] + (u32)(s32){instr.Immediate}, {instr.Rt}u);";

        // Terminal-branch handling. A recovered slice ends at its first control-flow
        // instruction, and GenerateCModule emits every C label flat at the top of the function
        // body - so a taken branch can never "goto" code that sits below it in this slice; any
        // such goto would just re-enter the slice from the top (an infinite spin caught only by
        // the step watchdog). The one address where re-entry is meaningful is the slice's own
        // entry: a true loop (re-run the whole slice; the step-budget watchdog bounds genuine
        // spins and keeps the stop clean). Every other target transfers control through the
        // reconstructed-flow engine instead of a C goto, so execution can actually progress.
        if (instr.Mnemonic is "beq" or "bne" or "bltz" or "bgez" or "blez" or "bgtz" or
            "bltzal" or "bgezal")
        {
            string cond = instr.Mnemonic switch
            {
                "beq" => $"gpr[{instr.Rs}] == gpr[{instr.Rt}]",
                "bne" => $"gpr[{instr.Rs}] != gpr[{instr.Rt}]",
                "bltz" => $"(s32)gpr[{instr.Rs}] < 0",
                "bgez" => $"(s32)gpr[{instr.Rs}] >= 0",
                "blez" => $"(s32)gpr[{instr.Rs}] <= 0",
                "bgtz" => $"(s32)gpr[{instr.Rs}] > 0",
                "bltzal" => $"(s32)gpr[{instr.Rs}] < 0",
                _ => $"(s32)gpr[{instr.Rs}] >= 0"
            };

            // bne of a register with itself is never taken: fall through (delay slot continues).
            if (instr.Mnemonic == "bne" && instr.Rs == instr.Rt)
                return $"/* branch never taken */";

            bool alwaysTaken = instr.Mnemonic == "beq" && instr.Rs == instr.Rt; // beq rX,rX is unconditionally taken
            uint target = instr.BranchTarget;

            string takenBody;
            if (target == functionAddress)
            {
                // Loop back to this slice's entry: re-run the whole slice from the top.
                takenBody = $"goto {BuildLabelName(functionAddress, target)};";
            }
            else if (_generatedFunctionTargets.Contains(target))
            {
                // Target is another recovered function: tail-call it. Its trailing FlowNext (if
                // any) becomes this slice's continuation picked up by main(). Round 27: push the
                // plausible caller continuation (fall-through after branch+delay-slot, "as if not
                // taken") so a later stub-table terminus can unwind back into real code.
                takenBody = $"RaTailPush(0x{instr.Address + 8}u); {BuildFunctionName(target)}(); return;";
            }
            else
            {
                // No recovered body at the target: log once and hand flow to that exact PC so
                // main() stops cleanly with the real address instead of spinning forever.
                takenBody = $"UnresolvedBranch(\"{instr.Mnemonic}\", 0x{target:X8}u); FlowNext(0x{target:X8}u); return;";
            }

            // MIPS delay slot: the instruction at pc+4 executes BEFORE a taken branch's transfer
            // takes effect. Flat per-slice emission skips it on every transfer path (goto / tail
            // call / FlowNext), which strands loop counters and makes bounded loops spin forever
            // (Round 19 trap root cause). Inline the delay slot's pure side-effect statement into
            // each taken body; not-taken paths fall through to the standalone pc+4 statement as
            // before, so there is no double execution.
            string dsEffect = TryInlineDelaySlot(instr.Address);
            bool branchAndLink = instr.Mnemonic is "bltzal" or "bgezal";
            if (branchAndLink)
            {
                string link = $"ra = 0x{instr.Address + 8:X8}u;";
                takenBody = string.IsNullOrEmpty(dsEffect)
                    ? $"{{ {link} {takenBody} }}"
                    : $"{{ {link} {dsEffect} {takenBody} }}";
            }
            else if (!string.IsNullOrEmpty(dsEffect))
            {
                takenBody = $"{{ {dsEffect} {takenBody} }}";
            }

            if (alwaysTaken)
                return takenBody;

            return $"if ({cond}) {{ {takenBody} }}";
        }

        if (instr.Mnemonic == "j")
        {
            if (_generatedFunctionTargets.Contains(instr.TargetAddress) &&
                instr.TargetAddress != functionAddress)
                // Round 27: push the plausible caller continuation before the tail call.
                return $"RaTailPush(0x{instr.Address + 8}u); {BuildFunctionName(instr.TargetAddress)}(); return;";

            if (_currentFunctionLabels.Contains(instr.TargetAddress))
                return $"goto {BuildLabelName(functionAddress, instr.TargetAddress)};";

            // Unrecovered jump target: an EE kernel/service entry with no recovered body. Model it
            // as a completed service (plausible success state) and continue at pc+4 - the delay-
            // slot/next instruction in this linear reconstruction - so boot advances to the next
            // boundary instead of dying here. Unobserved targets make KernelJump return 0, which
            // keeps flow a clean terminus (same guarantee as before). Range mirrors the trailing
            // FlowNext policy: outside [0x100000, 0x2000000) there is no continuation.
            uint jt = instr.TargetAddress;
            if ((instr.Address + 4u) >= 0x00100000 && (instr.Address + 4u) < 0x02000000)
                return $"if (!KernelJump(0x{jt:X8}u)) return; FlowNext(0x{instr.Address + 4u:X8}u); return;";
            return $"KernelJump(0x{jt:X8}u); return;";
        }

        if (instr.Mnemonic == "jal")
        {
            // A jal to address 0x0 is not a real call site (usually data misread as code).
            // The module generator emits an exit(1) stub for it, mirroring unresolved branches.
            return $"{{ u32 saved_ra = ra; ra = 0; {BuildFunctionName(instr.TargetAddress)}(); ra = saved_ra; }}";
        }

        // jr/jalr: same delay-slot treatment as conditional branches — the pc+4 side effect must
        // run before control transfers (epilogue pattern `jr ra ; addiu sp,sp,N` previously left
        // sp unrestored on every return).
        if (instr.Mnemonic == "jalr")
        {
            string dsEffect = TryInlineDelaySlot(instr.Address);
            if (instr.Rs == 31)
                // Round 27: RaJrRa() continues flow when a real in-window ra is present.
                return string.IsNullOrEmpty(dsEffect) ? "RaJrRa(); return;" : $"{{ {dsEffect} RaJrRa(); return; }}";

            return string.IsNullOrEmpty(dsEffect)
                ? $"CallIndirect(gpr[{instr.Rs}]);"
                : $"{{ {dsEffect} CallIndirect(gpr[{instr.Rs}]); }}";
        }

        if (instr.Mnemonic == "jr")
        {
            string dsEffect = TryInlineDelaySlot(instr.Address);
            if (instr.Rs == 31)
                // Round 27: RaJrRa() continues flow when a real in-window ra is present.
                return string.IsNullOrEmpty(dsEffect) ? "RaJrRa(); return;" : $"{{ {dsEffect} RaJrRa(); return; }}";

            return string.IsNullOrEmpty(dsEffect)
                ? $"CallIndirect(gpr[{instr.Rs}]); return;"
                : $"{{ {dsEffect} CallIndirect(gpr[{instr.Rs}]); return; }}";
        }

        // R-type set-less-than (funct 0x2A/0x2B): register compare, result in Rd as 1 or 0
        if (instr.Mnemonic == "slt")
            return $"gpr[{instr.Rd}] = ((s32)gpr[{instr.Rs}] < (s32)gpr[{instr.Rt}]) ? 1u : 0u;";

        if (instr.Mnemonic == "sltu")
            return $"gpr[{instr.Rd}] = (gpr[{instr.Rs}] < gpr[{instr.Rt}]) ? 1u : 0u;";

        // movz/movn: conditional register move based on a zero/nonzero selector
        if (instr.Mnemonic == "movz")
            return $"if (gpr[{instr.Rt}] == 0) gpr[{instr.Rd}] = gpr[{instr.Rs}];";

        if (instr.Mnemonic == "movn")
            return $"if (gpr[{instr.Rt}] != 0) gpr[{instr.Rd}] = gpr[{instr.Rs}];";

        if (instr.IsSyscall)
            return PS2SyscallEmitter.Emit(instr);

        return $"/* {instr.Mnemonic} {instr.Operands} */";
    }

    private string BuildFunctionDeclaration(uint targetAddress)
    {
        return $"void {BuildFunctionName(targetAddress)}(void);";
    }

    public bool TryCompileModule(string moduleName, string outputDirectory, out string executablePath, out string output)
    {
        output = string.Empty;
        bool isWindows = OperatingSystem.IsWindows();
        string exeName = isWindows ? moduleName + ".exe" : moduleName;
        executablePath = Path.Combine(outputDirectory, exeName);

        var sourcePath = Path.Combine(outputDirectory, moduleName + "_launcher.c");
        var runtimePath = Path.Combine(outputDirectory, moduleName + "_runtime.c");

        try
        {
            ProcessStartInfo psi;

            if (!isWindows)
            {
                // Original macOS/Linux behavior: prefer cc, fall back to clang.
                string compiler = "clang";
                foreach (string cc in new[] { "/usr/bin/cc", "/usr/local/bin/cc", "/opt/homebrew/bin/cc" })
                    if (File.Exists(cc)) { compiler = "cc"; break; }

                psi = NewCompilerProcess(outputDirectory, compiler);
            }
            else
            {
                // Windows: gcc (MinGW/MSYS2) → clang → MSVC cl via vcvars64.bat.
                string? gcc = FindToolOnPath("gcc");
                if (gcc != null)
                    psi = NewCompilerProcess(outputDirectory, gcc);
                else
                {
                    string? clang = FindToolOnPath("clang");
                    if (clang != null)
                        psi = NewCompilerProcess(outputDirectory, clang);
                    else
                    {
                        string? vcvars = FindVcVars64();
                        if (vcvars == null)
                        {
                            output = "No C compiler found. Install MinGW-w64/MSYS2 (gcc on PATH), LLVM clang, or Visual Studio Build Tools with the 'Desktop development with C++' workload.";
                            return false;
                        }

                        // Drive MSVC through a batch file to avoid cmd /c nested-quoting issues.
                        string batPath = Path.Combine(outputDirectory, moduleName + "_build.bat");
                        File.WriteAllText(batPath,
                            "@echo off\r\n" +
                            $"call \"{vcvars}\"\r\n" +
                            $"cl /nologo /std:c11 /bigobj /O2 \"/Fe:{executablePath}\" \"{sourcePath}\"\r\n");

                        psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
                        {
                            WorkingDirectory = outputDirectory,
                            RedirectStandardOutput = true,
                            RedirectStandardError = true,
                            UseShellExecute = false,
                            CreateNoWindow = true
                        };
                        psi.ArgumentList.Add("/c");
                        psi.ArgumentList.Add(batPath);
                    }
                }
            }

            // GCC/clang-family only; the MSVC branch already set its own arguments.
            if (!psi.FileName.EndsWith("cmd.exe"))
                foreach (string a in new[] { sourcePath, runtimePath, "-std=c99", "-O2", "-o", exeName })
                    psi.ArgumentList.Add(a);

            using var compile = Process.Start(psi) ?? throw new InvalidOperationException("Compiler process failed to start.");
            // Read both streams asynchronously so a chatty compiler cannot deadlock the sync reads.
            var stdoutTask = compile.StandardOutput.ReadToEndAsync();
            var stderrTask = compile.StandardError.ReadToEndAsync();
            compile.WaitForExit();
            output = stdoutTask.GetAwaiter().GetResult() + stderrTask.GetAwaiter().GetResult();

            if (compile.ExitCode != 0) { output = "Compile failed: " + output; return false; }
            output = "Compile succeeded.";
            return true;
        }
        catch (Exception ex)
        {
            output = ex.ToString();
            return false;
        }
    }

    private static ProcessStartInfo NewCompilerProcess(string workingDir, string compilerPath)
    {
        return new ProcessStartInfo(compilerPath)
        {
            WorkingDirectory = workingDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
    }

    private static string? FindToolOnPath(string toolName)
    {
        string pathVar = Environment.GetEnvironmentVariable("PATH") ?? "";
        var searchNames = new List<string> { toolName };
        if (OperatingSystem.IsWindows())
            foreach (string ext in (Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE").Split(';', StringSplitOptions.RemoveEmptyEntries))
                searchNames.Add(toolName + ext);

        foreach (string dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string trimmed = dir.Trim().Trim('"');
            if (trimmed.Length == 0) continue;
            foreach (string name in searchNames)
            {
                try
                {
                    string c = Path.Combine(trimmed, name);
                    if (File.Exists(c)) return Path.GetFullPath(c);
                }
                catch { /* skip bad PATH entry */ }
            }
        }
        return null;
    }

    // Locate vcvars64.bat for the newest available Visual Studio / Build Tools install that has
    // the "Desktop development with C++" workload. Discovery order:
    //   1) vswhere.exe (ships with every VS Installer),
    //   2) a two-level managed walk of the standard install roots.
    private static string? FindVcVars64()
    {
        List<string> found = new List<string>();

        // 1) vswhere, if it can be launched. The installer directory is a single path segment,
        // "Microsoft Visual Studio" — Path.Combine must receive it as ONE argument; splitting it
        // into two segments produces a non-existent path and silently kills this whole branch.
        string pfX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        string vswhere = Path.Combine(pfX86, "Microsoft Visual Studio", "Installer", "vswhere.exe");
        if (File.Exists(vswhere))
        {
            try
            {
                var psi = new ProcessStartInfo(vswhere)
                {
                    RedirectStandardOutput = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                foreach (string a in new[] { "-all", "-products", "*", "-property", "installationPath" })
                    psi.ArgumentList.Add(a);
                using var p = Process.Start(psi)!;
                List<string> lines = new List<string>();
                string? l2;
                while ((l2 = p.StandardOutput.ReadLine()) != null)
                    if (!string.IsNullOrWhiteSpace(l2)) lines.Add(l2.Trim());
                p.WaitForExit();

                foreach (string line in lines)
                {
                    try
                    {
                        string vcvars = Path.Combine(line, "VC", "Auxiliary", "Build", "vcvars64.bat");
                        if (File.Exists(vcvars)) found.Add(vcvars);
                    }
                    catch { /* skip malformed vswhere output line */ }
                }
            }
            catch { /* vswhere not runnable here — fall through to the directory scan below */ }
        }

        // 2) Fallback: vswhere is not always installed. Walk <root>/<version>/<edition> directly;
        // both levels are listed with managed Directory APIs, which have been verified working on
        // Windows machines (including under Program Files (x86)) — a bounded two-level walk also
        // avoids the cost and abort-proneness of a recursive `dir /s` over an entire drive tree.
        string drive = Environment.GetEnvironmentVariable("SystemDrive") ?? "C:";
        var roots = new List<string>();
        void AddRoot(string r)
        {
            try
            {
                string f = Path.GetFullPath(r);
                if (!roots.Contains(f)) roots.Add(f);
            }
            catch { /* malformed root — skip */ }
        }
        AddRoot(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft Visual Studio"));
        AddRoot(Path.Combine(pfX86, "Microsoft Visual Studio"));
        AddRoot(Path.Combine(drive, "Program Files", "Microsoft Visual Studio"));
        AddRoot(Path.Combine(drive, "Program Files (x86)", "Microsoft Visual Studio"));

        foreach (string root in roots)
        {
            string[] versionDirs;
            try { versionDirs = Directory.GetDirectories(root); } catch { continue; }

            foreach (string versionDir in versionDirs)
            {
                // Skip obvious non-version entries (e.g. "Installer") cheaply before listing.
                var vName = System.IO.Path.GetFileName(versionDir);
                if (vName.Length == 0 || !char.IsDigit(vName[0])) continue;

                string[] editionDirs;
                try { editionDirs = Directory.GetDirectories(versionDir); } catch { continue; }

                foreach (string editionDir in editionDirs)
                {
                    string vcvars = Path.Combine(editionDir, "VC", "Auxiliary", "Build", "vcvars64.bat");
                    if (File.Exists(vcvars)) found.Add(vcvars);
                }
            }
        }

        // De-duplicate, preferring the shortest equivalent form.
        var candidates = new List<string>();
        foreach (string c in found)
            if (!candidates.Any(x => string.Equals(System.IO.Path.GetFullPath(x), System.IO.Path.GetFullPath(c), StringComparison.OrdinalIgnoreCase)))
                candidates.Add(c);

        // 3) Pick the most recent-looking installation, same scoring as before:
        // vcvars64.bat lives at <VS root>/<version>/<edition>/VC/Auxiliary/Build/vcvars64.bat,
        // so the version folder name is five directory levels above the file.
        string? best = null;
        int bestScore = -1;
        foreach (string c in candidates)
        {
            // vcvars64.bat lives at <VS root>/<version>/<edition>/VC/Auxiliary/Build/vcvars64.bat,
            // so the version folder name is five directory levels above the file.
            string dir = c;
            for (int i = 0; i < 5; i++)
            {
                var up = Path.GetDirectoryName(dir);
                if (up == null) break;
                dir = up;
            }
            string versionFolderName = Path.GetFileName(dir);
            int score;
            if (!int.TryParse(versionFolderName, out score) || score < 2015 || score > 2999)
                score = 9999; // e.g. "18" (VS 2025 internal versioning) — treat as newest
            if (score > bestScore) { bestScore = score; best = c; }
        }
        return best;
    }


    // =========================================================
    // C# CODE BUILDER
    // =========================================================
    private class CSharpCodeBuilder
    {
        private readonly List<string> _lines = new();
        private readonly Dictionary<uint, string> _labels = new();
        private readonly HashSet<string> _emittedLabels = new();

        public void StartFunction(uint entryPoint)
        {
            _lines.Add($"    public static void func_{entryPoint:X8}()");
            _lines.Add("    {");
        }

        public void EndFunction()
        {
            _lines.Add("    }");
        }

        public void StartBlock(uint addr)
        {
            EmitLabel(addr);
        }

        public void EmitInstruction(MIPSInstruction instr)
        {
            EmitLabel(instr.Address);
            _lines.Add($"        // {instr}");
        }

        public void EmitSyscall(int id, MIPSSemanticLayer.SyscallSemantic semantic)
        {
            _lines.Add($"        // SYSCALL {id:X}: {semantic.Name}");
            _lines.Add($"        {semantic.Emit}");
        }

        public void SetExits(List<uint> exits)
        {
            if (exits == null) return;

            foreach (var e in exits)
                EmitLabel(e);
        }

        public string BuildText()
            => string.Join(Environment.NewLine, _lines);

        private string GetLabel(uint addr)
        {
            if (!_labels.TryGetValue(addr, out var label))
            {
                label = $"loc_{addr:X8}";
                _labels[addr] = label;
            }
            return label;
        }

        private void EmitLabel(uint addr)
        {
            var label = GetLabel(addr);

            if (_emittedLabels.Add(label))
                _lines.Add($"    {label}:");
        }
    }

    // =========================================================
    // PSEUDOCODE BUILDER
    // =========================================================
    private class PseudocodeBuilder
    {
        private readonly List<string> _lines = new();
        private readonly Dictionary<uint, string> _labels = new();

        public void StartFunction(uint entry)
        {
            _lines.Add($"void func_{entry:X8}()");
            _lines.Add("{");
        }

        public void EndFunction()
        {
            _lines.Add("}");
        }

        public void StartBlock(uint addr)
        {
            _lines.Add($"    {GetLabel(addr)}:");
        }

        public void EmitInstruction(MIPSInstruction instr)
        {
            _lines.Add($"    // {instr}");
        }

        public void SetExits(List<uint> exits)
        {
            if (exits == null) return;

            foreach (var e in exits)
                GetLabel(e);
        }

        public string BuildText()
            => string.Join(Environment.NewLine, _lines);

        private string GetLabel(uint addr)
        {
            if (!_labels.TryGetValue(addr, out var label))
            {
                label = $"loc_{addr:X8}";
                _labels[addr] = label;
            }
            return label;
        }
    }
}
