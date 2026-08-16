using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

public class MIPSDecompiler
{
    private readonly PS2RAM _ram;

    public MIPSDecompiler(PS2RAM ram)
    {
        _ram = ram;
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

    public string GenerateCModule(
        string moduleName,
        uint entryPoint,
        Dictionary<uint, List<MIPSBasicBlockBuilder.BasicBlock>> functionBlocks)
    {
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
            "u8 mem[MEM_SIZE];",
            "",
            "static u32 load_u32(u32 addr)",
            "{",
            "    u32 baseAddr = addr & MEM_MASK;",
            "    return ((u32)mem[baseAddr] << 24) |",
            "           ((u32)mem[baseAddr + 1] << 16) |",
            "           ((u32)mem[baseAddr + 2] << 8) |",
            "           ((u32)mem[baseAddr + 3]);",
            "}",
            "",
            "static void store_u32(u32 addr, u32 value)",
            "{",
            "    u32 baseAddr = addr & MEM_MASK;",
            "    mem[baseAddr] = (u8)(value >> 24);",
            "    mem[baseAddr + 1] = (u8)(value >> 16);",
            "    mem[baseAddr + 2] = (u8)(value >> 8);",
            "    mem[baseAddr + 3] = (u8)value;",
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
                    if (instr.Mnemonic == "jal" && instr.TargetAddress != 0)
                        calledFunctionTargets.Add(instr.TargetAddress);
                }
            }
        }

        foreach (var fn in functionBlocks.OrderBy(k => k.Key))
        {
            lines.Add($"void func_{fn.Key:X8}(void);");
        }

        foreach (var target in calledFunctionTargets.OrderBy(a => a))
        {
            if (!allKnownFunctionTargets.Contains(target))
                lines.Add($"void func_{target:X8}(void);");
        }

        lines.Add("");

        foreach (var fn in functionBlocks.OrderBy(k => k.Key))
        {
            lines.Add($"void func_{fn.Key:X8}(void)");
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

            foreach (var block in orderedBlocks)
            {
                foreach (var instr in block.Instructions)
                {
                    var line = TranslateInstructionToC(instr, fn.Key);
                    if (!string.IsNullOrWhiteSpace(line))
                        lines.Add("    " + line);
                }

                if (block.Exits.Count > 0)
                {
                    foreach (var exit in block.Exits.Distinct())
                    {
                        lines.Add($"    /* fallthrough/branch target: 0x{exit:X8} */");
                    }
                }
            }

            lines.Add("}");
            lines.Add("");
        }

        foreach (var target in calledFunctionTargets.OrderBy(a => a))
        {
            if (!allKnownFunctionTargets.Contains(target))
            {
                lines.Add($"void func_{target:X8}(void)");
                lines.Add("{");
                lines.Add($"    printf(\"[UNRESOLVED CALL] func_{target:X8}()\\n\");");
                lines.Add("    exit(1);");
                lines.Add("}");
                lines.Add("");
            }
        }

        return string.Join(Environment.NewLine, lines);
    }

    public string GenerateCLauncher(string moduleName, uint entryPoint)
    {
        return $"#include \"{moduleName}_runtime.c\"\n#include \"{moduleName}.c\"\n\nint main(void) {{\n    InitRegisters();\n    LoadMemoryImage();\n    func_{entryPoint:X8}();\n    return 0;\n}}\n";
    }

    public string GenerateCRuntime(string moduleName)
    {
        var lines = new List<string>
        {
            "#include <stdint.h>",
            "#include <stdio.h>",
            "#include <stdlib.h>",
            "#include <string.h>",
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
            "static void UnknownSyscall(int id)",
            "{",
            "    fprintf(stderr, \"[UNKNOWN SYSCALL] 0x%02x\\n\", id);",
            "    fflush(stderr);",
            "}",
            "",
            "static void UnresolvedBranch(const char* kind, unsigned int reg)",
            "{",
            "    fprintf(stderr, \"[UNRESOLVED %s] register $%u\\n\", kind, reg);",
            "    exit(1);",
            "}",
            "",
            "static void ExitProgram(void)",
            "{",
            "    exit(0);",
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

        if (instr.Mnemonic == "ori")
            return $"gpr[{instr.Rt}] = gpr[{instr.Rs}] | 0x{instr.UImmediate:X};";

        if (instr.Mnemonic == "andi")
            return $"gpr[{instr.Rt}] = gpr[{instr.Rs}] & 0x{instr.UImmediate:X};";

        if (instr.Mnemonic == "lui")
            return $"gpr[{instr.Rt}] = 0x{instr.UImmediate:X} << 16;";

        if (instr.Mnemonic == "lw")
            return $"gpr[{instr.Rt}] = load_u32(gpr[{instr.Rs}] + {instr.Immediate});";

        if (instr.Mnemonic == "sw")
            return $"store_u32(gpr[{instr.Rs}] + {instr.Immediate}, gpr[{instr.Rt}]);";

        if (instr.Mnemonic == "beq")
        {
            if (instr.Rs == instr.Rt)
                return $"goto {BuildLabelName(functionAddress, instr.BranchTarget)};";

            return $"if (gpr[{instr.Rs}] == gpr[{instr.Rt}]) goto {BuildLabelName(functionAddress, instr.BranchTarget)};";
        }

        if (instr.Mnemonic == "bne")
        {
            if (instr.Rs == instr.Rt)
                return $"/* branch never taken */";

            return $"if (gpr[{instr.Rs}] != gpr[{instr.Rt}]) goto {BuildLabelName(functionAddress, instr.BranchTarget)};";
        }

        if (instr.Mnemonic == "bltz")
            return $"if ((s32)gpr[{instr.Rs}] < 0) goto {BuildLabelName(functionAddress, instr.BranchTarget)};";

        if (instr.Mnemonic == "bgez")
            return $"if ((s32)gpr[{instr.Rs}] >= 0) goto {BuildLabelName(functionAddress, instr.BranchTarget)};";

        if (instr.Mnemonic == "jal")
            return $"{{ u32 saved_ra = ra; ra = 0; func_{instr.TargetAddress:X8}(); ra = saved_ra; }}";

        if (instr.Mnemonic == "jalr")
        {
            if (instr.Rs == 31)
                return "return;";

            return $"UnresolvedBranch(\"jalr\", {instr.Rs}); return;";
        }

        if (instr.Mnemonic == "jr")
        {
            if (instr.Rs == 31)
                return "return;";

            return $"UnresolvedBranch(\"jr\", {instr.Rs}); return;";
        }

        if (instr.IsSyscall)
            return PS2SyscallEmitter.Emit(instr);

        return $"/* {instr.Mnemonic} {instr.Operands} */";
    }

    private string BuildFunctionDeclaration(uint targetAddress)
    {
        return $"void func_{targetAddress:X8}(void);";
    }

    public bool TryCompileModule(string moduleName, string outputDirectory, out string executablePath, out string output)
    {
        executablePath = Path.Combine(outputDirectory, moduleName);
        output = string.Empty;

        try
        {
            string compiler = "cc";
            if (!File.Exists("/usr/bin/cc") && !File.Exists("/usr/local/bin/cc") && !File.Exists("/opt/homebrew/bin/cc"))
                compiler = "clang";

            var sourcePath = Path.Combine(outputDirectory, moduleName + "_launcher.c");
            var runtimePath = Path.Combine(outputDirectory, moduleName + "_runtime.c");

            var psi = new ProcessStartInfo
            {
                FileName = compiler,
                WorkingDirectory = outputDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            psi.ArgumentList.Add(sourcePath);
            psi.ArgumentList.Add(runtimePath);
            psi.ArgumentList.Add("-std=c99");
            psi.ArgumentList.Add("-O2");
            psi.ArgumentList.Add("-o");
            psi.ArgumentList.Add(executablePath);

            using var compile = Process.Start(psi);
            if (compile == null)
            {
                output = "Compiler process failed to start.";
                return false;
            }

            output = compile.StandardOutput.ReadToEnd() + compile.StandardError.ReadToEnd();
            compile.WaitForExit();

            if (compile.ExitCode != 0)
            {
                output = "Compile failed: " + output;
                return false;
            }

            output = "Compile succeeded.";
            return true;
        }
        catch (Exception ex)
        {
            output = ex.ToString();
            return false;
        }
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
