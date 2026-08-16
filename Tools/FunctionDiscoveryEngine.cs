using System;
using System.Collections.Generic;
using System.Linq;

public class FunctionDiscoveryEngine
{
    private readonly Dictionary<uint, List<MIPSBasicBlockBuilder.BasicBlock>> _rawBlocks;
    private readonly PS2RAM _ram;

    public FunctionDiscoveryEngine(
        Dictionary<uint, List<MIPSBasicBlockBuilder.BasicBlock>> rawBlocks,
        PS2RAM ram)
    {
        _rawBlocks = rawBlocks;
        _ram = ram;
    }

    // =========================================================
    // SINGLE SOURCE OF TRUTH FUNCTION DISCOVERY
    // (REPLACES RecursiveFunctionResolver + IndirectFunctionResolver)
    // =========================================================
    public HashSet<uint> DiscoverFunctions()
    {
        Console.WriteLine("[FUNC] Unified discovery pipeline start");

        // -------------------------
        // STEP 1: FLATTEN CFG BLOCKS
        // -------------------------
        var flatBlocks = _rawBlocks.Values
            .SelectMany(x => x)
            .ToList();

        // -------------------------
        // STEP 2: CFG REFINEMENT
        // -------------------------
        var cfg = new ControlFlowGraphRefiner();
        var refined = cfg.Refine(flatBlocks);

        Console.WriteLine($"[FUNC] CFG blocks: {refined.Count}");

        // -------------------------
        // STEP 3: BUILD SEED SET
        // -------------------------
        var seeds = new HashSet<uint>();

        foreach (var b in refined)
        {
            seeds.Add(b.StartAddress);

            foreach (var s in b.Successors)
                seeds.Add(s);
        }

        foreach (var k in _rawBlocks.Keys)
            seeds.Add(k);

        // -------------------------
        // STEP 4: UNIFIED EXPANSION ENGINE
        // -------------------------
        var result = Expand(seeds);

        Console.WriteLine($"[FUNC] expanded functions: {result.Count}");

        // -------------------------
        // STEP 5: FINAL CLEANUP RULESET
        // -------------------------
        return Cleanup(result);
    }

    // =========================================================
    // UNIFIED EXPANSION ENGINE
    // (REPLACES BOTH OLD RESOLVERS)
    // =========================================================
    private HashSet<uint> Expand(HashSet<uint> seeds)
    {
        var result = new HashSet<uint>(seeds);
        var queue = new Queue<uint>(seeds);

        while (queue.Count > 0)
        {
            uint func = queue.Dequeue();

            foreach (var callee in ScanFunction(func))
            {
                if (result.Add(callee))
                    queue.Enqueue(callee);
            }
        }

        return result;
    }

    // =========================================================
    // SINGLE FUNCTION SCANNER (MERGED LOGIC)
    // Handles:
    // - jal (direct calls)
    // - jalr (indirect calls heuristic)
    // - computed jumps
    // =========================================================
    private List<uint> ScanFunction(uint funcStart)
    {
        var found = new List<uint>();

        uint pc = funcStart;
        const int maxInstructions = 256;

        for (int i = 0; i < maxInstructions; i++)
        {
            if (!IsCode(pc))
                break;

            uint raw = _ram.Read32(pc);
            var instr = MIPSDisassembler.Decode(pc, raw);

            // -------------------------
            // DIRECT CALL (jal)
            // -------------------------
            if (instr.Mnemonic == "jal")
            {
                if (IsCode(instr.TargetAddress))
                    found.Add(Normalize(instr.TargetAddress));
            }

            // -------------------------
            // INDIRECT CALL (jalr)
            // -------------------------
            if (instr.Mnemonic == "jalr")
            {
                found.AddRange(ResolveIndirect(instr));
            }

            // -------------------------
            // COMPUTED JUMP
            // -------------------------
            if (instr.IsJump && instr.Mnemonic != "jal")
            {
                if (IsCode(instr.TargetAddress))
                    found.Add(Normalize(instr.TargetAddress));
            }

            pc += 4;
        }

        return found;
    }

    // =========================================================
    // INDIRECT RESOLUTION (HEURISTIC LAYER)
    // (kept intentionally conservative)
    // =========================================================
    private IEnumerable<uint> ResolveIndirect(MIPSInstruction instr)
    {
        // Conservative heuristic: look backwards for a nearby `lui` + `ori`
        // sequence that materializes a 32-bit constant into the target register
        // e.g.  lui t9,0x1234; ori t9,t9,0x5678; ...; jalr t9
        var targetReg = instr.Rs;
        const int maxBack = 8; // check up to 8 instructions (32 bytes)

        for (int i = 1; i <= maxBack; i++)
        {
            uint scanAddr = instr.Address - (uint)(i * 4);
            if (scanAddr == 0 || !IsCode(scanAddr))
                break;

            uint raw = _ram.Read32(scanAddr);
            var dec = MIPSDisassembler.Decode(scanAddr, raw);

            if (dec.Mnemonic == "lui" && dec.Rt == targetReg)
            {
                // look forward for an `ori` that completes the constant
                for (int j = 1; j <= 4; j++)
                {
                    uint faddr = scanAddr + (uint)(j * 4);
                    if (!IsCode(faddr)) break;
                    uint fraw = _ram.Read32(faddr);
                    var fdec = MIPSDisassembler.Decode(faddr, fraw);
                    if ((fdec.Mnemonic == "ori" || fdec.Mnemonic == "addi" || fdec.Mnemonic == "addiu") && fdec.Rt == targetReg && fdec.Rs == targetReg)
                    {
                        uint high = (uint)dec.UImmediate;
                        uint low = (uint)fdec.UImmediate;
                        uint candidate = (high << 16) | low;
                        if (IsCode(candidate))
                            yield return Normalize(candidate);
                        yield break;
                    }
                }
            }
        }

        // Very conservative fallback: no resolution
        yield break;
    }

    // =========================================================
    // NORMALIZATION
    // =========================================================
    private uint Normalize(uint addr)
        => addr & 0xFFFFFFFC;

    // =========================================================
    // VALIDATION RULESET (GLOBAL AUTHORITY)
    // =========================================================
    private bool IsCode(uint addr)
    {
        if (addr < 0x00100000)
            return false;

        if (addr >= 0x02000000 && addr < 0x80000000)
            return false;

        if ((addr & 3) != 0)
            return false;

        return true;
    }

    // =========================================================
    // FINAL CLEANUP RULESET
    // =========================================================
    private HashSet<uint> Cleanup(HashSet<uint> input)
    {
        var output = new HashSet<uint>();

        foreach (var addr in input)
        {
            if (IsCode(addr))
                output.Add(Normalize(addr));
        }

        return output;
    }
}