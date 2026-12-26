using System;
using System.Collections.Generic;

public class MIPSBasicBlockBuilder
{
    private readonly PS2RAM _ram;

    // =========================================================
    // SHARED STATE (one builder = one global pass)
    //
    // Each instruction address in RAM is claimed by at most ONE
    // function key. Seeds are processed in the order Build() is
    // called: an earlier seed owns any overlapping instructions, so
    // later seeds get exactly their own entry block (plus whatever
    // code is not yet claimed). This keeps the total work bounded
    // by O(reachable .text) no matter how many seeds are built.
    // =========================================================
    private readonly HashSet<uint> _visited = new();
    private readonly Dictionary<uint, BasicBlock> _blockMap = new();

    public const int MAX_TOTAL_INSTRUCTIONS = 4_000_000;

    private bool _capAnnounced = false;

    // =========================
    // SEED REGISTRY (function-aware walking)
    // =========================
    private readonly HashSet<uint> _seedEntries = new();   // function entries known before building
    private readonly HashSet<uint> _discoveredEntries = new(); // call targets found while building

    public MIPSBasicBlockBuilder(PS2RAM ram)
    {
        _ram = ram;
    }

    /// <summary>Total instructions decoded so far on this instance (diagnostics).</summary>
    public int InstructionsDecoded => _visited.Count;

    // Register all known function entries BEFORE the first Build() call.
    // While walking a function, execution stops at any registered entry —
    // that is what keeps overlapping/adjacent functions from swallowing
    // each other (e.g. a caller falling through into the next function,
    // or a `jr $ra` epilogue running into the following prologue).
    public void RegisterEntries(IEnumerable<uint> entries)
    {
        foreach (var e in entries)
            _seedEntries.Add(e);
    }

    public bool IsFunctionEntry(uint address) =>
        _seedEntries.Contains(address) || _discoveredEntries.Contains(address);

    /// <summary>True if this address is already claimed by a built basic block.</summary>
    public bool IsAddressClaimed(uint address) => _visited.Contains(address);

    /// <summary>All known function entries (registered seeds + call targets noted while walking)
    /// that do not yet have their own built blocks. Build() on an already-claimed address is a
    /// cheap no-op, so it is safe to build every address in this set.</summary>
    public IEnumerable<uint> GetUnbuiltFunctionEntries()
    {
        foreach (var entry in _seedEntries)
            if (!_visited.Contains(entry))
                yield return entry;

        foreach (var entry in _discoveredEntries)
            if (!_visited.Contains(entry) && !_seedEntries.Contains(entry))
                yield return entry;
    }

    // PS2 main RAM is 32MB. Addresses outside it get wrapped by PS2RAM
    // (& 0x01FFFFFF), which would drag the scan into unrelated data and
    // kernel regions, exploding the BFS — never follow targets outside
    // [0x00100000, 0x02000000).
    private static bool IsFollowableAddress(uint address)
    {
        return address >= 0x00100000 && (address & ~0x01FFFFFFu) == 0;
    }

    // =========================
    // CODE-REGION AWARENESS (OpenGOAL-style section-scoped recovery)
    // =========================
    // The ELF's own segment table knows exactly which address ranges hold
    // executable code (.vutext, core.text, .text). OpenGOAL only recovers
    // functions from known code sections; decoding data as instructions is
    // what spawns phantom "functions" inside rodata gaps (e.g. 0x13CFC4 in
    // the gap between core.text and .text) whose flow then wanders through
    // arbitrary bytes until it dies at an unrecovered address. When regions
    // are registered, decoding is confined to them:
    //   - Build() refuses out-of-region start addresses entirely;
    //   - a linear walk stops cleanly when the next PC leaves every region;
    //   - branch/jump targets outside regions still record an Exit (so the
    //     C-level FlowNext/UnresolvedBranch behavior and the session's clean
    //     stop at that exact address are unchanged), but they are never
    //     enqueued for decoding nor registered as function entries.
    private readonly List<(uint Start, uint End)> _codeRegions = new();

    /// <summary>Register the executable code ranges (from the ELF section table).
    /// Call before the first Build(). If no regions are ever registered, every
    /// address inside the followable window is treated as potential code.</summary>
    public void RegisterCodeRegions(IEnumerable<(uint Start, uint End)> regions)
    {
        foreach (var r in regions)
            _codeRegions.Add((r.Start & ~3u, r.End));
    }

    /// <summary>True if this address lies inside a registered code section.</summary>
    public bool IsInCodeRegion(uint address)
    {
        if (_codeRegions.Count == 0) return true; // legacy: no sections registered
        foreach (var r in _codeRegions)
            if (address >= r.Start && address < r.End)
                return true;
        return false;
    }

    // A new function entry discovered from a jal/jalr target while building.
    private void NoteEntry(uint address, bool log = true)
    {
        if (!IsFollowableAddress(address)) return;
        // Data-gap targets are recorded in Exits (C-level flow) but never
        // become function entries: that is what killed the phantom chain.
        if (!IsInCodeRegion(address))
            return;
        if (_seedEntries.Contains(address) || _discoveredEntries.Contains(address))
            return;
        _discoveredEntries.Add(address);
        if (log && IsFunctionEntryLogThrottled())
            Console.WriteLine($"[CFG] Discovered function entry at 0x{address:X8}");
    }

    private static int _entryLogs = 0;
    // Log the first few discovered entries, then every 512th one — real ISOs
    // produce thousands of jal targets and we don't want to spam the console.
    private bool IsFunctionEntryLogThrottled()
    {
        if (_entryLogs < 8) return true;
        return _entryLogs % 512 == 0;
    }

    public List<BasicBlock> Build(uint startAddress, int maxInstructions = 500)
    {
        var newBlocks = new List<BasicBlock>();

        // Region already covered by an earlier call — nothing to do.
        if (_visited.Contains(startAddress))
            return newBlocks;

        if (!IsFollowableAddress(startAddress))
            return newBlocks;

        // Section-scoped recovery (OpenGOAL): an entry outside every known code
        // section lives in data. Refuse before decoding anything.
        if (!IsInCodeRegion(startAddress))
            return newBlocks;

        if (_visited.Count >= MAX_TOTAL_INSTRUCTIONS)
            return newBlocks;

        Console.WriteLine($"[CFG] Building basic blocks from 0x{startAddress:X8}...");

        var workQueue = new Queue<uint>();
        workQueue.Enqueue(startAddress);

        while (workQueue.Count > 0)
        {
            uint pc = workQueue.Dequeue();

            if (_visited.Contains(pc))
                continue;

            // Defense in depth: a dequeued PC must sit inside a code section.
            if (!IsInCodeRegion(pc))
                continue;

            // Global cap: stop expanding, keep the partial result.
            if (_visited.Count >= MAX_TOTAL_INSTRUCTIONS)
            {
                return newBlocks;
            }

            var block = new BasicBlock(pc);

            _blockMap[pc] = block;
            newBlocks.Add(block);

            uint currentPc = pc;

            for (int i = 0; i < maxInstructions; i++)
            {
                if (_visited.Contains(currentPc))
                    break;

                if (_visited.Count >= MAX_TOTAL_INSTRUCTIONS)
                    return newBlocks;

                // Section boundary reached: stop decoding here. The block's
                // trailing flow hands off to this address via FlowNext and the
                // session engine stops cleanly at the first byte outside code
                // instead of walking into data.
                if (!IsInCodeRegion(currentPc))
                    break;

                _visited.Add(currentPc);

                uint raw = _ram.Read32(currentPc);

                MIPSInstruction instr =
                    MIPSDisassembler.Decode(currentPc, raw);

                block.Instructions.Add(instr);

                // A registered seed is an independently discovered function
                // entry. Stop only at those entries; discovered branch targets
                // are ordinary CFG nodes and must remain in the current body.
                uint nextPc = currentPc + 4;
                if (nextPc != startAddress && _seedEntries.Contains(nextPc))
                {
                    block.Exits.Add(nextPc);
                    break;
                }

                // =========================
                // BRANCH
                // =========================
                if (instr.IsBranch)
                {
                    uint target = instr.BranchTarget;
                    uint fallthrough = currentPc + 8;

                    uint delayRaw = _ram.Read32(currentPc + 4);

                    block.Instructions.Add(
                        MIPSDisassembler.Decode(
                            currentPc + 4,
                            delayRaw
                        )
                    );

                    if (IsFollowableAddress(target))
                    {
                        block.Exits.Add(target);
                        NoteEntry(target, log: false); // branch target = potential entry
                    }

                    if (IsFollowableAddress(fallthrough))
                        block.Exits.Add(fallthrough);

                    Console.WriteLine(
                        $"[CFG] Branch at 0x{currentPc:X8} -> 0x{target:X8} / 0x{fallthrough:X8}"
                    );

                    // Only walk targets that live inside a code section: branch
                    // edges into data gaps stay in Exits (for the C-level flow)
                    // but are never decoded as instructions.
                    if (IsFollowableAddress(target) &&
                        IsInCodeRegion(target) &&
                        !_visited.Contains(target) &&
                        !_blockMap.ContainsKey(target))
                    {
                        workQueue.Enqueue(target);
                    }

                    if (IsFollowableAddress(fallthrough) &&
                        IsInCodeRegion(fallthrough) &&
                        !_visited.Contains(fallthrough) &&
                        !_blockMap.ContainsKey(fallthrough))
                    {
                        workQueue.Enqueue(fallthrough);
                    }

                    break;
                }

                // =========================
                // JUMP / CALL
                // =========================
                if (instr.IsJump)
                {
                    uint target = instr.TargetAddress;

                    uint delayRaw = _ram.Read32(currentPc + 4);

                    block.Instructions.Add(
                        MIPSDisassembler.Decode(
                            currentPc + 4,
                            delayRaw
                        )
                    );

                    if (instr.Mnemonic == "jal" || instr.Mnemonic == "jalr")
                    {
                        // Call: record the target as a function entry so later
                        // walking treats it as its own function.
                        NoteEntry(target);
                    }

                    block.Exits.Add(target);

                    Console.WriteLine(
                        $"[CFG] Jump at 0x{currentPc:X8} -> 0x{target:X8}"
                    );

                    // A call target is a separate function. Do not enqueue it
                    // in this function's work queue: doing so claims the callee
                    // instructions under the caller and leaves expansion with
                    // no body to build.

                    break;
                }

                // =========================
                // RETURN
                // =========================
                if (instr.IsReturn)
                {
                    uint delayRaw = _ram.Read32(currentPc + 4);

                    block.Instructions.Add(
                        MIPSDisassembler.Decode(
                            currentPc + 4,
                            delayRaw
                        )
                    );

                    Console.WriteLine(
                        $"[CFG] Return at 0x{currentPc:X8}"
                    );

                    break;
                }

                currentPc += 4;
            }
        }

        if (!_capAnnounced && _visited.Count >= MAX_TOTAL_INSTRUCTIONS)
        {
            Console.WriteLine(
                $"[CFG] Instruction cap reached ({MAX_TOTAL_INSTRUCTIONS}) — stopping expansion"
            );
            _capAnnounced = true;
        }

        Console.WriteLine($"[CFG] Blocks created: {newBlocks.Count}");

        return newBlocks;
    }

    // =========================
    // BASIC BLOCK STRUCTURE
    // =========================
    public class BasicBlock
    {
        public uint StartAddress;

        public List<MIPSInstruction> Instructions = new();

        public List<uint> Exits = new();

        public BasicBlock(uint start)
        {
            StartAddress = start;
        }
    }
}
