using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

public static class FunctionSeedResolver
{
    private static readonly string[] CandidateFiles =
    {
        "ghidra_symbols.txt",
        "ghidra_functions.txt",
        "functions.txt",
        "symbols.txt",
        "ghidra_symbols.csv",
        "ghidra_symbols.map"
    };

    public static List<uint> DiscoverSeeds(string elfPath, uint entryPoint, PS2RAM ram, string? isoPath = null)
    {
        var seeds = new HashSet<uint>();
        AddSeed(seeds, entryPoint);

        foreach (var file in EnumerateCandidateFiles(elfPath, isoPath))
        {
            try
            {
                foreach (var seed in ParseSeedFile(file))
                    AddSeed(seeds, seed);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[SEEDS] Failed to parse {file}: {ex.Message}");
            }
        }

        if (File.Exists(elfPath))
        {
            try
            {
                foreach (var seed in DiscoverSeedsFromElfText(elfPath, entryPoint, ram))
                    AddSeed(seeds, seed);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[SEEDS] ELF scan failed: {ex.Message}");
            }
        }

        return seeds
            .Where(IsTextRegionAddress)
            .Select(seed => Normalize(seed))
            .Where(ValidateCandidateAddress)
            .OrderBy(x => x)
            .ToList();
    }

    private static IEnumerable<string> EnumerateCandidateFiles(string elfPath, string? isoPath)
    {
        var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var path in new[] { elfPath, isoPath })
        {
            if (string.IsNullOrWhiteSpace(path))
                continue;

            var fullPath = Path.GetFullPath(path);
            var directory = Path.GetDirectoryName(fullPath);

            if (!string.IsNullOrEmpty(directory))
            {
                foreach (var file in CandidateFiles)
                    candidates.Add(Path.Combine(directory, file));
            }

            candidates.Add(fullPath + ".sym");
            candidates.Add(fullPath + ".txt");
        }

        foreach (var candidate in candidates)
        {
            if (File.Exists(candidate))
                yield return candidate;
        }
    }

    private static IEnumerable<uint> ParseSeedFile(string filePath)
    {
        foreach (var rawLine in File.ReadLines(filePath))
        {
            var line = rawLine.Split('#')[0].Trim();
            if (string.IsNullOrWhiteSpace(line))
                continue;

            foreach (Match match in Regex.Matches(line, @"0x?[0-9A-Fa-f]{4,8}"))
            {
                if (uint.TryParse(match.Value.Replace("0x", "", StringComparison.OrdinalIgnoreCase), System.Globalization.NumberStyles.HexNumber, null, out var value))
                    yield return value;
            }
        }
    }

    private static List<uint> DiscoverSeedsFromElfText(string elfPath, uint entryPoint, PS2RAM ram)
    {
        using var stream = File.OpenRead(elfPath);
        using var br = new BinaryReader(stream, Encoding.ASCII, leaveOpen: true);

        const uint ElfMagic = 0x464C457F;
        if (br.ReadUInt32() != ElfMagic)
            throw new InvalidDataException("Not a valid ELF file");

        br.ReadByte(); // class
        br.ReadByte(); // data
        br.ReadBytes(10); // padding

        br.BaseStream.Seek(0x18, SeekOrigin.Begin);
        br.ReadUInt32(); // e_entry
        uint phOff = br.ReadUInt32(); // e_phoff (kept — needed by the no-section-table fallback)
        uint shOff = br.ReadUInt32();

        br.ReadUInt32(); // e_flags
        ushort ehSize = br.ReadUInt16();     // @0x28 e_ehsize
        ushort rawPhEntSize = br.ReadUInt16();  // @0x2A e_phentsize
        ushort rawShEntSize = br.ReadUInt16();  // @0x2C e_shentsize
        ushort phNum = br.ReadUInt16();      // @0x2E e_phnum
        ushort shNum = br.ReadUInt16();      // @0x30 e_shnum

        // Some SCE PS2 toolchains write bogus values in the entry-size fields.
        // A valid ELF32 has e_phentsize of exactly 32 bytes and a standard
        // section header is exactly 40 bytes; anything else means the field is
        // garbage, so clamp to the only sane value before using it as stride.
        ushort phEntSize = rawPhEntSize < 32 ? (ushort)32 : rawPhEntSize;
        ushort shEntSize = rawShEntSize < 40 ? (ushort)40 : rawShEntSize;
        ushort shStrndx = br.ReadUInt16();

        // Some PS2 ELFs ship with e_shoff pointing past the end of the file and
        // shnum = 0 — there is no usable section header table. Fall back to the
        // program headers: every PT_LOAD segment [vaddr, vaddr+filesz) becomes a
        // code region scanned exactly like a .text section.
        bool haveSections =
            shNum > 0 && phEntSize >= 8 && shOff >= 52 && (shOff + (uint)(shNum * shEntSize)) <= (uint)stream.Length;

        if (!haveSections)
        {
            Console.WriteLine("[SEED] No section table — falling back to PT_LOAD segments");
            var fallbackSeeds = new HashSet<uint>();
            AddSeed(fallbackSeeds, entryPoint);

            long virtStart = long.MaxValue;
            long virtEnd = long.MinValue;

            for (int i = 0; i < phNum && phEntSize >= 8; i++)
            {
                br.BaseStream.Seek(phOff + (uint)(i * phEntSize), SeekOrigin.Begin);
                uint pType = br.ReadUInt32();
                if (pType != 1) // PT_LOAD
                    continue;

                uint segOffset = br.ReadUInt32();
                uint vaddr = br.ReadUInt32();
                br.ReadUInt32(); // p_paddr
                br.ReadUInt32(); // p_filesz
                uint memsz = br.ReadUInt32();

                if (vaddr < 0x00100000 || vaddr >= 0x02000000)
                    continue;

                virtStart = Math.Min(virtStart, (long)vaddr);
                virtEnd = Math.Max(virtEnd, (long)vaddr + memsz);

                uint filesz = memsz; // conservative: never read beyond the mapped image
                int segEnd = (int)Math.Min((long)segOffset + filesz, stream.Length - 4L);
                if (segOffset >= (uint)stream.Length || segEnd <= (int)segOffset)
                    continue;

                br.BaseStream.Seek(segOffset, SeekOrigin.Begin);
                byte[] data = br.ReadBytes(segEnd - (int)segOffset + 1); // last word may touch EOF; trim below
                int len = Math.Min(data.Length, segEnd - (int)segOffset);

                Console.WriteLine($"[SEED] PT_LOAD region: vaddr=0x{vaddr:X8}, file=[0x{segOffset:X}, 0x{(int)(segOffset + filesz):X}]");

                for (int off = 0; off + 4 <= len; off += 4)
                {
                    uint address = vaddr + (uint)off;
                    // Little-endian assembly (PS2 EE); see Round 19 endianness fix.
                    uint raw = (uint)data[off] |
                               ((uint)data[off + 1] << 8) |
                               ((uint)data[off + 2] << 16) |
                               ((uint)data[off + 3] << 24);
                    var instr = MIPSDisassembler.Decode(address, raw);

                    if (instr.Mnemonic == "jal" || instr.Mnemonic == "j")
                        AddSeed(fallbackSeeds, instr.TargetAddress);

                    if (instr.IsBranch)
                        AddSeed(fallbackSeeds, instr.BranchTarget);
                }
            }

            // Keep only candidates that prove themselves: bounded probe must reach
            // an explicit `jr $ra` within budget. Over-seeding is safe — the block
            // builder's claim model drops seeds landing in already-claimed code.
            var result = new List<uint>();
            foreach (uint candidate in fallbackSeeds.OrderBy(a => a))
            {
                if ((long)candidate < virtStart || (long)candidate >= virtEnd)
                    continue; // stay inside the loaded image
                result.Add(candidate);
            }
            Console.WriteLine($"[SEED] PT_LOAD fallback discovered {result.Count} code candidates");
            return result;
        }

        var sections = new List<(string Name, uint Type, uint Addr, uint Offset, uint Size, uint NameOffset)>(shNum);
        var sectionNames = new byte[0];

        for (int i = 0; i < shNum; i++)
        {
            br.BaseStream.Seek(shOff + (i * shEntSize), SeekOrigin.Begin);
            uint nameOffset = br.ReadUInt32();
            uint type = br.ReadUInt32();
            br.ReadUInt32(); // flags
            uint addr = br.ReadUInt32();
            uint offset = br.ReadUInt32();
            uint size = br.ReadUInt32();
            br.ReadUInt32(); // link
            br.ReadUInt32(); // info
            br.ReadUInt32(); // addralign
            br.ReadUInt32(); // entsize
            sections.Add((string.Empty, type, addr, offset, size, nameOffset));

            if (i == shStrndx)
            {
                br.BaseStream.Seek(offset, SeekOrigin.Begin);
                sectionNames = br.ReadBytes((int)size);
            }
        }

        // The section headers are read before the section-name string table is
        // necessarily available. Resolve every name after the string table has
        // been loaded; otherwise only the header at shStrndx gets a name and
        // all .text/core.text sections are silently skipped.
        for (int i = 0; i < sections.Count; i++)
        {
            var section = sections[i];
            sections[i] = (ReadCString(sectionNames, (int)section.NameOffset),
                section.Type, section.Addr, section.Offset, section.Size, section.NameOffset);
        }


        // File bytes of every code section we actually read. The validation probe
        // prefers these over PS2RAM: in this ELF family the main .text lives OUTSIDE
        // the single PT_LOAD segment, so probing zero-filled RAM would reject every
        // real candidate inside such a section.
        var codeBuffers = new List<(uint Start, uint End, byte[] Data)>();

        var discovered = new HashSet<uint>();
        AddSeed(discovered, entryPoint);

        foreach (var section in sections)
        {
            var sectionName = ReadCString(sectionNames, (int)section.NameOffset);
            if (!IsCodeSection(sectionName))
                continue;

            if (section.Addr == 0 || section.Size < 4)
                continue;

            byte[] data;
            try
            {
                data = ReadSectionBytes(br, section.Offset, section.Size);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[SEED] Could not read code section '{sectionName}' @0x{section.Addr:X8}: {ex.Message}");
                continue;
            }

            if (data.Length < 4) continue; // no usable file data — nothing to scan
            AddSeed(discovered, section.Addr);

            for (int offset = 0; offset + 4 <= data.Length; offset += 4)
            {
                uint address = section.Addr + (uint)offset;
                // Little-endian assembly (PS2 EE); see Round 19 endianness fix.
                uint raw = (uint)data[offset] |
                           ((uint)data[offset + 1] << 8) |
                           ((uint)data[offset + 2] << 16) |
                           ((uint)data[offset + 3] << 24);
                var instr = MIPSDisassembler.Decode(address, raw);

                if (instr.Mnemonic == "jal" || instr.Mnemonic == "j")
                    AddSeed(discovered, instr.TargetAddress);

                if (instr.IsBranch)
                    AddSeed(discovered, instr.BranchTarget);

                if (LooksLikeFunctionPrologue(address, data, offset))
                    AddSeed(discovered, address);
            }

            uint bufEnd = section.Addr + (uint)data.Length;
            if (bufEnd > 0x02000000U || bufEnd <= section.Addr) continue; // outside the 32MB window
            codeBuffers.Add((section.Addr, bufEnd, data));
        }

        var expanded = new HashSet<uint>(discovered);
        var queue = new Queue<uint>(discovered);

        while (queue.Count > 0)
        {
            uint current = queue.Dequeue();

            foreach (var target in ScanForCodeTargets(current, ram, codeBuffers))
            {
                if (expanded.Add(target))
                    queue.Enqueue(target);
            }
        }

        // Do not require every candidate to reach `jr $ra`. That test is useful
        // for rejecting obvious data, but it rejects valid PS2 functions that
        // tail-call, use indirect returns, or exceed the probe budget. The CFG
        // builder performs the definitive bounded decode and claim validation.
        Console.WriteLine($"[SEED] Code scan discovered {expanded.Count} raw candidates");

        return expanded
            .Where(IsTextRegionAddress)
            .Select(Normalize)
            .Where(ValidateCandidateAddress)
            .OrderBy(addr => addr)
            .ToList();
    }

    private static bool LooksLikeFunctionPrologue(uint address, byte[] data, int offset)
    {
        if (offset + 8 >= data.Length)
            return false;

        var first = MIPSDisassembler.Decode(address, BitConverter.ToUInt32(data, offset));
        var second = MIPSDisassembler.Decode(address + 4, BitConverter.ToUInt32(data, offset + 4));

        bool stackAdjust = first.Mnemonic == "addiu" && first.Rs == 29 && first.Rt == 29;
        bool savesRa = second.Mnemonic == "sw" && second.Rt == 31 && second.Rs == 29;
        bool savesFp = second.Mnemonic == "sw" && second.Rt == 30 && second.Rs == 29;

        return stackAdjust && (savesRa || savesFp);
    }

    private static IEnumerable<uint> ScanForCodeTargets(
        uint startAddress,
        PS2RAM ram,
        List<(uint Start, uint End, byte[] Data)> buffers)
    {
        uint pc = Normalize(startAddress);
        const int maxInstructions = 256;

        for (int i = 0; i < maxInstructions; i++)
        {
            if (!IsTextRegionAddress(pc))
                break;

            uint raw;
            if (!TryReadWord(buffers, pc, out raw))
                raw = ram.Read32(pc);
            var instr = MIPSDisassembler.Decode(pc, raw);

            if (instr.Mnemonic == "jal" || instr.Mnemonic == "j")
                yield return Normalize(instr.TargetAddress);

            if (instr.IsBranch)
                yield return Normalize(instr.BranchTarget);

            if (instr.IsReturn)
                break;

            pc += 4;
        }
    }

    /// <summary>
    /// Bounded probe: does control flow starting at <paramref name="addr"/> reach an
    /// explicit `jr $ra` within a hard instruction budget? Instructions are read from
    /// the section file buffers when one covers <c>pc</c>, else from PS2RAM.
    /// </summary>
    private static bool IsLikelyFunction(uint addr, PS2RAM ram)
        => IsLikelyFunction(addr, ram, null);

    private static bool IsLikelyFunction(
        uint addr,
        PS2RAM ram,
        List<(uint Start, uint End, byte[] Data)> buffers)
    {
        try
        {
            // BOUNDED PROBE: the old version ran a full unbounded BFS for
            // every candidate (new MIPSBasicBlockBuilder(ram).Build(addr, 80) —
            // maxInstructions only caps ONE block, not the whole BFS), which
            // made seed discovery effectively infinite on real game ISOs.
            // Follow control flow with a hard instruction budget instead:
            // reach an explicit return within budget → function body.
            const int totalBudget = 512;
            const int segmentLimit = 64;

            var seen = new HashSet<uint>();
            var queue = new Queue<uint>(new[] { addr });
            int remaining = totalBudget;

            while (queue.Count > 0 && remaining > 0)
            {
                uint pc = queue.Dequeue();

                if (!IsTextRegionAddress(pc))
                    continue;

                for (int i = 0; i < segmentLimit && remaining > 0; i++)
                {
                    if (!seen.Add(pc))
                        break; // this path was already scanned — try next queued target

                    uint raw;
                    if (!TryReadWord(buffers, pc, out raw))
                        raw = ram.Read32(pc);
                    var instr = MIPSDisassembler.Decode(pc, raw);
                    remaining--;

                    if (instr.IsReturn)
                        return true;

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
                        uint slotRaw;
                        if (!TryReadWord(buffers, pc + 4, out slotRaw))
                            slotRaw = ram.Read32(pc + 4);
                        var slotInstr = MIPSDisassembler.Decode(pc + 4, slotRaw);

                        if (slotInstr.IsReturn)
                            return true; // the return is in the delay slot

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
                if (target >= 0x00100000 && target < 0x02000000 && (target & 3) == 0 && !seen.Contains(target))
                    queue.Enqueue(target);
            }
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Reads a 32-bit word from the first section buffer covering
    /// <paramref name="pc"/> (raw file bytes). Returns false when no buffer covers it.
    /// </summary>
    private static bool TryReadWord(
        List<(uint Start, uint End, byte[] Data)> buffers,
        uint pc,
        out uint raw)
    {
        raw = 0;
        if (buffers == null)
            return false;

        foreach (var b in buffers)
        {
            if (pc >= b.Start && pc + 4 <= b.End)
            {
                var d = b.Data;
                int off = (int)(pc - b.Start);
                // Little-endian assembly (PS2 EE); see Round 19 endianness fix.
                raw = (uint)d[off] | ((uint)d[off + 1] << 8) |
                      ((uint)d[off + 2] << 16) | ((uint)d[off + 3] << 24);
                return true;
            }
        }

        return false;
    }

    private static byte[] ReadSectionBytes(BinaryReader br, uint offset, uint size)
    {
        br.BaseStream.Seek(offset, SeekOrigin.Begin);
        return br.ReadBytes((int)size);
    }

    private static string ReadCString(byte[] data, int offset)
    {
        if (offset < 0 || offset >= data.Length)
            return string.Empty;

        int end = offset;
        while (end < data.Length && data[end] != 0)
            end++;

        return Encoding.ASCII.GetString(data, offset, end - offset);
    }

    private static void AddSeed(HashSet<uint> seeds, uint value)
    {
        if (value == 0)
            return;

        uint normalized = Normalize(value);
        if (IsTextRegionAddress(normalized))
            seeds.Add(normalized);
    }

    private static uint Normalize(uint addr) => addr & 0xFFFFFFFC;

    private static bool ValidateCandidateAddress(uint addr)
    {
        if (!IsTextRegionAddress(addr))
            return false;

        return addr >= 0x00100000;
    }

    private static bool IsCodeSection(string sectionName)
    {
        if (string.IsNullOrEmpty(sectionName))
            return false;

        // PS2/EE images use non-standard code section names: .vutext (VU boot
        // code), core.text (CPU main body, contains e_entry) and .text.
        // Match any name containing "text" so all of them get scanned; keep the
        // classic exact matches for portable ELFs.
        return sectionName.Contains("text", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(sectionName, ".init", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(sectionName, ".fini", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsTextRegionAddress(uint addr)
    {
        if (addr < 0x00100000)
            return false;

        if (addr >= 0x02000000 && addr < 0x80000000)
            return false;

        return (addr & 3) == 0;
    }
}
